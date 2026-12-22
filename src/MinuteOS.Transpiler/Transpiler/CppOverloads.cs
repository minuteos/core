using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

/// <summary>What a call or a name would reach in C++ other than what C# bound, and no name can settle (docs/dialect.md, Core contracts).</summary>
static class CppOverloads
{
    public static void Validate(SemanticModel model, SyntaxNode root)
    {
        // the emitted call lists its arguments as written, so written they stand where their parameters do
        foreach (var named in root.DescendantNodes().OfType<ArgumentSyntax>().Where(a => a.NameColon != null))
            if (model.GetOperation(named) is IArgumentOperation { Parameter: { } to, Parent: var call } && named.Parent is BaseArgumentListSyntax list
                && list.Arguments.IndexOf(named) != to.Ordinal - (call is IInvocationOperation { Arguments: [{ Syntax: not ArgumentSyntax }, ..] } ? 1 : 0))
                throw new TranspileException(
                    $"`{named}` at {named.GetLocation().GetLineSpan()} names a parameter out of its position - the emitted call would hand it to "
                    + "another: write the arguments in the order of the parameters (docs/dialect.md)");

        // a template binds a member of the type it is given, where C# bound the constraint's
        foreach (var hider in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Select(d => model.GetDeclaredSymbol(d)).OfType<INamedTypeSymbol>()
                     .Where(t => !ObjectModel.Native(t)).SelectMany(t => t.GetMembers()).Where(m => m is IPropertySymbol or IFieldSymbol && !m.IsImplicitlyDeclared))
            for (var at = hider.ContainingType.BaseType; at is { SpecialType: SpecialType.None }; at = at.BaseType)
                if (at.GetMembers(hider.Name).FirstOrDefault(m => m is IPropertySymbol or IFieldSymbol && m.DeclaredAccessibility != Accessibility.Private
                        && !Overrides(hider as IPropertySymbol, m)) is { } hidden)
                    throw new TranspileException(
                        $"`{hider.ToDisplayString()}` at {hider.Locations[0].GetLineSpan()} hides `{hidden.ToDisplayString()}` - C++ has one member of a name in a "
                        + "class, and generic code would reach this one where C# reaches the hidden one: rename it (docs/dialect.md)");
    }

    static bool Overrides(IPropertySymbol? by, ISymbol what)
    {
        for (var at = by?.OverriddenProperty; at != null; at = at.OverriddenProperty)
            if (SymbolEqualityComparer.Default.Equals(at.OriginalDefinition, what.OriginalDefinition)) return true;
        return false;
    }
}
