using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace MinuteOS.Build;

/// <summary>
/// The manifest at a package's well-defined root (package.yaml beside
/// components/ and targets/). Names the package - which lets the driver skip
/// an implicit package when the project itself IS that package - and is where
/// version/publishing metadata will live.
/// </summary>
[YamlSerializable]
public class PackageManifest
{
    public const string FileName = "package.yaml";

    /// <summary>The package name (what projects reference in <c>packages:</c>).</summary>
    public string? Name { get; set; }

    private static readonly IDeserializer Deserializer = new StaticDeserializerBuilder(new YamlContext())
        .WithNamingConvention(HyphenatedNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    public static PackageManifest? TryLoad(string dir)
    {
        var path = Path.Combine(dir, FileName);
        if (!File.Exists(path))
            return null;
        return Deserializer.Deserialize<PackageManifest>(File.ReadAllText(path));
    }
}
