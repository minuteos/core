using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace MinuteOS.Transpiler;

/// <summary>
/// Project-level configuration loaded from minute-cs.yaml.
/// Combines type mappings, transpiler settings, and reference gen settings.
/// </summary>
public class ProjectConfig
{
    /// <summary>Type mappings (merged on top of defaults)</summary>
    public TypeMap? TypeMap { get; set; }

    /// <summary>Default transpile command settings</summary>
    public TranspileConfig? Transpile { get; set; }

    /// <summary>Default generate-refs command settings</summary>
    public GenerateRefsConfig? GenerateRefs { get; set; }

    public static ProjectConfig LoadFromFile(string path)
    {
        var yaml = File.ReadAllText(path);
        return Deserializer.Deserialize<ProjectConfig>(yaml) ?? new ProjectConfig();
    }

    public void SaveToFile(string path)
    {
        var yaml = Serializer.Serialize(this);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, yaml);
    }

    /// <summary>
    /// Searches for minute-cs.yaml in the given directory and parent directories.
    /// Returns null if not found.
    /// </summary>
    public static ProjectConfig? FindAndLoad(string startDir)
    {
        var dir = Path.GetFullPath(startDir);
        while (dir != null)
        {
            var configPath = Path.Combine(dir, "minute-cs.yaml");
            if (File.Exists(configPath))
                return LoadFromFile(configPath);
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    public static ProjectConfig CreateDefault()
    {
        return new ProjectConfig
        {
            TypeMap = TypeMap.CreateDefault(),
            Transpile = new TranspileConfig(),
            GenerateRefs = new GenerateRefsConfig(),
        };
    }

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitDefaults)
        .Build();
}

public class TranspileConfig
{
    /// <summary>Default output directory</summary>
    public string OutputDir { get; set; } = "out";

    /// <summary>Generate header-only output</summary>
    public bool HeaderOnly { get; set; }

    /// <summary>Root namespace for C++ includes</summary>
    public string? Namespace { get; set; }

    /// <summary>Reference assemblies (.dll) to resolve against, e.g. the generated minuteOS reference</summary>
    public List<string>? References { get; set; }
}

public class GenerateRefsConfig
{
    /// <summary>Default output directory</summary>
    public string OutputDir { get; set; } = "refs";

    /// <summary>Assembly name for generated reference</summary>
    public string AssemblyName { get; set; } = "MinuteOS.Reference";

    /// <summary>C# namespace for generated types</summary>
    public string? Namespace { get; set; }

    /// <summary>Additional C++ include directories</summary>
    public List<string>? IncludeDirs { get; set; }

    /// <summary>Preprocessor defines</summary>
    public List<string>? Defines { get; set; }

    /// <summary>Also emit C# source files</summary>
    public bool EmitSource { get; set; }
}
