/*
 * Copyright (c) 2025 triaxis s.r.o.
 * Licensed under the MIT license. See LICENSE.txt file in the repository root
 * for full license information.
 *
 * kernel/tests/sanity/GeneratedThrow.cpp
 *
 * Validates transpiled exception throwing/propagation (minute-cs output,
 * vendored verbatim): frameless inline throw, framed post-suspension throw,
 * propagation through transpiled parents to a native await_catch.
 */

#include <testrunner/TestCase.h>

#include <kernel/kernel.h>
#include <kernel/async_transpiled.h>
#include <base/MemPool.h>

// ===== generated: Probe.h =====



namespace gen_throw
{
DECLARE_EXCEPTION(GenTimeoutError);
class ThrowWorker
{
public:
    async_res_t Leaf(AsyncFrame& __caller, int x);
    async_res_t SlowThrow(AsyncFrame& __caller, int x);
    async_res_t _SlowThrow_body(AsyncFrame* __base, int __state);   // transpiler-internal
    static async_res_t _SlowThrow_step(AsyncFrame* __base);   // transpiler-internal
    async_res_t Outer(AsyncFrame& __caller, int x);
    async_res_t _Outer_body(AsyncFrame* __base, int __state);   // transpiler-internal
    static async_res_t _Outer_step(AsyncFrame* __base);   // transpiler-internal
    async_res_t Chain(AsyncFrame& __caller, int x);
    async_res_t _Chain_body(AsyncFrame* __base, int __state);   // transpiler-internal
    static async_res_t _Chain_step(AsyncFrame* __base);   // transpiler-internal
};

}

// ===== generated: Probe.cpp =====


namespace gen_throw
{

DEFINE_EXCEPTION(GenTimeoutError);

#line 10 "Probe.cs"
async_res_t ThrowWorker::Leaf(AsyncFrame&, int x)
{
#line 12 "Probe.cs"
    if (x < 0)
#line 13 "Probe.cs"
        return _ASYNC_RES((intptr_t)(x), (AsyncResult)::kernel::ExceptionType(GenTimeoutError));
#line 14 "Probe.cs"
    return _ASYNC_RES((intptr_t)(x * 2), AsyncResult::Complete);
}

namespace { struct __frame_ThrowWorker_SlowThrow { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; ThrowWorker* __self; int x; }; }

#line 18 "Probe.cs"
async_res_t ThrowWorker::_SlowThrow_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_ThrowWorker_SlowThrow& f = *(__frame_ThrowWorker_SlowThrow*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            #line 20 "Probe.cs"
            f.__async.cont = (contptr_t)(intptr_t)1; f.__suspended = true;
            return _drSuspend(&f.__async, _ASYNC_RES(1, AsyncResult::DelayMilliseconds));
        }
        case 1:
        {
            #line 21 "Probe.cs"
            if (f.x < 0)
            #line 22 "Probe.cs"
                return _drThrow(&f.__async, f.__caller, f.__suspended, (intptr_t)(f.x), ::kernel::ExceptionType(GenTimeoutError));
            #line 23 "Probe.cs"
            return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)(f.x + 1));
        }
        }
    }
}

async_res_t ThrowWorker::_SlowThrow_step(AsyncFrame* __base) { return ((__frame_ThrowWorker_SlowThrow*)__base)->__self->_SlowThrow_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_ThrowWorker_SlowThrow_spec = { MemPoolGet<__frame_ThrowWorker_SlowThrow>(), sizeof(__frame_ThrowWorker_SlowThrow), nullptr, &_async_epilog, &ThrowWorker::_SlowThrow_step };

#line 18 "Probe.cs"
async_res_t ThrowWorker::SlowThrow(AsyncFrame& __caller, int x)
{
    auto* __f = (__frame_ThrowWorker_SlowThrow*)__frame_ThrowWorker_SlowThrow_spec.pool->Alloc();
    __f->__async.spec = &__frame_ThrowWorker_SlowThrow_spec;
    __f->__caller = &__caller;
    __f->__suspended = false;
    __f->__self = this;
    __f->x = x;
    return _SlowThrow_body(&__f->__async, 0);
}

namespace { struct __frame_ThrowWorker_Outer { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; ThrowWorker* __self; int _x_w; int v; }; }

#line 27 "Probe.cs"
async_res_t ThrowWorker::_Outer_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_ThrowWorker_Outer& f = *(__frame_ThrowWorker_Outer*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            #line 29 "Probe.cs"
            { __async_res_t __r { Leaf(f.__async, f._x_w) };
            if (__r.u.IsException()) return _drPropagate(&f.__async, f.__caller, f.__suspended, __r.u);
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)1; f.__suspended = true; return __r.p; }
            f.v = __r.u.value; }
            __state = 2; continue;
        }
        case 1:
        {
            if (f.__async.waitResult.u.IsException()) return _drPropagate(&f.__async, f.__caller, f.__suspended, f.__async.waitResult.u);
            f.v = f.__async.waitResult.u.value;
            __state = 2; continue;
        }
        case 2:
        {
            #line 30 "Probe.cs"
            f.__async.cont = (contptr_t)(intptr_t)3; f.__suspended = true;
            return _drSuspend(&f.__async, _ASYNC_RES(1, AsyncResult::DelayMilliseconds));
        }
        case 3:
        {
            #line 31 "Probe.cs"
            { __async_res_t __r { Leaf(f.__async, f.v) };
            if (__r.u.IsException()) return _drPropagate(&f.__async, f.__caller, f.__suspended, __r.u);
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)4; f.__suspended = true; return __r.p; }
            f._x_w = __r.u.value; }
            __state = 5; continue;
        }
        case 4:
        {
            if (f.__async.waitResult.u.IsException()) return _drPropagate(&f.__async, f.__caller, f.__suspended, f.__async.waitResult.u);
            f._x_w = f.__async.waitResult.u.value;
            __state = 5; continue;
        }
        case 5:
        {
            #line 32 "Probe.cs"
            return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)(f._x_w));
        }
        }
    }
}

