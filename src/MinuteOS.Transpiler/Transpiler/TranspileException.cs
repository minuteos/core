namespace MinuteOS.Transpiler;

public class TranspileException : Exception
{
    public TranspileException(string message) : base(message) { }
    public TranspileException(string message, Exception inner) : base(message, inner) { }
}
