using System.Diagnostics;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

/// <summary>What the gates that hand emitted C++ to the host compiler share (docs/shapes.md, docs/runs.md).</summary>
static class HostCxx
{
    public const string Marker = "/*SHAPE*/";
    public static readonly string Root = FindRoot(AppContext.BaseDirectory);

    private static string FindRoot(string from)
        => File.Exists(Path.Combine(from, "MinuteOS.slnx")) ? from : FindRoot(Path.GetDirectoryName(from)!);

    public static TranspilerOptions Options(string? rootNamespace) => new()
    {
        LineDirectives = false,
        RootNamespace = rootNamespace,
        AsyncRuntimeInclude = "minuteos/async.h",
        AsyncAbiInclude = "minuteos/abi.h",
        CheckRefs = true,
    };

    /// <summary>Where the native side of the OS components is found.</summary>
    public static IEnumerable<string> Natives => Directory.GetDirectories(Path.Combine(Root, "components")).Select(c => Path.Combine(c, "native"))
        .Append(Path.Combine(Root, "targets", "cortex-m")).Append(Path.Combine(Root, "eng", "harness"));

    public static void Write(string dir, TranspileResult unit)
    {
        foreach (var f in unit.OutputFiles)
        {
            var path = Path.Combine(dir, f.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, f.Content);
        }
    }

    /// <summary>Compiles every unit under `dir` with the flags given; what the compiler's first error says, or nothing.</summary>
    public static string Compile(string dir, IEnumerable<string> includes, params string[] flags)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("CXX") ?? "g++") { RedirectStandardError = true };
        foreach (var arg in (string[])["-std=gnu++17", "-Wall", "-Werror", "-fno-exceptions", "-fno-rtti", "-fwrapv", .. flags, "-I", dir])
            start.ArgumentList.Add(arg);
        foreach (var include in includes) { start.ArgumentList.Add("-I"); start.ArgumentList.Add(include); }
        foreach (var unit in Directory.GetFiles(dir, "*.cpp", SearchOption.AllDirectories)) start.ArgumentList.Add(unit);
        using var cxx = Process.Start(start)!;
        var said = cxx.StandardError.ReadToEnd();
        cxx.WaitForExit();
        if (cxx.ExitCode == 0) return "";
        return said.Split('\n').FirstOrDefault(l => l.Contains("error:"))?.Trim() ?? $"exit {cxx.ExitCode} {said.Trim()}";
    }
}
