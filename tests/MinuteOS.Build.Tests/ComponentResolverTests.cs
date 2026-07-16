using MinuteOS.Build;

namespace MinuteOS.Build.Tests;

public class ComponentResolverTests : IDisposable
{
    private readonly string _tempDir;

    public ComponentResolverTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"minuteos-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    private void Component(string name, string yaml = "")
    {
        var dir = Path.Combine(_tempDir, "components", name);
        Directory.CreateDirectory(dir);
        if (yaml.Length > 0)
            File.WriteAllText(Path.Combine(dir, "component.yaml"), yaml);
    }

    private ComponentResolver Resolver() => new(new ProjectLayout(_tempDir));

    [Fact]
    public void Resolve_TransitiveRequires_DependenciesFirst()
    {
        Component("base");
        Component("io", "requires: [base]\n");
        Component("kernel", "requires: [io]\n");

        var resolved = Resolver().ResolveComponents(["kernel"]);

        Assert.Equal(["base", "io", "kernel"], resolved);
    }

    [Fact]
    public void Resolve_SharedDependency_ResolvesOnce()
    {
        Component("base");
        Component("a", "requires: [base]\n");
        Component("b", "requires: [base]\n");

        var resolved = Resolver().ResolveComponents(["a", "b"]);

        Assert.Equal(["base", "a", "b"], resolved);
    }

    [Fact]
    public void Resolve_Cycle_Throws()
    {
        Component("a", "requires: [b]\n");
        Component("b", "requires: [a]\n");

        var ex = Assert.Throws<InvalidOperationException>(() => Resolver().ResolveComponents(["a"]));
        Assert.Contains("Circular", ex.Message);
    }

    [Fact]
    public void Resolve_MissingComponent_ThrowsWithSearchRoots()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Resolver().ResolveComponents(["ghost"]));
        Assert.Contains("ghost", ex.Message);
        Assert.Contains("components/", ex.Message.Replace('\\', '/'));
    }

    [Fact]
    public void Resolve_NoManifest_IsAValidLeafComponent()
    {
        Component("plain");

        var resolver = Resolver();
        var resolved = resolver.ResolveComponents(["plain"]);

        Assert.Equal(["plain"], resolved);
        Assert.Equal("plain", resolver.ComponentMetadata["plain"].Name);
    }

    [Fact]
    public void Resolve_MetadataCarriesNativeAndSettings()
    {
        Component("kernel", "native: [native]\nsettings:\n  transpile.namespace: os\n");

        var resolver = Resolver();
        resolver.ResolveComponents(["kernel"]);
        var meta = resolver.ComponentMetadata["kernel"];

        Assert.Equal(["native"], meta.Native);
        Assert.Equal("os", meta.Settings!["transpile.namespace"]);
    }

    [Fact]
    public void Resolve_ProjectComponentShadowsLibComponent()
    {
        Component("kernel", "requires: []\n");
        var libDir = Path.Combine(_tempDir, "lib", "components", "kernel");
        Directory.CreateDirectory(libDir);
        File.WriteAllText(Path.Combine(libDir, "component.yaml"), "requires: [ghost-dep]\n");

        var resolver = Resolver();
        var resolved = resolver.ResolveComponents(["kernel"]);

        // the project-root component won: its (empty) requires were used
        Assert.Equal(["kernel"], resolved);
        Assert.Equal(Path.Combine(_tempDir, "components", "kernel"), resolver.ComponentMetadata["kernel"].ComponentDir);
    }
}
