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
    async_res_t Measure(AsyncFrame** __pCallee, int a);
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

namespace { struct __frame_Probe_Measure { AsyncFrame __async; int a; int x; int y; }; }
static const AsyncSpec __frame_Probe_Measure_spec = { MemPoolGet<__frame_Probe_Measure>(), sizeof(__frame_Probe_Measure), nullptr, &_async_epilog };

async_res_t Probe::Measure(AsyncFrame** __pCallee, int a)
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
            f.a = a;
            f.__async.callee = NULL;
            { __async_res_t __r { ReadRegister(&f.__async.callee, f.a) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)1; return _async_wait_or_rethrow(__r.p, __pCallee); }
            f.x = __r.u.value; }
            __state = 2; continue;
        }
        case 1:
        {
            { __async_res_t __r { ReadRegister(&f.__async.callee, f.a) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)1; return _async_wait_or_rethrow(__r.p, __pCallee); }
            f.x = __r.u.value; }
            __state = 2; continue;
        }
        case 2:
        {
            f.__async.callee = NULL;
            { __async_res_t __r { ReadRegister(&f.__async.callee, f.x) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)3; return _async_wait_or_rethrow(__r.p, __pCallee); }
            f.y = __r.u.value; }
            __state = 4; continue;
        }
        case 3:
        {
            { __async_res_t __r { ReadRegister(&f.__async.callee, f.x) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)3; return _async_wait_or_rethrow(__r.p, __pCallee); }
            f.y = __r.u.value; }
            __state = 4; continue;
        }
        case 4:
        {
            f.__async.callee = NULL;
            { __async_res_t __r { WriteByte(&f.__async.callee, f.y) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)5; return _async_wait_or_rethrow(__r.p, __pCallee); }
            }
            __state = 6; continue;
        }
        case 5:
        {
            { __async_res_t __r { WriteByte(&f.__async.callee, f.y) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)5; return _async_wait_or_rethrow(__r.p, __pCallee); }
            }
            __state = 6; continue;
        }
        case 6:
        {
            return _async_epilog(_ASYNC_RES(f.x + f.y, AsyncResult::Complete), __pCallee);
        }
        }
    }
}

Probe g_slProbe;

TEST_CASE("20 Generated straight-line async runs under scheduler")
{
    static int result = -1;
    kernel::Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t {
        async_def(int r;) { f.r = await(g_slProbe.Measure, 7); result = f.r; async_return(0); } async_end
    });
    s.Run();
    AssertEqual(result, 14);
}

}
