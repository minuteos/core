using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class RunTests
{
    private const int Limit = 10_000;
    private const string Endless = "does not end";

    [Fact]
    public void Runs_BehaveAsCSharpDoes() => RowGate.Check("Runs", ["same"], "differs", "public static long M() { return 0; }", (work, own) =>
    {
        var host = Path.Combine(own, "host");
        // every row runs on the kernel: its own C#, on a platform whose clock the gate owns
        var kernel = SourceRoots.Collect([Path.Combine(RowGate.Root, "components")]).Where(f => f.RelativePath.Split('/', '\\')[0] == "kernel")
            .Select(f => new SourceFile(f.RelativePath, File.ReadAllText(f.FullPath)))
            .Append(new SourceFile("Platform.cs", File.ReadAllText(Path.Combine(host, "Platform.cs")))).ToList();
        var surface = File.ReadAllText(Path.Combine(host, "Async.cs"));
        var includes = RowGate.Natives.Append(own).ToList();
        return (source, dir) =>
        {
            List<SourceFile> files = [.. kernel, new SourceFile("W.cs", source)];
            var program = Path.Combine(dir, "run");
            // the host's `char` is signed, the target's is not; the sanitizers end a run that only agrees by what memory happens to hold
            var built = RowGate.Compiles(files, "os", dir, includes, "-Os", "-funsigned-char", "-fsanitize=address,undefined", "-fno-sanitize-recover=all",
                Path.Combine(host, "main.cpp"), "-o", program);
            if (built != "ok") return built;
            // the image runs no static constructors (docs/dialect.md): what needs one does not link there
            if (Said("nm", program).Contains("_GLOBAL__sub_I")) return "gap: a static needs a constructor run";
            var (managed, native) = (AsCSharp(files, surface), Said(program));
            var answers = $"C# says {managed}, C++ says {native}";
            return managed == Endless || native == Endless ? "endless: " + answers : managed == native ? "same" : "differs: " + answers;
        };
    });

    private static string AsCSharp(IReadOnlyList<SourceFile> files, string surface)
    {
        var read = new TranspilerDriver(RowGate.Options("os")).Compile(files).Program;
        // the transpiler reads the async surface as declarations: to run, it is what it means on .NET
        var declared = read.SyntaxTrees.Single(t => t.FilePath == "__minuteos_async.cs");
        var image = new MemoryStream();
        var built = read.ReplaceSyntaxTree(declared, CSharpSyntaxTree.ParseText(surface, (CSharpParseOptions)declared.Options, "Async.cs")).Emit(image);
        if (!built.Success) throw new InvalidOperationException(built.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error).ToString());
        var program = Assembly.Load(image.ToArray());
        object? returned = null;
        // a thread of its own: the pool's are busy with rows, and one that does not end is left behind
        var run = new Thread(() =>
        {
            try
            {
                returned = program.GetType("W")!.GetMethod("M")!.Invoke(null, null);
            }
            catch (Exception e)
            {
                returned = e;
            }
        }) { IsBackground = true };
        run.Start();
        if (!run.Join(Limit)) return Endless;
        if (returned is TargetInvocationException { InnerException: { } thrown }) return "threw " + thrown.GetType().Name;
        if (returned is Exception failed) throw failed;
        var said = program.GetType("Out")!;
        return string.Join(" ", ((long[])said.GetField("said")!.GetValue(null)!).Take((int)said.GetField("count")!.GetValue(null)!).Append((long)returned!)
            .Select(v => v.ToString(CultureInfo.InvariantCulture)));
    }

    private static string Said(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true };
        start.Environment["ASAN_OPTIONS"] = "detect_stack_use_after_return=1:detect_leaks=0";
        using var run = Process.Start(start)!;
        var said = run.StandardOutput.ReadToEndAsync();
        if (!run.WaitForExit(Limit))
        {
            run.Kill();
            return Endless;
        }
        return run.ExitCode == 0 ? said.Result.TrimEnd() : $"exit {run.ExitCode}";
    }
}
