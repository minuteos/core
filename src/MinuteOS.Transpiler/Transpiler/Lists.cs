using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

/// <summary>A list of values is an array C# makes, which nothing here stores: it is braces, and only where C++ says what they mean (docs/dialect.md, Core contracts).</summary>
static class Lists
{
    public static void Validate(SemanticModel model, SyntaxNode root)
    {
        // an attribute's arguments and a native stub's body are never emitted
        var emitted = root.DescendantNodes().Select(n => model.GetOperation(n)).OfType<IOperation>().Where(op => op is { Parent: null } and not IAttributeOperation)
            .Where(op => !ObjectModel.NativeMember(model.GetDeclaredSymbol(op.Syntax) ?? model.GetEnclosingSymbol(op.Syntax.SpanStart)));
        foreach (var list in emitted.SelectMany(op => op.DescendantsAndSelf()).Where(Listed))
        {
            if (Braced(list)) continue;
            if (list.Parent is IArgumentOperation { ArgumentKind: ArgumentKind.ParamArray or ArgumentKind.ParamCollection })
                throw new TranspileException(
                    $"`{list.Syntax}` at {list.Syntax.GetLocation().GetLineSpan()} gives a `params` parameter its elements one by one - the array C# makes "
                    + "of them has no storage here (docs/dialect.md)");
            // the empty one is the empty value of what takes it (CppCodeGenerator.Empty)
            if (list is IArrayCreationOperation { Initializer.ElementValues.Length: > 0 } or ICollectionExpressionOperation { Elements.Length: > 0 })
                throw new TranspileException(
                    $"`{list.Syntax}` at {list.Syntax.GetLocation().GetLineSpan()} is not supported - a list of values is an array C# makes, which has "
                    + "no storage here (docs/dialect.md)");
        }
    }

    /// <summary>Whether an expression is a list that is printed as braces.</summary>
    public static bool Braced(ExpressionSyntax e, SemanticModel model) => model.GetOperation(Held.Peeled(e)) is { } list && Listed(list) && Braced(list);

    static bool Listed(IOperation op) => op is IArrayCreationOperation { Initializer: not null } or ICollectionExpressionOperation;

    // Where C++ says what the braces mean: a static array's initializer, and what a native declaration takes - a list within that one too.
    static bool Braced(IOperation list, bool within = false)
    {
        var given = list;
        while (given.Parent is IConversionOperation { IsImplicit: true, OperatorMethod: null } converted) given = converted;
        return given.Parent switch
        {
            IFieldInitializerOperation field => !within && field.InitializedFields.All(f
                => f.Type is IArrayTypeSymbol { Rank: 1, ElementType: not IArrayTypeSymbol, NullableAnnotation: not NullableAnnotation.Annotated }),
            IArrayInitializerOperation { Parent: IArrayCreationOperation outer } => Braced(outer, true),
            ICollectionExpressionOperation outer => Braced(outer, true),
            _ => Native(given),
        };
    }

    /// <summary>Whether the native side takes an array where it stands, to read as its own declaration says: its parameter, its member, its conversion.
    /// A span is this tree's own type.</summary>
    public static bool Native(IOperation given) => given.Parent switch
    {
        // `params` elements are printed one by one, whatever would have held them
        IArgumentOperation { Parameter: { } to, ArgumentKind: var kind }
            => (kind != ArgumentKind.Explicit || to.Type is IArrayTypeSymbol) && ObjectModel.NativeMember(to.ContainingSymbol),
        ISimpleAssignmentOperation { Target: IMemberReferenceOperation { Member: var target, Type: IArrayTypeSymbol } } => ObjectModel.NativeMember(target),
        IConversionOperation { OperatorMethod: { Parameters: [{ Type: IArrayTypeSymbol }] } by } => ObjectModel.NativeMember(by),
        _ => false,
    };
}
