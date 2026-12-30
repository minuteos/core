using System.Diagnostics;
using System.Text.RegularExpressions;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

static class RowGate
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

    public static IEnumerable<string> Natives => Directory.GetDirectories(Path.Combine(Root, "components")).Select(c => Path.Combine(c, "native"))
        .Append(Path.Combine(Root, "targets", "cortex-m")).Append(Path.Combine(Root, "eng", "harness"));

    /// <summary>
    /// A row of `folder` is a record - one of `plain`, or `keyed(key)` with the key named in the folder's doc - a space, and the C#.
    /// `does` answers what a source does: a record's word, then a colon and the detail. `alone` is the row a world must do `plain[0]` with.
    /// </summary>
    public static void Check(string folder, string[] plain, string keyed, string alone, Func<string, string, Func<string, string, string>> does)
    {
        var kind = folder.ToLowerInvariant();
        var own = Path.Combine(Root, "tests", "MinuteOS.Transpiler.Tests", folder);
        var work = Directory.CreateTempSubdirectory(kind).FullName;
        bool keep = false;
        try
        {
            var inner = does(work, own);
            string behave(string source, string dir)
            {
                try
                {
                    return inner(source, dir);
                }
                catch (Exception e)
                {
                    return "crashed: " + e;
                }
            }
            var keys = File.ReadAllText(Path.Combine(Root, "docs", kind + ".md"));
            var rows = new List<(string Where, string World, string Recorded, string Source)>();
            foreach (var file in Directory.GetFiles(own, "*." + kind).Order())
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var world = File.ReadAllText(Path.ChangeExtension(file, ".world"));
                Assert.True(world.Contains(Marker), $"{name}.world has no {Marker}");
                var said = behave(world.Replace(Marker, alone), Path.Combine(work, name));
                Assert.True(said == plain[0], $"{name}.world is not `{plain[0]}` on its own: {said}");
                foreach (var (i, text) in File.ReadAllLines(file).Index().Where(l => l.Item.Length > 0))
                {
                    var row = Regex.Match(text, $@"^({string.Join('|', plain)}|{keyed}\(([a-z-]+)\)) (.+)$");
                    Assert.True(row.Success, $"{name}.{kind}:{i + 1}: a row is {string.Join(", ", plain.Select(p => $"`{p}`"))} or `{keyed}(key)`, a space, and the C#");
                    Assert.True(!row.Groups[2].Success || keys.Contains($"| `{row.Groups[2].Value}` |"),
                        $"{name}.{kind}:{i + 1}: docs/{kind}.md does not name the key `{row.Groups[2].Value}`");
                    rows.Add(($"{name}.{kind}:{i + 1}", world, row.Groups[1].Value, row.Groups[3].Value));
                }
            }

            var actual = new string[rows.Count];
            Parallel.For(0, rows.Count, i =>
                actual[i] = behave(rows[i].World.Replace(Marker, rows[i].Source), Path.Combine(work, i.ToString())));

            var wrong = Enumerable.Range(0, rows.Count)
                .Where(i => actual[i].Split(':')[0] != rows[i].Recorded.Split('(')[0])
                .Select(i => $"{rows[i].Where}: recorded {rows[i].Recorded}, is {actual[i]}\n    {rows[i].Source}").ToList();
            keep = wrong.Count > 0;
            Assert.True(!keep, $"{wrong.Count} {kind} do not behave as recorded (units in {work}):\n" + string.Join("\n", wrong));
        }
        finally
        {
            if (!keep) Directory.Delete(work, recursive: true);
        }
    }

    public static void Write(string dir, TranspileResult unit)
    {
        foreach (var f in unit.OutputFiles)
        {
            var path = Path.Combine(dir, f.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, f.Content);
        }
    }

    /// <summary>`ok`, or the shapes gate's word for what stopped the source, a colon and the detail.</summary>
    public static string Compiles(IReadOnlyList<SourceFile> files, string? rootNamespace, string dir, IEnumerable<string> includes, params string[] flags)
    {
        try
        {
            foreach (var unit in new TranspilerDriver(Options(rootNamespace)).Transpile(files)) Write(dir, unit);
        }
        catch (TranspileException e)
        {
            bool notCSharp = e.Message.StartsWith("C# did not compile") || e.Message.StartsWith("Parse errors");
            return notCSharp ? "invalid: " + e.Message.Split('\n').Last().Trim() : "refused: " + e.Message.Split('\n')[0];
        }
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("CXX") ?? "g++") { RedirectStandardError = true };
        foreach (var arg in (string[])["-std=gnu++17", "-Wall", "-Werror", "-fno-exceptions", "-fno-rtti", "-fwrapv", "-funsigned-char", .. flags, "-I", dir])
            start.ArgumentList.Add(arg);
        foreach (var include in includes) { start.ArgumentList.Add("-I"); start.ArgumentList.Add(include); }
        foreach (var unit in Directory.GetFiles(dir, "*.cpp", SearchOption.AllDirectories)) start.ArgumentList.Add(unit);
        using var cxx = Process.Start(start)!;
        var said = cxx.StandardError.ReadToEnd();
        cxx.WaitForExit();
        return cxx.ExitCode == 0 ? "ok" : "gap: " + (said.Split('\n').FirstOrDefault(l => l.Contains("error:"))?.Trim() ?? $"exit {cxx.ExitCode} {said.Trim()}");
    }
}
