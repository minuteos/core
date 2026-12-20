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
// is fine. Both are `ref struct`s: a span is a view (docs/byref.md). The conversion is
// what lets an extension declared once on ReadOnlySpan<T> bind to a Span<T>.
namespace System
{
    [CppName("ReadOnlySpan"), Include("base/Span.h")]
    public readonly unsafe ref struct ReadOnlySpan<T>
    {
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
    public readonly unsafe ref struct Span<T>
    {
        public extern Span(void* pointer, nuint length);

        public static extern Span<T> Empty { get; }

        public extern nuint Length { get; }
        public extern bool IsEmpty { get; }
        public extern ref T this[nuint index] { get; }

        public extern Span<T> Slice(nuint start);
        public extern Span<T> Slice(nuint start, nuint count);

        public extern void CopyTo(Span<T> destination);
        public extern void Fill(T value);
        public extern void Clear();

        public static extern implicit operator ReadOnlySpan<T>(Span<T> span);
    }
}
