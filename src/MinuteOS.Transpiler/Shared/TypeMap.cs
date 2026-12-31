using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace MinuteOS.Transpiler;

/// <summary>
/// Bidirectional type mapping between C# and minuteOS C++ types.
/// Loaded from YAML, used by both transpiler and reference generator.
/// </summary>
public class TypeMap
{
    /// <summary>Primitive type mappings (C# keyword -> C++ type)</summary>
    public Dictionary<string, string> Primitives { get; set; } = new();

    /// <summary>Generic type mappings (C# generic name -> C++ template name)</summary>
    public List<GenericTypeMapping> Generics { get; set; } = new();

    /// <summary>Named type mappings for non-generic types</summary>
    public List<NamedTypeMapping> Types { get; set; } = new();

    /// <summary>Include file mappings (C++ type -> header path)</summary>
    public Dictionary<string, string> Includes { get; set; } = new();

    /// <summary>
    /// Async suspend intrinsics: fully-qualified C# method (Type.Method) -> minuteOS
    /// AsyncResult kind. An <c>await</c> of one of these lowers to a direct scheduler
    /// suspend (return _ASYNC_RES(arg, AsyncResult::Kind)) instead of a child call.
    /// </summary>
    public Dictionary<string, string> SuspendIntrinsics { get; set; } = new();

    /// <summary>Plain function mappings: fully-qualified C# method -> C++ function
    /// (e.g. System.Math.Min -> std::min).</summary>
    public Dictionary<string, string> Functions { get; set; } = new();

    public static TypeMap LoadFromFile(string path)
    {
        var yaml = File.ReadAllText(path);
        return Deserializer.Deserialize<TypeMap>(yaml) ?? new TypeMap();
    }

