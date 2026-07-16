using Microsoft.Extensions.Logging;
using MinuteOS.Transpiler;
using CsSourceFile = MinuteOS.Transpiler.SourceFile;

namespace MinuteOS.Build.Graph.Steps;

/// <summary>
/// Discovers C# sources from the configured <see cref="IBuildConfiguration.CsSourceRoots"/>
/// (recursively) and emits one <c>kind=source, lang=cs</c> artifact per file,
/// carrying its emitted relative path in the <c>emit</c> property
/// (root prefix + root-relative path). A <c>targets/&lt;t&gt;/</c> subtree directly
/// under a root is included only when <c>t</c> is an active target - the
/// by-convention filter for target-specific component code (docs/components.md).
/// Always present in the bundle; harmless when a project has no <c>.cs</c> files.
/// </summary>
public sealed class CsScanStep : IGraphStep
{
    public string Name => "scan:cs";

    public StepSignature Signature => StepSignature.Source(
        consumes: null, [("kind", "source"), ("lang", "cs")]);

    public IEnumerable<BuildAction> Plan(PlanContext ctx)
    {
        var activeTargets = ctx.Config.Targets.ToHashSet(StringComparer.Ordinal);
        var files = new List<Artifact>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in ctx.Config.CsSourceRoots)
        {
            if (!Directory.Exists(root.Dir))
                continue;
            var rootDir = Path.GetFullPath(root.Dir);
            foreach (var file in Directory.EnumerateFiles(rootDir, "*.cs", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                var rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');

                // targets/<t>/... is included only for active targets.
                if (rel.StartsWith("targets/", StringComparison.Ordinal))
                {
                    var t = rel.Split('/', 3) is [_, var name, ..] ? name : "";
                    if (!activeTargets.Contains(t))
                        continue;
                }

                if (!seen.Add(file))
                    continue;
                files.Add(Artifact.File(file, ("kind", "source"), ("lang", "cs"), ("emit", root.EmitPrefix + rel)));
            }
        }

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
/// <c>transpile.async-include</c>, <c>transpile.async-abi-include</c>,
/// <c>transpile.split-async-states</c>); an explicitly configured step's
/// config keys (same names, unprefixed) override the settings.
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
            if (Opt("async-include") is { } ai) options.AsyncRuntimeInclude = ai;
            if (Opt("async-abi-include") is { } aai) options.AsyncAbiInclude = aai;
            if (Opt("split-async-states") is { } split) options.SplitAsyncStates = split == "true";
            if (Opt("backend") is { } backend) options.Backend = CppBackend.Resolve(backend);

            // The build's C<name>/T<name> component/target markers and DEBUG/TRACE
            // become C# preprocessor symbols, so #if selection works in the dialect
            // exactly as in the native floor. C# symbols are name-only, so a
            // value-style define (NAME=value) contributes just its name.
            options.PreprocessorSymbols = ctx.Settings.List("defines")
                .Select(d => { var i = d.IndexOf('='); return i < 0 ? d : d[..i]; })
                .Where(n => n.Length > 0)
                .Distinct()
                .ToList();

            // The emitted relative path was computed by the scan (root prefix +
            // root-relative path), so components/kernel/Kernel.cs lands at
            // <ns>/kernel/Kernel.h regardless of where the component lives on disk.
            var sources = new List<CsSourceFile>(inputs.Count);
            foreach (var input in inputs)
            {
                var rel = input.Properties.GetValueOrDefault("emit") ?? Path.GetFileName(input.Id);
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
