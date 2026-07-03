/*
 * kernel/tests/sanity/GeneratedDirectResume.cpp
 *
 * Validates the cs-transpiler direct-resume code shape (members + __self recovery +
 * entry/body/step split) against the real scheduler.
 *
 * Part A pastes the *verbatim* transpiler output for a class whose async methods
 * await transpiled children (no suspension): proves the generated shape compiles,
 * the AsyncFrame& binding works from a native task, member dispatch + _drComplete
 * inline path are correct.
 *
 * Part B hand-instantiates the generator's *native-await* pattern (a method whose
 * child presents the AsyncFrame** ABI and sleeps): proves the generated shape
 * suspends via _drSuspend and trampolines to a native caller via _drComplete.
 */

#include <testrunner/TestCase.h>

#include <base/MemPool.h>
#include <kernel/async.h>
#include <kernel/Scheduler.h>
#include <kernel/Task.h>
#include <kernel/async_transpiled.h>

// ===== Part A: verbatim transpiler output =====
// (from `class Probe { async Task<int> ReadRegister(int reg) => reg;
//   async Task WriteByte(int value) {} async Task<int> Measure(int a) {
//   int x = await ReadRegister(a); await WriteByte(x); return x; } }`)

class Probe
{
public:
    async_res_t ReadRegister(AsyncFrame& __caller, int reg);
    async_res_t _ReadRegister_body(AsyncFrame* __base, int __state);
    static async_res_t _ReadRegister_step(AsyncFrame* __base);
    async_res_t WriteByte(AsyncFrame& __caller, int value);
    async_res_t _WriteByte_body(AsyncFrame* __base, int __state);
    static async_res_t _WriteByte_step(AsyncFrame* __base);
    async_res_t Measure(AsyncFrame& __caller, int a);
    async_res_t _Measure_body(AsyncFrame* __base, int __state);
    static async_res_t _Measure_step(AsyncFrame* __base);
};

namespace { struct __frame_Probe_ReadRegister { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; Probe* __self; int reg; }; }

async_res_t Probe::_ReadRegister_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_Probe_ReadRegister& f = *(__frame_Probe_ReadRegister*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)(f.reg));
        }
        }
    }
}

async_res_t Probe::_ReadRegister_step(AsyncFrame* __base) { return ((__frame_Probe_ReadRegister*)__base)->__self->_ReadRegister_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_Probe_ReadRegister_spec = { MemPoolGet<__frame_Probe_ReadRegister>(), sizeof(__frame_Probe_ReadRegister), nullptr, &_async_epilog, &Probe::_ReadRegister_step };

async_res_t Probe::ReadRegister(AsyncFrame& __caller, int reg)
{
    auto* __f = (__frame_Probe_ReadRegister*)__frame_Probe_ReadRegister_spec.pool->Alloc();
    __f->__async.spec = &__frame_Probe_ReadRegister_spec;
    __f->__caller = &__caller;
    __f->__suspended = false;
    __f->__self = this;
    __f->reg = reg;
    return _ReadRegister_body(&__f->__async, 0);
}

namespace { struct __frame_Probe_WriteByte { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; Probe* __self; }; }

async_res_t Probe::_WriteByte_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_Probe_WriteByte& f = *(__frame_Probe_WriteByte*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            return _drComplete(&f.__async, f.__caller, f.__suspended, 0);
        }
        }
    }
}

async_res_t Probe::_WriteByte_step(AsyncFrame* __base) { return ((__frame_Probe_WriteByte*)__base)->__self->_WriteByte_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_Probe_WriteByte_spec = { MemPoolGet<__frame_Probe_WriteByte>(), sizeof(__frame_Probe_WriteByte), nullptr, &_async_epilog, &Probe::_WriteByte_step };

async_res_t Probe::WriteByte(AsyncFrame& __caller, int value)
{
    auto* __f = (__frame_Probe_WriteByte*)__frame_Probe_WriteByte_spec.pool->Alloc();
    __f->__async.spec = &__frame_Probe_WriteByte_spec;
    __f->__caller = &__caller;
    __f->__suspended = false;
    __f->__self = this;
    return _WriteByte_body(&__f->__async, 0);
}

namespace { struct __frame_Probe_Measure { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; Probe* __self; int a; int x; }; }

async_res_t Probe::_Measure_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_Probe_Measure& f = *(__frame_Probe_Measure*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            { __async_res_t __r { ReadRegister(f.__async, f.a) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)1; f.__suspended = true; return __r.p; }
            f.x = __r.u.value; }
            __state = 2; continue;
        }
        case 1:
        {
            f.x = f.__async.waitResult.u.value;
            __state = 2; continue;
        }
        case 2:
        {
            { __async_res_t __r { WriteByte(f.__async, f.x) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)3; f.__suspended = true; return __r.p; }
            }
            __state = 4; continue;
        }
        case 3:
        {
            __state = 4; continue;
        }
        case 4:
        {
            return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)(f.x));
        }
        }
    }
}

