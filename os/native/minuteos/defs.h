/*
 * minuteos/defs.h
 *
 * The native prelude: everything the emitted C++ and the ABI floor assume
 * without including. Compile every TU with `-include minuteos/defs.h`.
 */

#pragma once

#include <cstddef>
#include <cstdint>

#define ALWAYS_INLINE   __attribute__((always_inline, artificial)) inline
#define NO_INLINE       __attribute__((noinline))
#define OPTIMIZE        __attribute__((optimize("-O3"), optimize("-Os")))
