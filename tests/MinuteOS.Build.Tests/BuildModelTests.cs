using Microsoft.Extensions.Logging.Abstractions;
using MinuteOS.Build;
using MinuteOS.Build.Graph;
using MinuteOS.Build.Graph.Steps;

namespace MinuteOS.Build.Tests;

/// <summary>End-to-end resolution tests of the v2 component/target model
/// (docs/components.md): codeless targets activating components, marker
/// derivation, native include dirs, and target-subtree source filtering.</summary>
public class BuildModelTests : IDisposable
{
    private readonly string _root;

    public BuildModelTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"minuteos-model-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private void Write(string rel, string content)
    {
        var path = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private BuildConfiguration Create(string config = "board")
        => BuildConfiguration.Create(ProjectConfig.Load(_root), config, _root);

    private void ScaffoldModel()
    {
        Write("minuteos.yaml",
            "name: demo\nconfigurations:\n  board:\n    target: board\n    components: [kernel]\n");
        Write("components/kernel/component.yaml", "requires: [base]\nnative: [native]\n");
        Write("components/kernel/native/floor.h", "#pragma once\n");
        Write("components/kernel/Kernel.cs", "public static class K { }\n");
        Write("components/base/Base.cs", "public static class B { }\n");
        Write("components/hal/component.yaml", "");
        Write("components/hal/Hal.cs", "public static class H { }\n");
        // target-specific code inside a component: included only when active
        Write("components/hal/targets/board/BoardHal.cs", "public static class BH { }\n");
        Write("components/hal/targets/other/OtherHal.cs", "public static class OH { }\n");
        Write("targets/arch/target.yaml", "settings:\n  gcc.arch-flags: [-mfake]\n");
        Write("targets/board/target.yaml", "requires: [arch]\ncomponents: [hal]\n");
        Write("src/App.cs", "public static class App { }\n");
    }

    [Fact]
    public void Create_TargetActivatesComponents_AndDerivesMarkers()
    {
        ScaffoldModel();
        var config = Create();

        Assert.Equal(["arch", "board"], config.Targets);
        Assert.Equal(["hal", "base", "kernel"], config.Components);

        var defines = config.Settings.List("defines");
        Assert.Contains("Ckernel", defines);
        Assert.Contains("Cbase", defines);
        Assert.Contains("Chal", defines);
        Assert.Contains("Tarch", defines);
        Assert.Contains("Tboard", defines);

        // the target chain's settings flowed into the bag
        Assert.Contains("-mfake", config.Settings.List("gcc.arch-flags"));
    }

    [Fact]
    public void Create_ComponentNativeDirs_OnIncludePath()
    {
        ScaffoldModel();
        var config = Create();

        Assert.Contains(Path.Combine(_root, "components", "kernel", "native"),
            config.Settings.List("include-dirs"));
    }

    [Fact]
    public void CsScan_ComponentPrefixes_AndTargetSubtreeFiltering()
    {
        ScaffoldModel();
        var config = Create();

        var ctx = new PlanContext
        {
            Config = config,
            Settings = config.Settings,
            Toolchain = new Toolchain("", NullLogger.Instance),
            Logger = NullLogger.Instance,
            Inputs = [],
        };
        var action = Assert.Single(new CsScanStep().Plan(ctx));
        var emits = action.Outputs.Select(a => a.Properties["emit"]).ToList();

        Assert.Contains("App.cs", emits);                          // project src, flat
        Assert.Contains("kernel/Kernel.cs", emits);                // component prefix
        Assert.Contains("base/Base.cs", emits);
        Assert.Contains("hal/Hal.cs", emits);
        Assert.Contains("hal/targets/board/BoardHal.cs", emits);   // active target subtree
        Assert.DoesNotContain(emits, e => e.Contains("OtherHal")); // inactive subtree excluded
    }

    [Fact]
    public void Create_RootComponents_AlwaysPresent_ConfigOnlyAdds()
    {
        Write("minuteos.yaml", """
            name: demo
            components: [base]
            configurations:
              board:
                targets: [board]
                components: [extra]
            """);
        Write("components/base/Base.cs", "public static class B { }\n");
        Write("components/extra/Extra.cs", "public static class E { }\n");
        Write("targets/board/target.yaml", "");

        var config = Create();

        // the root set survives; the configuration's list only added to it
        Assert.Equal(["base", "extra"], config.Components);
    }

    [Fact]
    public void Create_DefaultsProperties_PlainOverrideByConfiguration()
    {
        Write("minuteos.yaml", """
            name: demo
            components: [base]
            defaults:
              targets: [board]
              components: [dev-extras]
              settings:
                app.key: default
            configurations:
              plain: {}
              hw:
                components: [hw-extras]
                settings:
                  app.other: set
            """);
        foreach (var c in new[] { "base", "dev-extras", "hw-extras" })
            Write($"components/{c}/{char.ToUpper(c[0])}.cs", "public static class X" + c.GetHashCode().ToString("X") + " { }\n");
        Write("targets/board/target.yaml", "");

        // untouched configuration inherits the defaults wholesale
        var plain = Create("plain");
        Assert.Equal(["base", "dev-extras"], plain.Components);
        Assert.Equal("default", plain.Settings.Scalar("app.key"));

        // a set property replaces the default wholesale - dev-extras is gone,
        // app.key is gone; only the root set is invariant
        var hw = Create("hw");
        Assert.Equal(["base", "hw-extras"], hw.Components);
        Assert.Null(hw.Settings.Scalar("app.key"));
        Assert.Equal("set", hw.Settings.Scalar("app.other"));
    }

    [Fact]
    public void Create_MultipleTargets_ComposeChains()
    {
        Write("minuteos.yaml", """
            name: demo
            configurations:
              board:
                targets: [board, tooling]
                components: []
            """);
        Write("targets/arch/target.yaml", "");
        Write("targets/board/target.yaml", "requires: [arch]\n");
        Write("targets/tooling/target.yaml", "");

        var config = Create();

        Assert.Equal(["arch", "board", "tooling"], config.Targets);
        Assert.Contains("Ttooling", config.Settings.List("defines"));
    }

    [Fact]
    public void Create_TargetAndTargets_BothSet_Throws()
    {
        Write("minuteos.yaml", """
            name: demo
            configurations:
              c:
                target: host
                targets: [host]
            """);

        var ex = Assert.Throws<InvalidOperationException>(() => Create("c"));
        Assert.Contains("sugar", ex.Message);
    }

    [Fact]
    public void Create_MissingComponent_FailsLoudly()
    {
        Write("minuteos.yaml",
            "name: demo\nconfigurations:\n  c:\n    target: host\n    components: [ghost]\n");

        var ex = Assert.Throws<InvalidOperationException>(() => Create("c"));
        Assert.Contains("ghost", ex.Message);
    }

    [Fact]
    public void Create_LdScript_ResolvesAgainstTargetDir()
    {
        Write("minuteos.yaml",
            "name: demo\nconfigurations:\n  board:\n    target: board\n    components: []\n");
        Write("targets/board/target.yaml", "settings:\n  gcc.ld-script: link.ld\n");
        Write("targets/board/link.ld", "/* */\n");

        var config = Create();

        Assert.Equal(Path.Combine(_root, "targets", "board", "link.ld"),
            config.Settings.Scalar("gcc.ld-script"));
    }
}
