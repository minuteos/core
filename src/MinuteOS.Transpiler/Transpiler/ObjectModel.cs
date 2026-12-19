using Microsoft.CodeAnalysis;

namespace MinuteOS.Transpiler;

/// <summary>Which C++ shape a C# type takes (docs/dialect.md): the one place that reads the `?` of a type,
/// so that the class's own model can decide instead (docs/byref.md, the flip).</summary>
static class ObjectModel
{
    /// <summary>A reference held through a pointer: `T?`.</summary>
    public static bool IsPointer(ITypeSymbol? t)
        => t is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated };

    /// <summary>A class or struct held by value: not a pointer, a scalar or an enum.</summary>
    public static bool IsByValueObject(ITypeSymbol t)
        => t.NullableAnnotation != NullableAnnotation.Annotated && t.SpecialType == SpecialType.None
        && t.TypeKind is TypeKind.Class or TypeKind.Struct;

    /// <summary>The object a pointer points at.</summary>
    public static ITypeSymbol Pointee(ITypeSymbol pointer) => pointer.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
}
