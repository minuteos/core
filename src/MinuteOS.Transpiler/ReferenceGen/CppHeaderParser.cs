using CppAst;
using Microsoft.Extensions.Logging;

namespace MinuteOS.Transpiler.ReferenceGen;

public class CppHeaderParser
{
    private readonly ILogger _logger;

    public CppHeaderParser(ILogger logger)
    {
        _logger = logger;
    }

    public CppCompilation Parse(string[] headerPaths, string[] includeDirs, string[] defines)
    {
        var options = new CppParserOptions
        {
            ParseMacros = true,
            ParseComments = true,
            TargetCpu = CppTargetCpu.X86_64,
        };

        foreach (var dir in includeDirs)
            options.IncludeFolders.Add(dir);

        // Auto-detect system include paths
        AddSystemIncludes(options);

        foreach (var def in defines)
            options.Defines.Add(def);

        // Add C++17 standard
        options.AdditionalArguments.Add("-std=gnu++17");
        options.AdditionalArguments.Add("-fno-rtti");

        var files = new List<string>();
        foreach (var path in headerPaths)
        {
            if (File.Exists(path))
            {
                files.Add(path);
            }
            else if (Directory.Exists(path))
            {
                files.AddRange(Directory.GetFiles(path, "*.h", SearchOption.AllDirectories));
            }
        }

        _logger.LogInformation("Parsing {Count} header file(s)", files.Count);

        var compilation = CppParser.ParseFiles(files, options);

        if (compilation.HasErrors)
        {
            foreach (var diag in compilation.Diagnostics.Messages)
            {
                if (diag.Type == CppLogMessageType.Error)
                    _logger.LogError("C++ parse error: {Message}", diag);
                else
                    _logger.LogWarning("C++ parse warning: {Message}", diag);
            }
        }

        _logger.LogInformation("Parsed: {Classes} classes, {Enums} enums, {Functions} functions, {Typedefs} typedefs",
            compilation.Classes.Count, compilation.Enums.Count, compilation.Functions.Count, compilation.Typedefs.Count);

        return compilation;
    }

    private void AddSystemIncludes(CppParserOptions options)
    {
        // Try to detect system include paths from the compiler
        try
        {
            var process = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "gcc",
                    Arguments = "-E -Wp,-v -x c++ /dev/null",
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }
            };

            process.Start();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(5000);

            bool inSearchList = false;
            foreach (var line in stderr.Split('\n'))
            {
                if (line.Contains("#include <...> search starts here"))
                {
                    inSearchList = true;
                    continue;
                }
                if (line.Contains("End of search list"))
                    break;

                if (inSearchList)
                {
                    var path = line.Trim();
                    if (Directory.Exists(path))
                    {
                        options.SystemIncludeFolders.Add(path);
                        _logger.LogDebug("System include: {Path}", path);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // The probe failed (clang++ missing, PATH, timeout); leave a trail before
            // falling back to hardcoded paths so a wrong include dir is diagnosable.
            _logger.LogWarning(ex, "clang++ include-path probe failed; using fallback system include paths");
            var fallbackPaths = new[]
            {
                "/usr/include",
                "/usr/local/include",
                "/usr/include/x86_64-linux-gnu",
            };

            foreach (var path in fallbackPaths)
            {
                if (Directory.Exists(path))
                    options.SystemIncludeFolders.Add(path);
            }
        }
    }
}
