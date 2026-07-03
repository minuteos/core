/*
 * kernel/tests/sanity/GeneratedSlotColor.cpp
 *
 * Validates slot-colored frames: `Seq` merges the non-overlapping `a` and `y` into
 * one frame slot (_a_y). Verbatim transpiler output, driven by a native task.
 */

#include <testrunner/TestCase.h>

#include <base/MemPool.h>
#include <kernel/async.h>
#include <kernel/Scheduler.h>
#include <kernel/Task.h>
#include <kernel/async_transpiled.h>

namespace probe
{
class P
{
public:
    async_res_t R(AsyncFrame& __caller, int reg);
    async_res_t Seq(AsyncFrame& __caller, int a);
    async_res_t _Seq_body(AsyncFrame* __base, int __state);
    static async_res_t _Seq_step(AsyncFrame* __base);
};

async_res_t P::R(AsyncFrame&, int reg) { return _ASYNC_RES((intptr_t)(reg), AsyncResult::Complete); }

namespace { struct __frame_P_Seq { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; P* __self; int _a_y; int x; }; }

async_res_t P::_Seq_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_P_Seq& f = *(__frame_P_Seq*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            { __async_res_t __r { R(f.__async, f._a_y) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)1; f.__suspended = true; return __r.p; }
            f.x = __r.u.value; }
            __state = 2; continue;
        }
        case 1: { f.x = f.__async.waitResult.u.value; __state = 2; continue; }
        case 2:
        {
            int use1 = f.x + 1;
            { __async_res_t __r { R(f.__async, use1) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)3; f.__suspended = true; return __r.p; }
            f._a_y = __r.u.value; }
            __state = 4; continue;
        }
        case 3: { f._a_y = f.__async.waitResult.u.value; __state = 4; continue; }
        case 4: return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)(f._a_y + 2));
        }
    }
}
async_res_t P::_Seq_step(AsyncFrame* __base) { return ((__frame_P_Seq*)__base)->__self->_Seq_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_P_Seq_spec = { MemPoolGet<__frame_P_Seq>(), sizeof(__frame_P_Seq), nullptr, &_async_epilog, &P::_Seq_step };
async_res_t P::Seq(AsyncFrame& __caller, int a)
{
    auto* __f = (__frame_P_Seq*)__frame_P_Seq_spec.pool->Alloc();
    __f->__async.spec = &__frame_P_Seq_spec;
    __f->__caller = &__caller; __f->__suspended = false; __f->__self = this; __f->_a_y = a;
    return _Seq_body(&__f->__async, 0);
}

namespace
{
TEST_CASE("37 Slot-colored frame (merged a/y) runs correctly")
{
    static int result = -1;
    static P p;
    kernel::Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(int r;) { f.r = await(p.Seq, 5); result = f.r; async_return(0); } async_end
    });
    s.Run();
    AssertEqual(result, 8);   // x=R(5)=5, use1=6, y=R(6)=6, return y+2=8 - slot reuse correct
}
}

}
