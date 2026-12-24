/* minuteOS 2 STM32L476 target. */
MEMORY
{
  FLASH (rx)  : ORIGIN = 0x08000000, LENGTH = 1024K
  RAM (rwx)   : ORIGIN = 0x20000000, LENGTH = 96K
}
INCLUDE sections.ld
