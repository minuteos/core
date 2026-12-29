using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

/// <summary>A struct's method that may change it is called on the struct in C++, and in C# on a copy wherever the struct is read-only there:
/// it is called only on what both take for the same thing (docs/dialect.md).</summary>
static class Receivers
{
    public static void Validate(SemanticModel model, SyntaxNode root)
    {
        foreach (var block in root.DescendantNodes().OfType<ExtensionBlockDeclarationSyntax>())
            if (block.ParameterList?.Parameters.FirstOrDefault() is { } on && model.GetDeclaredSymbol(on) is { RefKind: RefKind.Ref })
                throw new TranspileException(
                    $"`{on}` at {on.GetLocation().GetLineSpan()} has its members change what they are called on, and an extension block is given a copy: "
                    + "write them as `this ref` extension methods (docs/dialect.md)");
        foreach (var call in ObjectModel.Emitted(model, root).OfType<IInvocationOperation>())
        {
            // what a class declares (`object`, `Enum`) changes nothing, and an extension block is given a copy in both
            if (call is not { Instance: { Type.IsReferenceType: false } on, TargetMethod: { IsReadOnly: false, ContainingType.TypeKind: not (TypeKind.Class or TypeKind.Extension) } called }
                || Variable(on, model) || Fresh(on))
                continue;
            throw new TranspileException(
                $"`{call.Syntax}` at {call.Syntax.GetLocation().GetLineSpan()} calls `{called.Name}`, which may change what it is called on, and C# may call it on a copy of "
                + $"`{(on is IInstanceReferenceOperation ? "this" : on.Syntax)}`: mark `{called.Name}` `readonly` if it changes nothing, or call it on a local copy (docs/dialect.md)");
        }
    }

    // A variable C# lets a method change: what the method is called on in C++ too.
    static bool Variable(IOperation on, SemanticModel model) => on switch
    {
        ILocalReferenceOperation { Local.RefKind: var kind } => kind != RefKind.RefReadOnly,
        IParameterReferenceOperation { Parameter.RefKind: var kind } => kind is RefKind.None or RefKind.Ref or RefKind.Out,
        IInstanceReferenceOperation => model.GetEnclosingSymbol(on.Syntax.SpanStart) is not IMethodSymbol { IsReadOnly: true },
        IFieldReferenceOperation { Field: { RefKind: not RefKind.RefReadOnly } field, Instance: var holder }
            => (!field.IsReadOnly || holder is null or IInstanceReferenceOperation && Constructing(field, on, model))
                && (holder == null || holder.Type is not { IsReferenceType: false } || Variable(holder, model)),
        IArrayElementReferenceOperation => true,
        IInvocationOperation { TargetMethod.RefKind: RefKind.Ref } or IPropertyReferenceOperation { Property.RefKind: RefKind.Ref } => true,
        IConditionalOperation { IsRef: true, WhenTrue: var a, WhenFalse: { } b } => Variable(a, model) && Variable(b, model),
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
        IObjectCreationOperation or ITypeParameterObjectCreationOperation or IDefaultValueOperation => true,
        _ => false,
    };

    // C# lets a constructor of the field's type, an `init` accessor of it, and an initializer beside the field, change a `readonly` field.
    static bool Constructing(IFieldSymbol field, IOperation at, SemanticModel model) => model.GetEnclosingSymbol(at.Syntax.SpanStart) is var by
        && by is IMethodSymbol { MethodKind: MethodKind.Constructor } or IMethodSymbol { IsInitOnly: true } or IFieldSymbol
        && SymbolEqualityComparer.Default.Equals(by.ContainingType, field.ContainingType) && by.IsStatic == field.IsStatic;
}
