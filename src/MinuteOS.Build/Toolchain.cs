using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace MinuteOS.Build;

/// <summary>
/// GCC-based <see cref="IToolchain"/>: program names + process execution. The
/// clang dialect (<c>gcc.dialect: clang</c>) swaps the program set to stock
/// clang/LLVM (clang++, llvm-objcopy, ...) - the compile/link steps stay the
/// same, reading <c>clang.*</c> flag lists instead of <c>gcc.*</c>.
/// </summary>
public class Toolchain : IToolchain
{
    private readonly ILogger _logger;
    private readonly bool _clang;
    public string Prefix { get; }

    // The clang dialect ignores gcc.toolchain-prefix: clang is one binary that
    // cross-compiles via --target, the prefix names a GNU sysroot installation.
    public string CC => _clang ? "clang" : Prefix + "gcc";
    public string CXX => _clang ? "clang++" : Prefix + "g++";
    public string ObjCopy => _clang ? "llvm-objcopy" : Prefix + "objcopy";
    public string ObjDump => _clang ? "llvm-objdump" : Prefix + "objdump";
    public string Size => _clang ? "llvm-size" : Prefix + "size";

    public Toolchain(string prefix = "", ILogger? logger = null, string dialect = "gcc")
    {
        Prefix = prefix;
        _clang = dialect == "clang";
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    /// <summary>The toolchain a settings bag names (prefix + dialect).</summary>
    public static Toolchain For(Settings settings, ILogger? logger = null)
        => new(settings.Scalar("gcc.toolchain-prefix") ?? "", logger,
               settings.Scalar("gcc.dialect") ?? "gcc");

    public async Task<CompilationResult> SizeAsync(string elfPath, CancellationToken cancellationToken = default)
    {
        return await RunAsync(Size, [elfPath], Path.GetDirectoryName(elfPath)!, cancellationToken);
    }

    /// <summary>
    /// Runs an arbitrary toolchain program. Used by build steps.
    /// </summary>
    public Task<CompilationResult> RunToolAsync(
        string program,
        IEnumerable<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
        => RunAsync(program, arguments, workingDirectory, cancellationToken);

    /// <summary>
    /// Runs a command line through the system shell (so make-style recipes with
    /// pipes/redirects work). Used by the generic shell build step.
    /// </summary>
    public Task<CompilationResult> RunShellAsync(
        string command,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var (shell, flag) = OperatingSystem.IsWindows() ? ("cmd.exe", "/c") : ("/bin/sh", "-c");
        return RunAsync(shell, [flag, command], workingDirectory, cancellationToken);
    }

    private async Task<CompilationResult> RunAsync(
        string program,
        IEnumerable<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var argString = string.Join(' ', arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        _logger.LogDebug("{Program} {Args}", program, argString);

        var psi = new ProcessStartInfo
        {
            FileName = program,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {program}");

        var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken);

        return new CompilationResult(
            process.ExitCode,
            stdout,
            stderr,
            $"{program} {argString}");
    }
}
