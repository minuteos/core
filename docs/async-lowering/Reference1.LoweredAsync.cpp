/*
 * kernel/tests/sanity/LoweredAsync.cpp
 *
 * Reference #1 for the cs-transpiler frame-coroutine lowering.
 *
 * Validates that a hand-written "lowered" async function — a plain frame
 * struct (AsyncFrame header + state + args + locals) dispatched with a
 * switch, args copied into the frame on first call, dual entry points —
 * is bit-for-bit ABI-compatible with the async()/await() macros against
 * the REAL scheduler: identical async_res_t step sequences, no argument
 * re-evaluation on resume, and full interop (a macro caller awaiting a
 * lowered callee).
 */

#include <testrunner/TestCase.h>

#include <base/MemPool.h>
#include <kernel/async.h>
#include <kernel/Scheduler.h>

namespace
{

//============================================================================
// Macro baseline: Leaf sleeps once then returns res; Parent awaits Leaf and
// returns child result + add.
//============================================================================

async(LeafMacro, int ms, int res) async_def()
{
    async_sleep_ms(ms);
    async_return(res);
}
async_end

async(ParentMacro, int ms, int res, int add) async_def(int x;)
{
    f.x = await(LeafMacro, ms, res);
    async_return(f.x + add);
}
async_end

//============================================================================
// Hand-lowered equivalents.
//============================================================================

struct LeafFrame
{
    AsyncFrame __async;     // MUST be first: scheduler indexes this header
    int state;
    int ms;                 // args copied in on first call
    int res;
};

static const AsyncSpec leafSpec =
{
    MemPoolGet<LeafFrame>(), sizeof(LeafFrame), nullptr, &_async_epilog
};

// Shared body: dispatch on the frame state.
static async_res_t LeafStep(AsyncFrame** pCallee, LeafFrame& f)
{
    switch (f.state)
    {
    case 0:
        f.state = 1;
        return _ASYNC_RES(f.ms, AsyncResult::SleepMilliseconds);   // == async_sleep_ms(ms)
    case 1:
    default:
        return _async_epilog(_ASYNC_RES(f.res, AsyncResult::Complete), pCallee);  // == async_return(res)
    }
}

// Call counters for the args-once proof.
int g_leafFirst = 0;
int g_leafResume = 0;

// First-call entry: receives args, copies them into the frame, then dispatches.
static async_res_t LeafLowered(AsyncFrame** pCallee, int ms, int res)
{
    g_leafFirst++;
    bool first = !*pCallee;
    union { async_prolog_t p; _async_prolog_t u; } pr { _async_prolog(pCallee, &leafSpec) };
    LeafFrame& f = *(LeafFrame*)pr.u.frame;
    if (first) { f.state = 0; f.ms = ms; f.res = res; }
    return LeafStep(pCallee, f);
}

// Resume entry: frame-only, NO args re-passed or re-evaluated.
static async_res_t LeafLowered_resume(AsyncFrame** pCallee)
{
    g_leafResume++;
    union { async_prolog_t p; _async_prolog_t u; } pr { _async_prolog(pCallee, &leafSpec) };
    LeafFrame& f = *(LeafFrame*)pr.u.frame;
    return LeafStep(pCallee, f);
}

struct ParentFrame
{
    AsyncFrame __async;     // MUST be first
    int state;
    int ms, res, add;       // args
    int x;                  // local (child result)
};

static const AsyncSpec parentSpec =
{
    MemPoolGet<ParentFrame>(), sizeof(ParentFrame), nullptr, &_async_epilog
};

static async_res_t ParentStep(AsyncFrame** pCallee, ParentFrame& f)
{
    for (;;)
    {
        switch (f.state)
        {
        case 0:     // first reach of the await: evaluate args once, call child
        {
            f.__async.callee = nullptr;
            __async_res_t cr { LeafLowered(&f.__async.callee, f.ms, f.res) };
            if (cr.u.type != AsyncResult::Complete) { f.state = 1; return _async_wait_or_rethrow(cr.p, pCallee); }
            f.x = cr.u.value;
            f.state = 2;
            continue;
        }
        case 1:     // resumed after child suspended: re-enter child WITHOUT re-passing args
        {
            __async_res_t cr { LeafLowered_resume(&f.__async.callee) };
            if (cr.u.type != AsyncResult::Complete) return _async_wait_or_rethrow(cr.p, pCallee);
            f.x = cr.u.value;
            f.state = 2;
            continue;
        }
        case 2:
        default:
            return _async_epilog(_ASYNC_RES(f.x + f.add, AsyncResult::Complete), pCallee);
        }
    }
}

static async_res_t ParentLowered(AsyncFrame** pCallee, int ms, int res, int add)
{
    bool first = !*pCallee;
    union { async_prolog_t p; _async_prolog_t u; } pr { _async_prolog(pCallee, &parentSpec) };
    ParentFrame& f = *(ParentFrame*)pr.u.frame;
    if (first) { f.state = 0; f.ms = ms; f.res = res; f.add = add; }
    return ParentStep(pCallee, f);
}

//============================================================================
// Tests
//============================================================================

TEST_CASE("10 Lowered leaf matches macro")
{
    struct { AsyncFrame* p = NULL; async_res_t Step() { return LeafMacro(&p, 10, 30); } } m;
    struct { AsyncFrame* p = NULL; async_res_t Step() { return LeafLowered(&p, 10, 30); } } l;

    auto rm = m.Step();
    auto rl = l.Step();
    AssertEqual(_ASYNC_RES_TYPE(rl), _ASYNC_RES_TYPE(rm));
    AssertEqual(_ASYNC_RES_VALUE(rl), _ASYNC_RES_VALUE(rm));
    AssertEqual(_ASYNC_RES_TYPE(rl), AsyncResult::SleepMilliseconds);
    AssertEqual(_ASYNC_RES_VALUE(rl), 10);
    AssertNotEqual(l.p, (AsyncFrame*)NULL);     // frame allocated

    // resume via the frame-only entry
    rm = m.Step();
    rl = LeafLowered_resume(&l.p);
    AssertEqual(_ASYNC_RES_TYPE(rl), _ASYNC_RES_TYPE(rm));
    AssertEqual(_ASYNC_RES_VALUE(rl), _ASYNC_RES_VALUE(rm));
    AssertEqual(_ASYNC_RES_TYPE(rl), AsyncResult::Complete);
    AssertEqual(_ASYNC_RES_VALUE(rl), 30);
    AssertEqual(l.p, (AsyncFrame*)NULL);        // frame freed + slot nulled
}

TEST_CASE("11 Lowered parent+child matches macro")
{
    struct { AsyncFrame* p = NULL; async_res_t Step() { return ParentMacro(&p, 10, 30, 5); } } m;
    struct { AsyncFrame* p = NULL; async_res_t Step() { return ParentLowered(&p, 10, 30, 5); } } l;

    auto rm = m.Step();
    auto rl = l.Step();
    AssertEqual(_ASYNC_RES_TYPE(rl), _ASYNC_RES_TYPE(rm));   // both propagate the child's sleep up
    AssertEqual(_ASYNC_RES_VALUE(rl), _ASYNC_RES_VALUE(rm));
    AssertEqual(_ASYNC_RES_TYPE(rl), AsyncResult::SleepMilliseconds);
    AssertEqual(_ASYNC_RES_VALUE(rl), 10);

    rm = m.Step();
    rl = l.Step();
    AssertEqual(_ASYNC_RES_TYPE(rl), _ASYNC_RES_TYPE(rm));
    AssertEqual(_ASYNC_RES_VALUE(rl), _ASYNC_RES_VALUE(rm));
    AssertEqual(_ASYNC_RES_TYPE(rl), AsyncResult::Complete);
    AssertEqual(_ASYNC_RES_VALUE(rl), 35);                  // 30 + 5
    AssertEqual(l.p, (AsyncFrame*)NULL);
}

// Proves the payoff. The macro await re-invokes the child on resume, so a
// side-effecting await argument is evaluated TWICE; the lowered form binds args
// once (first-call entry) and resumes through the arg-less entry, so the child
// is "entered with args" exactly once.
int g_macroEvals = 0;

async(ParentMacroCounted, int ms, int res) async_def(int x;)
{
    f.x = await(LeafMacro, ms, (g_macroEvals++, res));
    async_return(f.x);
}
async_end

TEST_CASE("12 Lowered binds await args once, macro re-evaluates")
{
    // Macro: the await argument expression runs again on resume.
    g_macroEvals = 0;
    struct { AsyncFrame* p = NULL; async_res_t Step() { return ParentMacroCounted(&p, 10, 30); } } m;
    while (_ASYNC_RES_TYPE(m.Step()) != AsyncResult::Complete) {}
    AssertEqual(g_macroEvals, 2);

    // Lowered: child entered with args exactly once; resumed arg-less.
    g_leafFirst = 0;
    g_leafResume = 0;
    struct { AsyncFrame* p = NULL; async_res_t Step() { return ParentLowered(&p, 10, 30, 0); } } l;
    while (_ASYNC_RES_TYPE(l.Step()) != AsyncResult::Complete) {}
    AssertEqual(g_leafFirst, 1);    // args bound exactly once
    AssertEqual(g_leafResume, 1);   // resumed without re-passing args
}

// Interop + integration: a MACRO task awaits the hand-LOWERED parent, driven by
// the real scheduler. Proves a lowered callee is transparently awaitable by
// existing native code.
TEST_CASE("13 Macro awaits lowered under real scheduler")
{
    static int result = -1;
    kernel::Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(int r;)
        {
            f.r = await(ParentLowered, 10, 30, 5);
            result = f.r;
            async_return(0);
        }
        async_end
    });
    s.Run();
    AssertEqual(result, 35);
}

}
