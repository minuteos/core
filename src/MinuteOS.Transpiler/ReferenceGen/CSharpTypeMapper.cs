using CppAst;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.ReferenceGen;

/// <summary>
/// Maps C++ types back to C# types for reference assembly generation.
/// Uses the shared TypeMap for configurable mappings.
/// </summary>
public class CSharpTypeMapper
{
    private readonly TypeMap _map;

    // C++ primitive kind -> C# keyword (language-level, not configurable)
    private static readonly Dictionary<CppPrimitiveKind, string> s_primitiveMap = new()
    {
        [CppPrimitiveKind.Void] = "void",
        [CppPrimitiveKind.Bool] = "bool",
        [CppPrimitiveKind.Char] = "byte",
        [CppPrimitiveKind.Short] = "short",
        [CppPrimitiveKind.Int] = "int",
        [CppPrimitiveKind.LongLong] = "long",
        [CppPrimitiveKind.UnsignedChar] = "byte",
        [CppPrimitiveKind.UnsignedShort] = "ushort",
        [CppPrimitiveKind.UnsignedInt] = "uint",
        [CppPrimitiveKind.UnsignedLongLong] = "ulong",
        [CppPrimitiveKind.Float] = "float",
        [CppPrimitiveKind.Double] = "double",
    };

    // Standard C/C++ typedefs that map to C# built-in types (always present)
    private static readonly Dictionary<string, string> s_stdTypedefs = new()
    {
        ["uint8_t"] = "byte",
        ["int8_t"] = "sbyte",
        ["uint16_t"] = "ushort",
        ["int16_t"] = "short",
        ["uint32_t"] = "uint",
        ["int32_t"] = "int",
        ["uint64_t"] = "ulong",
        ["int64_t"] = "long",
        ["size_t"] = "nuint",
        ["intptr_t"] = "nint",
        ["uintptr_t"] = "nuint",
    };

    public CSharpTypeMapper(TypeMap map)
    {
        _map = map;
    }

    public string MapType(CppType type)
    {
        return type switch
        {
            CppPrimitiveType prim => MapPrimitive(prim),
            CppQualifiedType qual => MapType(qual.ElementType),
            CppPointerType ptr => MapPointer(ptr),
            CppReferenceType refType => MapType(refType.ElementType),
            CppArrayType arr => $"{MapType(arr.ElementType)}[]",
            CppEnum en => QualifiedName(en.Name, en),
            CppClass cls => QualifiedName(cls.Name, cls),
            CppTypedef td => MapTypedef(td),
            CppTemplateParameterType tp => tp.Name,
            CppUnexposedType unexposed => MapUnexposed(unexposed.Name),
            _ => type.GetDisplayName(),
        };
    }

    private static string MapPrimitive(CppPrimitiveType prim)
    {
        if (s_primitiveMap.TryGetValue(prim.Kind, out var mapped))
            return mapped;

        return prim.Kind switch
        {
            CppPrimitiveKind.Long => "int",
            CppPrimitiveKind.UnsignedLong => "uint",
            CppPrimitiveKind.WChar => "char",
            _ => "object",
        };
    }

    // Emitted types live in C# namespaces mirroring the C++ ones, so references are
    // qualified with the namespace chain. std:: types have no C# counterpart - the
    // "::" form is deliberately invalid so the referencing member gets skipped.
    private static string QualifiedName(string name, CppElement decl)
    {
        if (string.IsNullOrEmpty(name)) return "";   // anonymous type
        var parts = new List<string> { name };
        object? parent = decl.Parent;
        while (parent is CppClass pc) { parts.Insert(0, pc.Name); parent = pc.Parent; }
        while (parent is CppNamespace ns && !string.IsNullOrEmpty(ns.Name)) { parts.Insert(0, ns.Name); parent = ns.Parent; }
        if (parts[0] == "std") return $"std::{name}";
        return string.Join(".", parts);
    }

