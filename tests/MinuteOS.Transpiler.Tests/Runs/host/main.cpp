#include <os/W.h>
// a program with nothing to run before its entry has none
#if __has_include(<os/__init.g.h>)
#include <os/__init.g.h>
#else
static void minuteos_init() { }
#endif

// what a target's linker script lays out (minuteos/abi.h); not zero, as memory C++ has not initialized is not
asm(".data\n.balign 16\n.globl __heap_start\n__heap_start: .fill 1048576, 1, 0xA5\n.globl __heap_end\n__heap_end:\n"
    ".globl __gc_start\n__gc_start: .fill 65536, 1, 0xA5\n.globl __gc_end\n__gc_end:\n.text\n");

int main()
{
    minuteos_init();
    out_put(W::M());
    return 0;
}
