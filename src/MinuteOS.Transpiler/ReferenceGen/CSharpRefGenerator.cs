using System.Text;
using CppAst;
using Microsoft.Extensions.Logging;

namespace MinuteOS.Transpiler.ReferenceGen;

/// <summary>
/// Generates C# reference source files from parsed C++ headers.
/// The generated code provides type signatures (no implementations) for IntelliSense.
/// </summary>
public class CSharpRefGenerator
{
    private readonly ILogger _logger;
    private readonly string? _rootNamespace;
    private readonly CSharpTypeMapper _typeMapper;

    public CSharpRefGenerator(ILogger logger, string? rootNamespace, CSharpTypeMapper typeMapper)
    {
        _logger = logger;
        _rootNamespace = rootNamespace;
        _typeMapper = typeMapper;
    }

    // Names of template classes across the whole compilation: a *bare* reference to
    // one of these (no type arguments) is not valid C#, so such members are skipped.
    private readonly HashSet<string> _genericTypes = new();

    public List<(string FileName, string Content)> Generate(CppCompilation compilation)
    {
        CollectGenericTypes(compilation);
        var files = new List<(string, string)>();

        // Generate a single reference source file per logical grouping
        // Group by source file origin where possible

        var sb = new StringBuilder();
        GenerateHeader(sb);

        if (_rootNamespace != null) { sb.AppendLine($"namespace {_rootNamespace}"); sb.AppendLine("{"); }
        GenerateMembers(sb, compilation);
        foreach (var ns in compilation.Namespaces)
            GenerateNamespace(sb, ns);
        if (_rootNamespace != null) sb.AppendLine("}");

        GenerateFooter(sb);

        files.Add(("Reference.cs", sb.ToString()));

        return files;
    }

    private void CollectGenericTypes(ICppGlobalDeclarationContainer container)
    {
        foreach (var cls in container.Classes)
            CollectGenericTypes(cls);
        foreach (var ns in container.Namespaces)
            CollectGenericTypes(ns);
    }

    private void CollectGenericTypes(CppClass cls)
    {
        if (cls.TemplateParameters.Count > 0 && !string.IsNullOrEmpty(cls.Name))
            _genericTypes.Add(cls.Name);
        foreach (var nested in cls.Classes)
            CollectGenericTypes(nested);
    }

    // A type usable in an emitted signature: valid C#, and not a bare reference to a
    // template class (which would need type arguments).
    private bool IsUsable(string type)
    {
        if (!IsValidCsType(type)) return false;
        if (type.Contains('<')) return true;
        // Any segment naming a template class bare (LinkedList.Iterator) is unusable.
        return !type.Split('.').Any(_genericTypes.Contains);
    }

