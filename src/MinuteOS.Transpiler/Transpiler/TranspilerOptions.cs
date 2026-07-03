
namespace MinuteOS.Transpiler;

public class TranspilerOptions
{
    public bool HeaderOnly { get; set; }

    /// <summary>Emit #line directives so C++ diagnostics and debug info map back to
    /// the C# source (default on).</summary>
    public bool LineDirectives { get; set; } = true;
    public string? RootNamespace { get; set; }
    public TypeMap TypeMap { get; set; } = TypeMap.CreateDefault();

    /// <summary>Paths to reference assemblies (e.g. the generated minuteOS reference .dll).</summary>
    public List<string> ReferencePaths { get; set; } = new();
}
