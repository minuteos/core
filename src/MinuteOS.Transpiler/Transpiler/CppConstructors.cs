using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>The tag a constructor takes first where C++ could take another for it, so the call C# bound reaches no other (docs/dialect.md, Core contracts).</summary>
static class CppConstructors
{
    /// <summary>The tag type a constructor takes first, nested in its class; null where C++ has no other to take for it.</summary>
    public static string? Tag(IMethodSymbol? ctor)
    {
        // the parameters as declared: `T`, whatever a use gives it
        ctor = ctor?.OriginalDefinition;
        if (ctor is not { Parameters.Length: > 0, DeclaringSyntaxReferences.Length: > 0 } || ObjectModel.Native(ctor.ContainingType))
            return null;
        var written = ctor.ContainingType.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared).ToList();
        var tagged = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        // a tag is an argument more, which may bring a constructor to the count of another: tagged until C++ can take none for another
        for (int before = -1; before != tagged.Count;)
        {
            before = tagged.Count;
            (long Least, long Most) Counts(IMethodSymbol c) => (ArgumentCounts(c).Least + (tagged.Contains(c) ? 1 : 0), ArgumentCounts(c).Most + (tagged.Contains(c) ? 1L : 0));
            tagged.UnionWith(written.Where(c => c.Parameters.Length > 0
                && (Own(c) || Braced(c) && written.Count > 1 || Defaulted(c) || written.Any(other => !SymbolEqualityComparer.Default.Equals(other, c) && Counts(other).Least <= Counts(c).Most && Counts(c).Least <= Counts(other).Most))).ToList());
        }
        return tagged.Contains(ctor) ? "ctor__" + string.Join("_", CppNames.Codes(ctor)) : null;
    }

    // C++'s copy takes an object of the class, which is whatever one of its hierarchy can be given as
    static bool Own(IMethodSymbol ctor)
        => ObjectModel.IsByValueObject(ctor.ContainingType) && ArgumentCounts(ctor).Least <= 1 && MayBeOfHierarchy(ctor.Parameters[0].Type, ctor.ContainingType);

    // an array is written as braces, which C++ would make an object of the class from, by another constructor, and copy
    static bool Braced(IMethodSymbol ctor)
        => ArgumentCounts(ctor).Least <= 1 && ctor.Parameters[0].Type is IArrayTypeSymbol or INamedTypeSymbol { Name: "Span" or "ReadOnlySpan" };

    // `{}` initializes from what takes no argument, which must not also convert what is given for its first: the default that calls it does
    static bool Defaulted(IMethodSymbol ctor) => ctor.Parameters.All(p => p.IsOptional);

    /// <summary>Whether C# calls this tagged constructor where no argument is written, so C++ needs a default that does.</summary>
    public static bool StandsForNone(IMethodSymbol ctor)
        => Tag(ctor) != null && ctor.Parameters.All(p => p.IsOptional)
            && ctor.ContainingType.InstanceConstructors.Count(c => !c.IsImplicitlyDeclared && c.Parameters.All(p => p.IsOptional)) == 1;

    static (int Least, int Most) ArgumentCounts(IMethodSymbol ctor)
        => (ctor.Parameters.Count(p => !p.IsOptional && !p.IsParams), ctor.Parameters.Any(p => p.IsParams) ? int.MaxValue : ctor.Parameters.Length);

    static bool MayBeOfHierarchy(ITypeSymbol given, INamedTypeSymbol type)
    {
        static bool Derives(ITypeSymbol? t, ITypeSymbol from)
        {
            for (var at = t; at != null; at = at.BaseType)
                if (SymbolEqualityComparer.Default.Equals(at.OriginalDefinition, from.OriginalDefinition)) return true;
            return false;
        }
        if (given is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [var held] }) given = held;
        // a derived class may implement any interface
        return given is ITypeParameterSymbol or { TypeKind: TypeKind.Interface or TypeKind.Dynamic } || Derives(given, type) || Derives(type, given);
    }

    /// <summary>The tag as the argument of a call: `T::tag()`.</summary>
    public static string? Argument(IMethodSymbol? ctor, string type)
        => Tag(ctor) is { } tag ? $"{(ctor!.ContainingType.IsGenericType ? "typename " : "")}{type}::{tag}()" : null;

    public static void Validate(SemanticModel model, SyntaxNode root)
    {
        foreach (var t in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Select(d => model.GetDeclaredSymbol(d)).OfType<INamedTypeSymbol>().Where(t => !ObjectModel.Native(t)))
        {
            if (t.InstanceConstructors.Where(c => Tag(c) != null).GroupBy(Tag).FirstOrDefault(same => same.Count() > 1) is { } alike)
                throw new TranspileException(
                    $"`{alike.First().ToDisplayString()}` at {alike.First().Locations[0].GetLineSpan()} and `{alike.Last().ToDisplayString()}` would both take "
                    + $"`{alike.Key}` in C++: rename a parameter's type (docs/dialect.md)");
        }
    }
}
