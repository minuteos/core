using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

/// <summary>The run gate (docs/runs.md): a row of C# is run as C#, and as the C++ it is transpiled to, and the two say the same.</summary>
public class RunTests
{
    private static readonly string Runs = Path.Combine(HostCxx.Root, "tests", "MinuteOS.Transpiler.Tests", "Runs");

    // What a row that one side does not run answers with: the shapes gate's to record, and no record here accepts it.
    private const string NoRun = "not a run: ";

    private sealed record Row(string Where, string World, string Recorded, string Source);

    [Fact]
    public void Runs_BehaveAsCSharpDoes()
    {
        var work = Directory.CreateTempSubdirectory("runs").FullName;
        bool keep = false;
        try
        {
            var includes = HostCxx.Natives.Append(Runs).ToList();
            var keys = File.ReadAllText(Path.Combine(HostCxx.Root, "docs", "runs.md"));
            var rows = new List<Row>();
            foreach (var file in Directory.GetFiles(Runs, "*.runs").Order())
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var world = File.ReadAllText(Path.ChangeExtension(file, ".world"));
                Assert.True(world.Contains(HostCxx.Marker), $"{name}.world has no {HostCxx.Marker}");
                foreach (var (i, text) in File.ReadAllLines(file).Index().Where(l => l.Item.Length > 0))
                {
                    var row = Regex.Match(text, @"^(same|differs\(([a-z-]+)\)) (.+)$");
                    Assert.True(row.Success, $"{name}.runs:{i + 1}: a row is `same` or `differs(key)`, a space, and the C#");
                    Assert.True(!row.Groups[2].Success || keys.Contains($"| `{row.Groups[2].Value}` |"),
                        $"{name}.runs:{i + 1}: docs/runs.md does not name the difference `{row.Groups[2].Value}`");
                    rows.Add(new Row($"{name}.runs:{i + 1}", world, row.Groups[1].Value, row.Groups[3].Value));
                }
            }

            foreach (var world in rows.Select(r => r.World).Distinct())
            {
                var alone = AsCpp(world.Replace(HostCxx.Marker, "public static long M() { return 0; }"), Path.Combine(work, "world"), includes);
                Assert.True(alone == "0", $"a world does not run by itself: {alone}");
            }

            var actual = new string[rows.Count];
            Parallel.For(0, rows.Count, i =>
            {
                var source = rows[i].World.Replace(HostCxx.Marker, rows[i].Source);
                var (managed, native) = (AsCSharp(source), AsCpp(source, Path.Combine(work, i.ToString()), includes));
                actual[i] = managed.StartsWith(NoRun) ? managed : native.StartsWith(NoRun) ? native
                    : managed == native ? "same" : $"differs: C# says {managed}, C++ says {native}";
            });

            var wrong = Enumerable.Range(0, rows.Count)
                .Where(i => actual[i].Split(':')[0] != rows[i].Recorded.Split('(')[0])
                .Select(i => $"{rows[i].Where}: recorded {rows[i].Recorded}, is {actual[i]}\n    {rows[i].Source}").ToList();
            keep = wrong.Count > 0;
            Assert.True(!keep, $"{wrong.Count} rows do not behave as recorded (units in {work}):\n" + string.Join("\n", wrong));
        }
        finally
        {
            if (!keep) Directory.Delete(work, recursive: true);
        }
    }

    // What `W.M()` says and returns, run by .NET: the dialect is C#, and this is what the C# means.
    private static string AsCSharp(string source)
    {
        var image = new MemoryStream();
        try
        {
            var built = new TranspilerDriver(HostCxx.Options(null)).Compile([new SourceFile("W.cs", source)]).Program.Emit(image);
            if (!built.Success) return NoRun + built.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error);
        }
        catch (TranspileException e)
        {
            return NoRun + "not C#, " + e.Message.Split('\n').Last().Trim();
        }
        var loaded = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            image.Position = 0;
            var program = loaded.LoadFromStream(image);
            var returned = program.GetType("W")!.GetMethod("M", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
            var said = program.GetType("Out")!;
            return string.Join(" ", ((long[])said.GetField("said")!.GetValue(null)!).Take((int)said.GetField("count")!.GetValue(null)!)
                .Append(Convert.ToInt64(returned)));
        }
        catch (TargetInvocationException e)
        {
            return "threw " + e.InnerException!.GetType().Name;
        }
        finally
        {
            loaded.Unload();
        }
    }

    // The same from the emitted C++, built with what the driver builds a release with and run on the host.
    private static string AsCpp(string source, string dir, IEnumerable<string> includes)
    {
        try
        {
            HostCxx.Write(dir, new TranspilerDriver(HostCxx.Options(null)).Transpile(source, "W.cs"));
        }
        catch (TranspileException e)
        {
            return NoRun + "refused, " + e.Message.Split('\n')[0];
        }
        File.WriteAllText(Path.Combine(dir, "main.cpp"), "#include \"W.h\"\nint main() { out_put(W::M()); return 0; }\n");
        var program = Path.Combine(dir, "run");
        var said = HostCxx.Compile(dir, includes, "-Os", "-fno-threadsafe-statics", "-o", program);
        if (said.Length > 0) return NoRun + "does not compile, " + said;
        using var run = Process.Start(new ProcessStartInfo(program) { RedirectStandardOutput = true })!;
        var output = run.StandardOutput.ReadToEndAsync();
        if (!run.WaitForExit(10_000))
        {
            run.Kill();
            return "does not end";
        }
        return run.ExitCode == 0 ? string.Join(" ", output.Result.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : $"exit {run.ExitCode}";
    }
}
