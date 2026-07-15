#pragma once
#include <stdint.h>
static inline long sh(int op, void* arg){
    register long r0 asm("r0")=op; register void* r1 asm("r1")=arg;
    asm volatile("bkpt 0xAB":"+r"(r0):"r"(r1):"memory"); return r0;
}
static inline void sh_write0(const char* s){ sh(0x04,(void*)s); }
[[noreturn]] static inline void sh_exit(int code){ long b[2]={0x20026,(long)code}; sh(0x20,b); for(;;){} }
