// The ordering floor behind Order.Barrier (components/base/Order.cs).
#pragma once

//! Emits nothing; the compiler must assume it reads and writes all of memory.
__attribute__((always_inline)) inline void _orderBarrier() { __asm__ volatile("" ::: "memory"); }
