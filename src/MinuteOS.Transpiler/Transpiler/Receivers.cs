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
        foreach (var block in root.DescendantNodes().OfType<ExtensionBlockDeclarationSyntax>())
            if (block.ParameterList?.Parameters.FirstOrDefault() is { } given && model.GetDeclaredSymbol(given) is { RefKind: RefKind.Ref, ContainingType: var holder }
                && !ObjectModel.Native(holder.ContainingType))
                throw new TranspileException(
                    $"`{given}` at {given.GetLocation().GetLineSpan()} has its members change what they are called on, and an extension block is given a copy: "
                    + "write them as `this ref` extension methods (docs/dialect.md)");
        foreach (var op in ObjectModel.Emitted(model, root))
        {
            var (on, called, name) = op switch
            {
                IInvocationOperation { Instance: { } instance, TargetMethod: var method } => (instance, method, method.Name),
                IPropertyReferenceOperation { Instance: { } instance, Property: { GetMethod: { } getter } property } => (instance, getter, property.Name),
                _ => (null, null, null),
            };
            if (on?.Type is not { IsReferenceType: false } || !Changes(called!, model.Compilation) || Variable(on, model) || Fresh(on)) continue;
            throw new TranspileException(
                $"`{op.Syntax}` at {op.Syntax.GetLocation().GetLineSpan()} calls `{name}`, which may change what it is called on, and C# may call it on a copy of "
                + $"`{(on is IInstanceReferenceOperation ? "this" : on.Syntax)}`: mark `{name}` `readonly` if it changes nothing, or call it on a local copy (docs/dialect.md)");
        }
    }

    // What C# calls on a copy, and what its C++ function can change: a const one changes a `mutable` field alone, and an extension block is given a copy in both.
    // A method of a number or an enum (`HasFlag`) has no C++ that could change one: a mapped function is given a copy.
    static bool Changes(IMethodSymbol called, Compilation program) => called is { IsReadOnly: false, ContainingType: { TypeKind: not TypeKind.Extension } type }
        && !(ObjectModel.Library(called) && type.SpecialType != SpecialType.None)
        && (type.TypeKind == TypeKind.Interface || !(called.MethodKind == MethodKind.PropertyGet || called.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.ConstAttribute"))
            || Mutable(type, program) || MemberMarkers.GetterChanges(called, program));

    static bool Mutable(ITypeSymbol type, Compilation program) => type.GetMembers().OfType<IFieldSymbol>()
        .Any(f => MemberMarkers.HandedOutByRef(f, program) || f is { IsStatic: false, Type: { TypeKind: TypeKind.Struct } held } && Mutable(held, program));

    // A variable C# lets a method change: what the method is called on in C++ too.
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
        IConditionalOperation { IsRef: true, WhenTrue: var a, WhenFalse: { } b } => Variable(a, model) && Variable(b, model),
        // a pointer's target, which Roslyn gives no operation of its own: `*p`, `p[i]`, and the `p` of `p->`
        { Kind: OperationKind.None, Syntax: var written } => written.IsKind(SyntaxKind.PointerIndirectionExpression)
            || model.GetTypeInfo(written is ElementAccessExpressionSyntax { Expression: var indexed } ? indexed : written).Type is IPointerTypeSymbol,
        _ => false,
    };

    // A value that is nobody else's: a change to it is seen by no one, in either language.
    static bool Fresh(IOperation on) => on switch
    {
        IConversionOperation c => c.OperatorMethod != null || Fresh(c.Operand),
        IInvocationOperation { TargetMethod.RefKind: RefKind.None } or IPropertyReferenceOperation { Property.RefKind: RefKind.None } => true,
        IObjectCreationOperation or ITypeParameterObjectCreationOperation or IDefaultValueOperation or IBinaryOperation or IUnaryOperation => true,
        _ => false,
    };

    // C# lets a constructor of the field's type, an `init` accessor of it, and an initializer beside the field, change a `readonly` field.
    static bool Constructing(IFieldSymbol field, IOperation at, SemanticModel model) => model.GetEnclosingSymbol(at.Syntax.SpanStart) is var by
        && by is IMethodSymbol { MethodKind: MethodKind.Constructor } or IMethodSymbol { IsInitOnly: true } or IFieldSymbol
        && SymbolEqualityComparer.Default.Equals(by.ContainingType, field.ContainingType) && by.IsStatic == field.IsStatic;
}
