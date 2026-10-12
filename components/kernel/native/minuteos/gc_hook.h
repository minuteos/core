/*
 * minuteos/gc_hook.h
 *
 * The scheduler's collection hook (docs/gc.md). Kernel::Run cannot see
 * minuteos/async.h (that header includes the kernel), so the hook is declared
 * here TCB-opaque and WEAK: a program with [Collected] types defines it
 * strongly in its generated __gc.g.cpp (forwarding to _gcDispatchImpl in
 * async.h); any other program leaves it undefined, the dispatch below finds a
 * null address, and not one byte of collector code enters the image - the
 * collector is a per-program purchase, never ambient cost.
 */

#pragma once

#include <minuteos/abi.h>

class TCB;
async_res_t _gcDispatch(TCB* active, TCB* parked, intptr_t typeIdx) __attribute__((weak));

//! What Kernel::Run calls on a Collect result: the strong hook when the program
//! linked one, else a loud hang (a Collect without collected types cannot
//! happen - no allocation site exists to produce it).
inline async_res_t _gcCollect(TCB* active, TCB* parked, intptr_t typeIdx)
{
    if (!&_gcDispatch)
        for (;;) { }
    return _gcDispatch(active, parked, typeIdx);
}
