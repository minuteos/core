using MinuteOS.Build;

namespace MinuteOS.Build.Tests;

public class ProjectConfigTests : IDisposable
{
    private readonly string _tempDir;

    public ProjectConfigTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"minuteos-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    private void WriteConfig(string yaml)
    {
        File.WriteAllText(Path.Combine(_tempDir, ProjectConfig.FileName), yaml);
    }

    [Fact]
    public void Load_ParsesBasicConfig()
    {
        WriteConfig("""
            name: test-project
            defaults:
              target: host
              config: Release
              components:
                - kernel
            configurations:
              release: {}
            """);

        var config = ProjectConfig.Load(_tempDir);

        Assert.Equal("test-project", config.Name);
        Assert.Single(config.ConfigurationNames);
        Assert.Contains("release", config.ConfigurationNames);
    }

    [Fact]
    public void Resolve_InheritsDefaults()
    {
        WriteConfig("""
            name: test
            defaults:
              target: host
              config: Release
              components:
                - kernel
            configurations:
              release: {}
            """);

        var config = ProjectConfig.Load(_tempDir);
        var profile = config.Resolve("release");

        Assert.Equal("host", profile.Target);
        Assert.Equal("Release", profile.Config);
        Assert.NotNull(profile.Components);
        Assert.Contains("kernel", profile.Components);
    }

    [Fact]
    public void Resolve_OverridesDefaults()
    {
        WriteConfig("""
            name: test
            defaults:
              target: host
              config: Release
              components:
                - kernel
            configurations:
              debug:
                config: Debug
            """);

        var config = ProjectConfig.Load(_tempDir);
        var profile = config.Resolve("debug");

        Assert.Equal("host", profile.Target); // inherited
        Assert.Equal("Debug", profile.Config); // overridden
    }

    [Fact]
    public void Resolve_ProfileComponents_PlainOverride_RootComponentsSeparate()
    {
        WriteConfig("""
            name: test
            components: [kernel]
            defaults:
              components:
                - dev-tools
            configurations:
              test:
                components:
                  - testrunner
            """);

        var config = ProjectConfig.Load(_tempDir);
        var profile = config.Resolve("test");

        // profile components use plain override (config replaces defaults);
        // the always-present set lives at the root and is untouched by merging
        Assert.Equal(["testrunner"], profile.Components);
        Assert.Equal(["kernel"], config.Components);
    }

    [Fact]
    public void Resolve_TargetsListReplacesDefaults()
    {
        WriteConfig("""
            name: test
            defaults:
              target: host
            configurations:
              board:
                targets: [cortex-m3, tooling]
            """);

        var config = ProjectConfig.Load(_tempDir);
        var profile = config.Resolve("board");

        // machine selection is exclusive: the configuration's targets win wholesale
        Assert.Equal(["cortex-m3", "tooling"], profile.EffectiveTargets);
    }

    [Fact]
    public void Resolve_SourceDirAndSubBuildStep()
    {
        WriteConfig("""
            name: t
            configurations:
              loader:
                source-dir: lib/targets/all/loader
              app:
                steps:
                  - name: sub-build
                    phase: PreLink
                    config:
                      configuration: loader
                      blob-section: .binboot
            """);

        var config = ProjectConfig.Load(_tempDir);

        var loader = config.Resolve("loader");
        Assert.Equal("lib/targets/all/loader", loader.SourceDir);

        var app = config.Resolve("app");
        Assert.NotNull(app.Steps);
        var step = Assert.Single(app.Steps);
        Assert.Equal("sub-build", step.Name);
        Assert.Equal(MinuteOS.Build.Steps.BuildPhase.PreLink, step.Phase);
        Assert.NotNull(step.Config);
        Assert.Equal("loader", step.Config["configuration"]);
        Assert.Equal(".binboot", step.Config["blob-section"]);
    }

    [Fact]
    public void Resolve_UnknownConfig_Throws()
    {
        WriteConfig("""
            name: test
            configurations:
              release: {}
            """);

        var config = ProjectConfig.Load(_tempDir);

        Assert.Throws<InvalidOperationException>(() => config.Resolve("nonexistent"));
    }

    [Fact]
    public void Load_MissingFile_Throws()
    {
        Assert.Throws<FileNotFoundException>(() => ProjectConfig.Load(_tempDir));
    }

    [Fact]
    public void GetProjectRoot_WalksUpToFindConfig()
    {
        WriteConfig("name: test\nconfigurations:\n  r: {}\n");
        var subDir = Path.Combine(_tempDir, "sub", "deep");
        Directory.CreateDirectory(subDir);

        // Change to subdir context
        var originalDir = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(subDir);
            var root = ProjectConfig.GetProjectRoot(null);
            Assert.Equal(Path.GetFullPath(_tempDir), root);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDir);
        }
    }

    [Fact]
    public void Resolve_ArmProfile_AllFieldsMerged()
    {
        WriteConfig("""
            name: firmware
            defaults:
              target: host
              config: Release
              components:
                - kernel
            configurations:
              arm:
                target: cortex-m4
                defines:
                  - NDEBUG
                settings:
                  gcc.toolchain-prefix: arm-none-eabi-
                  gcc.arch-flags: [-mcpu=cortex-m4, -mthumb]
                  gcc.primary-ext: .axf
                  gcc.ld-script: default.ld
                  gcc.link-flags: [-nostartfiles]
            """);

        var config = ProjectConfig.Load(_tempDir);
        var profile = config.Resolve("arm");

        Assert.Equal("cortex-m4", profile.Target);
        Assert.Equal(["kernel"], profile.Components);   // inherited from defaults
        Assert.NotNull(profile.Defines);
        Assert.Contains("NDEBUG", profile.Defines);
        Assert.NotNull(profile.Settings);
        Assert.Equal("arm-none-eabi-", profile.Settings["gcc.toolchain-prefix"]);
        Assert.Equal(".axf", profile.Settings["gcc.primary-ext"]);
        Assert.True(profile.Settings.ContainsKey("gcc.link-flags"));
    }
}
