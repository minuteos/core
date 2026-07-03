/*
 * kernel/tests/sanity/GeneratedSuspendPrimitive.cpp
 *
 * Validates the cs-transpiler suspend-intrinsic lowering against the real
 * scheduler. Verbatim transpiler output for:
 *
 *   namespace kernel {
 *     public class GenWorker {
 *       public async Task<int> Run(uint ms) {
 *         int n = 0;
 *         await Async.DelayMs(ms);   // -> _ASYNC_RES(ms, DelayMilliseconds)
 *         n = n + 1;
 *         await Async.Yield();       // -> _ASYNC_RES(0, SleepTicks)
 *         return n;
 *       }
 *     }
 *   }
 */

#include <testrunner/TestCase.h>

#include <base/MemPool.h>
#include <kernel/async.h>
#include <kernel/Scheduler.h>
#include <kernel/Task.h>
#include <kernel/async_transpiled.h>

namespace kernel
{
class GenWorker
{
public:
    async_res_t Run(AsyncFrame& __caller, unsigned ms);
    async_res_t _Run_body(AsyncFrame* __base, int __state);
    static async_res_t _Run_step(AsyncFrame* __base);
};

namespace { struct __frame_GenWorker_Run { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; GenWorker* __self; unsigned ms; int n; }; }

async_res_t GenWorker::_Run_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_GenWorker_Run& f = *(__frame_GenWorker_Run*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            f.n = 0;
            f.__async.cont = (contptr_t)(intptr_t)1; f.__suspended = true;
            return _drSuspend(&f.__async, _ASYNC_RES(f.ms, AsyncResult::DelayMilliseconds));
        }
        case 1:
        {
            f.n = f.n + 1;
            f.__async.cont = (contptr_t)(intptr_t)2; f.__suspended = true;
            return _drSuspend(&f.__async, _ASYNC_RES(0, AsyncResult::SleepTicks));
        }
        case 2:
        {
            return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)(f.n));
        }
        }
    }
}

async_res_t GenWorker::_Run_step(AsyncFrame* __base) { return ((__frame_GenWorker_Run*)__base)->__self->_Run_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_GenWorker_Run_spec = { MemPoolGet<__frame_GenWorker_Run>(), sizeof(__frame_GenWorker_Run), nullptr, &_async_epilog, &GenWorker::_Run_step };

async_res_t GenWorker::Run(AsyncFrame& __caller, unsigned ms)
{
    auto* __f = (__frame_GenWorker_Run*)__frame_GenWorker_Run_spec.pool->Alloc();
    __f->__async.spec = &__frame_GenWorker_Run_spec;
    __f->__caller = &__caller;
    __f->__suspended = false;
    __f->__self = this;
    __f->ms = ms;
    return _Run_body(&__f->__async, 0);
}

namespace
{

TEST_CASE("35 Generated suspend intrinsics delay under the real scheduler")
{
    static int result = -1;
    static GenWorker worker;
    mono_t t0 = MONO_CLOCKS;
    Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(int r;) { f.r = await(worker.Run, 5); result = f.r; async_return(0); } async_end
    });
    s.Run();
    AssertEqual(result, 1);                                          // n: 0 -> +1 -> 1
    AssertGreaterOrEqual(MONO_CLOCKS - t0, MonoFromMilliseconds(5));  // the 5ms delay actually elapsed
}

}
}
