using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class ShapeTests
{
    [Fact]
    public void Shapes_BehaveAsRecorded() => RowGate.Check("Shapes", ["ok", "refused"], "gap", RowGate.Marker, (work, own) =>
    {
        // async code includes the kernel's own headers; the startup code calls a program's entry
        var kernel = SourceRoots.Collect([Path.Combine(RowGate.Root, "components")])
            .Select(f => new SourceFile(f.RelativePath, File.ReadAllText(f.FullPath)))
            .Append(new SourceFile("Program.cs", "public static class Program { public static void Main() { } }")).ToList();
        foreach (var unit in new TranspilerDriver(RowGate.Options("os")).Transpile(kernel))
            RowGate.Write(Path.Combine(work, "kernel"), unit);
        var includes = RowGate.Natives.Append(Path.Combine(work, "kernel")).Append(own).ToList();
        return (source, dir) => RowGate.Compiles([new SourceFile("W.cs", source)], null, dir, includes, "-fsyntax-only");
    });
}
