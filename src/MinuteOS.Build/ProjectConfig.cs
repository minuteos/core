using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace MinuteOS.Build;

/// <summary>
/// YAML project configuration model.
/// Loaded from minuteos.yaml in the project root.
/// </summary>
[YamlSerializable]
public class ProjectConfig
{
    public const string FileName = "minuteos.yaml";

    public string? Name { get; set; }

    /// <summary>
    /// External dependencies (typically git submodules) providing lib roots such
    /// as <c>lib</c> / <c>lib-arm</c>. Restored by <c>minuteos restore</c>; a lib
    /// dir already present on disk is used whether or not it is declared here.
    /// </summary>
    public List<Dependency>? Dependencies { get; set; }

    /// <summary>
    /// Default settings inherited by all configurations.
    /// </summary>
    public ConfigurationProfile Defaults { get; set; } = new();

    /// <summary>
    /// Named build configurations. Each inherits from Defaults
    /// and can override any setting.
    /// </summary>
    public Dictionary<string, ConfigurationProfile> Configurations { get; set; } = new();

    /// <summary>
    /// Resolves a named configuration by merging it with defaults.
    /// </summary>
    public ConfigurationProfile Resolve(string configName)
    {
        if (!Configurations.TryGetValue(configName, out var profile))
            throw new InvalidOperationException(
                $"Unknown configuration '{configName}'. Available: {string.Join(", ", Configurations.Keys)}");

        ValidateTargets(Defaults, "defaults");
        ValidateTargets(profile, $"configuration '{configName}'");
        return Defaults.MergeWith(profile);
    }

    private static void ValidateTargets(ConfigurationProfile p, string where)
    {
        if (p.Target != null && p.Targets != null)
            throw new InvalidOperationException(
                $"Both 'target' and 'targets' set in {where}; 'target' is sugar for a single-entry 'targets' - use one.");
    }

    /// <summary>
    /// Lists all available configuration names.
    /// </summary>
    public IEnumerable<string> ConfigurationNames => Configurations.Keys;

    public static ProjectConfig Load(string projectRoot)
    {
        var path = Path.Combine(projectRoot, FileName);
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"No {FileName} found in {projectRoot}. Run 'minuteos init' to create one.");

        var yaml = File.ReadAllText(path);
        var deserializer = new StaticDeserializerBuilder(new YamlContext())
            .WithNamingConvention(HyphenatedNamingConvention.Instance)
            .WithTypeConverter(SettingsMapConverter.Instance)
            .Build();

        var config = deserializer.Deserialize<ProjectConfig>(yaml)
            ?? throw new InvalidOperationException($"Failed to parse {FileName}");

        config.Name ??= Path.GetFileName(Path.GetFullPath(projectRoot));
        return config;
    }

    public static string GetProjectRoot(string? explicitPath)
    {
        if (explicitPath != null)
            return Path.GetFullPath(explicitPath);

        // Walk up looking for minuteos.yaml
        var dir = Directory.GetCurrentDirectory();
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, FileName)))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }

        return Directory.GetCurrentDirectory();
    }
}

/// <summary>
/// One configuration in <c>minuteos.yaml</c>: structural selections (target,
/// components, dirs, steps) plus a generic <see cref="Settings"/> map for all
/// toolchain configuration (flat <c>defines</c>/<c>include-dirs</c>, namespaced
/// <c>gcc.*</c>).
/// </summary>
[YamlSerializable]
public class ConfigurationProfile
{
    /// <summary>The configuration's primary targets. Multiple targets compose
    /// (e.g. a board plus a tooling pseudo-target); each contributes its chain.</summary>
    public List<string>? Targets { get; set; }

    /// <summary>Sugar for a single-entry <see cref="Targets"/>. Setting both is an error.</summary>
    public string? Target { get; set; }

    /// <summary>The effective target list (from <c>targets</c> or the <c>target</c> sugar).</summary>
    [YamlIgnore]
    public List<string>? EffectiveTargets => Targets ?? (Target != null ? [Target] : null);

    public string? Config { get; set; }
    public List<string>? Components { get; set; }

    public List<string>? Defines { get; set; }

    [YamlMember(Alias = "include-dirs")]
    public List<string>? IncludeDirs { get; set; }

    /// <summary>
    /// Overrides the project source directory (default: src/). Used by sub-build
    /// configurations like a bootloader that build from their own sources.
    /// </summary>
    [YamlMember(Alias = "source-dir")]
    public string? SourceDir { get; set; }

    /// <summary>
    /// Build steps to run. Components and targets also contribute steps.
    /// </summary>
    public List<StepReference>? Steps { get; set; }

    /// <summary>
    /// Generic, toolchain-agnostic settings merged into the build's Settings bag
    /// (each value a scalar or list).
    /// </summary>
    public Dictionary<string, object>? Settings { get; set; }

    /// <summary>
    /// Returns a new profile merging 'other' (a configuration) over this one (the
    /// defaults). Machine selection is exclusive: targets replace wholesale when the
    /// configuration sets any. Code and its knobs are cumulative: components,
    /// defines, include-dirs and steps concatenate (defaults first), and settings
    /// merge key-wise with the configuration winning per key.
    /// </summary>
    public ConfigurationProfile MergeWith(ConfigurationProfile other) => new()
    {
        Targets = other.EffectiveTargets != null ? other.Targets : Targets,
        Target = other.EffectiveTargets != null ? other.Target : Target,
        Config = other.Config ?? Config,
        Components = MergeLists(Components, other.Components, distinct: true),
        Defines = MergeLists(Defines, other.Defines),
        IncludeDirs = MergeLists(IncludeDirs, other.IncludeDirs),
        SourceDir = other.SourceDir ?? SourceDir,
        Steps = MergeLists(Steps, other.Steps),
        Settings = MergeSettings(Settings, other.Settings),
    };

    private static List<T>? MergeLists<T>(List<T>? baseList, List<T>? overrideList, bool distinct = false)
    {
        if (baseList == null) return overrideList;
        if (overrideList == null) return baseList;
        var merged = baseList.Concat(overrideList);
        return (distinct ? merged.Distinct() : merged).ToList();
    }

    private static Dictionary<string, object>? MergeSettings(
        Dictionary<string, object>? baseMap, Dictionary<string, object>? overrideMap)
    {
        if (baseMap == null) return overrideMap;
        if (overrideMap == null) return baseMap;
        var merged = new Dictionary<string, object>(baseMap);
        foreach (var (key, value) in overrideMap)
            merged[key] = value;
        return merged;
    }
}
