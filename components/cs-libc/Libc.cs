// minuteOS 2: the libc floor authored in C#.
//
// The compiler emits calls to these symbols on its own (aggregate copies and
// zeroing lower to mem*/__aeabi_mem*), so a freestanding image must define
// them somewhere - normally newlib/libgcc's job. [ExternC] emits each method
// as a free extern "C" function with builtin recognition disabled, so the
// definitions cannot collapse into calls to themselves; every caller still
// gets its small mem* calls opened up by the optimizer (libc-compatible
// semantics is the contract that allows it).
using MinuteOS.Attributes;

public static unsafe class Libc
{
    [ExternC] public static void* memset(void* d, int c, [CppType("size_t")] uint n)
    {
        byte* p = (byte*)d;
        while (n-- != 0) { *p++ = (byte)c; }
        return d;
    }

    [ExternC] public static void* memcpy(void* d, [ConstPointer] void* s, [CppType("size_t")] uint n)
    {
        byte* pd = (byte*)d;
        byte* ps = (byte*)s;
        while (n-- != 0) { *pd++ = *ps++; }
        return d;
    }

    // AEABI argument order differs from memset (dest, size, value) - and the
    // 4/8 variants only add an alignment guarantee, not different semantics.
    [ExternC] public static void __aeabi_memset(void* d, [CppType("size_t")] uint n, int c) { memset(d, c, n); }
    [ExternC] public static void __aeabi_memset4(void* d, [CppType("size_t")] uint n, int c) { memset(d, c, n); }
    [ExternC] public static void __aeabi_memset8(void* d, [CppType("size_t")] uint n, int c) { memset(d, c, n); }
    [ExternC] public static void __aeabi_memclr(void* d, [CppType("size_t")] uint n) { memset(d, 0, n); }
    [ExternC] public static void __aeabi_memclr4(void* d, [CppType("size_t")] uint n) { memset(d, 0, n); }
    [ExternC] public static void __aeabi_memclr8(void* d, [CppType("size_t")] uint n) { memset(d, 0, n); }
    [ExternC] public static void __aeabi_memcpy(void* d, [ConstPointer] void* s, [CppType("size_t")] uint n) { memcpy(d, s, n); }
    [ExternC] public static void __aeabi_memcpy4(void* d, [ConstPointer] void* s, [CppType("size_t")] uint n) { memcpy(d, s, n); }
    [ExternC] public static void __aeabi_memcpy8(void* d, [ConstPointer] void* s, [CppType("size_t")] uint n) { memcpy(d, s, n); }
}
