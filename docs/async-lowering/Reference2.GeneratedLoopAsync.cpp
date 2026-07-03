#include <testrunner/TestCase.h>
#include <base/MemPool.h>
#include <kernel/async.h>
#include <kernel/Scheduler.h>

namespace
{

class Probe
{
public:
    async_res_t ReadRegister(AsyncFrame** __pCallee, int reg);
    async_res_t WriteByte(AsyncFrame** __pCallee, int value);
    async_res_t Measure(AsyncFrame** __pCallee);
};

namespace { struct __frame_Probe_ReadRegister { AsyncFrame __async; }; }
static const AsyncSpec __frame_Probe_ReadRegister_spec = { MemPoolGet<__frame_Probe_ReadRegister>(), sizeof(__frame_Probe_ReadRegister), nullptr, &_async_epilog };

async_res_t Probe::ReadRegister(AsyncFrame** __pCallee, int reg)
{
    union { async_prolog_t p; _async_prolog_t u; } __pr { _async_prolog(__pCallee, &__frame_Probe_ReadRegister_spec) };
    [[maybe_unused]] __frame_Probe_ReadRegister& f = *(__frame_Probe_ReadRegister*)__pr.u.frame;
    int __state = (int)(intptr_t)__pr.u.cont;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            return _async_epilog(_ASYNC_RES(reg, AsyncResult::Complete), __pCallee);
        }
        }
    }
}

namespace { struct __frame_Probe_WriteByte { AsyncFrame __async; }; }
static const AsyncSpec __frame_Probe_WriteByte_spec = { MemPoolGet<__frame_Probe_WriteByte>(), sizeof(__frame_Probe_WriteByte), nullptr, &_async_epilog };

async_res_t Probe::WriteByte(AsyncFrame** __pCallee, int value)
{
    union { async_prolog_t p; _async_prolog_t u; } __pr { _async_prolog(__pCallee, &__frame_Probe_WriteByte_spec) };
    [[maybe_unused]] __frame_Probe_WriteByte& f = *(__frame_Probe_WriteByte*)__pr.u.frame;
    int __state = (int)(intptr_t)__pr.u.cont;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            return _async_epilog(_ASYNC_RES(0, AsyncResult::Complete), __pCallee);
        }
        }
    }
}

namespace { struct __frame_Probe_Measure { AsyncFrame __async; int sum; int i; int s; }; }
static const AsyncSpec __frame_Probe_Measure_spec = { MemPoolGet<__frame_Probe_Measure>(), sizeof(__frame_Probe_Measure), nullptr, &_async_epilog };

async_res_t Probe::Measure(AsyncFrame** __pCallee)
{
    union { async_prolog_t p; _async_prolog_t u; } __pr { _async_prolog(__pCallee, &__frame_Probe_Measure_spec) };
    [[maybe_unused]] __frame_Probe_Measure& f = *(__frame_Probe_Measure*)__pr.u.frame;
    int __state = (int)(intptr_t)__pr.u.cont;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            f.sum = 0;
            f.i = 0;
            __state = 1; continue;
        }
        case 1:
        {
            if (f.i < 4) { __state = 2; } else { __state = 4; } continue;
        }
        case 2:
        {
            f.__async.callee = NULL;
            { __async_res_t __r { ReadRegister(&f.__async.callee, f.i) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)5; return _async_wait_or_rethrow(__r.p, __pCallee); }
            f.s = __r.u.value; }
            __state = 6; continue;
        }
        case 3:
        {
            f.i++;
            __state = 1; continue;
        }
        case 4:
        {
            f.__async.callee = NULL;
            { __async_res_t __r { WriteByte(&f.__async.callee, f.sum) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)7; return _async_wait_or_rethrow(__r.p, __pCallee); }
            }
            __state = 8; continue;
        }
        case 5:
        {
            { __async_res_t __r { ReadRegister(&f.__async.callee, f.i) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)5; return _async_wait_or_rethrow(__r.p, __pCallee); }
            f.s = __r.u.value; }
            __state = 6; continue;
        }
        case 6:
        {
            f.sum = f.sum + f.s;
            __state = 3; continue;
        }
        case 7:
        {
            { __async_res_t __r { WriteByte(&f.__async.callee, f.sum) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)7; return _async_wait_or_rethrow(__r.p, __pCallee); }
            }
            __state = 8; continue;
        }
        case 8:
        {
            return _async_epilog(_ASYNC_RES(f.sum, AsyncResult::Complete), __pCallee);
        }
        }
    }
}

Probe g_loopProbe;

TEST_CASE("21 Generated for-loop-with-await runs under scheduler")
{
    static int result = -1;
    kernel::Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t {
        async_def(int r;) { f.r = await(g_loopProbe.Measure); result = f.r; async_return(0); } async_end
    });
    s.Run();
    AssertEqual(result, 6);
}

}
