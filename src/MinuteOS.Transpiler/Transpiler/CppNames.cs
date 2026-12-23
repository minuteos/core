using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>The C++ name of a method: where its C# name alone would let C++ choose a callee again, it carries the signature (docs/dialect.md, Core contracts).</summary>
sealed class CppNames
{
    static readonly ConditionalWeakTable<Compilation, CppNames> s_of = new();

    // a slot: a method, what it overrides and what it implements share one C++ name
    readonly Dictionary<IMethodSymbol, IMethodSymbol> _slot = new(SymbolEqualityComparer.Default);
    readonly Dictionary<IMethodSymbol, string> _names = new(SymbolEqualityComparer.Default);

    /// <summary>Refuses, before anything is emitted, two methods one type sees that no name can tell apart.</summary>
    public static void Validate(Compilation compilation) => s_of.GetValue(compilation, c => new CppNames(c));

    /// <summary>Refuses a name the emitted code would not read as C# does: one spelled with `@` or an escape, which
    /// every check and the emitter read as written, and one that begins with `__`, where the emitted code keeps its own.</summary>
    public static void ValidateSpelling(SemanticModel model, SyntaxNode root)
    {
        foreach (var id in root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)))
        {
            if (id.Text != id.ValueText)
                throw new TranspileException($"`{id.Text}` at {id.GetLocation().GetLineSpan()} is not spelled as the name it is (`@`, an escape, "
                    + "a formatting character), and a name is read as it is written - spell it plainly, or rename it (docs/dialect.md)");
            if (id.ValueText.StartsWith("__") && model.GetDeclaredSymbol(id.Parent!) is { } declared && !NativeNamed(declared))
                throw new TranspileException($"`{id.ValueText}` at {id.GetLocation().GetLineSpan()} begins with `__`, where the emitted code keeps "
                    + "names of its own (`__drop`, `__t0`) - rename it (docs/dialect.md)");
        }
    }

    // What the native side names is its own: an `[ExternC]` function (`__aeabi_memcpy`), a `[CppName]`, a native type's member, and their parameters.
    static bool NativeNamed(ISymbol s)
        => MemberMarkers.ExternCName(s) != null || MemberMarkers.CppName(s) != null || s.ContainingType is { } holder && ObjectModel.Native(holder)
            || s is IParameterSymbol { ContainingSymbol: { } of } && NativeNamed(of);

    public static string Of(IMethodSymbol method, Compilation compilation)
        => s_of.GetValue(compilation, c => new CppNames(c)).Name(method);

    public static string Of(MethodDeclarationSyntax method, SemanticModel model) => Of(model.GetDeclaredSymbol(method)!, model.Compilation);

    string Name(IMethodSymbol method)
    {
        var slot = Slot(method);
        return _names.TryGetValue(slot, out var name) ? name : slot.Name;
    }

    // Not what C++ names itself (an accessor, an operator, a constructor), nor a name the native side holds.
    static bool Renamable(IMethodSymbol m)
        => m.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation
            && m.DeclaringSyntaxReferences.Length > 0 && !m.IsExtern
            && MemberMarkers.CppName(m) == null && MemberMarkers.ExternCName(m) == null && !AsyncClassifier.IsAsyncOnce(m)
            && !ObjectModel.Native(m.ContainingType);

    IMethodSymbol Slot(IMethodSymbol m)
    {
        m = (m.ReducedFrom ?? m).OriginalDefinition;
        m = m.PartialDefinitionPart ?? m;
        while (_slot.TryGetValue(m, out var next)) m = next;
        return m;
    }

    void Join(IMethodSymbol a, IMethodSymbol b)
    {
        (a, b) = (Slot(a), Slot(b));
        if (SymbolEqualityComparer.Default.Equals(a, b)) return;
        // the slot's signature is its most general declaration's: an interface's, else the overridden one's
        if (a.ContainingType.TypeKind == TypeKind.Interface && b.ContainingType.TypeKind != TypeKind.Interface) (a, b) = (b, a);
        _slot[a] = b;
    }

    CppNames(Compilation compilation)
    {
        var types = compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type).OfType<INamedTypeSymbol>().Where(t => !ObjectModel.Native(t)).ToList();
        foreach (var t in types)
        {
            foreach (var m in t.GetMembers().OfType<IMethodSymbol>())
            {
                if (m.OverriddenMethod is { } overridden) Join(m, overridden);
                // an extension block's member and the static method C# makes of it in the holder are one function in C++
                if (m.AssociatedExtensionImplementation is { } made) Join(made, m);
            }
            foreach (var declared in t.AllInterfaces.SelectMany(i => i.GetMembers().OfType<IMethodSymbol>()))
                if (t.FindImplementationForInterfaceMember(declared) is IMethodSymbol by) Join(by, declared);
        }
        // C# calls the base's by its own name still; C++ has one virtual function for the slot
        foreach (var t in types)
            foreach (var m in Written(t))
                for (var at = t.BaseType; at is { SpecialType: SpecialType.None }; at = at.BaseType)
                    if (at.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(b => SymbolEqualityComparer.Default.Equals(Slot(b), Slot(m)) && !Overrides(m, b)) is { } before)
                        throw Alike(m, before, $"both stand for `{Slot(m).ToDisplayString()}`, which has one name in C++, where the derived one would override or hide the other");
        // one generic member taken twice (`I<ushort>`, `I<int>`) is one slot, so one name, for two functions
        foreach (var t in types)
            foreach (var same in Written(t).GroupBy(Slot, SymbolEqualityComparer.Default).Where(g => g.Count() > 1))
                throw Alike(same.First(), same.Last(), $"both stand for `{same.Key!.ToDisplayString()}`, which has one name in C++");

        // to C++ a name is whatever it finds first: another method, a getter, a field, a nested type, any class of that name
        var typeNames = compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type).Select(t => t.Name).ToHashSet();
        var contested = types.SelectMany(t => Slots(t).GroupBy(slot => slot.Name)
            .Where(named => named.Count() > 1 || typeNames.Contains(named.Key) || Scopes(t).Any(s => s.GetMembers(named.Key).Any(m => m is not IMethodSymbol)))
            .SelectMany(named => named));
        foreach (var slot in contested.Where(Renamable).ToList())
            _names[slot] = $"{slot.Name}__{Signature(slot)}";
        // where the signature is not enough - an interface's member beside the type's own - the declaring type says the rest
        foreach (var slot in types.SelectMany(t => Slots(t).GroupBy(Name).Where(same => same.Count() > 1).SelectMany(same => same)).Where(Renamable).ToList())
            _names[slot] = $"{slot.Name}__{Signature(slot, declarer: true)}";

        // an `[ExternC]` method is one C function, whichever class declares it
        foreach (var same in types.SelectMany(t => t.GetMembers().OfType<IMethodSymbol>()).Where(m => MemberMarkers.ExternCName(m) != null)
                     .GroupBy(m => m.Name).Where(g => g.Count() > 1))
            throw new TranspileException($"`{same.First().ToDisplayString()}` at {same.First().Locations[0].GetLineSpan()} and "
                + $"`{same.Last().ToDisplayString()}` are both the C function `{same.Key}` - declare it once (docs/dialect.md)");

        foreach (var t in types)
        {
            foreach (var same in Slots(t).GroupBy(Name).Where(g => g.Count() > 1 && g.Any(Renamable)))
                throw Alike(same.First(), same.Last(), $"would both be `{same.Key}` to `{t.Name}` in C++");
            // a hiding member keeps the name of the one it hides where the native side holds both
            foreach (var m in t.GetMembers().OfType<IMethodSymbol>().Where(m => m.MethodKind == MethodKind.Ordinary))
                if (Hidden(m) is { } hidden && Name(m) == Name(hidden))
                    throw Alike(m, hidden, $"would both be `{Name(m)}` in C++, where the one that hides would override the other");
        }
    }

    // a record's `Equals` is nothing the program emits
    static IEnumerable<IMethodSymbol> Written(INamedTypeSymbol t)
        => t.GetMembers().OfType<IMethodSymbol>().Where(m => !m.IsImplicitlyDeclared
            && m.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or MethodKind.PropertyGet or MethodKind.PropertySet);

    static bool Overrides(IMethodSymbol by, IMethodSymbol what)
    {
        for (IMethodSymbol? at = by; at != null; at = at.OverriddenMethod)
            if (SymbolEqualityComparer.Default.Equals(at.OriginalDefinition, what.OriginalDefinition)) return true;
        return false;
    }

    static TranspileException Alike(IMethodSymbol one, IMethodSymbol other, string why)
        => new($"`{one.ToDisplayString()}` at {one.Locations[0].GetLineSpan()} and `{other.ToDisplayString()}` {why} - "
            + "C++ would choose between them where C# already has: rename one (docs/dialect.md)");

    // Where C++ looks a name up from inside a type: the type, the bases it emits, its interfaces, the extension blocks
    // it holds, and the same of every type it is nested in.
    static IEnumerable<INamedTypeSymbol> Scopes(INamedTypeSymbol t)
    {
        for (INamedTypeSymbol? from = t; from != null; from = from.ContainingType)
        {
            for (INamedTypeSymbol? at = from; at is { SpecialType: SpecialType.None }; at = at.BaseType)
            {
                yield return at;
                foreach (var block in at.GetTypeMembers().Where(held => held.TypeKind == TypeKind.Extension)) yield return block;
            }
            foreach (var i in from.AllInterfaces) yield return i;
        }
    }

    IEnumerable<IMethodSymbol> Slots(INamedTypeSymbol t)
        => Scopes(t).SelectMany(s => s.GetMembers().OfType<IMethodSymbol>())
            .Where(m => m.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation)
            .Select(Slot).Distinct<IMethodSymbol>(SymbolEqualityComparer.Default);

    static string Signature(IMethodSymbol m, bool declarer = false)
    {
        // an extension block's member takes its receiver first, as the function C++ has of it does
        var shape = m.AssociatedExtensionImplementation ?? m;
        var parts = new List<string>();
        if (shape.Arity > 0) parts.Add(shape.Arity.ToString());
        parts.AddRange(Codes(shape));
        if (parts.Count == 0) parts.Add("0");
        // `in` is no type's name, so no parameter list ends like this
        if (declarer || Hidden(m) != null) parts.Add("in_" + m.ContainingType.Name);
        return string.Join("_", parts);
    }

    internal static IEnumerable<string> Codes(IMethodSymbol m) => m.Parameters.Select(p => (p.RefKind == RefKind.None ? "" : "ref_") + Code(p.Type));

    // What a `new` member hides has its signature: only the class tells them apart.
    static IMethodSymbol? Hidden(IMethodSymbol m)
    {
        static bool Same(ITypeSymbol a, ITypeSymbol b) => SymbolEqualityComparer.Default.Equals(a, b)
            || a is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } x && b is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } y && x.Ordinal == y.Ordinal;
        for (var at = m.ContainingType.BaseType; at is { SpecialType: SpecialType.None }; at = at.BaseType)
            if (at.GetMembers(m.Name).OfType<IMethodSymbol>().FirstOrDefault(hidden => hidden.Arity == m.Arity && hidden.Parameters.Length == m.Parameters.Length
                    && hidden.Parameters.Zip(m.Parameters, (h, p) => Same(h.Type, p.Type)).All(same => same) && !Overrides(m, hidden)) is { } found)
                return found;
        return null;
    }

    internal static string Code(ITypeSymbol t) => t switch
    {
        IArrayTypeSymbol a => Code(a.ElementType) + "_arr",
        IPointerTypeSymbol p => Code(p.PointedAtType) + "_ptr",
        IFunctionPointerTypeSymbol f => "fn_" + string.Join("_", f.Signature.Parameters.Select(p => Code(p.Type)).Append(Code(f.Signature.ReturnType))),
        // `string?` and `System.Array` are no identifiers
        { SpecialType: not SpecialType.None } and not INamedTypeSymbol { IsGenericType: true }
            => t.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString() is var keyword && keyword.All(char.IsLetterOrDigit) ? keyword : t.Name,
        INamedTypeSymbol n => string.Join("_", new[] { n.ContainingType is { } holder ? Code(holder) : null, n.Name }.Concat(n.TypeArguments.Select(Code)).OfType<string>()),
        _ => t.Name,
    };
}
