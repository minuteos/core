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
    async_res_t Pick(AsyncFrame** __pCallee, int a);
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

namespace { struct __frame_Probe_Pick { AsyncFrame __async; int a; int r; }; }
static const AsyncSpec __frame_Probe_Pick_spec = { MemPoolGet<__frame_Probe_Pick>(), sizeof(__frame_Probe_Pick), nullptr, &_async_epilog };

async_res_t Probe::Pick(AsyncFrame** __pCallee, int a)
{
    union { async_prolog_t p; _async_prolog_t u; } __pr { _async_prolog(__pCallee, &__frame_Probe_Pick_spec) };
    [[maybe_unused]] __frame_Probe_Pick& f = *(__frame_Probe_Pick*)__pr.u.frame;
    int __state = (int)(intptr_t)__pr.u.cont;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            f.a = a;
            if (f.a > 0) { __state = 1; } else { __state = 2; } continue;
        }
        case 1:
        {
            f.__async.callee = NULL;
            { __async_res_t __r { ReadRegister(&f.__async.callee, f.a) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)4; return _async_wait_or_rethrow(__r.p, __pCallee); }
            f.r = __r.u.value; }
            __state = 5; continue;
        }
        case 2:
        {
            f.__async.callee = NULL;
            { __async_res_t __r { ReadRegister(&f.__async.callee, 100) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)6; return _async_wait_or_rethrow(__r.p, __pCallee); }
            f.r = __r.u.value; }
            __state = 7; continue;
        }
        case 3:
        {
            return _async_epilog(_ASYNC_RES(f.r + 1, AsyncResult::Complete), __pCallee);
        }
        case 4:
        {
            { __async_res_t __r { ReadRegister(&f.__async.callee, f.a) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)4; return _async_wait_or_rethrow(__r.p, __pCallee); }
            f.r = __r.u.value; }
            __state = 5; continue;
        }
        case 5:
        {
            __state = 3; continue;
        }
        case 6:
        {
            { __async_res_t __r { ReadRegister(&f.__async.callee, 100) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)6; return _async_wait_or_rethrow(__r.p, __pCallee); }
            f.r = __r.u.value; }
            __state = 7; continue;
        }
        case 7:
        {
            __state = 3; continue;
        }
        }
    }
}

Probe g_ifProbe;

TEST_CASE("22 Generated if-else-with-await runs under scheduler")
{
    static int r1=-1, r2=-1;
    kernel::Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t {
        async_def() { r1 = await(g_ifProbe.Pick, 5); r2 = await(g_ifProbe.Pick, -1); async_return(0); } async_end
    });
    s.Run();
    AssertEqual(r1, 6); AssertEqual(r2, 101);
}

}
