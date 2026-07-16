/*
 * minuteos/async.h
 *
 * Direct-resume runtime for the C#-first kernel: the header every transpiled
 * async .cpp includes (--async-include minuteos/async.h). The shapes are in
 * minuteos/abi.h; every behavior here is a thin forward into the C#-AUTHORED
 * kernel (os/kernel/Kernel.h) - the scheduler, task bookkeeping and wait
 * stash live in C#.
 *
 * Frames are opaque: only the _DrLink linkage record at the head of every
 * frame is shared between this glue and the emitted code. Results travel in
 * registers - a completing/waking activation's result arrives as the `in`
 * argument of the resumed state (via TCB.res on the trampoline path).
 */

#pragma once

#include <minuteos/abi.h>
#include <os/kernel/Kernel.h>

// --- frame lifecycle ----------------------------------------------------------

//! Shared public-entry prologue: allocate the frame and seed its linkage.
inline NO_INLINE void* _drEnter(MemPool* pool, _drState ret, void* retf)
{
    auto* f = (_DrLink*)pool->Alloc();
    f->ret = ret;
    f->retf = retf;
    f->suspended = false;
    return f;
}

//! A frame suspends: register the leaf resume on the current task.
inline NO_INLINE async_res_t _drSuspend(_drState fn, void* frame, async_res_t wait)
{
    Kernel::_SuspendLeaf(fn, frame);
    return wait;
}

//! A frame completes with an arbitrary result: free it (the pool is statically
//! known at every completion site) and deliver - by plain return while the
//! caller is still on the stack, else by trampolining the task to the linkage
//! target with the result riding TCB.res.
inline NO_INLINE async_res_t _drPropagate(MemPool* pool, void* frame, async_res_t result)
{
    auto link = *(_DrLink*)frame;
    pool->Free(frame);
    if (!link.suspended)
        return result;
    Kernel::_ResumeWith(link.ret, link.retf, result);
    return _ASYNC_RES(0, AsyncResult::Continue);
}

//! The transpiled equivalent of async_throw.
inline NO_INLINE async_res_t _drThrow(MemPool* pool, void* frame, intptr_t value, ::kernel::ExceptionType type)
{
    return _drPropagate(pool, frame, _ASYNC_RES(value, (AsyncResult)type));
}

//! A frame completes normally.
inline NO_INLINE async_res_t _drComplete(MemPool* pool, void* frame, intptr_t result)
{
    return _drPropagate(pool, frame, _ASYNC_RES(result, AsyncResult::Complete));
}

// --- wait preparation ----------------------------------------------------------
// The wait subscription (watched word, mask/expect, mode bits, raw timeout)
// belongs to the TASK - the whole task waits for the stimulus, not the single
// frame - so a non-immediate wait stashes it straight into the current TCB
// (Kernel::_StashWait). The wait outcome (true = satisfied, false = timeout)
// is delivered in registers: inline via the return value, after a suspension
// via the resumed state's `in` argument (the scheduler writes TCB.res).

inline NO_INLINE async_res_t _drPrepareWait(AsyncResult type, uintptr_t* ptr, uintptr_t mask, uintptr_t expect, mono_t timeout)
{
    expect &= mask;
    bool match = (*ptr & mask) == expect;
    if (match != (type && AsyncResult::_WaitInvertedMask))
    {
        if (type && AsyncResult::_WaitAcquireMask)
            *ptr ^= mask;
        return _ASYNC_RES(1, AsyncResult::Complete);
    }
    Kernel::_StashWait(ptr, mask, expect, timeout,
        type && AsyncResult::_WaitInvertedMask, type && AsyncResult::_WaitAcquireMask);
    return _ASYNC_RES(0, type);
}

//! Signal (byte) wait: subscribes the containing word with the byte's mask.
inline NO_INLINE async_res_t _drPrepareWaitSignal(AsyncResult type, uintptr_t* sig, mono_t timeout)
{
    bool match = !*(uint8_t*)sig;
    if (match != (type && AsyncResult::_WaitInvertedMask))
        return _ASYNC_RES(1, AsyncResult::Complete);
    uintptr_t addr = (uintptr_t)sig;
    Kernel::_StashWait((uintptr_t*)(addr & ~(sizeof(uintptr_t) - 1)),
        uintptr_t(0xFF) << ((addr & (sizeof(uintptr_t) - 1)) << 3), 0, timeout,
        type && AsyncResult::_WaitInvertedMask, false);
    return _ASYNC_RES(0, type);
}

// --- the awaitable mask/signal family (1.x names, frameless) -------------------

template<typename TReg, typename TMask, typename TExpect> ALWAYS_INLINE async_res_t WaitMask(TReg& reg, TMask mask, TExpect expect, Timeout timeout = {})
    { return _drPrepareWait(AsyncResult::Wait, (uintptr_t*)&reg, uintptr_t(mask), uintptr_t(expect), Timeout::__raw_value(timeout)); }

template<typename TReg, typename TMask, typename TExpect> ALWAYS_INLINE async_res_t WaitMaskNot(TReg& reg, TMask mask, TExpect expect, Timeout timeout = {})
    { return _drPrepareWait(AsyncResult::WaitInverted, (uintptr_t*)&reg, uintptr_t(mask), uintptr_t(expect), Timeout::__raw_value(timeout)); }

template<typename TReg, typename TMask> ALWAYS_INLINE async_res_t AcquireMask(TReg& reg, TMask mask, Timeout timeout = {})
    { return _drPrepareWait(AsyncResult::WaitAcquire, (uintptr_t*)&reg, uintptr_t(mask), 0, Timeout::__raw_value(timeout)); }

template<typename TReg, typename TMask> ALWAYS_INLINE async_res_t AcquireMaskZero(TReg& reg, TMask mask, Timeout timeout = {})
    { return _drPrepareWait(AsyncResult::WaitAcquire, (uintptr_t*)&reg, uintptr_t(mask), uintptr_t(mask), Timeout::__raw_value(timeout)); }

template<typename TSig> ALWAYS_INLINE async_res_t WaitSignal(TSig& signal, Timeout timeout = {})
    { return _drPrepareWaitSignal(AsyncResult::WaitSignal, (uintptr_t*)&signal, Timeout::__raw_value(timeout)); }

template<typename TSig> ALWAYS_INLINE async_res_t WaitSignalOff(TSig& signal, Timeout timeout = {})
    { return _drPrepareWaitSignal(AsyncResult::WaitInvertedSignal, (uintptr_t*)&signal, Timeout::__raw_value(timeout)); }

// --- task spawn -----------------------------------------------------------------
// Binds the (typed) method call synchronously on the caller's stack; the C#
// kernel provides task allocation, the current-task swap, and the post-call
// dispatch (drop if completed inline, schedule if suspended). The spawned
// method's linkage target IS the task terminator - no synthetic root frame,
// no return-to-top capture. The local swap handles nested spawns on the C++
// stack, exactly like 1.x _DrSpawn.
#define _drTaskRun(obj, method, ...) \
    ([&]() -> ::TCB* { \
        ::TCB* __t = ::Kernel::_SpawnBegin(); \
        ::TCB* __prev = ::Kernel::_CurrentSwap(__t); \
        async_res_t __r = (obj)->method(&::Kernel::_Terminate, __t, ## __VA_ARGS__); \
        ::Kernel::_CurrentSwap(__prev); \
        return ::Kernel::_SpawnFinish(__t, __r); \
    })()
