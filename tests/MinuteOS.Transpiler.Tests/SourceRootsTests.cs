using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class SourceRootsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("srcroots").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Make(string relative)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// test");
        return path;
    }

    [Fact]
    public void MultipleRoots_RelativePathsPerRoot()
    {
        Make("os/kernel/Kernel.cs");
        Make("os/boot/Startup.cs");
        Make("app/Program.cs");

        var files = SourceRoots.Collect([Path.Combine(_dir, "os"), Path.Combine(_dir, "app")]);

        Assert.Equal(
            ["boot/Startup.cs", "kernel/Kernel.cs", "Program.cs"],
            files.Select(f => f.RelativePath.Replace('\\', '/')));
    }

    [Fact]
    public void DuplicateRelativePath_AcrossRoots_Throws()
    {
        Make("a/Program.cs");
        Make("b/Program.cs");

        var ex = Assert.Throws<InvalidOperationException>(
            () => SourceRoots.Collect([Path.Combine(_dir, "a"), Path.Combine(_dir, "b")]));
        Assert.Contains("Program.cs", ex.Message);
    }

    [Fact]
    public void FileRoot_MapsToItsOwnName()
    {
        var file = Make("single/Only.cs");
        var files = SourceRoots.Collect([file]);
        Assert.Equal([("Only.cs")], files.Select(f => f.RelativePath));
    }

    [Fact]
    public void MissingRoot_Throws()
    {
        Assert.Throws<FileNotFoundException>(
            () => SourceRoots.Collect([Path.Combine(_dir, "nope")]));
    }
}