    private string MapPointer(CppPointerType ptr)
    {
        // Qualifiers don't change the mapping (const void* is still an opaque pointer).
        var inner = ptr.ElementType is CppQualifiedType qual ? qual.ElementType : ptr.ElementType;

        // (const) char* -> string
        if (inner is CppPrimitiveType charPrim && charPrim.Kind == CppPrimitiveKind.Char)
            return "string";

        // (const) void* -> IntPtr
        if (inner is CppPrimitiveType voidPrim && voidPrim.Kind == CppPrimitiveKind.Void)
            return "IntPtr";

        // Function pointers
        if (inner is CppFunctionType)
            return "IntPtr";

        return MapType(inner);
    }

    private string MapTypedef(CppTypedef td)
    {
        // Standard C typedefs first
        if (s_stdTypedefs.TryGetValue(td.Name, out var stdMapped))
            return stdMapped;

        // Check TypeMap for custom reverse mappings
        var mapping = _map.FindNamedCppToCs(td.Name);
        if (mapping != null)
            return mapping.CSharp;

        return MapType(td.ElementType);
    }

    private string MapUnexposed(string name)
    {
        // Check for template instantiations and map using the TypeMap
        var (templateName, innerArgs) = ParseTemplateInstantiation(name);
        if (templateName != null)
        {
            var mapping = _map.FindGenericCppToCs(templateName);
            if (mapping != null)
            {
                var mappedArgs = innerArgs!.Select(MapUnexposed).ToArray();
                return ApplyReverseGenericMapping(mapping.CSharp, mappedArgs);
            }

            // Special case: Delegate<TRes, Args...> -> Action/Func
            if (templateName == "Delegate")
            {
                return MapDelegateType(innerArgs!);
            }
        }

        // Resolution order: an explicit named reverse mapping wins over the standard
        // typedef table, which wins over the built-in primitive keywords.
        var namedMapping = _map.FindNamedCppToCs(name);
        if (namedMapping != null)
            return namedMapping.CSharp;

        if (s_stdTypedefs.TryGetValue(name, out var mapped))
            return mapped;

        return name switch
        {
            "bool" => "bool",
            "int" => "int",
            "unsigned" => "uint",
            "float" => "float",
            "double" => "double",
            "void" => "void",
            _ => name,
        };
    }

    private static string MapDelegateType(List<string> args)
    {
        if (args.Count == 0) return "Action";

        var returnType = args[0].Trim();
        var argTypes = args.Skip(1).Select(a => a.Trim()).ToList();

        if (returnType == "void")
        {
            return argTypes.Count == 0
                ? "Action"
                : $"Action<{string.Join(", ", argTypes)}>";
        }

        var allTypes = argTypes.Append(returnType).ToList();
        return $"Func<{string.Join(", ", allTypes)}>";
    }

    private static string ApplyReverseGenericMapping(string pattern, string[] args)
    {
        // Pattern like "Span<T>" or "List<T>" - replace T with concrete arg
        var result = pattern;
        if (args.Length >= 1)
            result = result.Replace("T", args[0]);
        return result;
    }

    private static (string? Name, List<string>? Args) ParseTemplateInstantiation(string name)
    {
        var angleBracket = name.IndexOf('<');
        if (angleBracket < 0 || !name.EndsWith(">"))
            return (null, null);

        var templateName = name[..angleBracket].Trim();
        var argsStr = name[(angleBracket + 1)..^1];
        var args = SplitTemplateArgs(argsStr);
        return (templateName, args);
    }

    private static List<string> SplitTemplateArgs(string args)
    {
        var result = new List<string>();
        int depth = 0;
        int start = 0;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case '<': depth++; break;
                case '>': depth--; break;
                case ',' when depth == 0:
                    result.Add(args[start..i]);
                    start = i + 1;
                    break;
            }
        }

        if (start < args.Length)
            result.Add(args[start..]);

        return result;
    }
}
