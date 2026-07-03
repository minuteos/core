/*
 * kernel/tests/sanity/GeneratedWaitTimeout.cpp
 *
 * Validates timeout-carrying masked waits through a transpiled frame: the
 * timeout is written into OUR frame header (the async_once has no frame), and
 * the scheduler both times the wait out (-> false) and satisfies it (-> true).
 * Hand-instantiated transpiler output for:
 *   async Task<bool> W() { return await WaitMask(ref word, 0xFF, 5, Timeout.Ms(2)); }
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

static uintptr_t g_word;

class Waiter
{
public:
    async_res_t W(AsyncFrame& __caller);
    async_res_t _W_body(AsyncFrame* __base, int __state);
    static async_res_t _W_step(AsyncFrame* __base);
};

namespace { struct __frame_Waiter_W { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; Waiter* __self; }; }

async_res_t Waiter::_W_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_Waiter_W& f = *(__frame_Waiter_W*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            { __async_res_t __r { WaitMask(f.__async, g_word, 0xFF, 5, Timeout::Milliseconds(2)) };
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
async_res_t Waiter::_W_step(AsyncFrame* __base) { return ((__frame_Waiter_W*)__base)->__self->_W_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_Waiter_W_spec = { MemPoolGet<__frame_Waiter_W>(), sizeof(__frame_Waiter_W), nullptr, &_async_epilog, &Waiter::_W_step };
async_res_t Waiter::W(AsyncFrame& __caller)
{
    auto* __f = (__frame_Waiter_W*)__frame_Waiter_W_spec.pool->Alloc();
    __f->__async.spec = &__frame_Waiter_W_spec;
    __f->__caller = &__caller; __f->__suspended = false; __f->__self = this;
    return _W_body(&__f->__async, 0);
}

async(SetLate)   // arrives after the 2ms timeout
async_def() { async_delay_ms(5); g_word = 5; async_return(0); } async_end

async(SetEarly)  // arrives before it
async_def() { async_delay_ms(1); g_word = 5; async_return(0); } async_end

TEST_CASE("41 Timeout-carrying wait through a transpiled frame times out")
{
    static intptr_t result = -1;
    static Waiter waiter;
    g_word = 0;
    mono_t t0 = MONO_CLOCKS;
    Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(intptr_t r;) { f.r = await(waiter.W); result = f.r; async_return(0); } async_end
    });
    s.Add(SetLate);
    s.Run();
    AssertEqual(result, (intptr_t)0);                                 // timed out -> false
    AssertGreaterOrEqual(MONO_CLOCKS - t0, MonoFromMilliseconds(2));  // ...after the 2ms
}

TEST_CASE("42 Timeout-carrying wait satisfied before the deadline")
{
    static intptr_t result = -1;
    static Waiter waiter;
    g_word = 0;
    Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(intptr_t r;) { f.r = await(waiter.W); result = f.r; async_return(0); } async_end
    });
    s.Add(SetEarly);
    s.Run();
    AssertEqual(result, (intptr_t)1);   // satisfied -> true
    AssertEqual(g_word, (uintptr_t)5);
}

}
