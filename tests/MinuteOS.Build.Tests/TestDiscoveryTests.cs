using MinuteOS.Build;

namespace MinuteOS.Build.Tests;

public class TestDiscoveryTests : IDisposable
{
    private readonly string _tempDir;

    public TestDiscoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"minuteos-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    private void WriteSource(string relativePath)
    {
        var path = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// test\n");
    }

    private (string, string) Root(string component) => (Path.Combine(_tempDir, "components", component), component);

    [Fact]
    public void Discover_ComponentRoot_FindsSuite()
    {
        WriteSource("components/base/tests/sanity/sanity.cpp");

        var suites = new TestDiscovery().Discover([Root("base")]);

        Assert.Single(suites);
        Assert.Equal("base", suites[0].Component);
        Assert.Equal("sanity", suites[0].Name);
        Assert.Equal("base/sanity", suites[0].Id);
    }

    [Fact]
    public void Discover_CsSuites_AreFound()
    {
        WriteSource("components/kernel/tests/sched/sched.cs");

        var suites = new TestDiscovery().Discover([Root("kernel")]);

        Assert.Single(suites);
        Assert.Equal("kernel/sched", suites[0].Id);
    }

    [Fact]
    public void Discover_NestedTestsDir_DerivesSubpathId()
    {
        WriteSource("components/sensors/environment/tests/basic/basic.cpp");

        var suites = new TestDiscovery().Discover([Root("sensors")]);

        Assert.Single(suites);
        Assert.Equal("sensors/environment", suites[0].Component);
        Assert.Equal("basic", suites[0].Name);
    }

    [Fact]
    public void Discover_MultipleSuitesAcrossComponents_AllFound()
    {
        WriteSource("components/base/tests/sanity/a.cpp");
        WriteSource("components/base/tests/edge/b.cpp");
        WriteSource("components/kernel/tests/sched/c.cpp");

        var suites = new TestDiscovery().Discover([Root("base"), Root("kernel")]);

        Assert.Equal(3, suites.Count);
        Assert.Contains(suites, s => s.Id == "base/sanity");
        Assert.Contains(suites, s => s.Id == "base/edge");
        Assert.Contains(suites, s => s.Id == "kernel/sched");
    }

    [Fact]
    public void Discover_EmptySuiteDir_Ignored()
    {
        // tests/empty/ exists but has no source files
        Directory.CreateDirectory(Path.Combine(_tempDir, "components/base/tests/empty"));
        WriteSource("components/base/tests/real/real.cpp");

        var suites = new TestDiscovery().Discover([Root("base")]);

        Assert.Single(suites);
        Assert.Equal("real", suites[0].Name);
    }

    [Fact]
    public void Discover_ComponentFilter_LimitsResults()
    {
        WriteSource("components/base/tests/sanity/a.cpp");
        WriteSource("components/kernel/tests/sched/c.cpp");

        var suites = new TestDiscovery().Discover([Root("base"), Root("kernel")], ["base"]);

        Assert.Single(suites);
        Assert.Equal("base", suites[0].Component);
    }

    [Fact]
    public void Discover_NoTests_ReturnsEmpty()
    {
        WriteSource("components/base/base.cpp");

        var suites = new TestDiscovery().Discover([Root("base")]);

        Assert.Empty(suites);
    }
}
