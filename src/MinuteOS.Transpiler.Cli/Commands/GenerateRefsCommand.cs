using Microsoft.Extensions.Logging;
using triaxis.CommandLine;
using MinuteOS.Transpiler.ReferenceGen;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Cli.Commands;

[Command("generate-refs", Description = "Generate C# reference assemblies from minuteOS C++ headers for IntelliSense support")]
class GenerateRefsCommand
{
    private readonly ILogger<GenerateRefsCommand> _logger;

    [Argument("input", Description = "Input directory containing C++ header files")]
    public string Input { get; set; } = ".";

    [Option("--output-dir", "-d", Description = "Output directory for generated reference assembly")]
    public string Output { get; set; } = "refs";

    [Option("--assembly-name", "-a", Description = "Name of the generated reference assembly")]
    public string AssemblyName { get; set; } = "MinuteOS.Reference";

    [Option("--namespace", "-n", Description = "Root C# namespace for generated types")]
    public string? RootNamespace { get; set; }

    [Option("--include", "-I", Description = "Additional include directories for C++ parsing")]
    public string[]? IncludeDirs { get; set; }

    [Option("--define", "-D", Description = "Preprocessor defines for C++ parsing")]
    public string[]? Defines { get; set; }

    [Option("--emit-source", Description = "Also emit the generated C# source files")]
    public bool EmitSource { get; set; }

    [Option("--type-map", Description = "Path to a JSON type map file (overrides/extends defaults)")]
    public string? TypeMapPath { get; set; }

    public GenerateRefsCommand(ILogger<GenerateRefsCommand> logger)
    {
        _logger = logger;
    }

    public Task<int> ExecuteAsync(CancellationToken cancellationToken)
    {
        var inputPath = Path.GetFullPath(Input);
        var outputPath = Path.GetFullPath(Output);

        if (!Directory.Exists(inputPath))
        {
            _logger.LogError("Input directory does not exist: {Path}", inputPath);
            return Task.FromResult(1);
        }

        // Load config: project config (auto-discovered) -> CLI overrides
        var config = ProjectConfig.FindAndLoad(inputPath);
        if (config != null)
            _logger.LogDebug("Using project config from minute-cs.yaml");

        var refConfig = config?.GenerateRefs;

        var includeDirs = new List<string> { inputPath };
        if (IncludeDirs != null)
            includeDirs.AddRange(IncludeDirs.Select(Path.GetFullPath));
        if (refConfig?.IncludeDirs != null)
            includeDirs.AddRange(refConfig.IncludeDirs.Select(Path.GetFullPath));

        var defines = Defines ?? refConfig?.Defines?.ToArray() ?? Array.Empty<string>();

        // Parse C++ headers
        var parser = new CppHeaderParser(_logger);
        var compilation = parser.Parse(
            new[] { inputPath },
            includeDirs.ToArray(),
            defines);

        if (compilation.HasErrors)
        {
            _logger.LogWarning("C++ parsing had errors - generated references may be incomplete");
        }

        // Load type map
        var typeMap = TypeMap.CreateDefault();
        if (config?.TypeMap != null)
            typeMap.MergeFrom(config.TypeMap);
        if (TypeMapPath != null)
        {
            var customMap = TypeMap.LoadFromFile(Path.GetFullPath(TypeMapPath));
            typeMap.MergeFrom(customMap);
            _logger.LogInformation("Loaded custom type map from {Path}", TypeMapPath);
        }

        // Generate C# reference source
        var typeMapper = new CSharpTypeMapper(typeMap);
        var generator = new CSharpRefGenerator(_logger, RootNamespace, typeMapper);
        var sources = generator.Generate(compilation);

        if (sources.Count == 0)
        {
            _logger.LogWarning("No types found to generate");
            return Task.FromResult(1);
        }

        _logger.LogInformation("Generated {Count} reference source file(s)", sources.Count);

        // Optionally emit C# sources
        if (EmitSource)
        {
            var srcDir = Path.Combine(outputPath, "src");
            Directory.CreateDirectory(srcDir);
            foreach (var (fileName, content) in sources)
            {
                var outFile = Path.Combine(srcDir, fileName);
                File.WriteAllText(outFile, content);
                _logger.LogInformation("  -> {File}", Path.GetRelativePath(outputPath, outFile));
            }
        }

        // Compile to reference assembly
        var compiler = new ReferenceAssemblyCompiler(_logger);
        var dllPath = Path.Combine(outputPath, $"{AssemblyName}.dll");

        if (!compiler.Compile(sources, dllPath, AssemblyName))
        {
            _logger.LogError("Failed to compile reference assembly");

            // Write source files for debugging even if compilation fails
            if (!EmitSource)
            {
                var srcDir = Path.Combine(outputPath, "src");
                Directory.CreateDirectory(srcDir);
                foreach (var (fileName, content) in sources)
                {
                    File.WriteAllText(Path.Combine(srcDir, fileName), content);
                }
                _logger.LogInformation("Source files written to {Dir} for debugging", srcDir);
            }

            return Task.FromResult(1);
        }

        _logger.LogInformation("Reference assembly: {Path}", dllPath);
        return Task.FromResult(0);
    }
}
