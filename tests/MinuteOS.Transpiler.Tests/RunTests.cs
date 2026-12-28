using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class RunTests
{
    private const int Limit = 10_000;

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
            var (managed, native) = (AsCSharp(source), AsCpp(program));
            return managed == native ? "same" : $"differs: C# says {managed}, C++ says {native}";
        };
    });

    private static string AsCSharp(string source)
    {
        var image = new MemoryStream();
        var built = new TranspilerDriver(RowGate.Options(null)).Compile([new SourceFile("W.cs", source)]).Program.Emit(image);
        if (!built.Success) return "not emitted: " + built.Diagnostics.First();
        var program = Assembly.Load(image.ToArray());
        object? returned = null;
        // a thread of its own: the pool's are busy with rows, and one that does not end is left behind
        var run = new Thread(() =>
        {
            try
            {
                returned = program.GetType("W")!.GetMethod("M")!.Invoke(null, null);
            }
            catch (TargetInvocationException e)
            {
                returned = e.InnerException;
            }
        }) { IsBackground = true };
        run.Start();
        if (!run.Join(Limit)) return "does not end";
        if (returned is Exception thrown) return "threw " + thrown.GetType().Name;
        var said = program.GetType("Out")!;
        return string.Join(" ", ((long[])said.GetField("said")!.GetValue(null)!).Take((int)said.GetField("count")!.GetValue(null)!).Append((long)returned!)
            .Select(v => v.ToString(CultureInfo.InvariantCulture)));
    }

    private static string AsCpp(string program)
    {
        using var run = Process.Start(new ProcessStartInfo(program) { RedirectStandardOutput = true })!;
        var said = run.StandardOutput.ReadToEndAsync();
        if (!run.WaitForExit(Limit))
        {
            run.Kill();
            return "does not end";
        }
        return run.ExitCode == 0 ? said.Result.TrimEnd() : $"exit {run.ExitCode}";
    }
}
