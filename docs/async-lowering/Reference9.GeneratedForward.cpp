/*
 * kernel/tests/sanity/GeneratedForward.cpp
 *
 * Validates the frameless forward lowering of a bare Task-returning method:
 *   Task<int> Fwd(int x) => Child(x);
 * transpiles to `async_res_t Fwd(AsyncFrame& caller, int x) { return Child(caller, x); }`
 * - the caller frame is passed straight through, so a suspending Child trampolines
 * to the original caller and Fwd is never part of the frame chain.
 */

#include <testrunner/TestCase.h>

#include <base/MemPool.h>
#include <kernel/async.h>
#include <kernel/Scheduler.h>
#include <kernel/Task.h>
#include <kernel/async_transpiled.h>

namespace kernel
{

// native suspending leaf
namespace { async(FwdLeaf, int v) async_def() { async_sleep_ms(1); async_return(v); } async_end }

// transpiled Child: awaits the native leaf, returns leaf(x)+1 (framed - it suspends)
class FwdChild
{
public:
    async_res_t Run(AsyncFrame& __caller, int x);
    async_res_t _Run_body(AsyncFrame* __base, int __state);
    static async_res_t _Run_step(AsyncFrame* __base);
};
namespace { struct __frame_FwdChild_Run { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; FwdChild* __self; int x; }; }

async_res_t FwdChild::_Run_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_FwdChild_Run& f = *(__frame_FwdChild_Run*)__base;
    for (;;) switch (__state)
    {
    case 0: f.__async.callee = NULL; __state = 1; continue;
    case 1:
    {
        __async_res_t __r { FwdLeaf(&f.__async.callee, f.x) };
        if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)1; f.__suspended = true; return _drSuspend(&f.__async, __r.p); }
        f.x = __r.u.value; __state = 2; continue;
    }
    default: return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)(f.x + 1));
    }
}
async_res_t FwdChild::_Run_step(AsyncFrame* __base) { return ((__frame_FwdChild_Run*)__base)->__self->_Run_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_FwdChild_Run_spec = { MemPoolGet<__frame_FwdChild_Run>(), sizeof(__frame_FwdChild_Run), nullptr, &_async_epilog, &FwdChild::_Run_step };
async_res_t FwdChild::Run(AsyncFrame& __caller, int x)
{
    auto* __f = (__frame_FwdChild_Run*)__frame_FwdChild_Run_spec.pool->Alloc();
    __f->__async.spec = &__frame_FwdChild_Run_spec;
    __f->__caller = &__caller; __f->__suspended = false; __f->__self = this; __f->x = x;
    return _Run_body(&__f->__async, 0);
}

// bare Task-returning forwarder: Task<int> Fwd(int x) => child.Run(x);
static FwdChild g_child;
class FwdOwner { public: async_res_t Fwd(AsyncFrame& __caller, int x); };
async_res_t FwdOwner::Fwd(AsyncFrame& __caller, int x) { return g_child.Run(__caller, x); }

namespace
{
TEST_CASE("36 Frameless forward passes the caller frame through a suspend")
{
    static int result = -1;
    static FwdOwner owner;
    Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(int r;) { f.r = await(owner.Fwd, 5); result = f.r; async_return(0); } async_end
    });
    s.Run();
    AssertEqual(result, 6);   // FwdLeaf(5)=5, Child = +1 = 6, forwarded transparently
}
}

}
