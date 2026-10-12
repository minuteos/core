/*
 * minuteos/worker.h
 *
 * The Cortex-M worker context switch: [Worker] methods run their bodies
 * linearly on a private stack (the stack IS the frame - no state machine),
 * bridged into the async world through the standard call linkage. See
 * docs/workers.md.
 *
 * The worker control block (_WkCb) is a _DrLink-headed opaque "frame": the
 * kernel resumes it through _wkResume like any other state, and completion
 * delivers through _drPropagate like any other frame. Results ride registers
 * end to end - the SVC switch moves r0/r1 between the kernel and the worker's
 * stopped call site, so the context switch IS the result delivery.
 *
 * One static SVC handler serves both directions, dispatched on EXC_RETURN
 * bit 2 (which stack the exception came from): from MSP = the kernel starting
 * a worker, from PSP = the worker yielding or completing. No dynamic vector
 * swapping (1.x PlatformWorker), no preemption yet (voluntary yields only -
 * forced slices via PendSV are a later platform feature; docs/workers.md).
 */

#pragma once

#include <minuteos/async.h>

//! The worker control block prefix: the frame linkage, the saved worker PSP,
//! the stack block, and the wcb's own pool (so the generic completion path
//! can free the emitter-typed block). The emitter appends __self + captured
//! parameters, exactly like an async frame.
struct _WkCb
{
    _DrLink __dr;
    uint32_t* sp;
    void* stack;
    MemPool* pool;
};

//! Worker stack block (one pool size class; freelist recycling, heap-backed).
#ifndef MINUTE_WORKER_STACK
#define MINUTE_WORKER_STACK     1024
#endif
struct _WkStack { uint32_t w[MINUTE_WORKER_STACK / 4]; };

#if defined(__arm__)

//! Both halves of the switch expect the callee-saved context (r4-r11, plus
//! s16-s31 with hardware FP) directly below the saved PSP exception frame.
//! The seeded initial context passes the wcb and body through r4/r5, so
//! resume can deliver results into the frame's r0/r1 unconditionally.

//! The worker SVC handler ([Handler(Vec.SVCall)] via a [CppName] stub).
__attribute__((naked)) inline void _wkSvc()
{
    __asm volatile (
        "tst lr, #4\n"              // which stack did the exception come from?
        "beq 1f\n"                  // MSP: the kernel is starting a worker
        // -- stop: the worker yielded/completed with an async_res_t in r0/r1.
        // Load it from the worker's stacked frame (a higher-priority handler
        // may have run first and changed the live registers), save the callee
        // context below PSP, and patch the result into the kernel's parked
        // MSP frame so _wkResume's svc returns it.
        "mrs r2, psp\n"
        "ldrd r0, r1, [r2]\n"
        "stmdb r2!, {r4-r11}\n"
#ifndef __SOFTFP__
        "vstmdb r2!, {s16-s31}\n"
#endif
        "bic lr, #4\n"              // return to thread mode on MSP
        "strd r0, r1, [sp]\n"
        "bx lr\n"
        // -- start: restore the worker's callee context from below its PSP
        // frame; the exception return pops the frame (r0/r1 pre-patched by
        // _wkResume with the incoming result).
        "1:\n"
        "orr lr, #4\n"              // return to thread mode on PSP
        "mrs r2, psp\n"
#ifndef __SOFTFP__
        "vldmdb r2!, {s16-s31}\n"
#endif
        "ldmdb r2!, {r4-r11}\n"
        "bx lr\n"
    );
}

//! The landing pad a worker body returns into (seeded LR): the final result
//! is already in r0/r1 - hand it to the stop path.
__attribute__((naked, noreturn)) inline void _wkDone()
{
    __asm volatile ("svc #0");
}

//! The first-start trampoline (seeded PC): the seeded callee context carries
//! the wcb in r4 and the body in r5; LR stays _wkDone.
__attribute__((naked)) inline void _wkEntry()
{
    __asm volatile (
        "mov r0, r4\n"
        "bx r5\n"
    );
}

