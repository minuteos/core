using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// Maps resolved C# type symbols to minuteOS-compatible C++ types using the shared TypeMap.
/// Operates on <see cref="ITypeSymbol"/> from the semantic model, not raw syntax, so
/// aliases, namespaces, nullable wrappers and constructed generics all resolve correctly.
/// </summary>
class CppTypeMapper
{
    private readonly TypeMap _map;

    public CppTypeMapper(TypeMap map)
    {
        _map = map;
    }

    /// <summary>Whether a `string` is the view: it is, unless a type map of the user's makes it another type, which C++ is then left to make of a literal.</summary>
    public bool StringIsView(Compilation compilation) => MapType(compilation.GetSpecialType(SpecialType.System_String)) == "ReadOnlySpan<char>";

    /// <summary>The underlying shared type map (function mappings etc.).</summary>
    public TypeMap Map => _map;

    // C# special types -> the keyword used as the TypeMap primitive key.
    private static readonly Dictionary<SpecialType, string> s_specialKeywords = new()
    {
        [SpecialType.System_Boolean] = "bool",
        [SpecialType.System_Byte] = "byte",
        [SpecialType.System_SByte] = "sbyte",
        [SpecialType.System_Int16] = "short",
        [SpecialType.System_UInt16] = "ushort",
        [SpecialType.System_Int32] = "int",
        [SpecialType.System_UInt32] = "uint",
        [SpecialType.System_Int64] = "long",
        [SpecialType.System_UInt64] = "ulong",
        [SpecialType.System_Single] = "float",
        [SpecialType.System_Double] = "double",
        [SpecialType.System_Char] = "char",
        [SpecialType.System_String] = "string",
        [SpecialType.System_Object] = "object",
        [SpecialType.System_Void] = "void",
        [SpecialType.System_IntPtr] = "nint",
        [SpecialType.System_UIntPtr] = "nuint",
    };

    /// <summary>The C++ type of a C# one. Where the type map gives it, the header the map names for that is added to
    /// <paramref name="headers"/>: the map is applied here and nowhere else, so nothing that only shares a spelling brings one.</summary>
    public string MapType(ITypeSymbol symbol, ISet<string>? headers = null)
    {
        switch (symbol)
        {
            case IArrayTypeSymbol array:
                return MapArray(MapType(array.ElementType, headers), headers);

            // The T? = T* contract applies to class-constrained type parameters too.
            case ITypeParameterSymbol tp:
                return tp.NullableAnnotation == NullableAnnotation.Annotated && tp.IsReferenceType && !ObjectModel.IsReference(tp)
                    ? tp.Name + "*"
                    : tp.Name;

            case IPointerTypeSymbol ptr:
                return MapType(ptr.PointedAtType, headers) + "*";

            // delegate*<A, B, R> -> R (*)(A, B); declarators splice the name into (*).
            case IFunctionPointerTypeSymbol fp:
                var sig = fp.Signature;
                var fpParams = string.Join(", ", sig.Parameters.Select(p => MapType(p.Type, headers)));
                return $"{MapType(sig.ReturnType, headers)} (*)({fpParams})";

            case INamedTypeSymbol named:
                // A reference class is a pointer however spelled; a [ByVal] one only as `T?`
                // (docs/byref.md). Primitives with a fixed mapping (object -> void*,
                // string -> Span) carry their own null representation.
                return (named.NullableAnnotation == NullableAnnotation.Annotated
                    && named.IsReferenceType
                    && !s_specialKeywords.ContainsKey(named.SpecialType)) || ObjectModel.IsReferenceClass(named)
                    ? MapNamed(named, headers) + "*"
                    : MapNamed(named, headers);

            default:
                return symbol.Name;
        }
    }

    /// <summary>The C++ class itself - what `new`, a base clause or a pool is spelled with - where MapType gives a variable's type.</summary>
    public string MapObject(ITypeSymbol symbol, ISet<string>? headers = null) => symbol is INamedTypeSymbol named ? MapNamed(named, headers) : MapType(symbol, headers);

