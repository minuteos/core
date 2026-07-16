using Microsoft.Extensions.Logging.Abstractions;
using MinuteOS.Build;

namespace MinuteOS.Build.Tests;

/// <summary>
/// Covers name+sources dependency declaration, locator parsing, cache-dir
/// resolution, the frozen/lock flow, and the sparse partial fetch (only the
/// package root of a repository is downloaded).
/// </summary>
public class DependencyTests : IDisposable
{
    private readonly string _root;

    public DependencyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"minuteos-dep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("MINUTEOS_CACHE", null);
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private ProjectConfig Load(string yaml)
    {
        File.WriteAllText(Path.Combine(_root, "minuteos.yaml"), yaml);
        return ProjectConfig.Load(_root);
    }

    [Fact]
    public void Packages_NamesAndSources_ParseFromYaml()
    {
        var project = Load("""
            name: p
            packages: [core, lib]
            sources:
              core: github:minuteos/core@main
            configurations:
              host:
                targets: [host]
            """);

        Assert.Equal(["core", "lib"], project.Packages);
        Assert.Equal("github:minuteos/core@main", project.Sources!["core"]);
    }

    [Fact]
    public void EffectivePackages_CoreIsImplicit_FirstAndNotDuplicated()
    {
        var project = Load("name: p\npackages: [lib]\nconfigurations:\n  host:\n    targets: [host]\n");
        Assert.Equal(["core", "lib"], project.EffectivePackages(_root));

        // explicitly declared core keeps its declared position, no duplicate
        var declared = Load("name: p\npackages: [lib, core]\nconfigurations:\n  host:\n    targets: [host]\n");
        Assert.Equal(["lib", "core"], declared.EffectivePackages(_root));
    }

    [Fact]
    public void EffectivePackages_CoreOptOut_ViaSourcesNone()
    {
        var project = Load("name: p\nsources:\n  core: none\nconfigurations:\n  host:\n    targets: [host]\n");
        Assert.Empty(project.EffectivePackages(_root));
    }

    [Fact]
    public void EffectivePackages_SelfPackage_IsSkipped()
    {
        // a project that IS the core package (its package.yaml claims the name)
        File.WriteAllText(Path.Combine(_root, "package.yaml"), "name: core\n");
        var project = Load("name: p\nconfigurations:\n  host:\n    targets: [host]\n");
        Assert.Empty(project.EffectivePackages(_root));
    }

    [Fact]
    public void DefaultSources_ResolveCoreToGitHub()
    {
        var dep = DependencySource.Resolve("core", null);
        Assert.Equal(DependencyKind.Git, dep.Kind);
        Assert.Equal("https://github.com/minuteos/core", dep.Url);
        Assert.Null(dep.Ref);   // HEAD -> default branch, pinned by the lock

        // the project sources map overrides the built-in default
        var local = DependencySource.Resolve("core", new Dictionary<string, string> { ["core"] = "../core" });
        Assert.Equal(DependencyKind.Path, local.Kind);
    }

    [Theory]
    [InlineData("github:minuteos/core@main", DependencyKind.Git, "https://github.com/minuteos/core", "main")]
    [InlineData("github:minuteos/core", DependencyKind.Git, "https://github.com/minuteos/core", null)]
    [InlineData("github:minuteos/core@0a1b2c3d", DependencyKind.Git, "https://github.com/minuteos/core", "0a1b2c3d")]
    [InlineData("git:https://host/x/lib@v1.2", DependencyKind.Git, "https://host/x/lib", "v1.2")]
    [InlineData("git:git@host:x/lib.git@main", DependencyKind.Git, "git@host:x/lib.git", "main")]  // ssh @ survives
    [InlineData("git:git@host:x/lib.git", DependencyKind.Git, "git@host:x/lib.git", null)]
    [InlineData("../shared/lib", DependencyKind.Path, null, null)]
    public void Locators_Parse(string locator, DependencyKind kind, string? url, string? @ref)
    {
        var dep = DependencySource.Resolve("d", new Dictionary<string, string> { ["d"] = locator });
        Assert.Equal(kind, dep.Kind);
        Assert.Equal(url, dep.Url);
        Assert.Equal(@ref, dep.Ref);
        if (kind == DependencyKind.Path)
            Assert.Equal(locator, dep.Path);
    }

    [Fact]
    public void UnmappedName_IsImplicitPathDependency()
    {
        var dep = DependencySource.Resolve("lib", null);
        Assert.Equal(DependencyKind.Path, dep.Kind);
        Assert.Equal("lib", dep.Path);
    }

    [Theory]
    [InlineData("0a1b2c3d", true)]                                 // short sha
    [InlineData("0123456789abcdef0123456789abcdef01234567", true)] // full sha
    [InlineData("main", false)]
    [InlineData("v1.2.3", false)]
    [InlineData(null, false)]                                      // default HEAD
    public void RefIsCommit_ClassifiesRefs(string? @ref, bool isCommit)
    {
        var dep = new DependencySource { Name = "l", Kind = DependencyKind.Git, Url = "u", Ref = @ref };
        Assert.Equal(isCommit, dep.RefIsCommit);
    }

