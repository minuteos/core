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

//! Shared public-entry prologue: allocate the frame and seed its linkage. The
//! map is the frame type's collected-slot table (docs/gc.md) - the emitter
//! passes it where the type has one, null otherwise.
inline NO_INLINE void* _drEnter(MemPool* pool, _drState ret, void* retf, const GcFrameMap* map = nullptr)
{
    auto* f = (_DrLink*)pool->Alloc();
    f->ret = ret;
    f->retf = retf;
    f->suspended = false;
    f->map = map;
    return f;
}

//! Registers the task's resume - a frame's state, or the linkage of a method with no frame - and passes the wait through.
//! A forwarded wait that completed inline registers too: a resume is only read after a suspension.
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

// --- the collector glue (docs/gc.md) ---------------------------------------------
// Collection runs ONLY at scheduler scope: every task is parked in its frames,
// so the root set is exactly the queues' frame chains plus the statics - no
// machine stack to scan. A program with [Collected] types emits __gc.g.cpp:
// the tables, and the strong _gcDispatch (minuteos/gc_hook.h) forwarding to
// _gcDispatchImpl below. Nothing here is instantiated otherwise.

//! The awaitable allocation (an async_once): the block when the arena has
//! room, else a Collect result carrying the type index - the task suspends,
//! the scheduler collects and retries on its behalf, and the block arrives as
//! the resumed state's `in`. The suspension is the safepoint: the framing
//! analysis places every collected local live across it in the frame.
inline NO_INLINE async_res_t GcAllocOnce(unsigned typeIdx)
{
    if (!_gcEnd)
        GcInit(&__gc_start, (size_t)(&__gc_end - &__gc_start));
    if (void* p = GcTryAlloc(typeIdx))
        return _ASYNC_RES((intptr_t)p, AsyncResult::Complete);
    return _ASYNC_RES((intptr_t)typeIdx, AsyncResult::Collect);
}

inline unsigned _gcCollections;    //!< collections so far (diagnostics; a test's proof that one ran)
inline unsigned _gcCollectionCount() { return _gcCollections; }

//! The scheduler-scope collection a Collect result requests. The requester is
//! back on the active queue, so both queues' chains are the complete live
//! set; each chain is walked from the task's leaf up to the TCB itself (the
//! spawn root's linkage target). A block delivered by an earlier dispatch may
//! still be in flight in a task's res (the task has not run since) - tagged
//! Allocated, it is a root too; every other res value is a scalar the walk
//! must not interpret. The block this call returns is delivered the same way -
//! or, when even a full collection leaves no room, the GcExhausted exception.
inline NO_INLINE async_res_t _gcDispatchImpl(TCB* active, TCB* parked, intptr_t typeIdx)
{
    _gcCollections++;
    GcMarkStatics();
    for (TCB* t = active; t; t = t->next)
    {
        GcMarkChain(t->arg, t);
        if (_ASYNC_RES_TYPE(t->res) == AsyncResult::Allocated) GcMarkRoot((void*)_ASYNC_RES_VALUE(t->res));
    }
    for (TCB* t = parked; t; t = t->next)
        GcMarkChain(t->arg, t);
    GcSweep();
    if (void* p = GcTryAlloc((unsigned)typeIdx))
        return _ASYNC_RES((intptr_t)p, AsyncResult::Allocated);
    // Still exhausted after a full collection: the live set does not leave
    // room. That is the requesting task's failure, not the kernel's - it
    // resumes with the exception, which unwinds its frames (dropping what
    // they rooted) while every other task runs on.
    return _ASYNC_RES(typeIdx, AsyncResult::GcExhausted);
}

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