    /// <summary>Whether the type map gives a type the program does not declare a C++ type of its own, whose members are then that type's.</summary>
    public bool Maps(INamedTypeSymbol named)
        => named.TypeArguments.Length > 0 ? _map.FindGenericCsToCpp(named.Name) != null || named.Name is "Action" or "Func" : _map.FindNamedCsToCpp(named.Name) != null;

    /// <summary>A type of the .NET library, among what a type is made of, that neither the dialect nor the type map gives a C++ type.
    /// A task is the dialect's: what returns one is a resumable function, and the type is not written.</summary>
    public INamedTypeSymbol? Unmapped(ITypeSymbol? type) => type switch
    {
        IArrayTypeSymbol array => Unmapped(array.ElementType),
        IPointerTypeSymbol pointer => Unmapped(pointer.PointedAtType),
        IFunctionPointerTypeSymbol { Signature: var taken } => taken.Parameters.Select(p => p.Type).Append(taken.ReturnType).Select(Unmapped).FirstOrDefault(u => u != null),
        INamedTypeSymbol named => ObjectModel.Library(named) && MemberMarkers.CppName(named) == null && !s_specialKeywords.ContainsKey(named.SpecialType)
            && named.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T && !AsyncClassifier.IsTask(named) && !Maps(named)
                ? named : named.TypeArguments.Append(Holder(named)).Select(Unmapped).FirstOrDefault(u => u != null),
        _ => null,
    };

    /// <summary>Refuses what is written with a type the library alone has: its C# name would be all there is to write. The map itself
    /// answers for any type, as more than what emits asks it.</summary>
    public ITypeSymbol Written(SyntaxNode written, ITypeSymbol type)
        => Through(Named(written, type)) is { } nested
            ? throw new TranspileException($"`{written}` at {written.GetLocation().GetLineSpan()} names `{nested.Name}` through `{nested.ContainingType.ToDisplayString()}`, "
                + "whose arguments are type parameters here: C++ cannot tell that it is a type, nor find a type argument through it - "
                + $"declare `{nested.Name}` outside, or name it through types (docs/dialect.md)")
            : type;

    /// <summary>A type named where a type's member is: what C++ takes as a name, with no word on whether it is a type.</summary>
    public ITypeSymbol Named(SyntaxNode written, ITypeSymbol type)
        => Unmapped(type) is { } library
            ? throw new TranspileException($"`{written}` at {written.GetLocation().GetLineSpan()} is of `{library.ToDisplayString()}`, a type of the .NET library, "
                + "which is not there when the program runs, and the type map gives it no C++ type (docs/dialect.md)")
            : type;

    /// <summary>The class a nested type is written through: none for one with a C++ name of its own.</summary>
    private static INamedTypeSymbol? Holder(INamedTypeSymbol named) => MemberMarkers.CppName(named) == null ? named.ContainingType : null;

    /// <summary>A type, among what a type is made of, nested in a class template that is given a type parameter of where it is written.</summary>
    private static INamedTypeSymbol? Through(ITypeSymbol? type) => type switch
    {
        IArrayTypeSymbol array => Through(array.ElementType),
        IPointerTypeSymbol pointer => Through(pointer.PointedAtType),
        IFunctionPointerTypeSymbol { Signature: var taken } => taken.Parameters.Select(p => p.Type).Append(taken.ReturnType).Select(Through).FirstOrDefault(t => t != null),
        INamedTypeSymbol named when Holder(named) is { } holder && !SymbolEqualityComparer.Default.Equals(holder, holder.OriginalDefinition) && Open(holder) => named,
        INamedTypeSymbol named => named.TypeArguments.Append(Holder(named)).Select(Through).FirstOrDefault(t => t != null),
        _ => null,
    };

