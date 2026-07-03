using Microsoft.CodeAnalysis;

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

    public string MapType(ITypeSymbol symbol)
    {
        switch (symbol)
        {
            case IArrayTypeSymbol array:
                return MapArray(MapType(array.ElementType));

            // The T? = T* contract applies to class-constrained type parameters too.
            case ITypeParameterSymbol tp:
                return tp.NullableAnnotation == NullableAnnotation.Annotated && tp.IsReferenceType
                    ? tp.Name + "*"
                    : tp.Name;

            case IPointerTypeSymbol ptr:
                return MapType(ptr.PointedAtType) + "*";

            // delegate*<A, B, R> -> R (*)(A, B); declarators splice the name into (*).
            case IFunctionPointerTypeSymbol fp:
                var sig = fp.Signature;
                var fpParams = string.Join(", ", sig.Parameters.Select(p => MapType(p.Type)));
                return $"{MapType(sig.ReturnType)} (*)({fpParams})";

            case INamedTypeSymbol named:
                // The reference-semantics contract: a nullable class type (T?) is a
                // pointer; a non-nullable class type is a by-value C++ class.
                return named.NullableAnnotation == NullableAnnotation.Annotated && named.IsReferenceType
                    ? MapNamed(named) + "*"
                    : MapNamed(named);

            default:
                return symbol.Name;
        }
    }

    private string MapNamed(INamedTypeSymbol named)
    {
        // [CppName] pins an exact native type name (e.g. a mono_t typedef stand-in).
        if (MemberMarkers.CppName(named) is string cpp)
            return cpp;

        // Nullable<T> -> T (C++ has no nullable value types in this model)
        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return MapType(named.TypeArguments[0]);

        // Primitives via SpecialType (covers int, string, object, void, etc.)
        if (s_specialKeywords.TryGetValue(named.SpecialType, out var keyword))
            return _map.MapPrimitiveToCpp(keyword) ?? keyword;

        // TypeArguments, not IsGenericType: a type nested in a generic container
        // reports IsGenericType with zero arguments of its own, and inside the
        // emitted template it is referenced by plain name.
        if (named.TypeArguments.Length > 0)
        {
            var name = named.Name;
            var args = named.TypeArguments.Select(MapType).ToArray();

            var mapping = _map.FindGenericCsToCpp(name);
            if (mapping != null)
                return ApplyGenericMapping(mapping.Cpp, args);

            return name switch
            {
                "Dictionary" => $"/* TODO: Dictionary<{string.Join(", ", args)}> */",
                "Action" => $"Delegate<void, {string.Join(", ", args)}>",
                "Func" => $"Delegate<{args.Last()}{(args.Length > 1 ? ", " + string.Join(", ", args.Take(args.Length - 1)) : "")}>",
                // qualify a nested generic with its containers, like the non-generic path
                _ => $"{Qualify(named, name)}<{string.Join(", ", args)}>",
            };
        }

        // Non-generic named type
        var nmap = _map.FindNamedCsToCpp(named.Name);
        if (nmap != null)
            return nmap.Cpp;

        // A nested type is qualified with its containers so references from
        // outside (frame structs at namespace scope) resolve.
        return Qualify(named, named.Name);
    }

    // Prepends the enclosing-type chain (Outer::Inner) to a mapped type name.
    private static string Qualify(INamedTypeSymbol named, string name)
    {
        for (var c = named.ContainingType; c != null; c = c.ContainingType)
            name = $"{c.Name}::{name}";
        return name;
    }

    private string MapArray(string elementCpp)
    {
        var mapping = _map.FindGenericCsToCpp("Span");
        if (mapping != null)
            return ApplyGenericMapping(mapping.Cpp, elementCpp);
        return $"TypedSpan<{elementCpp}>";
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
        if (args.Length > 1)
        {
            result = result.Replace("TResult", args.Last());
            result = result.Replace("TArgs", string.Join(", ", args.Take(args.Length - 1)));
        }
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\bT\b", args[0]);
        return result;
    }
}
