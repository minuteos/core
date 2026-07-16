/* minuteOS 2 QEMU lm3s6965 target: cortex-m image layout with the ld_symbols.h contract
 * (__data_load/__data_start/__data_end, __bss_start/__bss_end, __stack_end).
 * .data has distinct load (flash) and run (RAM) addresses, so the reset
 * handler's copy is real and testable. */
MEMORY
{
  FLASH (rx)  : ORIGIN = 0x00000000, LENGTH = 256K
  RAM (rwx)   : ORIGIN = 0x20000000, LENGTH = 64K
}
SECTIONS
{
  .text : { KEEP(*(.isr_vector)) *(.text*) *(.rodata*) } > FLASH
  __data_load = LOADADDR(.data);
  .data : { __data_start = .; *(.data*); __data_end = .; } > RAM AT> FLASH
  .bss  : { __bss_start = .; *(.bss*) *(COMMON); __bss_end = .; } > RAM
  /* pool heap: everything between .bss and the reserved stack at the top of RAM */
  __heap_start = ALIGN(8);
  __stack_end = ORIGIN(RAM) + LENGTH(RAM);
  __heap_end = __stack_end - 4K;
  ASSERT(__heap_start <= __heap_end, "RAM overflow: no room for the heap")
}
