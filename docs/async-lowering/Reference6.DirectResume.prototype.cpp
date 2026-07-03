/*
 * kernel/tests/sanity/DirectResume.cpp
 *
 * Reference #2 (prototype) for the cs-transpiler direct-resume model.
 *
 * A transpiled function presents the async_once-style signature (AsyncFrame&),
 * so a macro caller binds it with contAfter == true and resumes via next2 -
 * never re-calling it, so its args are evaluated once. The function owns its
 * frame, self-registers its resume on the task when it suspends (so the
 * scheduler resumes it directly), and on completion writes its result into the
 * caller frame and trampolines via AsyncResult::Continue.
 *
 * Parent kind is read from AsyncSpec::resume: transpiled specs set it, native
 * specs zero-init it to NULL. So a completing frame resumes a transpiled parent
 * directly (O(1)); a native parent (or the top) is reached by restoring the
 * task's saved top resume and re-walking - which is cheap because every
 * transpiled await is next2 (skipped, never re-called).
 */

#include <testrunner/TestCase.h>

#include <base/MemPool.h>
#include <kernel/async.h>
#include <kernel/Scheduler.h>
#include <kernel/Task.h>

namespace
{

// ===== generic direct-resume runtime helpers =====

// Type-erased resume: dispatch through the frame's spec.
static async_res_t _frameResume(AsyncFrame* f, AsyncFrame** /*top*/) { return f->spec->resume(f); }

// Called when a transpiled frame suspends: register direct resume, remember the
// "return to top" resume the first time anything in the task suspends.
static async_res_t _drSuspend(AsyncFrame* self, async_res_t wait)
{
    auto& task = ::kernel::Scheduler::Current().CurrentTask();
    if (!task.drReturnSet) { task.drReturn = task._GetResume(); task.drReturnSet = true; }
    task._SetResume(GetDelegate(&_frameResume, self));
    return wait;
}

// Called when a transpiled frame completes: deliver the result to the caller and
// either trampoline (if it had suspended) or return inline (if it ran in one go).
static async_res_t _drComplete(AsyncFrame* self, AsyncFrame* parent, bool suspended, intptr_t result)
{
    parent->waitResult.u = { result, AsyncResult::Complete };
    self->spec->pool->Free(self);
    if (!suspended)
        return _ASYNC_RES(result, AsyncResult::Complete);     // never suspended -> inline result
    auto& task = ::kernel::Scheduler::Current().CurrentTask();
    if (parent->spec->resume)
        task._SetResume(GetDelegate(&_frameResume, parent));  // transpiled parent: direct O(1)
    else
        task._SetResume(task.drReturn);                       // native/top parent: re-walk
    return _ASYNC_RES(intptr_t(parent), AsyncResult::Continue);
}

// ===== native suspending leaf =====
async(Leaf, int v)
async_def()
{
    async_sleep_ms(1);
    async_return(v);
}
async_end

// ===== a transpiled frame layout shared by the prototype functions =====
struct DRFrame
{
    AsyncFrame __async;     // header
    AsyncFrame* parent;
    bool suspended;
    int state;
    int a;
    int x;
};

// Helper to allocate + init a transpiled frame.
template<const AsyncSpec* SPEC> static DRFrame* drAlloc(AsyncFrame& parent, int a)
{
    auto* f = (DRFrame*)SPEC->pool->Alloc();
    f->__async.spec = SPEC;
    f->parent = &parent;
    f->suspended = false;
    f->state = 0;
    f->a = a;
    return f;
}

// ---- C: awaits the native Leaf, returns Leaf(a)+1 ----
static async_res_t CStep(AsyncFrame* base)
{
    auto* f = (DRFrame*)base;
    for (;;) switch (f->state)
    {
    case 0: f->__async.callee = NULL;   // fall through
    case 1:
    {
        __async_res_t r { Leaf(&f->__async.callee, f->a) };   // native child: re-call on resume
        if (r.u.type != AsyncResult::Complete) { f->state = 1; f->suspended = true; return _drSuspend(&f->__async, r.p); }
        f->x = r.u.value; f->state = 2; continue;
    }
    default: return _drComplete(&f->__async, f->parent, f->suspended, f->x + 1);
    }
}
static const AsyncSpec cSpec = { MemPoolGet<DRFrame>(), sizeof(DRFrame), nullptr, &_async_epilog, &CStep };
async_res_t C(AsyncFrame& parent, int a) { return CStep(&drAlloc<&cSpec>(parent, a)->__async); }

// ---- B: awaits transpiled C, returns C(a)+1 ----
static async_res_t BStep(AsyncFrame* base)
{
    auto* f = (DRFrame*)base;
    for (;;) switch (f->state)
    {
    case 0:
    {
        __async_res_t r { C(f->__async, f->a) };   // transpiled child: result arrives in our waitResult
        // transpiled child already registered the leaf resume; just propagate the wait
        if (r.u.type != AsyncResult::Complete) { f->state = 1; f->suspended = true; return r.p; }
        f->x = r.u.value; f->state = 2; continue;
    }
    case 1: f->x = f->__async.waitResult.u.value; f->state = 2; continue;   // resume: read child's result
    default: return _drComplete(&f->__async, f->parent, f->suspended, f->x + 1);
    }
}
static const AsyncSpec bSpec = { MemPoolGet<DRFrame>(), sizeof(DRFrame), nullptr, &_async_epilog, &BStep };
async_res_t B(AsyncFrame& parent, int a) { return BStep(&drAlloc<&bSpec>(parent, a)->__async); }

// ---- A: awaits transpiled B, returns B(a)+1 ----
static async_res_t AStep(AsyncFrame* base)
{
    auto* f = (DRFrame*)base;
    for (;;) switch (f->state)
    {
    case 0:
    {
        __async_res_t r { B(f->__async, f->a) };
        // transpiled child already registered the leaf resume; just propagate the wait
        if (r.u.type != AsyncResult::Complete) { f->state = 1; f->suspended = true; return r.p; }
        f->x = r.u.value; f->state = 2; continue;
    }
    case 1: f->x = f->__async.waitResult.u.value; f->state = 2; continue;
    default: return _drComplete(&f->__async, f->parent, f->suspended, f->x + 1);
    }
}
static const AsyncSpec aSpec = { MemPoolGet<DRFrame>(), sizeof(DRFrame), nullptr, &_async_epilog, &AStep };
async_res_t A(AsyncFrame& parent, int a) { return AStep(&drAlloc<&aSpec>(parent, a)->__async); }

// ---- Inner: awaits native Leaf, returns Leaf(a)+1 (used in the native-sandwiched chain) ----
static async_res_t InnerStep(AsyncFrame* base)
{
    auto* f = (DRFrame*)base;
    for (;;) switch (f->state)
    {
    case 0: f->__async.callee = NULL;
    case 1:
    {
        __async_res_t r { Leaf(&f->__async.callee, f->a) };
        if (r.u.type != AsyncResult::Complete) { f->state = 1; f->suspended = true; return _drSuspend(&f->__async, r.p); }
        f->x = r.u.value; f->state = 2; continue;
    }
    default: return _drComplete(&f->__async, f->parent, f->suspended, f->x + 1);
    }
}
static const AsyncSpec innerSpec = { MemPoolGet<DRFrame>(), sizeof(DRFrame), nullptr, &_async_epilog, &InnerStep };
async_res_t Inner(AsyncFrame& parent, int a) { return InnerStep(&drAlloc<&innerSpec>(parent, a)->__async); }

// native macro functions that await transpiled children
int g_topArgEvals = 0;

// native Top awaiting a single transpiled Mid (== C here), counting arg evals
async(TopC, int a)
async_def(int r;)
{
    f.r = await(C, (g_topArgEvals++, a));
    async_return(f.r);
}
async_end

// native-sandwiched: TopN(native) -> MidN(native) -> Inner(transpiled)
async(MidN, int a)
async_def(int r;)
{
    f.r = await(Inner, a);
    async_return(f.r + 1);
}
async_end

async(TopN, int a)
async_def(int r;)
{
    f.r = await(MidN, a);
    async_return(f.r + 1);
}
async_end

// ===== tests =====

TEST_CASE("30 Direct-resume + args-once across a native caller")
{
    static int result = -1;
    g_topArgEvals = 0;
    kernel::Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(int r;) { f.r = await(TopC, 5); result = f.r; async_return(0); } async_end
    });
    s.Run();
    AssertEqual(result, 6);          // Leaf(5)=5, C=6
    AssertEqual(g_topArgEvals, 1);   // C's argument evaluated once despite suspend/resume
}

TEST_CASE("31 Deep pure-transpiled chain: direct O(1) parent resume")
{
    static int result = -1;
    kernel::Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(int r;) { f.r = await(A, 5); result = f.r; async_return(0); } async_end
    });
    s.Run();
    AssertEqual(result, 8);   // Leaf(5)=5, C=6, B=7, A=8
}

TEST_CASE("32 Native-sandwiched chain: re-walk fallback through a native mid-frame")
{
    static int result = -1;
    kernel::Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(int r;) { f.r = await(TopN, 5); result = f.r; async_return(0); } async_end
    });
    s.Run();
    AssertEqual(result, 8);   // Leaf(5)=5, Inner=6, MidN=7, TopN=8
}

}
