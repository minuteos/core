using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

/// <summary>A struct's member that may change it is called on the struct in C++, and in C# on a copy wherever the struct is read-only there:
/// it is called only on what both take for the same thing (docs/dialect.md).</summary>
static class Receivers
{
    public static void Validate(SemanticModel model, SyntaxNode root)
    {
        // an attribute's arguments and a native stub's body are never emitted
        var emitted = root.DescendantNodes().Select(n => model.GetOperation(n)).OfType<IOperation>().Where(op => op is { Parent: null } and not IAttributeOperation)
            .Where(op => !ObjectModel.NativeMember(model.GetDeclaredSymbol(op.Syntax) ?? model.GetEnclosingSymbol(op.Syntax.SpanStart)));
        foreach (var op in emitted.SelectMany(op => op.DescendantsAndSelf()))
        {
            var (on, called) = op switch
            {
                IInvocationOperation { Instance: { } instance, TargetMethod: var method } => (instance, method),
                IMethodReferenceOperation { Instance: { } instance, Method: var method } => (instance, method),
                IPropertyReferenceOperation { Instance: { } instance, Property.GetMethod: { } getter } => (instance, getter),
                _ => (null, null),
            };
            // what `object` and `Enum` declare changes nothing
            if (on == null || called == null || called.IsReadOnly || called.ContainingType.TypeKind == TypeKind.Class || on.Type is not { IsReferenceType: false }) continue;
            if (!Variable(on, model) && !Fresh(on))
                throw new TranspileException(
                    $"`{op.Syntax}` at {op.Syntax.GetLocation().GetLineSpan()} calls `{called.Name}`, which may change what it is called on, and C# calls it on a copy of "
                    + $"`{on.Syntax}`: mark `{called.Name}` `readonly`, or call it on a local copy (docs/dialect.md)");
        }
    }

    // A variable C# lets a member change: what the member is called on in C++ too.
    static bool Variable(IOperation on, SemanticModel model) => on switch
    {
        ILocalReferenceOperation { Local.RefKind: var kind } => kind != RefKind.RefReadOnly,
        IParameterReferenceOperation { Parameter.RefKind: var kind } => kind is RefKind.None or RefKind.Ref or RefKind.Out,
        IInstanceReferenceOperation => model.GetEnclosingSymbol(on.Syntax.SpanStart) is not IMethodSymbol { IsReadOnly: true },
        IFieldReferenceOperation { Field: var field, Instance: var holder }
            => (!field.IsReadOnly || holder is null or IInstanceReferenceOperation && Constructing(field, on, model))
                && (holder == null || holder.Type is not { IsReferenceType: false } || Variable(holder, model)),
        IArrayElementReferenceOperation => true,
        IInvocationOperation { TargetMethod.RefKind: RefKind.Ref } or IPropertyReferenceOperation { Property.RefKind: RefKind.Ref } => true,
        // a pointer's target, which Roslyn gives no operation of its own: `*p`, `p[i]`, and the `p` of `p->`
        { Kind: OperationKind.None, Syntax: var written } => written.IsKind(SyntaxKind.PointerIndirectionExpression)
            || model.GetTypeInfo(written is ElementAccessExpressionSyntax { Expression: var indexed } ? indexed : written).Type is IPointerTypeSymbol,
        _ => false,
    };

    // A value that is nobody else's: a change to it is seen by no one, in either language.
    static bool Fresh(IOperation on) => on switch
    {
        IConversionOperation c => Fresh(c.Operand),
        IInvocationOperation { TargetMethod.RefKind: RefKind.None } or IPropertyReferenceOperation { Property.RefKind: RefKind.None } => true,
        IObjectCreationOperation or ITypeParameterObjectCreationOperation or IDefaultValueOperation or IWithOperation or IAwaitOperation or IBinaryOperation or IUnaryOperation or ILiteralOperation => true,
        _ => false,
    };

    // C# lets a constructor of the field's class, and an initializer beside it, change a `readonly` field.
    static bool Constructing(IFieldSymbol field, IOperation at, SemanticModel model) => model.GetEnclosingSymbol(at.Syntax.SpanStart) is var by
        && by is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } or IMethodSymbol { IsInitOnly: true } or IFieldSymbol or IPropertySymbol
        && SymbolEqualityComparer.Default.Equals(by.ContainingType, field.ContainingType) && by.IsStatic == field.IsStatic;
}