    [Fact]
    public void ResolveDir_ByKind()
    {
        // path: explicit dir, or the name as the dir (a submodule).
        Assert.Equal(Path.GetFullPath("/proj/../shared/lib"),
            DependencyRestorer.ResolveDir(DependencySource.Resolve("lib",
                new Dictionary<string, string> { ["lib"] = "../shared/lib" }), "/proj"));
        Assert.Equal(Path.Combine(Path.GetFullPath("/proj"), "lib"),
            DependencyRestorer.ResolveDir(DependencySource.Resolve("lib", null), "/proj"));

        // git pinned to a commit: cache keyed by the commit, no lock needed.
        var srcs = new Dictionary<string, string> { ["lib"] = "github:x/lib@abc1234" };
        var pinned = DependencyRestorer.ResolveDir(DependencySource.Resolve("lib", srcs), _root);
        Assert.StartsWith(DependencyRestorer.CacheRoot, pinned);
        Assert.EndsWith(Path.Combine("lib", "abc1234"), pinned);

        // git on a branch: unresolved until restore writes the lock...
        srcs["lib"] = "github:x/lib@main";
        Assert.EndsWith("_unresolved_", DependencyRestorer.ResolveDir(DependencySource.Resolve("lib", srcs), _root));

        // ...then resolves through the locked commit.
        File.WriteAllText(Path.Combine(_root, DependencyLock.FileName), "lib: fedcba9876543210\n");
        Assert.EndsWith(Path.Combine("lib", "fedcba9876543210"),
            DependencyRestorer.ResolveDir(DependencySource.Resolve("lib", srcs), _root));
    }

    [Fact]
    public async Task Frozen_FailsOnUnlockedMutableRef_UsesLockOtherwise()
    {
        var cache = Path.Combine(_root, "cache");
        Environment.SetEnvironmentVariable("MINUTEOS_CACHE", cache);
        var project = Load("""
            name: p
            packages: [lib]
            sources:
              core: none
              lib: git:https://example.invalid/lib@main
            configurations:
              host:
                targets: [host]
            """);

        // No lock entry: frozen restore must fail without touching the network.
        var results = await DependencyRestorer.RestoreAsync(project, _root, NullLogger.Instance, CancellationToken.None, frozen: true);
        var r = Assert.Single(results);
        Assert.False(r.Ok);
        Assert.Contains("not locked", r.Status);

        // Locked + cached: frozen restore succeeds offline.
        File.WriteAllText(Path.Combine(_root, DependencyLock.FileName), "lib: abc1234def5678\n");
        var dir = Path.Combine(cache, "lib", "abc1234def5678");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "marker"), "");

        results = await DependencyRestorer.RestoreAsync(project, _root, NullLogger.Instance, CancellationToken.None, frozen: true);
        r = Assert.Single(results);
        Assert.True(r.Ok, r.Status);
        Assert.Contains("frozen", r.Status);
    }

    [Fact]
    public async Task Restore_Git_SparseFetchesOnlyThePackageRoot()
    {
        // A local "package repo": components/ + targets/ (the package root) plus
        // a big src/ tree that must NOT be fetched.
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "components", "kernel"));
        Directory.CreateDirectory(Path.Combine(repo, "targets", "host"));
        Directory.CreateDirectory(Path.Combine(repo, "src", "tool"));
        File.WriteAllText(Path.Combine(repo, "components", "kernel", "Kernel.cs"), "// k\n");
        File.WriteAllText(Path.Combine(repo, "targets", "host", "target.yaml"), "");
        File.WriteAllText(Path.Combine(repo, "src", "tool", "Big.cs"), new string('x', 256 * 1024));

        await Git(repo, "init", "-q", "-b", "main");
        await Git(repo, "config", "user.email", "t@t");
        await Git(repo, "config", "user.name", "t");
        await Git(repo, "config", "uploadpack.allowFilter", "true");
        await Git(repo, "add", "-A");
        await Git(repo, "commit", "-q", "-m", "pkg");

        var cache = Path.Combine(_root, "cache");
        Environment.SetEnvironmentVariable("MINUTEOS_CACHE", cache);
        var project = Load($"""
            name: p
            packages: [pkg]
            sources:
              core: none
              pkg: git:file://{repo.Replace('\\', '/')}@main
            configurations:
              host:
                targets: [host]
            """);

        var results = await DependencyRestorer.RestoreAsync(project, _root, NullLogger.Instance, CancellationToken.None);
        var r = Assert.Single(results);
        Assert.True(r.Ok, r.Status);

        var dir = DependencyRestorer.ResolveDir(DependencySource.Resolve("pkg", project.Sources), _root);
        // the package root is present and usable as a lib root...
        Assert.True(File.Exists(Path.Combine(dir, "components", "kernel", "Kernel.cs")));
        Assert.True(File.Exists(Path.Combine(dir, "targets", "host", "target.yaml")));
        // ...and the non-package tree was neither checked out nor its blob fetched
        Assert.False(Directory.Exists(Path.Combine(dir, "src")));
        var packSize = new DirectoryInfo(Path.Combine(dir, ".git")).EnumerateFiles("*", SearchOption.AllDirectories)
            .Sum(f => f.Length);
        Assert.True(packSize < 128 * 1024, $"object store too big ({packSize} B) - the src/ blob leaked in");

        // second restore: cached, offline
        results = await DependencyRestorer.RestoreAsync(project, _root, NullLogger.Instance, CancellationToken.None);
        Assert.Contains("cached", Assert.Single(results).Status);
    }

    private static async Task Git(string cwd, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        await p.WaitForExitAsync();
        Assert.Equal(0, p.ExitCode);
    }
}
