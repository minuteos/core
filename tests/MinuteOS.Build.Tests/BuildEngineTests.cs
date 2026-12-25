using Microsoft.Extensions.Logging.Abstractions;
using MinuteOS.Build;
using MinuteOS.Build.Graph;

namespace MinuteOS.Build.Tests;

/// <summary>
/// Exercises the task-graph engine in isolation: artifact/selector matching,
/// property-based wiring + topological ordering, and lazy fan-out (a consumer
/// planning over the artifacts a producer emitted).
/// </summary>
public class BuildEngineTests : IDisposable
{
    private readonly string _tmp;

    public BuildEngineTests()
    {
        _tmp = Path.Combine(Path.GetTempPath(), $"minuteos-engine-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tmp);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tmp))
            Directory.Delete(_tmp, true);
    }

    private string P(string rel) => Path.Combine(_tmp, rel);

    [Fact]
    public void Artifact_Matches_RequiresAllSelectorPairs()
    {
        var a = Artifact.File("/x/foo.cpp", ("kind", "source"), ("lang", "cpp"));

        Assert.True(a.Matches(Selector.Of(("kind", "source"))));
        Assert.True(a.Matches(Selector.Of(("kind", "source"), ("lang", "cpp"))));
        Assert.False(a.Matches(Selector.Of(("kind", "source"), ("lang", "c"))));
        Assert.False(a.Matches(Selector.Of(("kind", "object"))));
    }

    /// <summary>A → B → C declared out of order; the engine must run them A,B,C.</summary>
    [Fact]
    public async Task Engine_OrdersByProperties_AndFansOutLazily()
    {
        var order = new List<string>();

        // C: object -> image
        var c = new FakeStep("link",
            consumes: [Selector.Of(("kind", "object"))],
            produces: [[("kind", "image")]],
            plan: ctx =>
            {
                order.Add("link");
                // Lazy fan-out: sees the objects B produced.
                Assert.Equal(2, ctx.Inputs.Count);
                return [Action("img", ctx.Inputs, [Artifact.File(P("out/app"), ("kind", "image"))])];
            });

        // B: source -> object (one per source)
        var b = new FakeStep("compile",
            consumes: [Selector.Of(("kind", "source"))],
            produces: [[("kind", "object")]],
            plan: ctx =>
            {
                order.Add("compile");
                return ctx.Inputs.Select((s, i) =>
                    Action($"o{i}", [s], [Artifact.File(P($"out/{i}.o"), ("kind", "object"))])).ToList();
            });

        // A: produces two sources
        var a = new FakeStep("scan",
            consumes: [],
            produces: [[("kind", "source")]],
            plan: _ =>
            {
                order.Add("scan");
                return [Action("scan", [],
                    [Artifact.File(P("src/a.cpp"), ("kind", "source")), Artifact.File(P("src/b.cpp"), ("kind", "source"))])];
            });

        var engine = new BuildEngine(new Toolchain("", NullLogger.Instance), NullLogger.Instance);
        // Pass deliberately out of dependency order.
        var ok = await engine.RunAsync([c, b, a], FakeConfig(), CancellationToken.None, quiet: true);

        Assert.True(ok);
        Assert.Equal(["scan", "compile", "link"], order);
    }

    [Fact]
    public async Task Engine_PropagatesActionFailure()
    {
        var step = new FakeStep("boom",
            consumes: [],
            produces: [[("kind", "image")]],
            plan: _ => [new BuildAction("fail", [], [], _ => Task.FromResult(ActionResult.Fail("nope")))]);

        var engine = new BuildEngine(new Toolchain("", NullLogger.Instance), NullLogger.Instance);
        Assert.False(await engine.RunAsync([step], FakeConfig(), CancellationToken.None, quiet: true));
    }

    [Fact]
    public async Task Engine_DeletesOrphansUnderTheOutputRootOnly()
    {
        var config = FakeConfig();
        var source = config.OutputRoot + "2/a.cpp";
        var obj = Path.Combine(config.OutputRoot, "obj", "a.o");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "");

        // what the scan steps do: a source that is already there, published as an output
        var scan = new FakeStep("scan", consumes: [], produces: [[("kind", "source")]],
            plan: _ => [Action("scan", [], [Artifact.File(source, ("kind", "source"))])]);
        var compile = new FakeStep("compile", consumes: [Selector.Of(("kind", "source"))], produces: [[("kind", "object")]],
            plan: ctx => ctx.Inputs.Select(s => new BuildAction("o", [s], [Artifact.File(obj, ("kind", "object"))],
                _ => { File.WriteAllText(obj, ""); return Task.FromResult(ActionResult.Ok()); })).ToList());
        var none = new FakeStep("scan", consumes: [], produces: [[("kind", "source")]], plan: _ => [Action("scan", [], [])]);

        var engine = new BuildEngine(new Toolchain("", NullLogger.Instance), NullLogger.Instance);
        Assert.True(await engine.RunAsync([scan, compile], config, CancellationToken.None, quiet: true));
        Assert.True(File.Exists(obj));

        // the source leaves the build: its object goes, the source stays
        Assert.True(await engine.RunAsync([none, compile], config, CancellationToken.None, quiet: true));
        Assert.False(File.Exists(obj));
        Assert.True(File.Exists(source));
    }

    private static BuildAction Action(string label, IReadOnlyList<Artifact> ins, IReadOnlyList<Artifact> outs) =>
        new(label, ins, outs, _ => Task.FromResult(ActionResult.Ok())) { AlwaysRun = true };

    private BuildConfiguration FakeConfig()
    {
        File.WriteAllText(Path.Combine(_tmp, "minuteos.yaml"),
            "name: d\nconfigurations:\n  c:\n    target: host\n    components: []\n");
        return BuildConfiguration.Create(ProjectConfig.Load(_tmp), "c", _tmp);
    }

    private sealed class FakeStep(
        string name,
        IReadOnlyList<Selector> consumes,
        IReadOnlyList<(string, string)[]> produces,
        Func<PlanContext, IEnumerable<BuildAction>> plan) : IGraphStep
    {
        public string Name => name;
        public StepSignature Signature => StepSignature.Source(consumes, produces.ToArray());
        public IEnumerable<BuildAction> Plan(PlanContext context) => plan(context);
    }
}
