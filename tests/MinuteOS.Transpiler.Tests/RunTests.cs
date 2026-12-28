using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Microsoft.CodeAnalysis;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class RunTests
{
    private const int Limit = 10_000;
    private const string Endless = "does not end";

    [Fact]
    public void Runs_BehaveAsCSharpDoes() => RowGate.Check("Runs", ["same"], "differs", "public static long M() { return 0; }", (work, own) =>
    {
        var includes = RowGate.Natives.Append(own).ToList();
        return (source, dir) =>
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "main.cpp"), "#include \"W.h\"\nint main() { out_put(W::M()); return 0; }\n");
            var program = Path.Combine(dir, "run");
            // the host's `char` is signed, the target's is not
            var built = RowGate.Compiles(source, dir, includes, "-Os", "-funsigned-char", "-o", program);
            if (built != "ok") return built;
            // the image runs no static constructors (docs/dialect.md): what needs one does not link there
            if (Said("nm", program).Contains("_GLOBAL__sub_I")) return "gap: a static needs a constructor run";
            var (managed, native) = (AsCSharp(source), Said(program));
            var answers = $"C# says {managed}, C++ says {native}";
            return managed == Endless || native == Endless ? "endless: " + answers : managed == native ? "same" : "differs: " + answers;
        };
    });

    private static string AsCSharp(string source)
    {
        var image = new MemoryStream();
        var built = new TranspilerDriver(RowGate.Options(null)).Compile([new SourceFile("W.cs", source)]).Program.Emit(image);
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
        using var run = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        var said = run.StandardOutput.ReadToEndAsync();
        if (!run.WaitForExit(Limit))
        {
            run.Kill();
            return Endless;
        }
        return run.ExitCode == 0 ? said.Result.TrimEnd() : $"exit {run.ExitCode}";
    }
}
