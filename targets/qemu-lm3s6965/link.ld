/* minuteOS 2 QEMU lm3s6965 target: cortex-m image layout with the ld_symbols.h contract
 * (__data_load/__data_start/__data_end, __bss_start/__bss_end, __stack_end).
 * .data has distinct load (flash) and run (RAM) addresses, so the reset
 * handler's copy is real and testable. */
/* The Cortex-M boots through the vector table, so the ELF entry is cosmetic;
 * pinning it to the reset handler (mangled name, same one the Renode harness
 * resolves) points it somewhere meaningful and stops both GNU ld and lld
 * warning about a missing _start under -nostdlib. */
ENTRY(_ZN7Startup12ResetHandlerEv)
MEMORY
{
  FLASH (rx)  : ORIGIN = 0x00000000, LENGTH = 256K
  RAM (rwx)   : ORIGIN = 0x20000000, LENGTH = 64K
}
SECTIONS
{
  .text : { KEEP(*(.isr_vector)) *(.text*) *(.rodata*) } > FLASH
  /* The image runs no static constructors: nothing walks .init_array, every
     static is .data/.bss (docs/design.md). A dynamic initializer would be
     dropped without a word and its object left zeroed, so one is a link
     error - kept here only to be counted. */
  .init_array : { __init_array_start = .; KEEP(*(.init_array*)) KEEP(*(.ctors*)) __init_array_end = .; } > FLASH
  ASSERT(__init_array_start == __init_array_end,
    "a static object needs a dynamic initializer, which this image never runs - give it a constant initializer (no field initializer or constructor on a class with a static instance) or initialize it from an [Init] method")
  __data_load = LOADADDR(.data);
  .data : { __data_start = .; *(.data*); __data_end = .; } > RAM AT> FLASH
  .bss  : { __bss_start = .; *(.bss*) *(COMMON); __bss_end = .; } > RAM
  /* pool heap: everything between .bss and the collected arena; the arena
     (docs/gc.md, [Collected] types only) sits under the reserved stack at the
     top of RAM - its own region, so one range check tells collected objects
     from pools, frames and statics */
  __heap_start = ALIGN(8);
  __stack_end = ORIGIN(RAM) + LENGTH(RAM);
  __gc_end = __stack_end - 4K;
  __gc_start = __gc_end - 2K;
  __heap_end = __gc_start;
  ASSERT(__heap_start <= __heap_end, "RAM overflow: no room for the heap")
}