    private static bool Open(ITypeSymbol? type) => type switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol array => Open(array.ElementType),
        IPointerTypeSymbol pointer => Open(pointer.PointedAtType),
        INamedTypeSymbol named => named.TypeArguments.Any(Open) || Open(named.ContainingType),
        _ => false,
    };

    private string Mapped(string cpp, ISet<string>? headers)
    {
        if (headers != null && _map.GetInclude(cpp.Split('<')[0].Trim()) is { } header) headers.Add(header);
        return cpp;
    }

    private string MapNamed(INamedTypeSymbol named, ISet<string>? headers)
    {
        // [CppName] pins an exact native type name (e.g. a mono_t typedef stand-in).
        // A generic native type keeps its arguments (ReadOnlySpan -> ReadOnlySpan<T>).
        if (MemberMarkers.CppName(named) is string cpp)
        {
            // a stub lives where it says it does, or else where the map says its C++ name does
            if (MemberMarkers.IncludeOf(named.OriginalDefinition) is { } own) headers?.Add(own);
            else Mapped(cpp, headers);
            return named.TypeArguments.Length > 0
                ? $"{cpp}<{string.Join(", ", named.TypeArguments.Select(t => MapType(t, headers)))}>"
                : cpp;
        }

        // A type authored in the compilation is emitted under its own name - the
        // TypeMap only redirects BCL/native types (from metadata), so an authored
        // type is never rewritten to the mapping target that shares its spelling.
        if (named.OriginalDefinition.DeclaringSyntaxReferences.Length > 0)
            return named.TypeArguments.Length > 0
                ? $"{Qualify(named, named.Name, headers)}<{string.Join(", ", named.TypeArguments.Select(t => MapType(t, headers)))}>"
                : Qualify(named, named.Name, headers);

        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            throw new TranspileException($"`{named}` is a nullable value type - the dialect has none (docs/dialect.md)");

        // Primitives via SpecialType (covers int, string, object, void, etc.)
        if (s_specialKeywords.TryGetValue(named.SpecialType, out var keyword))
            return Mapped(_map.MapPrimitiveToCpp(keyword) ?? keyword, headers);

        // TypeArguments, not IsGenericType: a type nested in a generic container
        // reports IsGenericType with zero arguments of its own, and inside the
        // emitted template it is referenced by plain name.
        if (named.TypeArguments.Length > 0)
        {
            var name = named.Name;
            var args = named.TypeArguments.Select(t => MapType(t, headers)).ToArray();

            var mapping = _map.FindGenericCsToCpp(name);
            if (mapping != null)
                return Mapped(ApplyGenericMapping(mapping.Cpp, args), headers);

            return name switch
            {
                "Dictionary" => throw new TranspileException(
                    $"Dictionary<{string.Join(", ", args)}> has no minuteOS mapping - a comment in type position would compile to broken C++"),
                "Action" => Mapped($"Delegate<void, {string.Join(", ", args)}>", headers),
                "Func" => Mapped($"Delegate<{args.Last()}{(args.Length > 1 ? ", " + string.Join(", ", args.Take(args.Length - 1)) : "")}>", headers),
                // qualify a nested generic with its containers, like the non-generic path
                _ => $"{Qualify(named, name, headers)}<{string.Join(", ", args)}>",
            };
        }

        // Non-generic named type
        var nmap = _map.FindNamedCsToCpp(named.Name);
        if (nmap != null)
            return Mapped(nmap.Cpp, headers);

        // A nested type is qualified with its containers so references from
        // outside (frame structs at namespace scope) resolve.
        return Qualify(named, named.Name, headers);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IAssemblySymbol, HashSet<string>> s_namesInScope = new();

    // Every name a member, a parameter or a local of the program bears: where such a name is in scope it is that, whatever type shares it.
    private static HashSet<string> NamesInScope(IAssemblySymbol program)
    {
        var names = new HashSet<string>();
        void Walk(INamespaceOrTypeSymbol at)
        {
            foreach (var member in at.GetMembers())
            {
                if (member is INamespaceOrTypeSymbol inner) Walk(inner);
                if (at is ITypeSymbol && member is not IMethodSymbol { MethodKind: not MethodKind.Ordinary }) names.Add(member.Name);
            }
            // a top-level type's syntax holds that of the types nested in it
            if (at is not ITypeSymbol { ContainingType: null }) return;
            foreach (var declared in at.DeclaringSyntaxReferences.SelectMany(r => r.GetSyntax().DescendantNodes()))
                if (declared switch
                    {
                        ParameterSyntax p => p.Identifier,
                        VariableDeclaratorSyntax v => v.Identifier,
                        SingleVariableDesignationSyntax v => v.Identifier,
                        ForEachStatementSyntax f => f.Identifier,
                        _ => default,
                    } is { RawKind: not 0 } name)
                    names.Add(name.ValueText);
        }
        Walk(program.GlobalNamespace);
        return names;
    }

    // Prepends the enclosing-type chain (Outer::Inner) to a mapped type name.
    private string Qualify(INamedTypeSymbol named, string name, ISet<string>? headers)
    {
        var top = named;
        var inTemplate = false;
        for (var c = named.ContainingType; c != null; c = c.ContainingType)
        {
            // a native type is written as its header names it, wherever C# declares it: the chain ends there
            if (MemberMarkers.CppName(c) != null) return $"{MapNamed(c, headers)}::{name}";
            // inside a template its own name stands for it with its own parameters; given other arguments, it is named with them
            var given = c.Arity > 0 && !SymbolEqualityComparer.Default.Equals(c, c.OriginalDefinition);
            name = $"{c.Name}{(given ? $"<{string.Join(", ", c.TypeArguments.Select(t => MapType(t, headers)))}>" : "")}::{name}";
            (top, inTemplate) = (c, inTemplate || c.Arity > 0 && !given);
        }
        // which a rooted name would have to spell
        if (inTemplate) return name;
        // rooted, so that nothing the name is written in can offer another of that name: a namespace, or a class with such a member
        return top.ContainingNamespace is { IsGlobalNamespace: false } ns ? $"::{ns.ToDisplayString().Replace(".", "::")}::{name}"
            : s_namesInScope.GetValue(top.ContainingAssembly, NamesInScope).Contains(top.Name) ? $"::{name}" : name;
    }

    // A C# array is a contiguous, writable view, so it maps to the writable span
    // (Span<T>) - the BCL Span<T> entry.
    private string MapArray(string elementCpp, ISet<string>? headers)
    {
        var mapping = _map.FindGenericCsToCpp("Span");
        return Mapped(mapping != null ? ApplyGenericMapping(mapping.Cpp, elementCpp) : $"Span<{elementCpp}>", headers);
    }

    public string GetIncludeForType(string cppType)
    {
        var baseName = cppType.Split('<')[0].Trim();
        return _map.GetInclude(baseName) ?? "";
    }

    /// <summary>
    /// Applies a generic mapping pattern like "TypedSpan&lt;T&gt;" with concrete type arguments.
    /// Patterns use T, TArgs, TResult as placeholders.
    /// </summary>
    private static string ApplyGenericMapping(string pattern, params string[] args)
    {
        if (args.Length == 0)
            return pattern;

        var angleBracket = pattern.IndexOf('<');
        if (angleBracket >= 0 && pattern.EndsWith(">"))
        {
            var prefix = pattern[..angleBracket];
            var paramPart = pattern[(angleBracket + 1)..^1];
            return $"{prefix}<{ReplacePlaceholders(paramPart, args)}>";
        }

        return ReplacePlaceholders(pattern, args);
    }

    private static string ReplacePlaceholders(string text, string[] args)
    {
        var result = text;
        // TResult (Func) consumes the last type argument; TArgs is the remaining
        // list (all args when there is no TResult, as for Action). Both must work
        // for a single type argument - Action<int> and Func<bool> included.
        if (result.Contains("TResult"))
        {
            result = result.Replace("TResult", args.Length > 0 ? args[^1] : "void");
            result = SubstituteTArgs(result, args.Take(args.Length - 1));
        }
        else if (result.Contains("TArgs"))
        {
            result = SubstituteTArgs(result, args);
        }
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\bT\b", args[0]);
        return result;
    }

    // Replaces TArgs with the comma-joined list, dropping a preceding ", " when the
    // list is empty so `Delegate<TResult, TArgs>` collapses to `Delegate<R>`.
    private static string SubstituteTArgs(string text, IEnumerable<string> items)
    {
        var joined = string.Join(", ", items);
        return joined.Length == 0
            ? text.Replace(", TArgs", "").Replace("TArgs", "")
            : text.Replace("TArgs", joined);
    }
}
