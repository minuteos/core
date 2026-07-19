using MinuteOS.Attributes;

// The members are `extern` - resolved by the transpiler to the native template, not
// by a runtime - so silence CS0626 (which expects a [DllImport] the OS has no use for).
#pragma warning disable CS0626

// System.Span<T> / System.ReadOnlySpan<T> - the .NET span pair, spelled with the
// real BCL names (in namespace System) so ported code reads as ordinary C# and our
// stub shadows the framework types (CS0436, ours win). These are [CppName] stubs:
// never emitted, they front the native floor (native/base/Span.h) which holds the
// actual T* + length. The native definition is why the pair needs no `unmanaged`
// constraint (a T* cannot be spelled in C# for a managed T) - a Span<SomeValueClass>
// is fine. Span<T> derives from ReadOnlySpan<T>: the derived->base reference
// conversion is what makes a read-only extension callable on a writable span, so a
// helper is declared once on ReadOnlySpan<T> and covers both. Members are `extern`:
// there is no C# body, the transpiler resolves them to the native template.
namespace System
{
    [CppName("ReadOnlySpan"), Include("base/Span.h")]
    public unsafe class ReadOnlySpan<T>
    {
        public extern ReadOnlySpan();
        public extern ReadOnlySpan(void* pointer, nuint length);

        public static extern ReadOnlySpan<T> Empty { get; }

        public extern nuint Length { get; }
        public extern bool IsEmpty { get; }
        public extern T this[nuint index] { get; }

        public extern ReadOnlySpan<T> Slice(nuint start);
        public extern ReadOnlySpan<T> Slice(nuint start, nuint count);

        public extern void CopyTo(Span<T> destination);
    }

    [CppName("Span"), Include("base/Span.h")]
    public unsafe class Span<T> : ReadOnlySpan<T>
    {
        public extern Span();
        public extern Span(void* pointer, nuint length);

        public static new extern Span<T> Empty { get; }

        public new extern ref T this[nuint index] { get; }

        public new extern Span<T> Slice(nuint start);
        public new extern Span<T> Slice(nuint start, nuint count);

        public extern void Fill(T value);
        public extern void Clear();
    }
}
