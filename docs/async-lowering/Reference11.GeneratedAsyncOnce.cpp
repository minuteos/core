/*
 * kernel/tests/sanity/GeneratedAsyncOnce.cpp
 *
 * Validates the async_once await lowering: a transpiled frame awaits a REAL native
 * async_once function (AsyncFrame& ABI). The once function has no frame of its own -
 * it writes wait bookkeeping into OUR frame and returns the wait, so the transpiled
 * frame is the suspension leaf (_drSuspend) and reads waitResult on resume, never
 * re-calling the once function.
 *
 * Test 38 awaits the real kernel::PeriodicWakeup::Next (async_once + delay).
 * Test 39 awaits the real WaitMask (async_once + a genuine word wait satisfied by
 * another task), proving the scheduler's wait.frame/waitResult path composes with
 * direct resume.
 */

#include <testrunner/TestCase.h>

#include <base/MemPool.h>
#include <kernel/async.h>
#include <kernel/Scheduler.h>
#include <kernel/Task.h>
#include <kernel/async_transpiled.h>

namespace
{

using namespace kernel;

// ===== hand-instantiated generator output =====
// class Blinker {
//   async Task<uint> RunOnce() { await wake.Next(); return Mono.Clocks; } }
class Blinker
{
public:
    PeriodicWakeup wake { 3, 700 };
    async_res_t RunOnce(AsyncFrame& __caller);
    async_res_t _RunOnce_body(AsyncFrame* __base, int __state);
    static async_res_t _RunOnce_step(AsyncFrame* __base);
};

namespace { struct __frame_Blinker_RunOnce { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; Blinker* __self; }; }

async_res_t Blinker::_RunOnce_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_Blinker_RunOnce& f = *(__frame_Blinker_RunOnce*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            { __async_res_t __r { wake.Next(f.__async) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)1; f.__suspended = true; return _drSuspend(&f.__async, __r.p); }
            }
            __state = 2; continue;
        }
        case 1:
        {
            __state = 2; continue;
        }
        case 2:
        {
            return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)MONO_CLOCKS);
        }
        }
    }
}
async_res_t Blinker::_RunOnce_step(AsyncFrame* __base) { return ((__frame_Blinker_RunOnce*)__base)->__self->_RunOnce_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_Blinker_RunOnce_spec = { MemPoolGet<__frame_Blinker_RunOnce>(), sizeof(__frame_Blinker_RunOnce), nullptr, &_async_epilog, &Blinker::_RunOnce_step };
async_res_t Blinker::RunOnce(AsyncFrame& __caller)
{
    auto* __f = (__frame_Blinker_RunOnce*)__frame_Blinker_RunOnce_spec.pool->Alloc();
    __f->__async.spec = &__frame_Blinker_RunOnce_spec;
    __f->__caller = &__caller; __f->__suspended = false; __f->__self = this;
    return _RunOnce_body(&__f->__async, 0);
}

// class Waiter {
//   async Task<uint> WaitReady() { uint v = await WaitMask(word, 0xFF, 5); return v; } }
static uintptr_t g_word;

class Waiter
{
public:
    async_res_t WaitReady(AsyncFrame& __caller);
    async_res_t _WaitReady_body(AsyncFrame* __base, int __state);
    static async_res_t _WaitReady_step(AsyncFrame* __base);
};

namespace { struct __frame_Waiter_WaitReady { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; Waiter* __self; }; }

async_res_t Waiter::_WaitReady_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_Waiter_WaitReady& f = *(__frame_Waiter_WaitReady*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            { __async_res_t __r { WaitMask(f.__async, g_word, 0xFF, 5) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)1; f.__suspended = true; return _drSuspend(&f.__async, __r.p); }
            return _drComplete(&f.__async, f.__caller, f.__suspended, __r.u.value); }
        }
        case 1:
        {
            return _drComplete(&f.__async, f.__caller, f.__suspended, f.__async.waitResult.u.value);
        }
        }
    }
}
async_res_t Waiter::_WaitReady_step(AsyncFrame* __base) { return ((__frame_Waiter_WaitReady*)__base)->__self->_WaitReady_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_Waiter_WaitReady_spec = { MemPoolGet<__frame_Waiter_WaitReady>(), sizeof(__frame_Waiter_WaitReady), nullptr, &_async_epilog, &Waiter::_WaitReady_step };
async_res_t Waiter::WaitReady(AsyncFrame& __caller)
{
    auto* __f = (__frame_Waiter_WaitReady*)__frame_Waiter_WaitReady_spec.pool->Alloc();
    __f->__async.spec = &__frame_Waiter_WaitReady_spec;
    __f->__caller = &__caller; __f->__suspended = false; __f->__self = this;
    return _WaitReady_body(&__f->__async, 0);
}

// a native task that satisfies the wait after a delay
async(Setter)
async_def()
{
    async_delay_ms(2);
    g_word = 5;
    async_return(0);
}
async_end

// ===== tests =====

TEST_CASE("38 Transpiled frame awaits a real native async_once (PeriodicWakeup::Next)")
{
    static intptr_t result = -1;
    static Blinker blinker;
    mono_t t0 = MONO_CLOCKS;
    Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(intptr_t r;) { f.r = await(blinker.RunOnce); result = f.r; async_return(0); } async_end
    });
    s.Run();
    // Next() delays to the first 700/3 boundary; time must actually have advanced.
    AssertGreaterOrEqual((mono_t)result - t0, 700u / 3u);
}

TEST_CASE("39 Transpiled frame awaits a real wait (WaitMask) satisfied by another task")
{
    static intptr_t result = -1;
    static Waiter waiter;
    g_word = 0;
    Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(intptr_t r;) { f.r = await(waiter.WaitReady); result = f.r; async_return(0); } async_end
    });
    s.Add(Setter);
    s.Run();
    AssertEqual(result, (intptr_t)1);   // a mask wait resolves to bool: true = satisfied (not timed out)
    AssertEqual(g_word, (uintptr_t)5);  // ...because the setter task stored the value
}

}