async_res_t Probe::_Measure_step(AsyncFrame* __base) { return ((__frame_Probe_Measure*)__base)->__self->_Measure_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_Probe_Measure_spec = { MemPoolGet<__frame_Probe_Measure>(), sizeof(__frame_Probe_Measure), nullptr, &_async_epilog, &Probe::_Measure_step };

async_res_t Probe::Measure(AsyncFrame& __caller, int a)
{
    auto* __f = (__frame_Probe_Measure*)__frame_Probe_Measure_spec.pool->Alloc();
    __f->__async.spec = &__frame_Probe_Measure_spec;
    __f->__caller = &__caller;
    __f->__suspended = false;
    __f->__self = this;
    __f->a = a;
    return _Measure_body(&__f->__async, 0);
}

// ===== Part B: native-await pattern (hand-instantiated generator output) =====

namespace
{
// native suspending leaf the generated method awaits
async(Leaf, int v)
async_def()
{
    async_sleep_ms(1);
    async_return(v);
}
async_end
}

// `class Gen { async Task<int> Calc(int a) { int x = await Leaf(a); return x + 1; } }`
// where Leaf is native -> generator emits the native-await path.
class Gen
{
public:
    async_res_t Calc(AsyncFrame& __caller, int a);
    async_res_t _Calc_body(AsyncFrame* __base, int __state);
    static async_res_t _Calc_step(AsyncFrame* __base);
};

namespace { struct __frame_Gen_Calc { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; Gen* __self; int a; int x; }; }

async_res_t Gen::_Calc_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_Gen_Calc& f = *(__frame_Gen_Calc*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            f.__async.callee = NULL;
            __state = 1; continue;
        }
        case 1:
        {
            { __async_res_t __r { Leaf(&f.__async.callee, f.a) };
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)1; f.__suspended = true; return _drSuspend(&f.__async, __r.p); }
            f.x = __r.u.value; }
            __state = 2; continue;
        }
        case 2:
        {
            return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)(f.x + 1));
        }
        }
    }
}

async_res_t Gen::_Calc_step(AsyncFrame* __base) { return ((__frame_Gen_Calc*)__base)->__self->_Calc_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_Gen_Calc_spec = { MemPoolGet<__frame_Gen_Calc>(), sizeof(__frame_Gen_Calc), nullptr, &_async_epilog, &Gen::_Calc_step };

async_res_t Gen::Calc(AsyncFrame& __caller, int a)
{
    auto* __f = (__frame_Gen_Calc*)__frame_Gen_Calc_spec.pool->Alloc();
    __f->__async.spec = &__frame_Gen_Calc_spec;
    __f->__caller = &__caller;
    __f->__suspended = false;
    __f->__self = this;
    __f->a = a;
    return _Calc_body(&__f->__async, 0);
}

// ===== tests =====

namespace
{

TEST_CASE("33 Generated transpiled-child chain (no suspend) under scheduler")
{
    static int result = -1;
    static Probe probe;
    kernel::Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(int r;) { f.r = await(probe.Measure, 7); result = f.r; async_return(0); } async_end
    });
    s.Run();
    AssertEqual(result, 7);   // ReadRegister(7)=7, x=7, return x
}

TEST_CASE("34 Generated native-await suspends and resumes a native caller")
{
    static int result = -1;
    static Gen gen;
    kernel::Scheduler s;
    s.Add([](AsyncFrame** __pCallee) -> async_res_t
    {
        async_def(int r;) { f.r = await(gen.Calc, 5); result = f.r; async_return(0); } async_end
    });
    s.Run();
    AssertEqual(result, 6);   // Leaf(5)=5 after sleep, Calc = x+1 = 6
}

}
