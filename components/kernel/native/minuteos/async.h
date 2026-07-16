/*
 * minuteos/async.h
 *
 * Direct-resume runtime for the C#-first kernel: the header every transpiled
 * async .cpp includes (--async-include minuteos/async.h). The types
 * are in minuteos/abi.h; every behavior here is a thin forward into the
 * C#-AUTHORED kernel (os/kernel/Kernel.h) - the scheduler, task bookkeeping
 * and wait stash live in C#. Mirrors 1.x kernel/async_transpiled.h.
 */

#pragma once

#include <minuteos/abi.h>
#include <os/kernel/Kernel.h>

// --- frame lifecycle ---------------------------------------------------------

//! Shared public-entry prologue: allocate + seed the common frame prefix.
inline NO_INLINE AsyncFrame* _drEnter(const AsyncSpec* spec, AsyncFrame* caller)
{
    struct _DrBase { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; };
    auto* f = (_DrBase*)spec->pool->Alloc();
    f->__async.spec = spec;
    f->__caller = caller;
    f->__suspended = false;
    return &f->__async;
}

//! A transpiled frame suspends: register the leaf resume on the current task.
inline NO_INLINE async_res_t _drSuspend(AsyncFrame* self, async_res_t wait)
{
    Kernel::_SuspendLeaf(self);
    return wait;
}

//! A transpiled frame completes with an arbitrary result (exception path).
inline NO_INLINE async_res_t _drPropagate(AsyncFrame* self, AsyncFrame* parent, bool suspended, _async_res_t result)
{
    parent->waitResult.u = result;
    self->spec->pool->Free(self);
    if (!suspended)
    {
        __async_res_t r { .u = result };
        return r.p;                                   // never suspended -> inline result
    }
    Kernel::_CompleteInto(parent);
    return _ASYNC_RES(intptr_t(parent), AsyncResult::Continue);
}

//! The transpiled equivalent of async_throw.
inline NO_INLINE async_res_t _drThrow(AsyncFrame* self, AsyncFrame* parent, bool suspended, intptr_t value, ::kernel::ExceptionType type)
{
    return _drPropagate(self, parent, suspended, { value, (AsyncResult)type });
}

//! A transpiled frame completes: deliver to the caller, return inline or trampoline.
inline NO_INLINE async_res_t _drComplete(AsyncFrame* self, AsyncFrame* parent, bool suspended, intptr_t result)
{
    parent->waitResult.u = { result, AsyncResult::Complete };
    self->spec->pool->Free(self);
    if (!suspended)
        return _ASYNC_RES(result, AsyncResult::Complete);
    Kernel::_CompleteInto(parent);
    return _ASYNC_RES(intptr_t(parent), AsyncResult::Continue);
}

// --- wait preparation ---------------------------------------------------------
// The wait subscription (watched word, mask/expect, mode bits, raw timeout)
// belongs to the TASK - the whole task waits for the stimulus, not the single
// frame - so a non-immediate wait stashes it straight into the current TCB
// (Kernel::_StashWait). The frame only receives the result on wake.

inline NO_INLINE async_res_t _drPrepareWait(AsyncFrame* f, AsyncResult type, uintptr_t* ptr, uintptr_t mask, uintptr_t expect, mono_t timeout)
{
    expect &= mask;
    bool match = (*ptr & mask) == expect;
    if (match != (type && AsyncResult::_WaitInvertedMask))
    {
        if (type && AsyncResult::_WaitAcquireMask)
            *ptr ^= mask;
        f->waitResult.u = { intptr_t(f), AsyncResult::Complete };
        return f->waitResult.p;
    }
    Kernel::_StashWait(ptr, mask, expect, timeout,
        type && AsyncResult::_WaitInvertedMask, type && AsyncResult::_WaitAcquireMask);
    return _ASYNC_RES(intptr_t(f), type);
}