async_res_t ThrowWorker::_Outer_step(AsyncFrame* __base) { return ((__frame_ThrowWorker_Outer*)__base)->__self->_Outer_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_ThrowWorker_Outer_spec = { MemPoolGet<__frame_ThrowWorker_Outer>(), sizeof(__frame_ThrowWorker_Outer), nullptr, &_async_epilog, &ThrowWorker::_Outer_step };

#line 27 "Probe.cs"
async_res_t ThrowWorker::Outer(AsyncFrame& __caller, int x)
{
    auto* __f = (__frame_ThrowWorker_Outer*)__frame_ThrowWorker_Outer_spec.pool->Alloc();
    __f->__async.spec = &__frame_ThrowWorker_Outer_spec;
    __f->__caller = &__caller;
    __f->__suspended = false;
    __f->__self = this;
    __f->_x_w = x;
    return _Outer_body(&__f->__async, 0);
}

namespace { struct __frame_ThrowWorker_Chain { AsyncFrame __async; AsyncFrame* __caller; bool __suspended; ThrowWorker* __self; int x; int v; }; }

#line 36 "Probe.cs"
async_res_t ThrowWorker::_Chain_body(AsyncFrame* __base, int __state)
{
    [[maybe_unused]] __frame_ThrowWorker_Chain& f = *(__frame_ThrowWorker_Chain*)__base;
    for (;;)
    {
        switch (__state)
        {
        case 0:
        {
            #line 38 "Probe.cs"
            { __async_res_t __r { SlowThrow(f.__async, f.x) };
            if (__r.u.IsException()) return _drPropagate(&f.__async, f.__caller, f.__suspended, __r.u);
            if (__r.u.type != AsyncResult::Complete) { f.__async.cont = (contptr_t)(intptr_t)1; f.__suspended = true; return __r.p; }
            f.v = __r.u.value; }
            __state = 2; continue;
        }
        case 1:
        {
            if (f.__async.waitResult.u.IsException()) return _drPropagate(&f.__async, f.__caller, f.__suspended, f.__async.waitResult.u);
            f.v = f.__async.waitResult.u.value;
            __state = 2; continue;
        }
        case 2:
        {
            #line 39 "Probe.cs"
            return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)(f.v * 10));
        }
        }
    }
}

async_res_t ThrowWorker::_Chain_step(AsyncFrame* __base) { return ((__frame_ThrowWorker_Chain*)__base)->__self->_Chain_body(__base, (int)(intptr_t)__base->cont); }
static const AsyncSpec __frame_ThrowWorker_Chain_spec = { MemPoolGet<__frame_ThrowWorker_Chain>(), sizeof(__frame_ThrowWorker_Chain), nullptr, &_async_epilog, &ThrowWorker::_Chain_step };

#line 36 "Probe.cs"
async_res_t ThrowWorker::Chain(AsyncFrame& __caller, int x)
{
    auto* __f = (__frame_ThrowWorker_Chain*)__frame_ThrowWorker_Chain_spec.pool->Alloc();
    __f->__async.spec = &__frame_ThrowWorker_Chain_spec;
    __f->__caller = &__caller;
    __f->__suspended = false;
    __f->__self = this;
    __f->x = x;
    return _Chain_body(&__f->__async, 0);
}

}


// ===== tests =====

namespace
{

using namespace gen_throw;

TEST_CASE("43 Generated frameless inline throw reaches native await_catch")
async_test
{
    NO_INLINE async(Run)
    async_def()
    {
        static ThrowWorker w;
        auto res = await_catch(w.Leaf, -7);
        AssertException(res, GenTimeoutError, -7);

        res = await_catch(w.Leaf, 21);
        Assert(res.Success());
        AssertEqual(res.Value(), 42);
    }
    async_end
}
async_test_end

TEST_CASE("44 Generated framed propagation of inline child throw")
async_test
{
    NO_INLINE async(Run)
    async_def()
    {
        static ThrowWorker w;
        auto res = await_catch(w.Outer, -3);
        AssertException(res, GenTimeoutError, -3);

        res = await_catch(w.Outer, 3);
        Assert(res.Success());
        AssertEqual(res.Value(), 12);
    }
    async_end
}
async_test_end

TEST_CASE("45 Generated post-suspension throw propagates through transpiled parent")
async_test
{
    NO_INLINE async(Run)
    async_def()
    {
        static ThrowWorker w;
        auto res = await_catch(w.Chain, -4);
        AssertException(res, GenTimeoutError, -4);

        res = await_catch(w.Chain, 4);
        Assert(res.Success());
        AssertEqual(res.Value(), 50);
    }
    async_end
}
async_test_end

}
