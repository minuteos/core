using MinuteOS.Build.Steps;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace MinuteOS.Build;

/// <summary>
/// Metadata loaded from a component's component.yaml (v2 model - see
/// docs/components.md). A component is one code tree; per-TU C++ notions
/// (include-dirs/source-dirs/pch) and per-component steps are gone - the
/// whole-program transpile doesn't need them. <see cref="Native"/> names the
/// dirs a component contributes to the native include path (its floor).
/// </summary>
[YamlSerializable]
public class ComponentMeta
{
    public const string FileName = "component.yaml";

    /// <summary>Other components this component depends on (transitive).</summary>
    public List<string>? Requires { get; set; }

    /// <summary>Dirs (relative to the component) added to the C++ include path -
    /// the component's native floor headers.</summary>
    public List<string>? Native { get; set; }

    /// <summary>
    /// Generic, toolchain-agnostic settings merged into the build's Settings bag
    /// (e.g. <c>gcc.cxx-flags</c>, <c>transpile.async-include</c>); each value a
    /// scalar or list.
    /// </summary>
    public Dictionary<string, object>? Settings { get; set; }

    /// <summary>The directory this metadata was loaded from.</summary>
    [YamlIgnore]
    public string ComponentDir { get; set; } = "";

    /// <summary>The component name (the directory name).</summary>
    [YamlIgnore]
    public string Name { get; set; } = "";

    private static readonly IDeserializer Deserializer = new StaticDeserializerBuilder(new YamlContext())
        .WithNamingConvention(HyphenatedNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .WithTypeConverter(SettingsMapConverter.Instance)
        .Build();

    public static ComponentMeta? TryLoad(string componentDir, string componentName)
    {
        var path = Path.Combine(componentDir, FileName);
        if (!File.Exists(path))
            return null;

        var yaml = File.ReadAllText(path);
        var meta = Deserializer.Deserialize<ComponentMeta>(yaml) ?? new ComponentMeta();
        meta.ComponentDir = componentDir;
        meta.Name = componentName;
        return meta;
    }

    /// <summary>Serializes this metadata to YAML (component.yaml form).</summary>
    public string ToYaml() => MetaYaml.Serializer.Serialize(this);
}

/// <summary>
/// Reference to a build step from minuteos.yaml (profile-level).
/// Can be a simple name or include configuration.
/// </summary>
[YamlSerializable]
public class StepReference
{
    /// <summary>
    /// Step name (matches a registered IBuildStep).
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// When this step runs relative to the build phases.
    /// </summary>
    public BuildPhase? Phase { get; set; }

    /// <summary>
    /// Arbitrary key-value configuration passed to the step.
    /// </summary>
    public Dictionary<string, string>? Config { get; set; }
}