    // Overload identity ignores default values (they are not part of a C# signature).
    private static string SignatureKey(string name, string parms)
        => $"{name}({System.Text.RegularExpressions.Regex.Replace(parms, @" = [^,)]+", "")})";

    // Emits the declarations directly in a container (the global scope or a namespace).
    private void GenerateMembers(StringBuilder sb, CppAst.ICppGlobalDeclarationContainer container)
    {
        // One name pool per container: template specializations parse as repeated
        // classes, and a typedef can shadow a class of the same name - emit the first.
        var typeNames = new HashSet<string>();

        foreach (var en in container.Enums)
            if (!ShouldSkip(en) && typeNames.Add(en.Name)) GenerateEnum(sb, en);

        foreach (var cls in container.Classes)
            if (!ShouldSkip(cls) && cls.ClassKind is CppClassKind.Class or CppClassKind.Struct
                && typeNames.Add(cls.Name))
                GenerateClass(sb, cls);

        foreach (var td in container.Typedefs)
            if (!ShouldSkip(td) && typeNames.Add(td.Name)) GenerateTypedef(sb, td);

        var functions = container.Functions.Where(f => !ShouldSkip(f)).ToList();
        if (functions.Count > 0)
            GenerateGlobalFunctions(sb, functions);
    }

    // A C++ namespace maps to a C# namespace block, recursing into nested namespaces.
    private void GenerateNamespace(StringBuilder sb, CppNamespace ns)
    {
        sb.AppendLine($"namespace {ns.Name}");
        sb.AppendLine("{");
        GenerateMembers(sb, ns);
        foreach (var nested in ns.Namespaces)
            GenerateNamespace(sb, nested);
        sb.AppendLine("}");
    }

    private void GenerateHeader(StringBuilder sb)
    {
        sb.AppendLine("// Auto-generated reference assembly source from minuteOS C++ headers");
        sb.AppendLine("// Do not edit - regenerate using: minute-cs generate-refs");
        sb.AppendLine();
        sb.AppendLine("#pragma warning disable CS0649 // Field is never assigned to");
        sb.AppendLine("#pragma warning disable CS0169 // Field is never used");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine();
        // The ABI marker the forward transpiler reads from metadata: an async_once
        // native (AsyncFrame&) is called with the awaiter's frame and never re-called.
        sb.AppendLine("namespace MinuteOS.Attributes");
        sb.AppendLine("{");
        sb.AppendLine("    [AttributeUsage(AttributeTargets.Method)]");
        sb.AppendLine("    public sealed class AsyncOnceAttribute : Attribute { }");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private void GenerateFooter(StringBuilder sb)
    {
        // nothing needed for file-scoped namespace
    }

    private void GenerateEnum(StringBuilder sb, CppEnum en)
    {
        if (string.IsNullOrEmpty(en.Name)) return;

        WriteXmlDoc(sb, en.Comment, 0);

        bool isFlags = IsFlagEnum(en);
        if (isFlags)
            sb.AppendLine("[Flags]");

        var underlyingType = MapEnumUnderlyingType(en);
        var baseClause = underlyingType != "int" ? $" : {underlyingType}" : "";

        sb.AppendLine($"public enum {SanitizeName(en.Name)}{baseClause}");
        sb.AppendLine("{");

        foreach (var item in en.Items)
        {
            WriteXmlDoc(sb, item.Comment, 1);
            var valueSuffix = $" = {item.Value}";
            sb.AppendLine($"    {SanitizeName(item.Name)}{valueSuffix},");
        }

        sb.AppendLine("}");
        sb.AppendLine();
    }

    private void GenerateClass(StringBuilder sb, CppClass cls)
    {
        if (string.IsNullOrEmpty(cls.Name)) return;
        // Skip anonymous structs/unions
        if (cls.Name.StartsWith("__")) return;

        // Skip template classes - they can't be directly represented in C#
        // unless we generate a non-generic wrapper
        bool isTemplate = cls.TemplateParameters.Count > 0;
        if (isTemplate)
        {
            GenerateTemplateClassComment(sb, cls);
            return;
        }

        WriteXmlDoc(sb, cls.Comment, 0);

        var className = ResolveNameConflict(cls.Name);
        var keyword = cls.ClassKind == CppClassKind.Struct ? "struct" : "class";
        bool isAbstract = cls.Functions.Any(f => f.IsPureVirtual);

        // A base with no C# representation (a template instantiation, std type) is
        // dropped - inheritance is a nicety in a reference assembly.
        var baseTypes = new List<string>();
        foreach (var baseType in cls.BaseTypes)
        {
            var baseName = _typeMapper.MapType(baseType.Type);
            if (IsUsable(baseName) && baseName != "void" && !baseName.Contains('<'))
                baseTypes.Add(baseName);
        }

        var baseClause = baseTypes.Count > 0 ? $" : {string.Join(", ", baseTypes)}" : "";
        var abstractKw = isAbstract ? "abstract " : "";

        sb.AppendLine($"public {abstractKw}{keyword} {className}{baseClause}");
        sb.AppendLine("{");

        // Fields
        foreach (var field in cls.Fields)
        {
            GenerateField(sb, field, cls);
        }

        // Constructors and methods share a dedup pool: distinct C++ overloads can
        // map to one C# signature.
        var emitted = new HashSet<string>();
        foreach (var ctor in cls.Constructors)
        {
            GenerateConstructor(sb, cls, ctor, emitted);
        }

        foreach (var method in cls.Functions)
        {
            GenerateMethod(sb, method, cls, emitted);
        }

        // Nested classes
        foreach (var nested in cls.Classes)
        {
            if (!string.IsNullOrEmpty(nested.Name) && !nested.Name.StartsWith("__"))
            {
                sb.Append("    ");
                // Simplified nested generation
                sb.AppendLine($"public class {SanitizeName(nested.Name)} {{ }}");
            }
        }

        // Nested enums
        foreach (var nested in cls.Enums)
        {
            if (!string.IsNullOrEmpty(nested.Name))
            {
                var indent = "    ";
                WriteXmlDoc(sb, nested.Comment, 1);
                sb.AppendLine($"{indent}public enum {SanitizeName(nested.Name)}");
                sb.AppendLine($"{indent}{{");
                foreach (var item in nested.Items)
                    sb.AppendLine($"{indent}    {SanitizeName(item.Name)} = {item.Value},");
                sb.AppendLine($"{indent}}}");
            }
        }

        sb.AppendLine("}");
        sb.AppendLine();
    }

    // A reference assembly only needs the accessible, representable surface: skip
    // private members (invisible from C#) and anything whose mapped signature is not
    // valid C# (member function pointers, anonymous types, ...). Skipping a member
    // keeps the assembly compiling; emitting raw C++ would break it for everyone.
    private static bool IsValidCsType(string type)
    {
        if (string.IsNullOrWhiteSpace(type)) return false;
        if (type.Contains('(') || type.Contains('&') || type.Contains('*')
            || type.Contains("::") || type.Contains("type-parameter") || type.Contains("const ")
            || type.Contains("..."))
            return false;
        // Spaces are only legitimate inside generic argument lists.
        var outside = System.Text.RegularExpressions.Regex.Replace(type, "<[^>]*>", "");
        return !outside.Contains(' ');
    }

    // Default-value expressions: literals and simple identifiers only; anything
    // else (macros, casts, brace-init) is replaced by `default`.
    private static bool IsValidCsExpression(string expr)
        => System.Text.RegularExpressions.Regex.IsMatch(expr, @"^[\w\.\-]+$")
        && expr != "NULL" && expr != "nullptr";

    private static readonly HashSet<string> s_csPrimitives = new()
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint",
        "long", "ulong", "float", "double", "char", "string",
    };

    // A C# member may not share its enclosing type's name.
    private static string MemberName(string name, CppClass cls)
    {
        var n = SanitizeName(name);
        return n == SanitizeName(cls.Name) ? n + "_" : n;
    }

    private void GenerateField(StringBuilder sb, CppField field, CppClass cls)
    {
        if (field.Name.StartsWith("__")) return;
        if (field.Visibility == CppVisibility.Private) return;

        var csType = _typeMapper.MapType(field.Type);
        if (!IsUsable(csType)) return;
        var visibility = MapVisibility(field.Visibility);

        WriteXmlDoc(sb, field.Comment, 1);

        if (field.StorageQualifier == CppStorageQualifier.Static)
        {
            // static constexpr -> const for primitives; C# const doesn't allow other
            // types, so those become static readonly (initializer only if it survived
            // translation as a valid C# expression).
            var initExpr = field.InitExpression != null ? TranslateExpression(field.InitExpression) : null;
            if (initExpr != null && !IsValidCsExpression(initExpr)) initExpr = null;
            if (s_csPrimitives.Contains(csType))
                sb.AppendLine($"    {visibility} const {csType} {MemberName(field.Name, cls)}{(initExpr != null ? $" = {initExpr}" : " = default")};");
            else
                sb.AppendLine($"    {visibility} static readonly {csType} {MemberName(field.Name, cls)}{(initExpr != null ? $" = {initExpr}" : "")};");
        }
        else
        {
            sb.AppendLine($"    {visibility} {csType} {MemberName(field.Name, cls)};");
        }
    }

    private void GenerateConstructor(StringBuilder sb, CppClass cls, CppFunction ctor, HashSet<string> emitted)
    {
        if (ctor.Visibility == CppVisibility.Private) return;
        if (ctor.TemplateParameters.Count > 0) return;
        var visibility = MapVisibility(ctor.Visibility);
        var parms = GenerateParameterList(ctor);
        if (parms == null) return;
        if (!emitted.Add(SignatureKey(cls.Name, parms))) return;
        sb.AppendLine($"    {visibility} {SanitizeName(cls.Name)}({parms}) {{ }}");
    }

    private void GenerateMethod(StringBuilder sb, CppFunction method, CppClass cls, HashSet<string> emitted)
    {
        if (string.IsNullOrEmpty(method.Name)) return;
        if (method.Name.StartsWith("operator")) return; // skip operators
        if (method.Name.StartsWith("~")) return; // skip destructors
        if (method.Visibility == CppVisibility.Private) return;
        // A template method has no single C# signature (see template classes).
        if (method.TemplateParameters.Count > 0) return;

        var visibility = MapVisibility(method.Visibility);
        var csRetType = _typeMapper.MapType(method.ReturnType);
        var parms = GenerateParameterList(method);
        if (parms == null || !IsUsable(csRetType)) return;
        // Distinct C++ overloads can map to one C# signature (e.g. two delegate
        // flavors) - keep the first.
        if (!emitted.Add(SignatureKey(method.Name, parms))) return;

        WriteXmlDoc(sb, method.Comment, 1);

        var modifiers = new List<string> { visibility };

        if (method.StorageQualifier == CppStorageQualifier.Static)
            modifiers.Add("static");
        else if (method.IsPureVirtual)
            modifiers.Add("abstract");
        else if (method.IsVirtual && IsOverridingBaseMethod(method, cls))
            modifiers.Add("override");
        else if (method.IsVirtual)
            modifiers.Add("virtual");

        // Check if this is an async method (minuteOS pattern)
        bool isAsyncOnce = IsAsyncOnceMethod(method);
        if (IsAsyncMethod(method) || isAsyncOnce)
        {
            csRetType = csRetType == "void"
                ? "System.Threading.Tasks.Task"
                : $"System.Threading.Tasks.Task<{csRetType}>";
        }
        if (isAsyncOnce)
            sb.AppendLine("    [MinuteOS.Attributes.AsyncOnce]");

        var modStr = string.Join(" ", modifiers);
        var body = method.IsPureVirtual ? ";" : " => throw new NotImplementedException();";

        sb.AppendLine($"    {modStr} {csRetType} {MemberName(method.Name, cls)}({parms}){body}");
    }

    private void GenerateTypedef(StringBuilder sb, CppTypedef td)
    {
        if (string.IsNullOrEmpty(td.Name)) return;
        if (td.Name.StartsWith("__")) return;
        // Skip standard typedefs
        if (td.Name.EndsWith("_t") && IsStandardTypedef(td.Name)) return;

        // Check if it's a delegate-like typedef
        if (td.ElementType is CppPointerType ptr && ptr.ElementType is CppFunctionType fnType)
        {
            GenerateDelegateTypedef(sb, td.Name, fnType);
            return;
        }

        // Generate a type alias as a struct wrapper. An alias of something with no
        // C# representation (member function pointers, template-dependent types) is
        // skipped - emitting it broken would poison the whole assembly.
        var csType = _typeMapper.MapType(td.ElementType);
        if (!IsUsable(csType)) return;
        WriteXmlDoc(sb, td.Comment, 0);
        sb.AppendLine($"/// <summary>Alias for <c>{td.ElementType.GetDisplayName()}</c></summary>");
        sb.AppendLine($"public struct {SanitizeName(td.Name)}");
        sb.AppendLine("{");
        sb.AppendLine($"    public {csType} Value;");
        var safeName = SanitizeName(td.Name);
        sb.AppendLine($"    public static implicit operator {safeName}({csType} v) {{ return new {safeName} {{ Value = v }}; }}");
        sb.AppendLine($"    public static implicit operator {csType}({safeName} v) {{ return v.Value; }}");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private void GenerateDelegateTypedef(StringBuilder sb, string name, CppFunctionType fnType)
    {
        var retType = _typeMapper.MapType(fnType.ReturnType);
        if (!IsUsable(retType)) return;
        var parmList = new List<string>();
        foreach (var p in fnType.Parameters)
        {
            var type = _typeMapper.MapType(p.Type);
            // A variadic-template signature ("Args...") has no C# shape - skip the typedef.
            if (!IsUsable(type) || type == "void") return;
            var pName = string.IsNullOrEmpty(p.Name) ? $"arg{fnType.Parameters.IndexOf(p)}" : p.Name;
            parmList.Add($"{type} {SanitizeName(pName)}");
        }

        sb.AppendLine($"public delegate {retType} {SanitizeName(name)}({string.Join(", ", parmList)});");
        sb.AppendLine();
    }

    private void GenerateGlobalFunctions(StringBuilder sb, List<CppFunction> functions)
    {
        sb.AppendLine("/// <summary>Global C++ functions</summary>");
        sb.AppendLine("public static class NativeFunctions");
        sb.AppendLine("{");

        var emitted = new HashSet<string>();
        foreach (var fn in functions)
        {
            if (fn.Name.StartsWith("__") || fn.Name.StartsWith("operator")) continue;
            if (fn.TemplateParameters.Count > 0) continue;   // no single C# signature

            var retType = _typeMapper.MapType(fn.ReturnType);
            var parms = GenerateParameterList(fn);
            if (parms == null || !IsUsable(retType)) continue;
            if (!emitted.Add(SignatureKey(fn.Name, parms))) continue;

            WriteXmlDoc(sb, fn.Comment, 1);
            sb.AppendLine($"    public static {retType} {SanitizeName(fn.Name)}({parms}) => throw new NotImplementedException();");
        }

        sb.AppendLine("}");
        sb.AppendLine();
    }

    // Returns null when any parameter has no valid C# representation (the member is
    // then skipped rather than emitted broken).
    private string? GenerateParameterList(CppFunction fn)
    {
        var parms = new List<string>();
        foreach (var p in fn.Parameters)
        {
            // Skip AsyncFrame** parameter (minuteOS async internal)
            if (p.Type.GetDisplayName().Contains("AsyncFrame"))
                continue;

            var type = _typeMapper.MapType(p.Type);
            if (!IsUsable(type) || type == "void") return null;
            var name = string.IsNullOrEmpty(p.Name) ? $"arg{fn.Parameters.IndexOf(p)}" : p.Name;

            // C++ non-const reference -> C# ref; a const reference is an in-parameter
            // and needs no keyword in a reference assembly.
            bool isRef = p.Type is CppReferenceType r
                && r.ElementType is not CppQualifiedType { Qualifier: CppTypeQualifier.Const };
            var refKw = isRef ? "ref " : "";

            // An untranslatable default (macros like NULL, brace-init, ...) becomes
            // `default` - the value doesn't matter in a reference assembly.
            var defaultExpr = p.InitExpression != null ? TranslateExpression(p.InitExpression) : null;
            if (defaultExpr != null && (string.IsNullOrWhiteSpace(defaultExpr) || !IsValidCsExpression(defaultExpr)))
                defaultExpr = "default";
            // C# forbids defaults on ref parameters.
            var defaultVal = defaultExpr != null && !isRef ? $" = {defaultExpr}" : "";

            parms.Add($"{refKw}{type} {SanitizeName(name)}{defaultVal}");
        }
        return string.Join(", ", parms);
    }

    private static bool IsFlagEnum(CppEnum en)
    {
        // Heuristic: if most non-zero values are powers of 2 and there's at least
        // one value > 2 that's a power of 2 (to avoid simple sequential enums)
        if (en.Items.Count < 3) return false;

        int nonZeroCount = 0;
        int powerOf2Count = 0;
        bool hasHighPowerOf2 = false;

        foreach (var item in en.Items)
        {
            var v = item.Value;
            if (v == 0) continue;
            nonZeroCount++;
            if ((v & (v - 1)) == 0)
            {
                powerOf2Count++;
                if (v > 2) hasHighPowerOf2 = true;
            }
        }

        // Need majority to be powers of 2 AND at least one > 2
        return nonZeroCount > 0 && powerOf2Count >= nonZeroCount / 2 && hasHighPowerOf2;
    }

    private static bool IsOverridingBaseMethod(CppFunction method, CppClass cls)
    {
        foreach (var baseType in cls.BaseTypes)
        {
            if (baseType.Type is CppClass baseClass)
            {
                if (baseClass.Functions.Any(f =>
                    f.Name == method.Name &&
                    f.Parameters.Count == method.Parameters.Count &&
                    (f.IsPureVirtual || f.IsVirtual)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsAsyncMethod(CppFunction method)
    {
        // In minuteOS an async function takes AsyncFrame** as a direct parameter (a
        // pointer to a pointer to AsyncFrame), not wrapped inside a function pointer.
        return method.Parameters.Any(p =>
            p.Type is CppPointerType { ElementType: CppPointerType { ElementType: var inner } }
            && inner.GetDisplayName().Replace(" ", "").Contains("AsyncFrame"));
    }

    // An async_once function takes AsyncFrame& (the caller's frame - it has none of
    // its own). Its call/resume ABI differs from a full async, so the generated C#
    // carries an [AsyncOnce] marker the forward transpiler reads from metadata.
    private static bool IsAsyncOnceMethod(CppFunction method)
    {
        return method.Parameters.FirstOrDefault()?.Type is CppReferenceType r
            && r.ElementType.GetDisplayName().Replace(" ", "").Contains("AsyncFrame");
    }

    private static string MapVisibility(CppVisibility visibility) => visibility switch
    {
        CppVisibility.Public => "public",
        CppVisibility.Protected => "protected",
        CppVisibility.Private => "private",
        _ => "public",
    };

    private static string MapEnumUnderlyingType(CppEnum en)
    {
        if (en.IntegerType is CppPrimitiveType prim)
        {
            return prim.Kind switch
            {
                CppPrimitiveKind.UnsignedInt => "uint",
                CppPrimitiveKind.UnsignedShort => "ushort",
                CppPrimitiveKind.UnsignedChar => "byte",
                CppPrimitiveKind.Short => "short",
                CppPrimitiveKind.Char => "sbyte",
                CppPrimitiveKind.Long or CppPrimitiveKind.LongLong => "long",
                CppPrimitiveKind.UnsignedLong or CppPrimitiveKind.UnsignedLongLong => "ulong",
                _ => "int",
            };
        }
        return "int";
    }

    private static string TranslateEnumValue(CppExpression expr)
    {
        return expr switch
        {
            CppLiteralExpression lit => lit.Value,
            CppBinaryExpression bin => $"{TranslateEnumValue(bin.Arguments[0])} {bin.Operator} {TranslateEnumValue(bin.Arguments[1])}",
            CppUnaryExpression un => $"{un.Operator}{TranslateEnumValue(un.Arguments[0])}",
            CppParenExpression paren => $"({TranslateEnumValue(paren.Arguments[0])})",
            CppRawExpression raw => raw.Text,
            _ => expr.ToString() ?? "0",
        };
    }

    private static string TranslateExpression(CppExpression expr)
    {
        return expr switch
        {
            CppLiteralExpression lit => TranslateLiteral(lit.Value),
            CppRawExpression raw => TranslateLiteral(raw.Text),
            _ => "default",
        };
    }

    private static string TranslateLiteral(string value)
    {
        if (value == "NULL" || value == "nullptr") return "null";
        if (value == "true" || value == "false") return value;
        return value;
    }

    private static bool IsStandardTypedef(string name) => name switch
    {
        "uint8_t" or "int8_t" or "uint16_t" or "int16_t" or
        "uint32_t" or "int32_t" or "uint64_t" or "int64_t" or
        "size_t" or "intptr_t" or "uintptr_t" or "ptrdiff_t" => true,
        _ => false,
    };

    private void GenerateTemplateClassComment(StringBuilder sb, CppClass cls)
    {
        // Generate a generic-style class for known templates. A non-type template
        // parameter ("unsigned long long size") keeps only its identifier - C#
        // generics have no value parameters, and a bare type parameter is the closest
        // faithful reference shape.
        var name = cls.Name;
        var typeParams = string.Join(", ", cls.TemplateParameters.Select(tp => tp.GetDisplayName().Split(' ').Last()));

        WriteXmlDoc(sb, cls.Comment, 0);
        sb.AppendLine($"public class {name}<{typeParams}>");
        sb.AppendLine("{");

        foreach (var fn in cls.Functions)
        {
            if (fn.Name.StartsWith("operator") || fn.Name.StartsWith("~")) continue;
            if (fn.Visibility == CppVisibility.Private || fn.TemplateParameters.Count > 0) continue;

            var retType = MapTemplateType(fn.ReturnType, cls);
            var parmList = new List<string>();
            bool valid = IsUsable(retType);
            foreach (var p in fn.Parameters)
            {
                var pType = MapTemplateType(p.Type, cls);
                if (!IsUsable(pType) || pType == "void") { valid = false; break; }
                var pName = string.IsNullOrEmpty(p.Name) ? $"arg{fn.Parameters.IndexOf(p)}" : p.Name;
                parmList.Add($"{pType} {SanitizeName(pName)}");
            }
            if (!valid) continue;   // no C# representation - skip, never emit broken

            var mods = fn.StorageQualifier == CppStorageQualifier.Static ? "static " : "";
            sb.AppendLine($"    public {mods}{retType} {SanitizeName(fn.Name)}({string.Join(", ", parmList)}) => throw new NotImplementedException();");
        }

        sb.AppendLine("}");
        sb.AppendLine();
    }

    private string MapTemplateType(CppType type, CppClass ownerTemplate)
    {
        // Recursively check if the type is or references a template parameter
        var tpName = ExtractTemplateParam(type);
        if (tpName != null) return tpName;

        // Also check display name against template parameter names
        var display = type.GetDisplayName();
        foreach (var tp in ownerTemplate.TemplateParameters)
        {
            var paramName = tp.GetDisplayName();
            // Match patterns like "const T *", "T *", "const T &", "T"
            var stripped = display
                .Replace("const ", "")
                .Replace(" *", "")
                .Replace("*", "")
                .Replace(" &", "")
                .Replace("&", "")
                .Trim();
            if (stripped == paramName)
                return paramName;
        }

        return _typeMapper.MapType(type);
    }

    private static string? ExtractTemplateParam(CppType type)
    {
        return type switch
        {
            CppTemplateParameterType tp => tp.GetDisplayName(),
            CppPointerType ptr => ExtractTemplateParam(ptr.ElementType),
            CppReferenceType refT => ExtractTemplateParam(refT.ElementType),
            CppQualifiedType qual => ExtractTemplateParam(qual.ElementType),
            _ => null,
        };
    }

    /// <summary>
    /// Resolves C# name conflicts with System types (Task, Span, etc.)
    /// </summary>
    private static string ResolveNameConflict(string name)
    {
        // These C++ names conflict with System types - we don't rename them,
        // because they ARE the types the user will reference. Instead we
        // don't import the conflicting System namespace.
        return name;
    }

    private static bool ShouldSkip(ICppDeclaration decl)
    {
        // Skip anonymous/unnamed declarations
        if (decl is ICppMember member && string.IsNullOrEmpty(member.Name))
            return true;

        // Skip internal/compiler-generated names
        if (decl is ICppMember m && m.Name.StartsWith("__"))
            return true;

        // Skip declarations from system headers
        if (decl is CppDeclaration d && d.Span.Start.File != null)
        {
            var file = d.Span.Start.File;
            if (file.Contains("/usr/") || file.Contains("\\usr\\"))
                return true;
        }

        return false;
    }

    private static string SanitizeName(string name)
    {
        // Remove leading underscores (C++ internal convention)
        var sanitized = name.TrimStart('_');
        if (sanitized.Length == 0) sanitized = name;

        // C# reserved keywords
        return sanitized switch
        {
            "event" or "class" or "struct" or "enum" or "interface" or
            "delegate" or "object" or "string" or "base" or "this" or
            "ref" or "out" or "in" or "is" or "as" or "new" or
            "override" or "virtual" or "abstract" or "sealed" or
            "static" or "const" or "readonly" or "volatile" or
            "operator" or "params" or "checked" or "unchecked" or
            "lock" or "namespace" or "using" or "return" or "throw" =>
                $"@{sanitized}",
            _ => sanitized,
        };
    }

    private static void WriteXmlDoc(StringBuilder sb, CppComment? comment, int indentLevel)
    {
        if (comment == null) return;

        var indent = new string(' ', indentLevel * 4);
        var text = comment.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        sb.AppendLine($"{indent}/// <summary>");
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
                sb.AppendLine($"{indent}/// {System.Security.SecurityElement.Escape(trimmed)}");
        }
        sb.AppendLine($"{indent}/// </summary>");
    }
}