    public static TypeMap CreateDefault()
    {
        return new TypeMap
        {
            Primitives = new()
            {
                ["bool"] = "bool",
                ["byte"] = "uint8_t",
                ["sbyte"] = "int8_t",
                ["short"] = "int16_t",
                ["ushort"] = "uint16_t",
                ["int"] = "int",
                ["uint"] = "unsigned",
                ["long"] = "int64_t",
                ["ulong"] = "uint64_t",
                ["float"] = "float",
                ["double"] = "double",
                ["char"] = "char",
                ["string"] = "ReadOnlySpan<char>",
                ["void"] = "void",
                ["object"] = "void*",
                ["nint"] = "intptr_t",
                ["nuint"] = "size_t",
            },
            Generics = new()
            {
                // System.Span/ReadOnlySpan resolve through their [CppName] stubs
                // (base/Span.cs) to the native templates; these entries map the array
                // (byte[] -> Span<T>) and Memory spellings onto the same C++ names.
                new() { CSharp = "Span<T>", Cpp = "Span<T>", Description = "Writable memory span" },
                new() { CSharp = "ReadOnlySpan<T>", Cpp = "ReadOnlySpan<T>", Description = "Read-only memory span" },
                new() { CSharp = "Memory<T>", Cpp = "Span<T>", Description = "Memory region" },
                new() { CSharp = "ReadOnlyMemory<T>", Cpp = "ReadOnlySpan<T>", Description = "Read-only memory region" },
                new() { CSharp = "List<T>", Cpp = "LinkedList<T>", Description = "Dynamic collection" },
                new() { CSharp = "Action<TArgs>", Cpp = "Delegate<void, TArgs>", Description = "Void delegate" },
                new() { CSharp = "Func<TArgs, TResult>", Cpp = "Delegate<TResult, TArgs>", Description = "Delegate with return value" },
                new() { CSharp = "Task<T>", Cpp = "/* async */ T", Description = "Async result" },
            },
            Types = new()
            {
                new() { CSharp = "Task", Cpp = "async_res_t", Description = "Async void" },
                new() { CSharp = "CancellationToken", Cpp = "/* CancellationToken */", Description = "Cancellation (not supported)" },
                new() { CSharp = "TimeSpan", Cpp = "mono_t", Description = "Time duration" },
                new() { CSharp = "DateTime", Cpp = "mono_t", Description = "Timestamp" },
                new() { CSharp = "Exception", Cpp = "/* Exception */", Description = "Exception type" },
                new() { CSharp = "Action", Cpp = "Delegate<void>", Description = "Parameterless void delegate" },
                // Reverse mappings (C++ -> C#) for reference assembly generation
                new() { CSharp = "byte[]", Cpp = "ReadOnlySpan", CppIsSource = true, Description = "Byte span" },
                new() { CSharp = "byte[]", Cpp = "Span", CppIsSource = true, Description = "Mutable byte span" },
                new() { CSharp = "long", Cpp = "mono_t", CppIsSource = true, Description = "Monotonic time" },
                new() { CSharp = "int", Cpp = "async_res_t", CppIsSource = true, Description = "Async result" },
            },
            Includes = new()
            {
                // System.Span/ReadOnlySpan are [CppName] stubs over the native floor
                // (components/base/native/base/Span.h); arrays and string map onto the
                // same C++ types and include it from there.
                ["Span"] = "base/Span.h",
                ["ReadOnlySpan"] = "base/Span.h",
                ["Delegate"] = "base/Delegate.h",
                ["LinkedList"] = "collections/LinkedList.h",
                ["async_res_t"] = "kernel/async.h",
                ["mono_t"] = "kernel/async.h",
                // for a map of the user's that names these
                ["std::min"] = "algorithm",
                ["std::max"] = "algorithm",
                ["std::clamp"] = "algorithm",
                ["std::abs"] = "cstdlib",
                ["sqrtf"] = "math.h",
                ["sinf"] = "math.h",
                ["cosf"] = "math.h",
                ["tanf"] = "math.h",
                ["fabsf"] = "math.h",
                ["atan2f"] = "math.h",
                ["::_min"] = "base/Math.h",
                ["::_max"] = "base/Math.h",
                ["::_clamp"] = "base/Math.h",
                ["::_abs"] = "base/Math.h",
                ["::_clz"] = "base/Math.h",
                ["::_ctz"] = "base/Math.h",
                ["::_popcount"] = "base/Math.h",
                ["::_bits"] = "base/Math.h",
                ["::_has"] = "base/Math.h",
            },
            // The kernel.Async surface mirrors the async_delay_*/async_sleep_* macros;
            // the awaited argument becomes the AsyncResult value. Yield is a zero-tick sleep.
            SuspendIntrinsics = new()
            {
                ["MinuteOS.Async.DelayMs"] = "DelayMilliseconds",
                ["MinuteOS.Async.DelaySec"] = "DelaySeconds",
                ["MinuteOS.Async.DelayTicks"] = "DelayTicks",
                ["MinuteOS.Async.DelayUntil"] = "DelayUntil",
                ["MinuteOS.Async.SleepMs"] = "SleepMilliseconds",
                ["MinuteOS.Async.SleepSec"] = "SleepSeconds",
                ["MinuteOS.Async.SleepTicks"] = "SleepTicks",
                ["MinuteOS.Async.SleepUntil"] = "SleepUntil",
                ["MinuteOS.Async.Yield"] = "SleepTicks",
                ["MinuteOS.Async.DelayTimeout"] = "DelayTimeout",
                ["MinuteOS.Async.SleepTimeout"] = "SleepTimeout",
                // the BCL spellings map to the same suspends
                ["System.Threading.Tasks.Task.Delay"] = "DelayMilliseconds",
                ["System.Threading.Tasks.Task.Yield"] = "SleepTicks",
            },
            // Plain function mappings (C# fully-qualified method -> C++ name)
            // `<>` is filled with the type of the first parameter of the overload C# chose (CppCodeGenerator.MappedFunction);
            // a method of a library's instance is given it as the first argument
            Functions = new()
            {
                ["System.Math.Min"] = "::_min<>",
                ["System.Math.Max"] = "::_max<>",
                ["System.Math.Abs"] = "::_abs<>",
                ["System.Math.Clamp"] = "::_clamp<>",
                // the compiler's own: an instruction where the core has one, else the C function of that name, which the image must then bring
                ["System.Math.Sqrt"] = "__builtin_sqrt",
                ["System.MathF.Sqrt"] = "__builtin_sqrtf",
                ["System.MathF.Sin"] = "__builtin_sinf",
                ["System.MathF.Cos"] = "__builtin_cosf",
                ["System.MathF.Tan"] = "__builtin_tanf",
                ["System.MathF.Abs"] = "__builtin_fabsf",
                ["System.MathF.Atan2"] = "__builtin_atan2f",
                ["System.BitConverter.SingleToUInt32Bits"] = "::_bits<uint32_t, float>",
                ["System.BitConverter.UInt32BitsToSingle"] = "::_bits<float, uint32_t>",
                ["System.Numerics.BitOperations.LeadingZeroCount"] = "::_clz<>",
                ["System.Numerics.BitOperations.TrailingZeroCount"] = "::_ctz<>",
                ["System.Numerics.BitOperations.PopCount"] = "::_popcount<>",
                ["System.Enum.HasFlag"] = "::_has",
            },
        };
    }

