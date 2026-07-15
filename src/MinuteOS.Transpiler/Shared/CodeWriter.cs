using System.Text;

namespace MinuteOS.Transpiler;

/// <summary>
/// A small indentation-aware sink for the code generators: one indent discipline,
/// scoped brace blocks, and blank-line control, instead of every emitter hand-rolling
/// a StringBuilder plus baked-in spaces. Output is produced through
/// <see cref="StringBuilder.AppendLine(string)"/> with a four-space indent, so a
/// generator migrated to it stays byte-identical to the hand-written form.
///
/// It is deliberately not <c>System.CodeDom.Compiler.IndentedTextWriter</c>: the async
/// state machine writes into per-state buffers out of order, which needs a sink the
/// caller can redirect (see <see cref="Retarget"/>), and exact whitespace control.
/// </summary>
public sealed class CodeWriter
{
    private StringBuilder _sb;
    private int _indent;

    public CodeWriter(StringBuilder? target = null) => _sb = target ?? new StringBuilder();

    public int Indent => _indent;

    /// <summary>An indented line. An empty line carries no indentation.</summary>
    public CodeWriter Line(string text)
    {
        if (text.Length > 0 && _indent > 0) _sb.Append(new string(' ', _indent * 4));
        _sb.AppendLine(text);
        return this;
    }

    /// <summary>A blank line (never indented).</summary>
    public CodeWriter Blank()
    {
        _sb.AppendLine();
        return this;
    }

    /// <summary>Opens `header` then `{`, indents one level, and on dispose de-indents
    /// and writes the closer (`}` by default; pass `};` for a braced initializer).
    /// Use with `using` so the block always balances:
    /// <code>using (w.Block("if (x)")) w.Line("y();");</code></summary>
    public IDisposable Block(string header, string close = "}")
    {
        Line(header);
        Line("{");
        _indent++;
        return new Scope(this, close);
    }

    /// <summary>Indents one level for the lifetime of the returned scope, with no
    /// braces (a bare indented run, e.g. a switch section).</summary>
    public IDisposable Indented()
    {
        _indent++;
        return new Scope(this, null);
    }

    /// <summary>Redirects subsequent output to another buffer (and returns the
    /// previous one), for emitters that fill several buffers - the async state
    /// machine routes each state's lines this way.</summary>
    public StringBuilder Retarget(StringBuilder target)
    {
        var prev = _sb;
        _sb = target;
        return prev;
    }

    public override string ToString() => _sb.ToString();

    private sealed class Scope(CodeWriter w, string? close) : IDisposable
    {
        public void Dispose()
        {
            w._indent--;
            if (close != null) w.Line(close);
        }
    }
}
