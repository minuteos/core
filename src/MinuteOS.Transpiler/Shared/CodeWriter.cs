using System.Text;

namespace MinuteOS.Transpiler;

/// <summary>
/// A small indentation-aware sink for the code generators: one indent discipline,
/// scoped brace blocks, and blank-line control, instead of every emitter hand-rolling
/// a StringBuilder plus baked-in spaces. <see cref="Line"/> prepends the current indent
/// exactly like the base generator's WriteLine (an empty line included), so a generator
/// migrated to it stays byte-identical to the hand-written form.
///
/// It is deliberately not <c>System.CodeDom.Compiler.IndentedTextWriter</c>: that writer
/// tracks indentation lazily and normalizes whitespace, whereas the generators need exact
/// control - a blank line carries no indentation (<see cref="Blank"/>), and brace blocks
/// always balance via <c>using</c>.
/// </summary>
public sealed class CodeWriter
{
    private readonly StringBuilder _sb;
    private int _indent;

    public CodeWriter(StringBuilder? target = null) => _sb = target ?? new StringBuilder();

    /// <summary>An indented line (indented even when empty, matching the base
    /// generator's WriteLine); use <see cref="Blank"/> for an unindented blank line.</summary>
    public CodeWriter Line(string text)
    {
        if (_indent > 0) _sb.Append(new string(' ', _indent * 4));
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

    public override string ToString() => _sb.ToString();

    private sealed class Scope(CodeWriter w, string close) : IDisposable
    {
        public void Dispose()
        {
            w._indent--;
            w.Line(close);
        }
    }
}
