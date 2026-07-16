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
    /// Packages providing lib roots, declared by NAME only (versions later).
    /// Where a name comes from is the <see cref="Sources"/> map's concern.
    /// Restored by <c>mn restore</c>; a lib dir already present on disk is
    /// used whether or not it is declared here. The <c>core</c> package is
    /// implicit in every project (see <see cref="EffectivePackages"/>).
    /// </summary>
    public List<string>? Packages { get; set; }

    /// <summary>
    /// Locates packages: name -> locator (<c>github:owner/repo[@ref]</c>,
    /// <c>git:url[@ref]</c>, a directory, or <c>none</c> to drop an implicit
    /// package). Unmapped names fall back to built-in defaults
    /// (<c>core</c> -> github:minuteos/core), then to an implicit ./&lt;name&gt;
    /// directory (the submodule convention). A future user-level sources file
    /// / registry layers between the project map and the built-ins.
    /// </summary>
    public Dictionary<string, string>? Sources { get; set; }

    /// <summary>Packages every project gets without declaring them.</summary>
    public static readonly string[] ImplicitPackages = ["core"];

    /// <summary>
    /// The effective package list: implicit packages first (core - the OS),
    /// then declared ones. An implicit package is skipped when mapped to
    /// <c>none</c> in <see cref="Sources"/>, or when the project itself IS that
    /// package (its package.yaml claims the name - e.g. core building its own
    /// samples).
    /// </summary>
    public IReadOnlyList<string> EffectivePackages(string projectRoot)
    {
        var declared = Packages ?? [];
        var self = PackageManifest.TryLoad(projectRoot)?.Name;
        var result = new List<string>();
        foreach (var name in ImplicitPackages)
        {
            if (declared.Contains(name) || name == self)
                continue;
            if (Sources?.GetValueOrDefault(name) == "none")
                continue;
            result.Add(name);
        }
        result.AddRange(declared.Where(d => !result.Contains(d)));
        return result;
    }

    /// <summary>
    /// Components that are always part of the build, in every configuration.
    /// Targets and configurations only ever ADD components; this root set is
    /// never overridden. (Per-configuration variation belongs in
    /// <see cref="Defaults"/>/the configuration profiles, which use plain
    /// override semantics.)
    /// </summary>
    public List<string>? Components { get; set; }

    /// <summary>
    /// Defaults for any profile property; a configuration that sets a property
    /// overrides the default (plain replace - no merge magic).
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
    /// Returns a new profile with values from 'other' (a configuration) taking
    /// precedence over this one (the defaults). Plain override semantics: a set
    /// property replaces the default wholesale. The always-present component set
    /// lives at the project root (<see cref="ProjectConfig.Components"/>), not here.
    /// </summary>
    public ConfigurationProfile MergeWith(ConfigurationProfile other) => new()
    {
        Targets = other.EffectiveTargets != null ? other.Targets : Targets,
        Target = other.EffectiveTargets != null ? other.Target : Target,
        Config = other.Config ?? Config,
        Components = other.Components ?? Components,
        Defines = other.Defines ?? Defines,
        IncludeDirs = other.IncludeDirs ?? IncludeDirs,
        SourceDir = other.SourceDir ?? SourceDir,
        Steps = other.Steps ?? Steps,
        Settings = other.Settings ?? Settings,
    };
}
