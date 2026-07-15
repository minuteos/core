// minuteOS 2: the Cortex-M startup authored in C#.
//
// The hardware does the only magical part - on reset the core loads SP from
// vector[0] and jumps to vector[1] - so ResetHandler starts as an ordinary
// function with a valid stack. Everything here mirrors lib-arm's startup.cpp:
// a two-entry flash vector table (minuteOS moves the real table to RAM later),
// the .data copy, the .bss zero, then main. The linker symbols come from
// lib-arm's ld_symbols.h (part of the native floor, like the .ld itself).
using MinuteOS.Attributes;

public static unsafe class Startup
{
    // linker symbols: declared by ld_symbols.h, defined by the linker script.
    // [CppName] binds the *address-of* expression - the symbol's address is the value.
    // (ld_symbols.h types the byte-granular ones as char; the binding casts once)
    [CppName("(uint8_t*)&__data_load"), Include("ld_symbols.h")] static byte* DataLoad => null;
    [CppName("(uint8_t*)&__data_start"), Include("ld_symbols.h")] static byte* DataStart => null;
    [CppName("(uint8_t*)&__data_end"), Include("ld_symbols.h")] static byte* DataEnd => null;
    [CppName("(uint8_t*)&__bss_start"), Include("ld_symbols.h")] static byte* BssStart => null;
    [CppName("(uint8_t*)&__bss_end"), Include("ld_symbols.h")] static byte* BssEnd => null;

    // the generated whole-program [Init] sequence (os/__init.g.cpp)
    [CppName("minuteos_init"), Include("os/__init.g.h")] static void RunInits() { }

    //! Reset entry: initialize RAM, run the inits, run the program. SP is
    //! already valid - the core loaded it from vector[0]. [Handler(1)] places
    //! this in the generated vector table (os/__vectors.g.cpp).
    [Handler(Vec.Reset)] public static void ResetHandler()
    {
        // copy pre-initialized data from its flash load address to RAM
        byte* src = DataLoad;
        for (byte* dst = DataStart; dst < DataEnd;) *dst++ = *src++;
        // zero the uninitialized data
        for (byte* bss = BssStart; bss < BssEnd;) *bss++ = 0;

        RunInits();
        Program.Main();
        for (; ; ) { }
    }

    // No hand-written vector table: the transpiler collects every [Handler(slot)]
    // in the program into the complete flash table (__vectors.g.cpp) - direct
    // entries, default-handler fill, initial SP from the linker.
}