//! Signal (byte) wait: subscribes the containing word with the byte's mask
//! (this alignment fixup used to live in the scheduler's capture path).
inline NO_INLINE async_res_t _drPrepareWaitSignal(AsyncFrame* f, AsyncResult type, uintptr_t* sig, mono_t timeout)
{
    bool match = !*(uint8_t*)sig;
    if (match != (type && AsyncResult::_WaitInvertedMask))
    {
        f->waitResult.u = { intptr_t(f), AsyncResult::Complete };
        return f->waitResult.p;
    }
    uintptr_t addr = (uintptr_t)sig;
    Kernel::_StashWait((uintptr_t*)(addr & ~(sizeof(uintptr_t) - 1)),
        uintptr_t(0xFF) << ((addr & (sizeof(uintptr_t) - 1)) << 3), 0, timeout,
        type && AsyncResult::_WaitInvertedMask, false);
    return _ASYNC_RES(intptr_t(f), type);
}

// --- the awaitable mask/signal family (1.x kernel/async.h signatures) --------

template<typename TReg, typename TMask, typename TExpect> ALWAYS_INLINE async_res_t WaitMask(AsyncFrame& f, TReg& reg, TMask mask, TExpect expect, Timeout timeout = {})
    { return _drPrepareWait(&f, AsyncResult::Wait, (uintptr_t*)&reg, uintptr_t(mask), uintptr_t(expect), Timeout::__raw_value(timeout)); }

template<typename TReg, typename TMask, typename TExpect> ALWAYS_INLINE async_res_t WaitMaskNot(AsyncFrame& f, TReg& reg, TMask mask, TExpect expect, Timeout timeout = {})
    { return _drPrepareWait(&f, AsyncResult::WaitInverted, (uintptr_t*)&reg, uintptr_t(mask), uintptr_t(expect), Timeout::__raw_value(timeout)); }

template<typename TReg, typename TMask> ALWAYS_INLINE async_res_t AcquireMask(AsyncFrame& f, TReg& reg, TMask mask, Timeout timeout = {})
    { return _drPrepareWait(&f, AsyncResult::WaitAcquire, (uintptr_t*)&reg, uintptr_t(mask), 0, Timeout::__raw_value(timeout)); }

template<typename TReg, typename TMask> ALWAYS_INLINE async_res_t AcquireMaskZero(AsyncFrame& f, TReg& reg, TMask mask, Timeout timeout = {})
    { return _drPrepareWait(&f, AsyncResult::WaitAcquire, (uintptr_t*)&reg, uintptr_t(mask), uintptr_t(mask), Timeout::__raw_value(timeout)); }

template<typename TSig> ALWAYS_INLINE async_res_t WaitSignal(AsyncFrame& f, TSig& signal, Timeout timeout = {})
    { return _drPrepareWaitSignal(&f, AsyncResult::WaitSignal, (uintptr_t*)&signal, Timeout::__raw_value(timeout)); }

template<typename TSig> ALWAYS_INLINE async_res_t WaitSignalOff(AsyncFrame& f, TSig& signal, Timeout timeout = {})
    { return _drPrepareWaitSignal(&f, AsyncResult::WaitInvertedSignal, (uintptr_t*)&signal, Timeout::__raw_value(timeout)); }

// --- task spawn ---------------------------------------------------------------
// Binds the (typed) method call synchronously on the caller's stack; the C#
// kernel provides task allocation, the current-task swap, and the post-call
// dispatch (drop if completed inline, schedule if suspended). The local swap
// handles nested spawns on the C++ stack, exactly like 1.x _DrSpawn.
#define _drTaskRun(obj, method, ...) \
    ([&]() -> ::TCB* { \
        ::TCB* __t = ::Kernel::_SpawnBegin(); \
        ::TCB* __prev = ::Kernel::_CurrentSwap(__t); \
        async_res_t __r = (obj)->method(*::Kernel::_TaskRoot(__t), ## __VA_ARGS__); \
        ::Kernel::_CurrentSwap(__prev); \
        return ::Kernel::_SpawnFinish(__t, __r); \
    })()
