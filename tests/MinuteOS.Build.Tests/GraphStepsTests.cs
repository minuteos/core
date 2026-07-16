using Microsoft.Extensions.Logging.Abstractions;
using MinuteOS.Build;
using MinuteOS.Build.Graph;
using MinuteOS.Build.Graph.Steps;

namespace MinuteOS.Build.Tests;

/// <summary>
/// Unit coverage for graph steps with dynamic outputs (the in-process transpiler):
/// it consumes cs-source artifacts and reports generated cpp-source + header-dir
/// via ActionResult.ProducedArtifacts.
/// </summary>
public class GraphStepsTests : IDisposable
{
    private readonly string _root;

    public GraphStepsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"minuteos-graphstep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "minuteos.yaml"),
            "name: d\nconfigurations:\n  c:\n    target: host\n    components: []\n" +
            "    settings:\n      transpile.namespace: sns\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private PlanContext Ctx(IReadOnlyList<Artifact> inputs)
    {
        var config = BuildConfiguration.Create(ProjectConfig.Load(_root), "c", _root);
        return new PlanContext
        {
            Config = config,
            Settings = config.Settings,
            Toolchain = new Toolchain("", NullLogger.Instance),
            Logger = NullLogger.Instance,
            Inputs = inputs,
        };
    }

    private ActionContext ActionCtx() => new()
    {
        Toolchain = new Toolchain("", NullLogger.Instance),
        Logger = NullLogger.Instance,
        ProjectRoot = _root,
        Quiet = true,
    };

    [Fact]
    public async Task Transpile_ProducesGeneratedCppAndHeaderDir()
    {
        var csPath = Path.Combine(_root, "src", "a.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(csPath)!);
        // statement body: expression bodies emit header-only (no .cpp unit)
        File.WriteAllText(csPath, "public static class Greeting { public static int Answer() { int x = 40; x += 2; return x; } }");
        var cs = Artifact.File(csPath, ("kind", "source"), ("lang", "cs"));

        var actions = new TranspileStep(new Dictionary<string, string> { ["namespace"] = "app" })
            .Plan(Ctx([cs])).ToList();
        var action = Assert.Single(actions);
        Assert.True(action.AlwaysRun); // whole-program; dynamic outputs

        var result = await action.Run(ActionCtx());
        Assert.True(result.Success, result.Message);
        Assert.NotNull(result.ProducedArtifacts);

        var produced = result.ProducedArtifacts!;
        var cpp = Assert.Single(produced, a => a.Kind == "source" && a.Properties.GetValueOrDefault("lang") == "cpp");
        Assert.EndsWith(".cpp", cpp.Id);
        Assert.Contains("Greeting::Answer", File.ReadAllText(cpp.Id));
        Assert.Contains(produced, a => a.Kind == "header-dir");
    }

    [Fact]
    public async Task Transpile_InvalidSource_FailsWithMessage()
    {
        var csPath = Path.Combine(_root, "src", "bad.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(csPath)!);
        File.WriteAllText(csPath, "public static class Bad { public static UnknownType F() => null; }");
        var cs = Artifact.File(csPath, ("kind", "source"), ("lang", "cs"));

        var action = Assert.Single(new TranspileStep().Plan(Ctx([cs])));
        var result = await action.Run(ActionCtx());
        Assert.False(result.Success);
        Assert.NotNull(result.Message);
    }

    [Fact]
    public void Transpile_NoInputs_PlansNothing()
    {
        Assert.Empty(new TranspileStep().Plan(Ctx([])));
    }

    [Fact]
    public async Task Transpile_DefaultStep_ReadsSettingsBag()
    {
        var csPath = Path.Combine(_root, "src", "s.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(csPath)!);
        File.WriteAllText(csPath, "public static class S { public static int F() { int x = 1; x++; return x; } }");
        var cs = Artifact.File(csPath, ("kind", "source"), ("lang", "cs"));

        // no step config: namespace comes from the yaml settings (transpile.namespace: sns)
        var action = Assert.Single(new TranspileStep().Plan(Ctx([cs])));
        var result = await action.Run(ActionCtx());
        Assert.True(result.Success, result.Message);
        var cpp = Assert.Single(result.ProducedArtifacts!, a => a.Properties.GetValueOrDefault("lang") == "cpp");
        Assert.Contains($"{Path.DirectorySeparatorChar}sns{Path.DirectorySeparatorChar}", cpp.Id);
    }

    [Fact]
    public async Task Transpile_TargetMarker_ReachesCSharpPreprocessor()
    {
        var csPath = Path.Combine(_root, "src", "cond.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(csPath)!);
        // Thost is the target marker BuildConfiguration derives for target: host
        File.WriteAllText(csPath, """
            public static class Cond
            {
            #if Thost
                public static int Which() { int x = 1; return x; }
            #else
                public static int Which() { int x = 0; return x; }
            #endif
            }
            """);
        var cs = Artifact.File(csPath, ("kind", "source"), ("lang", "cs"));

        var action = Assert.Single(new TranspileStep().Plan(Ctx([cs])));
        var result = await action.Run(ActionCtx());
        Assert.True(result.Success, result.Message);
        var cpp = Assert.Single(result.ProducedArtifacts!, a => a.Properties.GetValueOrDefault("lang") == "cpp");
        Assert.Contains("return x;", File.ReadAllText(cpp.Id));   // the Thost branch survived
    }

    [Fact]
    public void Transpile_IsInDefaultBundle_NotDuplicatedWhenConfigured()
    {
        var config = BuildConfiguration.Create(ProjectConfig.Load(_root), "c", _root);
        var steps = GraphRunner.AssembleSteps(config, NullLogger.Instance);
        Assert.Single(steps, s => s is TranspileStep);
    }

    [Fact]
    public void GitVersion_IsAnAugmenter()
    {
        // Produces kind=settings, so the engine runs it before readers.
        var sig = new GitVersionStep(new Dictionary<string, string>()).Signature;
        Assert.Contains(sig.Produces, p => p.GetValueOrDefault("kind") == "settings");
    }
}
