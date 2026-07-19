// Allocation-free debug logging over ITM (docs/interpolated-strings.md). An
// interpolated string binds to DebugLine, and the transpiler expands its holes
// at compile time into the Append* calls below - each pushes straight to the
// stimulus port. There is no runtime format-string parse and no va_list: this
// is the v2 answer to 1.x's DBG()/vformat (base/debug.h), strictly less work at
// the call site. Formatting is deliberately minimal for the first cut: signed
// decimal, unsigned hex, char, bool, and a nested string.
using System.Runtime.CompilerServices;

[InterpolatedStringHandler]
public ref struct DebugLine
{
    // Roslyn passes the literal length and hole count it computed; nothing is
    // buffered, so neither is needed - each piece goes straight out.
    public DebugLine(int literalLength, int formattedCount) { }

    // A literal run. Roslyn's handler contract requires the C# parameter be
    // `string` (a ReadOnlySpan<char> parameter cannot take the string literals it
    // feeds); `string` lowers to the native ReadOnlySpan<char>, so the emitted
    // view is length-carrying and iterates by its own bounds - no const char*
    // override, no NUL walk.
    public void AppendLiteral(string s)
    {
        foreach (char c in s) Itm.Write((byte)c);
    }

    // Digit order is naturally reversed, so recurse on the high part first; depth
    // is bounded (<= 10 decimal / 8 hex digits for a 32-bit value).
    static void Dec(uint v) { if (v >= 10) Dec(v / 10); Itm.Write((byte)('0' + v % 10)); }
    static void Hex(uint v) { if (v >= 16) Hex(v >> 4); uint d = v & 0xF; Itm.Write((byte)(d < 10 ? '0' + d : 'a' + (d - 10))); }

    public void AppendFormatted(int value)
    {
        if (value < 0) { Itm.Write((byte)'-'); Dec((uint)(-value)); } else Dec((uint)value);
    }
    public void AppendFormatted(uint value) { Hex(value); }
    public void AppendFormatted(char value) { Itm.Write((byte)value); }
    // Kept as two calls, not a `? :` - a ternary of two string literals decays to
    // const char*, which is not the array-ref shape the span literal ctor binds.
    public void AppendFormatted(bool value) { if (value) AppendLiteral("true"); else AppendLiteral("false"); }
    public void AppendFormatted(string value) { AppendLiteral(value); }
}

//! The debug logging front door. `Debug.Line($"...")` emits the formatted line
//! plus a terminating newline; `Debug.Write($"...")` omits the newline. The
//! interpolation is fully expanded before the method body runs, so the body only
//! adds the terminator.
public static class Debug
{
    public static void Line(DebugLine line) { Itm.Write((byte)'\n'); }
    public static void Write(DebugLine line) { }
}