//! Worker-side yield: hand a wait (or anything async_res_t) to the scheduler;
//! returns with the incoming result once the task is resumed.
ALWAYS_INLINE static async_res_t _wkYield(async_res_t res)
{
    register uint32_t r0 asm("r0") = (uint32_t)res;
    register uint32_t r1 asm("r1") = (uint32_t)(res >> 32);
    __asm volatile ("svc #0" : "+r" (r0), "+r" (r1) : : "memory");
    return r0 | ((uint64_t)r1 << 32);
}

//! Allocates and seeds a worker: the wcb (linkage + bookkeeping; the emitter
//! snapshots __self/params after), and the stack with the initial exception
//! frame (PC=_wkEntry, LR=_wkDone, thumb xPSR) plus the callee context
//! carrying the wcb/body through r4/r5. Workers always complete via the
//! trampoline, so the linkage is born suspended.
inline NO_INLINE void* _wkEnter(MemPool* pool, _drState ret, void* retf, async_res_t (*body)(void*))
{
    auto* w = (_WkCb*)pool->Alloc();
    w->__dr.ret = ret;
    w->__dr.retf = retf;
    w->__dr.suspended = true;
    w->__dr.map = nullptr;      // a worker's state lives on its own stack - never a collector root (docs/gc.md)
    w->pool = pool;
    auto* stk = (_WkStack*)MemPoolGet<_WkStack>()->Alloc();
    w->stack = stk;

    uint32_t* frame = &stk->w[MINUTE_WORKER_STACK / 4 - 8];
    frame[0] = 0;                           // r0 (overwritten by resume delivery)
    frame[1] = 0; frame[2] = 0; frame[3] = 0; frame[4] = 0;
    frame[5] = (uint32_t)&_wkDone;          // lr: body return -> final svc
    frame[6] = (uint32_t)&_wkEntry | 1;     // pc (thumb)
    frame[7] = 1u << 24;                    // xPSR: thumb state
    uint32_t* ctx = frame - 8;              // seeded callee context r4-r11
    ctx[0] = (uint32_t)w;                   // r4 -> _wkEntry's r0
    ctx[1] = (uint32_t)body;                // r5 -> _wkEntry's bx target
    for (int i = 2; i < 8; i++) ctx[i] = 0;
#ifndef __SOFTFP__
    for (int i = 0; i < 16; i++) *--ctx = 0;    // seeded s16-s31
#endif
    w->sp = frame;
    return w;
}

//! The worker's resume state (a plain _drState): deliver the incoming result
//! into the stopped worker's r0/r1, switch in via SVC, and dispatch whatever
//! comes back - a wait propagates to the scheduler (the task's fn is already
//! this function, or the awaited child's completion re-points it here), a
//! completion frees the worker and trampolines to the linkage.
inline NO_INLINE async_res_t _wkResume(void* frame, async_res_t in)
{
    auto* w = (_WkCb*)frame;
    uint32_t* sp = w->sp;
    sp[0] = (uint32_t)in;
    sp[1] = (uint32_t)(in >> 32);
    __asm volatile ("msr psp, %0" : : "r" (sp) : );

    register uint32_t r0 asm("r0");
    register uint32_t r1 asm("r1");
    __asm volatile ("svc #0" : "=r" (r0), "=r" (r1) : :
        "r2", "r3", "r12", "lr", "r4", "r5", "r6", "r7", "r8", "r9", "r10", "r11", "cc", "memory");
    async_res_t res = r0 | ((uint64_t)r1 << 32);

    uint32_t psp;
    __asm volatile ("mrs %0, psp" : "=r" (psp));
    w->sp = (uint32_t*)psp;

    if ((intptr_t)_ASYNC_RES_TYPE(res) <= (intptr_t)AsyncResult::Complete)
    {
        MemPoolGet<_WkStack>()->Free(w->stack);
        return _drPropagate(w->pool, w, res);
    }
    return res;
}

#else // !__arm__ (host syntax pass): declarations only, never linked

async_res_t _wkYield(async_res_t res);
void* _wkEnter(MemPool* pool, _drState ret, void* retf, async_res_t (*body)(void*));
async_res_t _wkResume(void* frame, async_res_t in);
void _wkSvc();

#endif
