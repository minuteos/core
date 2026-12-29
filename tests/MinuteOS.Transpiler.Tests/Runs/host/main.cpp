#include <os/W.h>
// a program with nothing to run before its entry has none
#if __has_include(<os/__init.g.h>)
#include <os/__init.g.h>
#else
static void minuteos_init() { }
#endif

// what a target's linker script lays out (minuteos/abi.h)
asm(".bss\n.balign 16\n.globl __heap_start\n__heap_start: .space 1048576\n.globl __heap_end\n__heap_end:\n"
    ".globl __gc_start\n__gc_start: .space 65536\n.globl __gc_end\n__gc_end:\n.text\n");

int main()
{
    minuteos_init();
    out_put(W::M());
    return 0;
}
