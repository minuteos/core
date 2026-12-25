/*
 * minuteos/abi.h
 *
 * The async ABI floor for the C#-first kernel (minuteOS 2): the result
 * encoding, the resumable-state shape, and the pools the cs-transpiler's
 * direct-resume emission compiles against. This header is DATA ONLY - the
 * behaviors (_dr* helpers, wait preparation, spawn) live in minuteos/async.h
 * and forward into the C#-authored kernel.
 *
 * There is deliberately NO frame type here: generated frames are opaque heap
 * activation records laid out entirely by the emitter; the kernel's only view
 * of an activation is the TCB's {fn, arg} pair plus the result it passes in.
 *
 * Everything here is ABI: shapes and values must match what the transpiler
 * emits (see CppImplementationGenerator) - change them together or not at all.
 */

#pragma once

#include <cstdint>
#include <cstddef>
#include <new>

// Attribute shorthands for the hand-written floor (generated code spells these
// directly). Defined here, the floor root, so async.h inherits them.
#define ALWAYS_INLINE   __attribute__((always_inline, artificial)) inline
#define NO_INLINE       __attribute__((noinline))

// The collector's data shapes (GcFrameLink mirrors _DrLink below; the tables
// are transpiler-emitted) - pure, so it precedes everything ABI.
#include <minuteos/gc.h>


typedef uint32_t mono_t;
typedef int32_t mono_signed_t;
#define MONO_SIGNED_MAX INT32_MAX

// MONO_FREQUENCY comes from the platform; the emulation platform runs SysTick
// at the emulated core clock, and the kernel currently measures in ticks only.
#ifndef MONO_FREQUENCY
#define MONO_FREQUENCY 1000000
#endif

//! State of asynchronous function execution. The 1.x per-unit Delay*/Sleep*
//! kinds are collapsed: every time value is a raw Timeout (0 = infinite,
//! relative ticks, or absolute | top bit), encoded at the await site by the
//! constexpr Timeout factories - the scheduler decodes exactly one format.
enum struct AsyncResult : intptr_t
{
    Complete,
    Sleep,      //!< stay active; the value bounds the idle sleep (raw Timeout)
    Delay,      //!< park until the deadline (raw Timeout; 0 is due now)

    _WaitInvertedMask = 0x1,
    _WaitAcquireMask = 0x2,
    _WaitSignalMask = 0x4,

    Wait = 0x10,
    WaitInverted = Wait | _WaitInvertedMask,
    WaitAcquire = Wait | _WaitAcquireMask,
    WaitSignal = Wait | _WaitSignalMask | _WaitInvertedMask,
    WaitInvertedSignal = Wait | _WaitSignalMask,
    _WaitEnd = 0x17,

    Continue = 0x18,    //!< re-call the (repointed) task fn immediately (direct-resume trampoline)
    Collect = 0x19,     //!< a [Collected] allocation found the arena full (value = type index):
                        //!< collect at scheduler scope, retry, resume with the block (docs/gc.md)
    Allocated = 0x1A,   //!< the retried block, delivered through TCB.res: tagged so the root walk
                        //!< marks a block in flight between the collection and the task's resume

    //! The kernel's own exception (every negative type is one): a [Collected]
    //! allocation the arena cannot satisfy even after a full collection
    //! (value = type index). Delivered to the requesting task's allocation
    //! site, it propagates through its awaits like any thrown exception.
    GcExhausted = -1,
};

// the emission spells exception types as ::kernel::ExceptionType
namespace kernel { using ExceptionType = AsyncResult; }

struct _async_res_t
{
    intptr_t value;
    AsyncResult type;
    bool IsException() const { return intptr_t(type) < 0; }
};

// The async result travels in registers on every target - encoded directly,
// no template machinery. On 32-bit targets the {value, type} pair is one
// 64-bit scalar (AAPCS returns fundamental 64-bit types in r0/r1; a composite
// would go through memory). On 64-bit hosts it is the plain two-word struct,
// which SysV/AAPCS64 already return in a register pair.
#if UINTPTR_MAX == 0xFFFFFFFFu
static_assert(__BYTE_ORDER__ == __ORDER_LITTLE_ENDIAN__,
    "the packed async result overlays a little-endian {value, type} pair");
