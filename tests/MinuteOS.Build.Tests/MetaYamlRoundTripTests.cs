using MinuteOS.Build;

namespace MinuteOS.Build.Tests;

public class MetaYamlRoundTripTests : IDisposable
{
    private readonly string _tempDir;

    public MetaYamlRoundTripTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"minuteos-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    [Fact]
    public void TargetMeta_RoundTrips_ThroughYaml()
    {
        var meta = new TargetMeta
        {
            Requires = ["cortex-m3"],
            Components = ["platform-emu"],
            Settings = new Dictionary<string, object>
            {
                ["gcc.toolchain-prefix"] = "arm-none-eabi-",
                ["gcc.arch-flags"] = new List<string> { "-mcpu=cortex-m3", "-mthumb" },
                ["gcc.primary-ext"] = ".axf",
            },
        };

        var dir = Path.Combine(_tempDir, "board");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, TargetMeta.FileName), meta.ToYaml());

        var loaded = TargetMeta.TryLoad(dir, "board");

        Assert.NotNull(loaded);
        Assert.Equal(["cortex-m3"], loaded.Requires);
        Assert.Equal(["platform-emu"], loaded.Components);
        Assert.NotNull(loaded.Settings);
        Assert.Equal("arm-none-eabi-", loaded.Settings["gcc.toolchain-prefix"]);
        Assert.Equal(".axf", loaded.Settings["gcc.primary-ext"]);
        // Round-trip is stable (settings survive serialize -> reload).
        Assert.Equal(meta.ToYaml(), loaded.ToYaml());
    }

    [Fact]
    public void ComponentMeta_RoundTrips_ThroughYaml()
    {
        var meta = new ComponentMeta
        {
            Requires = ["base"],
            Native = ["native"],
            Settings = new Dictionary<string, object>
            {
                ["transpile.async-include"] = "minuteos/async.h",
            },
        };

        var dir = Path.Combine(_tempDir, "kernel");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ComponentMeta.FileName), meta.ToYaml());

        var loaded = ComponentMeta.TryLoad(dir, "kernel");

        Assert.NotNull(loaded);
        Assert.Equal(["base"], loaded.Requires);
        Assert.Equal(["native"], loaded.Native);
        Assert.Equal("minuteos/async.h", loaded.Settings!["transpile.async-include"]);
    }

    [Fact]
    public void TargetMeta_SettingsMap_RoundTrips()
    {
        var meta = new TargetMeta
        {
            Requires = ["cortex-m"],
            Settings = new Dictionary<string, object>
            {
                ["gcc.toolchain-prefix"] = "arm-none-eabi-",
                ["gcc.arch-flags"] = new List<string> { "-mcpu=cortex-m3", "-mthumb" },
                ["gcc.ld-script"] = "lm3s.ld",
            },
        };

        var dir = Path.Combine(_tempDir, "t");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, TargetMeta.FileName), meta.ToYaml());

        var loaded = TargetMeta.TryLoad(dir, "t");
        Assert.NotNull(loaded);
        Assert.NotNull(loaded.Settings);
        Assert.Equal("arm-none-eabi-", loaded.Settings["gcc.toolchain-prefix"]);
        Assert.Equal("lm3s.ld", loaded.Settings["gcc.ld-script"]);
        var arch = Assert.IsAssignableFrom<System.Collections.IEnumerable>(loaded.Settings["gcc.arch-flags"]);
        Assert.Contains("-mthumb", arch.Cast<object>().Select(o => o.ToString()));
    }
}
