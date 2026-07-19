// The byte-oriented helpers of the lib's Span/Buffer, ported as C# 14 extension
// members on ReadOnlySpan<byte> (a Span<byte> is-a ReadOnlySpan<byte>, so they apply
// to both). This is where the domain surface lives - .NET keeps the same split
// (MemoryExtensions, BinaryPrimitives). Formatting stays out for now (it needs the
// native format floor).
using System;

public static class ByteSpanExtensions
{
    extension(ReadOnlySpan<byte> s)
    {
        // --- fixed-width integer decode (little / big endian) ---

        public byte ReadUInt8(byte def = 0) => s.Length < 1 ? def : s[0];
        public sbyte ReadInt8(sbyte def = 0) => s.Length < 1 ? def : (sbyte)s[0];

        public ushort ReadUIntLE16(ushort def = 0) => s.Length < 2 ? def : (ushort)(s[0] | s[1] << 8);
        public uint ReadUIntLE24(uint def = 0) => s.Length < 3 ? def : (uint)(s[0] | s[1] << 8 | s[2] << 16);
        public uint ReadUIntLE32(uint def = 0) => s.Length < 4 ? def : (uint)(s[0] | s[1] << 8 | s[2] << 16 | s[3] << 24);

        public ushort ReadUIntBE16(ushort def = 0) => s.Length < 2 ? def : (ushort)(s[0] << 8 | s[1]);
        public uint ReadUIntBE24(uint def = 0) => s.Length < 3 ? def : (uint)(s[0] << 16 | s[1] << 8 | s[2]);
        public uint ReadUIntBE32(uint def = 0) => s.Length < 4 ? def : (uint)(s[0] << 24 | s[1] << 16 | s[2] << 8 | s[3]);

        public short ReadIntLE16(short def = 0) => s.Length < 2 ? def : (short)s.ReadUIntLE16();
        public int ReadIntLE32(int def = 0) => s.Length < 4 ? def : (int)s.ReadUIntLE32();
        public short ReadIntBE16(short def = 0) => s.Length < 2 ? def : (short)s.ReadUIntBE16();
        public int ReadIntBE32(int def = 0) => s.Length < 4 ? def : (int)s.ReadUIntBE32();

        // --- content predicates ---

        public bool IsAll(byte value)
        {
            for (nuint i = 0; i < s.Length; i++) if (s[i] != value) return false;
            return true;
        }
        public bool IsAllZeroes => s.IsAll(0);
        public bool IsAllOnes => s.IsAll(0xFF);

        // --- comparison / search ---

        public bool SequenceEqual(ReadOnlySpan<byte> other)
        {
            if (s.Length != other.Length) return false;
            for (nuint i = 0; i < s.Length; i++) if (s[i] != other[i]) return false;
            return true;
        }

        public int CompareTo(ReadOnlySpan<byte> other)
        {
            nuint n = s.Length < other.Length ? s.Length : other.Length;
            for (nuint i = 0; i < n; i++) { int d = s[i] - other[i]; if (d != 0) return d; }
            return (int)s.Length - (int)other.Length;
        }

        public bool Contains(byte value) => s.IndexOf(value) >= 0;

        public nint IndexOf(byte value)
        {
            for (nuint i = 0; i < s.Length; i++) if (s[i] == value) return (nint)i;
            return -1;
        }

        // --- tokenizing ---
        // A ReadOnlySpan<byte> is a reference type to C#, so the receiver cannot advance in
        // place (no `this ref`); the remainder is yielded through an out parameter.
        // Idiom: while (s.Length > 0) { var part = s.Consume(';', out s); ... }

        // The part before the separator; rest is what follows it. When the separator is
        // absent, the result is empty and rest is the whole span (unconsumed).
        public ReadOnlySpan<byte> Split(char separator, out ReadOnlySpan<byte> rest)
        {
            for (nuint i = 0; i < s.Length; i++)
                if (s[i] == separator) { rest = s.Slice(i + 1); return s.Slice(0, i); }
            rest = s;
            return ReadOnlySpan<byte>.Empty;
        }

        // The part after the last separator; rest is what precedes it. When the
        // separator is absent, the result is empty and rest is the whole span.
        public ReadOnlySpan<byte> SplitRight(char separator, out ReadOnlySpan<byte> rest)
        {
            for (nuint i = s.Length; i > 0; i--)
                if (s[i - 1] == separator) { rest = s.Slice(0, i - 1); return s.Slice(i); }
            rest = s;
            return ReadOnlySpan<byte>.Empty;
        }

        // The part up to the separator, or the whole span when absent; rest is the
        // remainder after the separator (empty when absent). Drives a loop over parts.
        public ReadOnlySpan<byte> Consume(char separator, out ReadOnlySpan<byte> rest)
        {
            for (nuint i = 0; i < s.Length; i++)
                if (s[i] == separator) { rest = s.Slice(i + 1); return s.Slice(0, i); }
            rest = ReadOnlySpan<byte>.Empty;
            return s;
        }

        // --- ASCII integer parsing ---

        // Parses a signed integer in the given radix; leading whitespace and an
        // optional sign are skipped. Returns def when no digit is found.
        public int ParseInt(int def = 0, uint radix = 10)
        {
            nuint i = 0;
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t')) i++;
            bool neg = false;
            if (i < s.Length && (s[i] == '+' || s[i] == '-')) { neg = s[i] == '-'; i++; }
            bool any = false;
            int v = 0;
            for (; i < s.Length; i++)
            {
                int d = Digit(s[i]);
                if (d < 0 || (uint)d >= radix) break;
                v = v * (int)radix + d;
                any = true;
            }
            return any ? (neg ? -v : v) : def;
        }

        public uint ParseHex(uint def = 0) => (uint)s.ParseInt((int)def, 16);
    }

    private static int Digit(byte c)
        => c >= '0' && c <= '9' ? c - '0'
         : c >= 'a' && c <= 'z' ? c - 'a' + 10
         : c >= 'A' && c <= 'Z' ? c - 'A' + 10
         : -1;
}