typedef uint64_t async_res_t;
constexpr static intptr_t _ASYNC_RES_VALUE(async_res_t res) { return (intptr_t)(int32_t)res; }
constexpr static AsyncResult _ASYNC_RES_TYPE(async_res_t res) { return (AsyncResult)(intptr_t)(int32_t)(res >> 32); }
constexpr static async_res_t _ASYNC_RES(intptr_t value, AsyncResult type)
    { return (uint32_t)value | ((uint64_t)(uint32_t)(intptr_t)type << 32); }
#else
typedef _async_res_t async_res_t;
constexpr static intptr_t _ASYNC_RES_VALUE(async_res_t res) { return res.value; }
constexpr static AsyncResult _ASYNC_RES_TYPE(async_res_t res) { return res.type; }
constexpr static async_res_t _ASYNC_RES(intptr_t value, AsyncResult type) { return { value, type }; }
#endif

union __async_res_t { async_res_t p; _async_res_t u; };
constexpr static bool _ASYNC_RES_IS_EXCEPTION(async_res_t res)
    { return (intptr_t)_ASYNC_RES_TYPE(res) < 0; }
constexpr static AsyncResult operator &(AsyncResult type, AsyncResult flag)
    { return (AsyncResult)((intptr_t)(type) & (intptr_t)(flag)); }
constexpr static bool operator &&(AsyncResult type, AsyncResult flag)
    { return (type & flag) != AsyncResult::Complete; }

//! A resumable activation state: the shape of every generated state function
//! and every task-level resume target. `frame` is opaque to everything except
//! the code generated for that specific frame type; `in` delivers the incoming
//! result (child completion, wait outcome) in registers.
typedef async_res_t (*_drState)(void* frame, async_res_t in);

//! The call linkage record at the head of every generated async frame - the
//! heap activation record's return address + saved frame pointer: where the
//! result goes when this activation completes after suspending, plus the
//! has-suspended flag that picks completion-by-return vs by-trampoline.
//! A glue<->emitter convention (minuteos/async.h / CppImplementationGenerator);
//! the kernel never reads it.
struct _DrLink
{
    _drState ret;
    void* retf;
    bool suspended;
    // The collector's root map for this activation (docs/gc.md): stored by
    // _drEnter from the transpiler's per-frame table, null for a frame type
    // with no collected slots and for worker blocks. The only word here the
    // kernel glue reads - through the layout-identical GcFrameLink.
    const GcFrameMap* map;
};
static_assert(sizeof(_DrLink) == sizeof(GcFrameLink)
    && offsetof(_DrLink, retf) == offsetof(GcFrameLink, retf)
    && offsetof(_DrLink, map) == offsetof(GcFrameLink, map),
    "GcFrameLink must mirror _DrLink - the collector walks frame chains through it");

//! Timeout value semantics (1.x kernel/Timeout.h subset): 0 = infinite,
//! <= MONO_SIGNED_MAX = relative ticks, else absolute | top bit.
class Timeout
{
public:
    constexpr Timeout() : value(0) {}
    static constexpr Timeout Absolute(mono_t instant) { return Timeout(instant | (mono_t(MONO_SIGNED_MAX) + 1)); }
    static constexpr Timeout Ticks(mono_t v) { return Timeout(v); }
    static constexpr Timeout Milliseconds(mono_t v) { return Ticks(v * (MONO_FREQUENCY / 1000)); }
    static constexpr Timeout Seconds(mono_t v) { return Ticks(v * MONO_FREQUENCY); }
    static constexpr Timeout Infinite() { return Timeout(); }

    constexpr bool IsInfinite() const { return value == 0; }
    constexpr bool IsAbsolute() const { return value > MONO_SIGNED_MAX; }
    constexpr bool IsRelative() const { return value <= MONO_SIGNED_MAX; }
    ALWAYS_INLINE mono_signed_t Relative(mono_t to) const { return IsRelative() ? value : mono_signed_t((value - to) << 1) >> 1; }
    ALWAYS_INLINE mono_t ToMono(mono_t base) const { return base + Relative(base); }
    static constexpr mono_t __raw_value(const Timeout& timeout) { return timeout.value; }
    constexpr Timeout(mono_t value) : value(value) {}
    mono_t value;
};

