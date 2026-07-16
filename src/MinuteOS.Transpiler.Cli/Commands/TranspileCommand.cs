using Microsoft.Extensions.Logging;
using triaxis.CommandLine;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Cli.Commands;

[Command("transpile", Description = "Transpile C# source files to minuteOS-compatible C++ code")]
class TranspileCommand
{
    private readonly ILogger<TranspileCommand> _logger;

    [Argument("input", Description = "Input C# source file or directory")]
    public string Input { get; set; } = ".";

    [Option("--output-dir", "-d", Description = "Output directory for generated C++ files")]
    public string Output { get; set; } = "out";

    [Option("--header-only", Description = "Generate header-only output (no .cpp files)")]
    public bool HeaderOnly { get; set; }

    [Option("--no-line-directives", Description = "Do not emit #line directives mapping C++ diagnostics back to the C# source")]
    public bool NoLineDirectives { get; set; }

    [Option("--namespace", "-n", Description = "Root namespace for includes (e.g. 'app')")]
    public string? RootNamespace { get; set; }

    [Option("--type-map", Description = "Path to a YAML type map file (overrides/extends defaults)")]
    public string? TypeMapPath { get; set; }

    [Option("--ref", "-r", Description = "Reference assembly (.dll) to resolve against, e.g. the generated minuteOS reference")]
    public string[]? References { get; set; }

    [Option("--async-include", Description = "Header emitted async code includes for the direct-resume runtime (default kernel/async_transpiled.h)")]
    public string? AsyncInclude { get; set; }

    [Option("--async-abi-include", Description = "Header emitted async declarations include for the frame/result types (default kernel/async.h)")]
    public string? AsyncAbiInclude { get; set; }

    [Option("--split-async-states", Description = "Emit each async state as its own function (cont = state fnptr; needs a cont-resuming runtime)")]
    public bool SplitAsyncStates { get; set; }

    [Option("--debug-lines", Description = "Split compound expressions into one-per-statement locals so a debugger can step partial evaluation (sync bodies; -Os output unchanged)")]
    public bool DebugLines { get; set; }

    public TranspileCommand(ILogger<TranspileCommand> logger)
    {
        _logger = logger;
    }

    public async Task<int> ExecuteAsync(CancellationToken cancellationToken)
    {
        var inputPath = Path.GetFullPath(Input);
        var outputPath = Path.GetFullPath(Output);

        if (!File.Exists(inputPath) && !Directory.Exists(inputPath))
        {
            _logger.LogError("Input path does not exist: {Path}", inputPath);
            return 1;
        }

        var files = File.Exists(inputPath)
            ? new[] { inputPath }
            : Directory.GetFiles(inputPath, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Split(Path.DirectorySeparatorChar, StringSplitOptions.None)
                    .Any(seg => seg is "bin" or "obj"))
                .ToArray();

        if (files.Length == 0)
        {
            _logger.LogWarning("No .cs files found in {Path}", inputPath);
            return 1;
        }

        Directory.CreateDirectory(outputPath);

        _logger.LogInformation("Transpiling {Count} file(s) to {Output}", files.Length, outputPath);

        // Load config: project config (auto-discovered) -> CLI overrides
        var config = ProjectConfig.FindAndLoad(inputPath);
        if (config != null)
            _logger.LogDebug("Using project config from minute-cs.yaml");

        var typeMap = TypeMap.CreateDefault();
        if (config?.TypeMap != null)
            typeMap.MergeFrom(config.TypeMap);
        if (TypeMapPath != null)
        {
            typeMap.MergeFrom(TypeMap.LoadFromFile(Path.GetFullPath(TypeMapPath)));
            _logger.LogInformation("Loaded custom type map from {Path}", TypeMapPath);
        }

        var references = new List<string>();
        if (config?.Transpile?.References != null)
            references.AddRange(config.Transpile.References);
        if (References != null)
            references.AddRange(References);

        var options = new TranspilerOptions
        {
            HeaderOnly = HeaderOnly || (config?.Transpile?.HeaderOnly ?? false),
            LineDirectives = !NoLineDirectives,
            RootNamespace = RootNamespace ?? config?.Transpile?.Namespace,
            TypeMap = typeMap,
            ReferencePaths = references,
            SplitAsyncStates = SplitAsyncStates,
            DebugLines = DebugLines,
        };
        // the async-runtime include defaults live on the options type
        if (AsyncInclude != null) options.AsyncRuntimeInclude = AsyncInclude;
        if (AsyncAbiInclude != null) options.AsyncAbiInclude = AsyncAbiInclude;
        var transpiler = new CSharpToCppTranspiler(options);

        var inputRoot = Directory.Exists(inputPath) ? inputPath : Path.GetDirectoryName(inputPath)!;
        var inputs = new List<SourceFile>(files.Length);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(inputRoot, file);
            var source = await File.ReadAllTextAsync(file, cancellationToken);
            inputs.Add(new SourceFile(relativePath, source));
        }

        IReadOnlyList<TranspileResult> results;
        try
        {
            results = transpiler.Transpile(inputs);
        }
        catch (TranspileException ex)
        {
            _logger.LogError("{Message}", ex.Message);
            return 1;
        }
        catch (FileNotFoundException ex)
        {
            _logger.LogError("{Message}", ex.Message);
            return 1;
        }

        foreach (var result in results)
        {
            foreach (var output in result.OutputFiles)
            {
                var outFile = Path.Combine(outputPath, output.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
                await File.WriteAllTextAsync(outFile, output.Content, cancellationToken);
                _logger.LogInformation("  -> {File}", output.RelativePath);
            }
        }

        _logger.LogInformation("Done. {Count} file(s) transpiled successfully.", files.Length);
        return 0;
    }
}
