using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;

namespace MinuteOS.Transpiler.ReferenceGen;

/// <summary>
/// Compiles generated C# source into a reference assembly (.dll) using Roslyn.
/// </summary>
public class ReferenceAssemblyCompiler
{
    private readonly ILogger _logger;

    public ReferenceAssemblyCompiler(ILogger logger)
    {
        _logger = logger;
    }

    public bool Compile(List<(string FileName, string Content)> sources, string outputPath, string assemblyName)
    {
        var syntaxTrees = sources.Select(s =>
            CSharpSyntaxTree.ParseText(s.Content, path: s.FileName)).ToList();

        // Check for parse errors
        foreach (var tree in syntaxTrees)
        {
            var diags = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (diags.Count > 0)
            {
                foreach (var d in diags)
                    _logger.LogError("Parse error in {File} at {Location}: {Message}", tree.FilePath, d.Location.GetLineSpan(), d.GetMessage());
                return false;
            }
        }

        // Locate core reference assemblies
        var runtimeDir = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        var references = new[]
        {
            "System.Runtime.dll",
            "System.Collections.dll",
            "System.Threading.Tasks.dll",
            "System.Private.CoreLib.dll",
            "netstandard.dll",
        }
        .Select(name => Path.Combine(runtimeDir, name))
        .Where(File.Exists)
        .Select(path => MetadataReference.CreateFromFile(path))
        .Cast<MetadataReference>()
        .ToList();

        // Also add System.Runtime itself
        var sysRuntime = typeof(object).Assembly.Location;
        if (!references.Any(r => r.Display?.Contains("System.Private.CoreLib") == true))
            references.Add(MetadataReference.CreateFromFile(sysRuntime));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees: syntaxTrees,
            references: references,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                deterministic: true));

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        using var dllStream = File.Create(outputPath);
        using var xmlStream = File.Create(Path.ChangeExtension(outputPath, ".xml"));

        var result = compilation.Emit(dllStream, xmlDocumentationStream: xmlStream);

        if (!result.Success)
        {
            var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            foreach (var d in errors.Take(20))
                _logger.LogError("Compilation error: {Message}", d.GetMessage());

            if (errors.Count > 20)
                _logger.LogError("... and {Count} more errors", errors.Count - 20);

            return false;
        }

        var warnings = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning).ToList();
        if (warnings.Count > 0)
            _logger.LogDebug("{Count} compilation warning(s)", warnings.Count);

        _logger.LogInformation("Reference assembly written to {Path}", outputPath);
        return true;
    }
}
