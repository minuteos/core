using MinuteOS.Build;

namespace MinuteOS.Build.Tests;

public class ProjectLayoutTests : IDisposable
{
    private readonly string _tempDir;

    public ProjectLayoutTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"minuteos-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    private void CreateDir(string relativePath)
        => Directory.CreateDirectory(Path.Combine(_tempDir, relativePath));

    private void WriteFile(string relativePath, string content)
    {
        var path = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void Constructor_FindsLibRoots()
    {
        CreateDir("lib");
        CreateDir("lib-arm");
        CreateDir("not-a-lib");

        var layout = new ProjectLayout(_tempDir);

        Assert.Equal(2, layout.LibRoots.Count);
        Assert.Contains(layout.LibRoots, r => r.EndsWith("lib"));
        Assert.Contains(layout.LibRoots, r => r.EndsWith("lib-arm"));
    }

    [Fact]
    public void Constructor_ExtraLibRoots_AreSearched()
    {
        var external = Path.Combine(_tempDir, "elsewhere", "core");
        Directory.CreateDirectory(Path.Combine(external, "components", "kernel"));

        var layout = new ProjectLayout(_tempDir, extraLibRoots: [external]);

        Assert.Contains(external, layout.LibRoots);
        Assert.Equal(Path.Combine(external, "components", "kernel"), layout.FindComponentDir("kernel"));
    }

    [Fact]
    public void FindComponentDir_ProjectRootWinsOverLibs()
    {
        CreateDir("components/kernel");
        CreateDir("lib/components/kernel");

        var layout = new ProjectLayout(_tempDir);

        Assert.Equal(Path.Combine(_tempDir, "components", "kernel"), layout.FindComponentDir("kernel"));
    }

    [Fact]
    public void FindComponentDir_FallsBackToLibRoots_NullWhenAbsent()
    {
        CreateDir("lib/components/io");

        var layout = new ProjectLayout(_tempDir);

        Assert.Equal(Path.Combine(_tempDir, "lib", "components", "io"), layout.FindComponentDir("io"));
        Assert.Null(layout.FindComponentDir("nope"));
    }

    [Fact]
    public void ResolveTargetChain_ParentsFirst_WithMeta()
    {
        WriteFile("targets/cortex-m/target.yaml", "settings:\n  gcc.toolchain-prefix: arm-none-eabi-\n");
        WriteFile("targets/cortex-m3/target.yaml", "requires: [cortex-m]\n");
        WriteFile("targets/board/target.yaml", "requires: [cortex-m3]\n");

        var layout = new ProjectLayout(_tempDir);
        var chain = layout.ResolveTargetChain("board", out var meta);

        Assert.Equal(["cortex-m", "cortex-m3", "board"], chain);
        Assert.Equal("arm-none-eabi-", meta["cortex-m"].Settings!["gcc.toolchain-prefix"]);
    }

    [Fact]
    public void ResolveTargetChain_MissingTargetDir_IsAPureMarker()
    {
        var layout = new ProjectLayout(_tempDir);
        var chain = layout.ResolveTargetChain("host", out var meta);

        Assert.Equal(["host"], chain);
        Assert.Empty(meta);
        Assert.Null(layout.FindTargetDir("host"));
    }

    [Fact]
    public void ResolveTargetChain_NoAllPseudoTarget()
    {
        WriteFile("targets/host/target.yaml", "");
        var layout = new ProjectLayout(_tempDir);
        var chain = layout.ResolveTargetChain("host", out _);

        Assert.DoesNotContain("all", chain);
    }

    [Fact]
    public void ResolveTargetChain_DiamondResolvesOnce()
    {
        WriteFile("targets/base/target.yaml", "");
        WriteFile("targets/left/target.yaml", "requires: [base]\n");
        WriteFile("targets/right/target.yaml", "requires: [base]\n");
        WriteFile("targets/top/target.yaml", "requires: [left, right]\n");

        var layout = new ProjectLayout(_tempDir);
        var chain = layout.ResolveTargetChain("top", out _);

        Assert.Equal(["base", "left", "right", "top"], chain);
    }

    [Fact]
    public void ResolveTargetChain_ExtraTargets_AppendAfterPrimary()
    {
        WriteFile("targets/host/target.yaml", "");
        WriteFile("targets/test/target.yaml", "");

        var layout = new ProjectLayout(_tempDir);
        var chain = layout.ResolveTargetChain("host", ["test"], out _);

        Assert.Equal(["host", "test"], chain);
    }

    [Fact]
    public void FindTargetDir_ProjectRootWinsOverLibs()
    {
        CreateDir("targets/cortex-m");
        CreateDir("lib/targets/cortex-m");

        var layout = new ProjectLayout(_tempDir);

        Assert.Equal(Path.Combine(_tempDir, "targets", "cortex-m"), layout.FindTargetDir("cortex-m"));
    }

    [Fact]
    public void Name_DefaultsToDirectoryName_AndCanBeOverridden()
    {
        Assert.Equal(Path.GetFileName(_tempDir), new ProjectLayout(_tempDir).Name);
        Assert.Equal("custom", new ProjectLayout(_tempDir, "custom").Name);
    }
}
