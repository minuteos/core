namespace MinuteOS.Transpiler;

public class TranspileResult
{
    public List<OutputFile> OutputFiles { get; } = new();
}

public class OutputFile
{
    public required string RelativePath { get; init; }
    public required string Content { get; init; }
}
