using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// Inline members (docs/byref.md, mechanism A). A `readonly` field of pointer
/// (T?) class type that is given its object by `new` - in its initializer, or
/// in its type's constructors - is not a pointer slot: the object is embedded
/// in the container (a static one in static storage) and constructed in place,
/// and a read of the field is the embedded object's address. The field is
/// claimed by its births alone; whether they satisfy the contract (exactly one
/// per construction path, one created type) is OwnedContract's to enforce
/// before anything is emitted.
/// </summary>
static class InlineMembers
{
    private sealed record Info(IReadOnlyList<BaseObjectCreationExpressionSyntax> Births, INamedTypeSymbol? Created, bool Raw);
    private static readonly Info s_none = new(Array.Empty<BaseObjectCreationExpressionSyntax>(), null, false);
    // Memoized: NeedsDrop asks at every `new` and every by-value type name. Keyed on the definition
    // symbol, which a compilation hands out once.
    private static readonly ConditionalWeakTable<IFieldSymbol, Info> s_info = new();

    /// <summary>The `new` expressions that give the field its object: its
    /// initializer, and for an instance field every top-level `f = new ...`
    /// statement of its type's constructors. Empty when the field is not
    /// inline.</summary>
    public static IReadOnlyList<BaseObjectCreationExpressionSyntax> Births(IFieldSymbol? f) => Get(f).Births;

    /// <summary>The type the embedded storage takes - the created one, not the
    /// declared one (`readonly Shape? s = new Circle()` embeds a Circle) - or
    /// null when the field is not inline.</summary>
    public static INamedTypeSymbol? CreatedType(IFieldSymbol? f) => Get(f).Created;

    /// <summary>Whether the member's storage is raw bytes that a statement
    /// constructs - a constructor's assignment, or for a static the class's
    /// __cctor - rather than a typed member its initializer constructs.</summary>
    public static bool IsRaw(IFieldSymbol? f) => Get(f).Raw;

    /// <summary>Whether a type has static inline members - it then carries the
    /// __cctor that constructs them.</summary>
    public static bool HasStatics(INamedTypeSymbol type)
        => type.GetMembers().OfType<IFieldSymbol>().Any(f => f.IsStatic && CreatedType(f) != null);

    /// <summary>Whether a `new` constructs an inline member.</summary>
    public static bool IsBirth(BaseObjectCreationExpressionSyntax oc, SemanticModel model)
        => Births(oc.Parent switch
        {
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax } d }
                => model.GetDeclaredSymbol(d) as IFieldSymbol,
            AssignmentExpressionSyntax a when a.Right == oc => model.GetSymbolInfo(a.Left).Symbol as IFieldSymbol,
            _ => null,
        }).Contains(oc);

    private static Info Get(IFieldSymbol? f)
    {
        if (f?.OriginalDefinition is not
            {
                IsReadOnly: true,
                Type: { TypeKind: TypeKind.Class, SpecialType: SpecialType.None, NullableAnnotation: NullableAnnotation.Annotated },
                ContainingAssembly: ISourceAssemblySymbol { Compilation: var compilation },
            } def
            || MemberMarkers.IsOwnedField(def) || MemberMarkers.IsCollected(def.Type) || MemberMarkers.CppName(def) != null)
            return s_none;
        return s_info.GetValue(def, d => Compute(d, compilation));
    }

    private static Info Compute(IFieldSymbol f, Compilation compilation)
    {
        var births = new List<BaseObjectCreationExpressionSyntax>();
        var initializer = (f.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as VariableDeclaratorSyntax)?.Initializer;
        if (initializer?.Value is BaseObjectCreationExpressionSyntax init)
            births.Add(init);
        if (!f.IsStatic)
            foreach (var ctor in f.ContainingType.InstanceConstructors)
                foreach (var r in ctor.DeclaringSyntaxReferences)
                    if (r.GetSyntax() is ConstructorDeclarationSyntax { Body: { } body })
                        births.AddRange(OwnedContract.CtorAssignments(body, f, compilation.GetSemanticModel(body.SyntaxTree))
                            .Select(a => a.Right).OfType<BaseObjectCreationExpressionSyntax>());
        if (births.Count == 0) return s_none;
        var created = compilation.GetSemanticModel(births[0].SyntaxTree).GetTypeInfo(births[0]).Type
            ?.WithNullableAnnotation(NullableAnnotation.NotAnnotated) as INamedTypeSymbol;
        return created is { TypeKind: TypeKind.Class } ? new Info(births, created, f.IsStatic || initializer == null) : s_none;
    }
}
