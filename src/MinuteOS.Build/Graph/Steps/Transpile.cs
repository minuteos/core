using Microsoft.Extensions.Logging;
using MinuteOS.Transpiler;
using CsSourceFile = MinuteOS.Transpiler.SourceFile;

namespace MinuteOS.Build.Graph.Steps;

/// <summary>
/// Discovers C# sources from the structural source dirs and emits one
/// <c>kind=source, lang=cs</c> artifact per file. Always present in the bundle;
/// harmless (produces nothing) when a project has no <c>.cs</c> files.
/// </summary>
public sealed class CsScanStep : IGraphStep
{
    public string Name => "scan:cs";

    public StepSignature Signature => StepSignature.Source(
        consumes: null, [("kind", "source"), ("lang", "cs")]);

    public IEnumerable<BuildAction> Plan(PlanContext ctx)
    {
        var files = ctx.Config.SourceDirs.Distinct()
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs"))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => Artifact.File(p, ("kind", "source"), ("lang", "cs")))
            .ToList();

        yield return new BuildAction("scan:cs", [], files, _ => Task.FromResult(ActionResult.Ok()))
        {
            AlwaysRun = true,
        };
    }
}

/// <summary>
/// In-process C#→C++ transpilation as a graph step. Consumes the whole-program
/// <c>cs-source</c> set in one <see cref="CSharpToCppTranspiler"/> pass (the
/// [Init]/[Handler] collection and init ordering are whole-program by design)
/// and produces the generated <c>cpp-source</c> units + a <c>header-dir</c> via
/// <see cref="ActionResult.ProducedArtifacts"/> (dynamic outputs). The action
/// always runs; write-if-changed keeps downstream compiles incremental, and
/// the recorded produced set drives orphan cleanup when a .cs is removed.
///
/// Part of the default bundle: C# is the primary language, so the step is
/// always present and simply plans nothing when the project has no <c>.cs</c>
/// sources. Options come from the settings bag (<c>transpile.namespace</c>,
/// <c>transpile.base-include</c>, <c>transpile.async-include</c>,
/// <c>transpile.async-abi-include</c>, <c>transpile.split-async-states</c>);
/// an explicitly configured step's config keys (same names, unprefixed)
/// override the settings.
/// </summary>
public sealed class TranspileStep : IGraphStep
{
    private readonly IReadOnlyDictionary<string, string> _config;

    public TranspileStep(IReadOnlyDictionary<string, string>? config = null)
        => _config = config ?? new Dictionary<string, string>();

    public string Name => "transpile";

    public StepSignature Signature => StepSignature.Source(
        consumes: [Selector.Of(("kind", "source"), ("lang", "cs"))],
        [("kind", "source"), ("lang", "cpp")],
        [("kind", "header-dir")]);

    public IEnumerable<BuildAction> Plan(PlanContext ctx)
    {
        var inputs = ctx.Inputs;
        if (inputs.Count == 0)
            yield break;

        var generatedDir = Path.Combine(ctx.Config.OutputRoot, "generated", "cs");
        var projectRoot = ctx.Config.ProjectRoot;

        yield return new BuildAction("transpile", inputs, [], async actx =>
        {
            string? Opt(string key) =>
                _config.TryGetValue(key, out var v) ? v : ctx.Settings.Scalar("transpile." + key);

            var options = new TranspilerOptions();
            if (Opt("namespace") is { } ns) options.RootNamespace = ns;
            if (Opt("base-include") is { } bi) options.BaseInclude = bi;
            if (Opt("async-include") is { } ai) options.AsyncRuntimeInclude = ai;
            if (Opt("async-abi-include") is { } aai) options.AsyncAbiInclude = aai;
            if (Opt("split-async-states") is { } split) options.SplitAsyncStates = split == "true";

            // The build's C<name>/T<name> component/target markers and DEBUG/TRACE
            // become C# preprocessor symbols, so #if selection works in the dialect
            // exactly as in the native floor. C# symbols are name-only, so a
            // value-style define (NAME=value) contributes just its name.
            options.PreprocessorSymbols = ctx.Settings.List("defines")
                .Select(d => { var i = d.IndexOf('='); return i < 0 ? d : d[..i]; })
                .Where(n => n.Length > 0)
                .Distinct()
                .ToList();

            // Relative paths are per source dir (the same contract as the minute-cs
            // CLI's multiple input roots), so the generated include path of
            // src/Greeting.cs is <ns>/Greeting.h, not <ns>/src/Greeting.h.
            var roots = ctx.Config.SourceDirs.Select(Path.GetFullPath)
                .OrderByDescending(d => d.Length).ToList();
            var sources = new List<CsSourceFile>(inputs.Count);
            foreach (var input in inputs)
            {
                var root = roots.FirstOrDefault(r => input.Id.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.Ordinal));
                var rel = root != null ? Path.GetRelativePath(root, input.Id) : Path.GetFileName(input.Id);
                sources.Add(new CsSourceFile(rel, await File.ReadAllTextAsync(input.Id)));
            }

            IReadOnlyList<TranspileResult> results;
            try
            {
                results = new CSharpToCppTranspiler(options).Transpile(sources);
            }
            catch (TranspileException ex)
            {
                return ActionResult.Fail(ex.Message);
            }

            Directory.CreateDirectory(generatedDir);
            var produced = new List<Artifact>();
            var changed = 0;

            foreach (var output in results.SelectMany(r => r.OutputFiles))
            {
                var path = Path.Combine(generatedDir, output.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (WriteIfChanged(path, output.Content)) changed++;
                if (path.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase))
                    produced.Add(Artifact.File(path, ("kind", "source"), ("lang", "cpp")));
            }

            produced.Add(Artifact.File(generatedDir, ("kind", "header-dir")));

            if (!actx.Quiet)
                actx.Logger.LogInformation("  transpile[cs]: {N} input(s) -> {Dir} ({C} file(s) changed)",
                    inputs.Count, Path.GetRelativePath(projectRoot, generatedDir), changed);

            return ActionResult.Ok(produced);
        })
        {
            AlwaysRun = true,
        };
    }

    private static bool WriteIfChanged(string path, string content)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content)
            return false;
        File.WriteAllText(path, content);
        return true;
    }
}
