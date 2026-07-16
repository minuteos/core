/*
 * minuteos/abi.h
 *
 * The async ABI floor for the C#-first kernel (minuteOS 2): the frame/result
 * types the cs-transpiler's direct-resume emission compiles against, extracted
 * from minuteOS 1.x kernel/async.h. This header is DATA ONLY - the behaviors
 * (_dr* helpers, wait preparation, spawn) live in minuteos/async.h
 * and forward into the C#-authored kernel.
 *
 * Everything here is ABI: shapes and values must match what the transpiler
 * emits (see CppImplementationGenerator) - change them together or not at all.
 *
 * PROVISIONAL: this floor is emulator-proven but not final; the remaining
 * rework (transpiler-managed pool layout) is tracked in docs/abi-review.md.
 */

#pragma once

#include <cstdint>
#include <cstddef>
#include <new>

// Attribute shorthands for the hand-written floor (generated code spells these
// directly). Defined here, the floor root, so async.h inherits them.
#define ALWAYS_INLINE   __attribute__((always_inline, artificial)) inline
#define NO_INLINE       __attribute__((noinline))


typedef uint32_t mono_t;
typedef int32_t mono_signed_t;
#define MONO_SIGNED_MAX INT32_MAX

typedef const void* contptr_t;

// MONO_FREQUENCY comes from the platform; the emulation platform runs SysTick
// at the emulated core clock, and the kernel currently measures in ticks only.
#ifndef MONO_FREQUENCY
#define MONO_FREQUENCY 1000000
#endif

//! State of asynchronous function execution (1.x kernel/async.h, verbatim)
enum struct AsyncResult : intptr_t
{
    Complete,
    SleepTimeout, SleepUntil, SleepTicks, SleepSeconds, SleepMilliseconds,
    DelayTimeout, DelayUntil, DelayTicks, DelaySeconds, DelayMilliseconds,
    WaitMultiple,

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
constexpr static AsyncResult operator &(AsyncResult type, AsyncResult flag)
    { return (AsyncResult)((intptr_t)(type) & (intptr_t)(flag)); }
constexpr static bool operator &&(AsyncResult type, AsyncResult flag)
    { return (type & flag) != AsyncResult::Complete; }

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

struct AsyncFrame;

//! Static definition of an asynchronous function (1.x layout; start/exit unused
//! by the direct-resume path but kept for shape compatibility)
struct AsyncSpec
{
    class MemPool* pool;
    size_t frameSize;
    contptr_t start;
    async_res_t (*exit)(async_res_t res, AsyncFrame** pCallee);
    async_res_t (*resume)(AsyncFrame* frame);   //!< direct-resume entry; NULL marks a re-walk boundary
};

//! Header of every async frame (1.x layout, verbatim)
struct AsyncFrame
{
    union
    {
        struct
        {
            uintptr_t children;
            AsyncFrame* callee;
        };
        struct
        {
            mono_t waitTimeout;     //!< raw Timeout value for the wait
            uintptr_t* waitPtr;     //!< word being monitored
        };
        __async_res_t waitResult;
    };
    contptr_t cont;
    const AsyncSpec* spec;

    async_res_t _prepare_wait(AsyncResult type, uintptr_t mask, uintptr_t expect);
    async_res_t _prepare_wait(AsyncResult type);
};

//! The state continuation stored in cont by the split-state emission.
typedef async_res_t (*async_state_fn)(AsyncFrame*);
//! Reads the continuation as a callable state function (split-state ABI).
ALWAYS_INLINE async_state_fn _abiCont(AsyncFrame* f) { return (async_state_fn)f->cont; }

//! The C# kernel writes wait results through this (no union-member syntax in C#).
ALWAYS_INLINE void _abiSetWaitResult(AsyncFrame* f, intptr_t value, AsyncResult type)
    { f->waitResult.u = { value, type }; }

//! Reads the raw wait timeout (union member) for the C# kernel.
ALWAYS_INLINE mono_t _abiWaitTimeout(AsyncFrame* f) { return f->waitTimeout; }
//! Reads the wait pointer (union member) for the C# kernel.
ALWAYS_INLINE uintptr_t* _abiWaitPtr(AsyncFrame* f) { return f->waitPtr; }
//! Clears the wait pointer after the scheduler captured it (1.x does the same).
ALWAYS_INLINE void _abiClearWaitPtr(AsyncFrame* f) { f->waitPtr = NULL; }

//! A synthetic root spec: resume == NULL marks the re-walk boundary that
//! completion hands back to via the task's captured return resume.
inline const AsyncSpec _abiRootSpec = {};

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

// heap bounds come from the target's linker script (see targets/*/link.ld)
extern char __heap_start, __heap_end;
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
        if (void* p = freeList) { freeList = *(void**)p; return p; }
        return AllocNew();
    }
    void Free(void* p) { *(void**)p = freeList; freeList = p; }

private:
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
//! pool address is a constant expression, so the generated AsyncSpec statics
//! CONST-initialize into .data - the image has no dynamic initializers and
//! needs no .init_array walk at reset. Keyed by the rounded size, so the
//! linker dedupes same-class pools across types and translation units.
template<size_t sizeClass> inline MemPool _poolFor { sizeClass };
template<typename T> ALWAYS_INLINE constexpr MemPool* MemPoolGet()
    { return &_poolFor<_poolSizeClass(sizeof(T))>; }

//! 1.x epilog hook referenced by every generated spec; the direct-resume path
//! frees frames in _drComplete/_drPropagate, so this is never invoked.
inline async_res_t _async_epilog(async_res_t res, AsyncFrame**) { return res; }
