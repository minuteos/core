using Microsoft.CodeAnalysis;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>Which C++ shape a C# type takes (docs/dialect.md): the one place that reads the `?` of a type,
/// so that the class's own model can decide instead (docs/byref.md, the flip).</summary>
static class ObjectModel
{
    /// <summary>A reference class (docs/byref.md): every class this program declares, unless [ByVal] or part of a native stub.</summary>
    public static bool IsReferenceClass(ITypeSymbol? t)
        => t?.OriginalDefinition is INamedTypeSymbol { TypeKind: TypeKind.Class } c
        && c.DeclaringSyntaxReferences.Length > 0 && !MemberMarkers.IsByVal(c) && !Native(c);

    internal static bool Native(INamedTypeSymbol? c) => c != null && (MemberMarkers.CppName(c) != null || Native(c.ContainingType));

    /// <summary>A member the native side declares: a `[CppName]`, a member of a native type or of a `[Structural]` shape, one a reference brings. Never emitted.</summary>
    internal static bool NativeMember(ISymbol? member)
    {
        var of = (member as IMethodSymbol)?.AssociatedSymbol ?? (member as IFieldSymbol)?.AssociatedSymbol ?? member;
        return of != null && (MemberMarkers.CppName(of) != null || Native(of.ContainingType) || of.DeclaringSyntaxReferences.IsEmpty && !of.IsImplicitlyDeclared
            || of.ContainingType?.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.StructuralAttribute") == true);
    }

    /// <summary>A hierarchy has one model: a derived object is its base, so both copy or neither does.</summary>
    public static void Validate(SemanticModel model, SyntaxNode root)
    {
        // C# calls a member that may write on a copy of what a `ref readonly` parameter names; the emitted reference has no copy to give
        foreach (var call in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
        {
            // a struct's own member, reached through fields held by value: nothing a reference or an extension would be given
            var member = model.GetSymbolInfo(call).Symbol;
            if (model.GetTypeInfo(call.Expression).Type is not { IsValueType: true } on
                || member is not (IMethodSymbol { IsReadOnly: false, IsStatic: false, MethodKind: MethodKind.Ordinary }
                    or IPropertySymbol { IsStatic: false, GetMethod.IsReadOnly: false })
                || !SymbolEqualityComparer.Default.Equals(member.ContainingType.OriginalDefinition, on.OriginalDefinition))
                continue;
            var through = call.Expression;
            while (through is MemberAccessExpressionSyntax { Expression: var inner } path && model.GetSymbolInfo(path).Symbol is IFieldSymbol
                    && model.GetTypeInfo(inner).Type is { IsValueType: true })
                through = inner;
            if (model.GetSymbolInfo(through).Symbol is IParameterSymbol { RefKind: RefKind.RefReadOnlyParameter })
                throw new TranspileException(
                    $"`{call}` at {call.GetLocation().GetLineSpan()} calls a member that may write through a `ref readonly` parameter - "
                    + "C# runs it on a copy: copy the parameter to a local first, or mark the member `readonly` (docs/byref.md)");
        }
        foreach (var decl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(decl) is not INamedTypeSymbol t || Native(t) || MemberMarkers.IsCollected(t)) continue;
            // the nearest base that has a model of its own; the collected domain closes its hierarchy in its own words
            var b = t.BaseType;
            while (b != null && Native(b)) b = b.BaseType;
            if (b is { DeclaringSyntaxReferences.Length: > 0 } && !MemberMarkers.IsCollected(b) && IsReferenceClass(t) != IsReferenceClass(b))
                throw new TranspileException(
                    $"`{t.Name}` at {decl.Identifier.GetLocation().GetLineSpan()} is {Named(t)} and derives from `{b.Name}`, "
                    + $"{Named(b)} - a hierarchy has one object model: mark both [ByVal] or neither (docs/byref.md)");
            // `a == b` on a reference is identity
            if (IsReferenceClass(t)
                && decl.Members.FirstOrDefault(m => m is OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax) is { } op)
                throw new TranspileException(
                    $"operator at {op.GetLocation().GetLineSpan()} is declared on `{t.Name}`, a reference class - a reference "
                    + "is an identity, not a value to compute with: mark the class [ByVal] (docs/byref.md)");
        }
        static string Named(ITypeSymbol t) => IsReferenceClass(t) ? "a reference class" : "a [ByVal] class";
    }

    /// <summary>A reference held through a pointer: `T?`, a reference class, or a type parameter that can only be one.</summary>
    public static bool IsPointer(ITypeSymbol? t)
        => t is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated } || IsReferenceClass(t) || IsReference(t);

    /// <summary>A type parameter constrained to a reference class: its argument is already the pointer.</summary>
    public static bool IsReference(ITypeSymbol? t) => t is ITypeParameterSymbol p && p.ConstraintTypes.Any(IsReferenceClass);

    /// <summary>A view (docs/byref.md): a `ref struct`, or a type parameter that may be one.</summary>
    public static bool IsView(ITypeSymbol? t) => t is { IsRefLikeType: true } or ITypeParameterSymbol { AllowsRefLikeType: true };

    /// <summary>A class or struct held by value: not a pointer, a scalar or an enum.</summary>
    public static bool IsByValueObject(ITypeSymbol t)
        => t.NullableAnnotation != NullableAnnotation.Annotated && t.SpecialType == SpecialType.None
        && t.TypeKind is TypeKind.Class or TypeKind.Struct && !IsReferenceClass(t);

    /// <summary>Whether what is declared with this type is a pointer: `T?`, or a reference class however spelled.</summary>
    public static bool IsPointer(TypeSyntax declared, SemanticModel model)
        => declared is NullableTypeSyntax || IsReferenceClass(model.GetTypeInfo(declared).Type);

    public static TypeSyntax Pointee(TypeSyntax declared) => declared is NullableTypeSyntax n ? n.ElementType : declared;

    /// <summary>The object a pointer points at.</summary>
    public static ITypeSymbol Pointee(ITypeSymbol pointer) => pointer.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
}
