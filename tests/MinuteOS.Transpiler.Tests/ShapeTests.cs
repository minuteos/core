using System.Text.RegularExpressions;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class ShapeTests
{
    private const string Marker = HostCxx.Marker;
    private static readonly string Root = HostCxx.Root;
    private static readonly string Shapes = Path.Combine(Root, "tests", "MinuteOS.Transpiler.Tests", "Shapes");

    private sealed record Row(string Where, string World, string Recorded, string Source);

    [Fact]
    public void Shapes_BehaveAsRecorded()
    {
        var work = Directory.CreateTempSubdirectory("shapes").FullName;
        bool keep = false;
        try
        {
            // async code includes the kernel's own headers; the startup code calls a program's entry
            var kernel = SourceRoots.Collect([Path.Combine(Root, "components")])
                .Select(f => new SourceFile(f.RelativePath, File.ReadAllText(f.FullPath)))
                .Append(new SourceFile("Program.cs", "public static class Program { public static void Main() { } }")).ToList();
            foreach (var unit in new TranspilerDriver(HostCxx.Options("os")).Transpile(kernel))
                HostCxx.Write(Path.Combine(work, "kernel"), unit);
            var includes = HostCxx.Natives.Append(Path.Combine(work, "kernel")).Append(Shapes).ToList();

            var keys = File.ReadAllText(Path.Combine(Root, "docs", "shapes.md"));
            var rows = new List<Row>();
            foreach (var file in Directory.GetFiles(Shapes, "*.shapes").Order())
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var world = File.ReadAllText(Path.ChangeExtension(file, ".world"));
                Assert.True(world.Contains(Marker), $"{name}.world has no {Marker}");
                var alone = Behave(world, Path.Combine(work, name), includes);
                Assert.True(alone == "ok", $"{name}.world does not compile on its own: {alone}");
                foreach (var (i, text) in File.ReadAllLines(file).Index().Where(l => l.Item.Length > 0))
                {
                    var row = Regex.Match(text, @"^(ok|refused|gap\(([a-z-]+)\)) (.+)$");
                    Assert.True(row.Success, $"{name}.shapes:{i + 1}: a row is `ok`, `refused` or `gap(key)`, a space, and the C#");
                    Assert.True(!row.Groups[2].Success || keys.Contains($"| `{row.Groups[2].Value}` |"),
                        $"{name}.shapes:{i + 1}: docs/shapes.md does not name the gap `{row.Groups[2].Value}`");
                    rows.Add(new Row($"{name}.shapes:{i + 1}", world, row.Groups[1].Value, row.Groups[3].Value));
                }
            }

            var actual = new string[rows.Count];
            Parallel.For(0, rows.Count, i =>
                actual[i] = Behave(rows[i].World.Replace(Marker, rows[i].Source), Path.Combine(work, i.ToString()), includes));

            var wrong = Enumerable.Range(0, rows.Count)
                .Where(i => actual[i].Split(':')[0] != rows[i].Recorded.Split('(')[0])
                .Select(i => $"{rows[i].Where}: recorded {rows[i].Recorded}, is {actual[i]}\n    {rows[i].Source}").ToList();
            keep = wrong.Count > 0;
            Assert.True(!keep, $"{wrong.Count} shapes do not behave as recorded (units in {work}):\n" + string.Join("\n", wrong));
        }
        finally
        {
            if (!keep) Directory.Delete(work, recursive: true);
        }
    }

    private static string Behave(string source, string dir, IEnumerable<string> includes)
    {
        try
        {
            HostCxx.Write(dir, new TranspilerDriver(HostCxx.Options(null)).Transpile(source, "W.cs"));
        }
        catch (TranspileException e)
        {
            bool notCSharp = e.Message.StartsWith("C# did not compile") || e.Message.StartsWith("Parse errors");
            return notCSharp ? "invalid: " + e.Message.Split('\n').Last().Trim() : "refused: " + e.Message.Split('\n')[0];
        }
        catch (Exception e)
        {
            return "crashed: " + e;
        }
        var said = HostCxx.Compile(dir, includes, "-fsyntax-only");
        return said.Length == 0 ? "ok" : "gap: " + said;
    }
}