//! Pool size classes round up to this (v1 MEMPOOL_GRANULARITY semantics);
//! types whose rounded sizes match share one pool, and freed blocks of one
//! type recycle into any other of the same class.
#ifndef MEMPOOL_GRANULARITY
#define MEMPOOL_GRANULARITY     (4 * sizeof(intptr_t))
#endif

// power-of-two >= 8: keeps the rounding a mask and every carved block
// 8-aligned (frames hold 64-bit results; __heap_start is 8-aligned)
static_assert(MEMPOOL_GRANULARITY >= 8 && (MEMPOOL_GRANULARITY & (MEMPOOL_GRANULARITY - 1)) == 0,
    "MEMPOOL_GRANULARITY must be a power of two >= 8");

// heap bounds come from the linker script (see targets/cortex-m/sections.ld);
// the collected arena (docs/gc.md) is its own region there, so one range
// check separates collected objects from pools, frames, statics and stack
extern char __heap_start, __heap_end;
extern char __gc_start, __gc_end;
//! Shared heap watermark: pools grow on demand by carving from the heap and
//! never shrink - freed blocks stay on their size class's freelist.
inline char* _poolBrk = &__heap_start;

//! Size-class freelist pool - the minimal allocator behind MemPoolGet<T>().
//! Frames and tasks recycle constantly; Alloc never clears the block (the
//! dialect guarantees no read-before-write of frame slots instead).
class MemPool
{
public:
    constexpr MemPool(size_t itemSize) : itemSize(itemSize), freeList(NULL) {}

    void* Alloc()
    {
        if (void* p = freeList) { freeList = *(_link_t*)p; return p; }
        return AllocNew();
    }
    void Free(void* p) { *(_link_t*)p = freeList; freeList = p; }

private:
    // The freelist link overlays the first word of whatever object the block
    // held, so it is read and written through a may_alias type. Through a
    // plain void** the compiler may assume the link store cannot touch a
    // field of the freed object and, once Free is inlined next to a pending
    // read of that field, order the read after it - clang does exactly that
    // (`a->v + b->v` followed by the release of a and b read the link as b->v).
    typedef void* __attribute__((may_alias)) _link_t;

    NO_INLINE void* AllocNew()
    {
        char* p = _poolBrk;
        if (size_t(&__heap_end - p) >= itemSize) { _poolBrk = p + itemSize; return p; }
        for (;;) { }    // heap exhausted - hang loudly (placeholder diagnostics)
    }

    size_t itemSize;
    void* freeList;
};

constexpr size_t _poolSizeClass(size_t size)
    { return (size + MEMPOOL_GRANULARITY - 1) & ~size_t(MEMPOOL_GRANULARITY - 1); }

//! One pool per size class. Inline variables with constexpr construction: the
//! pool address is a constant expression usable in constant initializers -
//! the image has no dynamic initializers and needs no .init_array walk at
//! reset. Keyed by the rounded size, so the linker dedupes same-class pools
//! across types and translation units.
template<size_t sizeClass> inline MemPool _poolFor { sizeClass };
template<typename T> ALWAYS_INLINE constexpr MemPool* MemPoolGet()
    { return &_poolFor<_poolSizeClass(sizeof(T))>; }

//! A Tier-1 owner's release. Called with `0`, which prefers `int`: the overload only a class with members to release first has.
template<typename T> ALWAYS_INLINE auto _own_release(T* p, int) -> decltype(T::__release(p)) { T::__release(p); }
template<typename T> ALWAYS_INLINE void _own_release(T* p, long) { MemPoolGet<T>()->Free(p); }
template<typename T> ALWAYS_INLINE void _own_put(T*& slot, T* owner) { T* held = slot; slot = owner; if (held) _own_release(held, 0); }
template<typename T> ALWAYS_INLINE void _own_drop(T*& slot) { if (T* held = slot) { slot = nullptr; _own_release(held, 0); } }
template<typename T> ALWAYS_INLINE T* _own_take(T*& slot) { T* held = slot; slot = nullptr; return held; }

//! The address of a temporary: valid to the end of the full-expression, no further.
template<typename T> ALWAYS_INLINE T* _temporary(T&& v) { return &v; }