    public void SaveToFile(string path)
    {
        var yaml = Serializer.Serialize(this);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, yaml);
    }

    /// <summary>Deep copy - for callers that need a private, mutable view. The
    /// dictionaries and the mutable list elements are all copied, so mutating the
    /// clone (or its entries) never reaches the original.</summary>
    public TypeMap Clone() => new()
    {
        Primitives = new(Primitives),
        Includes = new(Includes),
        SuspendIntrinsics = new(SuspendIntrinsics),
        Functions = new(Functions),
        Generics = Generics.Select(g => new GenericTypeMapping { CSharp = g.CSharp, Cpp = g.Cpp, Description = g.Description }).ToList(),
        Types = Types.Select(t => new NamedTypeMapping { CSharp = t.CSharp, Cpp = t.Cpp, CppIsSource = t.CppIsSource, Description = t.Description }).ToList(),
    };

    /// <summary>Merge another type map on top of this one (override/extend)</summary>
    public void MergeFrom(TypeMap other)
    {
        foreach (var (k, v) in other.Primitives)
            Primitives[k] = v;

        foreach (var g in other.Generics)
        {
            var existing = Generics.FindIndex(x => x.CSharp == g.CSharp);
            if (existing >= 0)
                Generics[existing] = g;
            else
                Generics.Add(g);
        }

        foreach (var t in other.Types)
        {
            var existing = Types.FindIndex(x => x.CSharp == t.CSharp && x.CppIsSource == t.CppIsSource);
            if (existing >= 0)
                Types[existing] = t;
            else
                Types.Add(t);
        }

        foreach (var (k, v) in other.Includes)
            Includes[k] = v;

        foreach (var (k, v) in other.SuspendIntrinsics)
            SuspendIntrinsics[k] = v;

        foreach (var (k, v) in other.Functions)
            Functions[k] = v;
    }

    // --- Lookup helpers ---

    /// <summary>Maps a C# primitive keyword to its C++ equivalent</summary>
    public string? MapPrimitiveToCpp(string csKeyword)
        => Primitives.GetValueOrDefault(csKeyword);

    /// <summary>Maps a C# generic type name (e.g. "Span") to its C++ template pattern</summary>
    public GenericTypeMapping? FindGenericCsToCpp(string csGenericName)
        => Generics.FirstOrDefault(g => ExtractName(g.CSharp) == csGenericName);

    /// <summary>Maps a C# named type to C++ (non-generic, non-primitive)</summary>
    public NamedTypeMapping? FindNamedCsToCpp(string csTypeName)
        => Types.FirstOrDefault(t => t.CSharp == csTypeName && !t.CppIsSource);

    /// <summary>Maps a C++ type name to its C# equivalent (for reference generation)</summary>
    public NamedTypeMapping? FindNamedCppToCs(string cppTypeName)
        => Types.FirstOrDefault(t => t.Cpp == cppTypeName && t.CppIsSource);

    /// <summary>Maps a C++ generic/template name to its C# equivalent</summary>
    public GenericTypeMapping? FindGenericCppToCs(string cppTemplateName)
        => Generics.FirstOrDefault(g => ExtractName(g.Cpp) == cppTemplateName);

    /// <summary>Gets the include path for a C++ type</summary>
    public string? GetInclude(string cppTypeName)
        => Includes.GetValueOrDefault(cppTypeName);

    private static string ExtractName(string pattern)
        => pattern.Split('<')[0].Trim();

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitDefaults)
        .Build();
}

public class GenericTypeMapping
{
    public string CSharp { get; set; } = "";
    public string Cpp { get; set; } = "";
    public string? Description { get; set; }
}

public class NamedTypeMapping
{
    public string CSharp { get; set; } = "";
    public string Cpp { get; set; } = "";
    /// <summary>When true, Cpp is the source and CSharp is the target (for reverse mapping)</summary>
    public bool CppIsSource { get; set; }
    public string? Description { get; set; }
}
