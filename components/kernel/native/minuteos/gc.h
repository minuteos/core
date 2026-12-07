/*
 * minuteos/gc.h
 *
 * The precise collector for [Collected] types (docs/gc.md; docs/memory.md
 * Tier 2): a non-moving, stop-the-world mark-sweep over its own arena, for the
 * shared lifetimes the static tiers reject. Frames and Tier-0/1 objects stay
 * manually managed - their lifetimes are already proven; this covers only the
 * residue, and only for types that opt in.
 *
 * PURE: no kernel or ABI dependency, so docs/gc/test_host.cpp runs it on the
 * host verbatim. The kernel glue (minuteos/async.h) binds the arena to the
 * linker region, decides WHEN to collect (only at scheduler scope - every task
 * is parked in its frames, so there is no machine stack to scan), and walks the
 * TCB queues; this header provides the pieces: typed marking from base
 * pointers (iterative, over a fixed stack), a frame-chain walk, the sweep, and
 * an allocation that never collects on its own.
 *
 * Header word, one per block, immediately before the payload:
 *   live:  (typeIndex << 2)          | mark?GC_MARK
 *   free:  (block stride bytes << 2) | GC_FREE
 * Stride includes the header and rounds to GC_GRAN, so the arena walks
 * linearly from either form. Freelists hold BLOCK bases, the next link in the
 * first payload word (dead payloads are done being data).
 */

#pragma once

#include <stdint.h>
#include <stddef.h>

typedef uintptr_t gcword_t;
// How the collector reads and writes a pointer slot it does not know the
// static type of - a field, a frame slot, a static root, the freelist link in
// a dead payload. may_alias, because those words are also accessed as the
// typed fields they are: through a plain void** the compiler may assume the
// two cannot overlap and reorder across them once the code meets in one
// function (the pool's freelist link was miscompiled exactly so, abi.h).
typedef void* __attribute__((may_alias)) gcslot_t;

#define GC_NOINLINE     __attribute__((noinline))
#define GC_GRAN         8u
// The number of recyclable classes, in GC_GRAN units of block stride: strides
// 8..(GC_CLASSES - 1) * GC_GRAN bytes, i.e. payloads up to 116. The emitted
// tables (__gc.g.cpp) static_assert every [Collected] type fits, so no block is
// ever unlisted.
#ifndef GC_CLASSES
#define GC_CLASSES      16u
#endif
// The mark stack's depth, in entries; it lives in the marking function's own
// frame (one word each), never in static RAM. Deeper graphs than it holds are
// still marked correctly, by rescanning (_gcMarkDrain).
#ifndef GC_MARK_STACK
#define GC_MARK_STACK   16u
#endif
#define GC_MARK         ((gcword_t)1)
#define GC_FREE         ((gcword_t)2)

//! Per-type trace info (transpiler-emitted, indexed by the header's type
//! index): payload size and the byte offsets, relative to the payload, of the
//! fields that may hold collected pointers.
struct GcType
{
    uint16_t size;
    uint16_t nrefs;
    const uint16_t* refs;
};

//! A frame's collected-pointer slots (transpiler-emitted per frame type;
//! offsets relative to the frame base). Frames are roots, never collected.
struct GcFrameMap
{
    uint16_t nrefs;
    const uint16_t* refs;
};

//! The link record at the head of every frame and worker block - layout-
//! identical to the ABI's _DrLink (abi.h asserts it). ret/retf are the
//! scheduler's linkage (the parent activation's resume), map is the
//! collector's addition: null means no collected slots (a worker block, or a
//! frame type without any).
struct GcFrameLink
{
    void* ret;
    void* retf;
    bool suspended;
    const GcFrameMap* map;
};

// The transpiler-emitted tables (__gc.g.cpp), as static members so the
// definitions' initializers may name private fields and statics - every class
// they describe befriends this struct. Weak, so a program without [Collected]
// types links the floor without them - nothing then ever reaches an
// allocation, and the statics walk sees an empty table.
struct GcTables
{
    static const GcType types[] __attribute__((weak));          //!< by header-word type index
    static const uint16_t refs[] __attribute__((weak));         //!< every type's ref offsets, flat (types[].refs points in)
    static void* const statics[] __attribute__((weak));         //!< the address of each static collected-pointer slot
    static const unsigned staticCount __attribute__((weak));
};

inline char* _gcBase;
inline char* _gcBrk;
inline char* _gcEnd;
inline void* _gcFree[GC_CLASSES];

//! Binds the arena (the glue passes the linker region; the host test a buffer).
inline void GcInit(void* base, size_t size)
{
    _gcBase = _gcBrk = (char*)base;
    _gcEnd = (char*)base + size;
    for (unsigned c = 0; c < GC_CLASSES; c++) _gcFree[c] = 0;
}

inline size_t _gcStride(size_t payload)
    { return (payload + sizeof(gcword_t) + (GC_GRAN - 1)) & ~(size_t)(GC_GRAN - 1); }

// A collected-object pointer is always a BASE pointer (the lowering audit,
// docs/gc.md), so membership is one range check - frames, pools, statics,
// stack and MMIO all fall outside the arena.
inline bool _gcInArena(const void* p)
    { return (const char*)p > _gcBase && (const char*)p < _gcBrk; }

// A block's stride, from either header form.
inline size_t _gcBlockStride(gcword_t h)
    { return (h & GC_FREE) ? (size_t)(h >> 2) : _gcStride(GcTables::types[h >> 2].size); }

// Marking is iterative over a fixed stack, so a collection's stack use is a
// constant whatever the object graph - a recursive mark is as deep as the
// longest list, on the scheduler's stack. An object is marked when DISCOVERED
// and scanned when popped; when the stack is full a discovered object stays
// marked-but-unscanned and this flag makes _gcMarkDrain find it again.
// Marking only ever writes header bits: object fields are never borrowed (no
// pointer reversal), so an interrupt reading the graph mid-collection sees it
// intact (docs/gc.md).
inline bool _gcOverflow;

// Marks p when it is a live, unmarked object; true when it then needs scanning.
inline bool _gcVisit(void* p)
{
    if (!_gcInArena(p))
        return false;
    gcword_t* h = (gcword_t*)p - 1;
    if (*h & (GC_MARK | GC_FREE))
        return false;
    *h |= GC_MARK;
    return true;
}

// Scans a marked object and everything reachable from it. A list needs one
// stack entry (pop the node, push its successor); depth grows with fan-out.
inline GC_NOINLINE void _gcScan(void* p)
{
    void* stack[GC_MARK_STACK];
    unsigned sp = 0;
    for (;;)
    {
        const GcType& t = GcTables::types[*((gcword_t*)p - 1) >> 2];
        for (unsigned i = 0; i < t.nrefs; i++)
        {
            void* c = *(gcslot_t*)((char*)p + t.refs[i]);
            if (_gcVisit(c))
            {
                if (sp < GC_MARK_STACK) stack[sp++] = c;
                else _gcOverflow = true;
            }
        }
        if (!sp)
            return;
        p = stack[--sp];
    }
}

inline void _gcMark(void* p) { if (_gcVisit(p)) _gcScan(p); }

// Completes the marking once the roots are in: while an overflow left marked
// objects unscanned, walk the arena and rescan every marked one (rescanning a
// finished object finds nothing new). Overflow is only ever set by a NEWLY
// marked object, so each extra pass makes progress and the loop terminates;
// without an overflow it costs one flag test.
inline GC_NOINLINE void _gcMarkDrain()
{
    while (_gcOverflow)
    {
        _gcOverflow = false;
        for (char* b = _gcBase; b < _gcBrk; )
        {
            gcword_t h = *(gcword_t*)b;
            if ((h & (GC_FREE | GC_MARK)) == GC_MARK)
                _gcScan(b + sizeof(gcword_t));
            b += _gcBlockStride(h);
        }
    }
}

//! Marks from the static root slots.
inline void GcMarkStatics()
{
    if (!&GcTables::staticCount) return;
    for (unsigned i = 0; i < GcTables::staticCount; i++)
        _gcMark(*(gcslot_t*)GcTables::statics[i]);
}

//! Marks one root value the glue holds outside any frame - a block in flight
//! in a task's pending result. Non-arena values are ignored, but the caller
//! must know the value IS a base pointer (the glue checks the result tag):
//! an arbitrary scalar that happened to fall in the arena range would be
//! read as a header.
inline void GcMarkRoot(void* p) { _gcMark(p); }

//! Marks from a parked task's frame chain: the leaf activation the task will
//! resume, then each parent through the linkage, up to the sentinel the root
//! frame links to (the scheduler passes the TCB itself - the spawn root's
//! retf). A block with no map (a worker, a frame with no collected slots)
//! contributes nothing but keeps the chain going.
inline void GcMarkChain(const void* leaf, const void* sentinel)
{
    for (auto* f = (const GcFrameLink*)leaf; f && f != sentinel; f = (const GcFrameLink*)f->retf)
        if (f->map)
            for (unsigned r = 0; r < f->map->nrefs; r++)
                _gcMark(*(gcslot_t*)((const char*)f + f->map->refs[r]));
}

//! The sweep - after completing the marking (_gcMarkDrain: the callers mark
//! their roots and call this, so an overflowed mark can never be swept
//! half-done): freelists rebuild from scratch (a surviving stale entry would
//! double-list a block), dead and already-free blocks rejoin their class,
//! live ones unmark for the next cycle. Never coalesces - the MemPool
//! discipline: a class's blocks recycle within the class.
inline GC_NOINLINE void GcSweep()
{
    _gcMarkDrain();
    for (unsigned c = 0; c < GC_CLASSES; c++) _gcFree[c] = 0;
    for (char* b = _gcBase; b < _gcBrk; )
    {
        gcword_t h = *(gcword_t*)b;
        size_t n = _gcBlockStride(h);
        if ((h & (GC_FREE | GC_MARK)) == GC_MARK)
            *(gcword_t*)b = h & ~GC_MARK;
        else
        {
            *(gcword_t*)b = ((gcword_t)n << 2) | GC_FREE;
            unsigned cls = (unsigned)(n / GC_GRAN);
            if (cls < GC_CLASSES)
            {
                *(gcslot_t*)(b + sizeof(gcword_t)) = _gcFree[cls];
                _gcFree[cls] = b;
            }
        }
        b += n;
    }
}

//! Allocates a collected object of the given type from a recycled block or the
//! arena bump, or returns null when both are exhausted. It NEVER collects:
//! a collection may only run where every collected pointer is framed or
//! static, which is scheduler scope - the glue makes exhausted allocation
//! suspend (docs/gc.md, the safepoint contract). Ref slots come back null: the
//! dialect zero-inits nothing, but a collection between the allocation and
//! the constructor's stores must never trace garbage.
inline GC_NOINLINE void* GcTryAlloc(unsigned typeIdx)
{
    const GcType& t = GcTables::types[typeIdx];
    size_t n = _gcStride(t.size);
    unsigned cls = (unsigned)(n / GC_GRAN);
    char* b;
    if (cls < GC_CLASSES && _gcFree[cls])
    {
        b = (char*)_gcFree[cls];
        _gcFree[cls] = *(gcslot_t*)(b + sizeof(gcword_t));
    }
    else if ((size_t)(_gcEnd - _gcBrk) >= n)
    {
        b = _gcBrk;
        _gcBrk += n;
    }
    else
        return 0;
    *(gcword_t*)b = (gcword_t)typeIdx << 2;
    void* obj = b + sizeof(gcword_t);
    for (unsigned i = 0; i < t.nrefs; i++)
        *(gcslot_t*)((char*)obj + t.refs[i]) = 0;
    return obj;
}

// Introspection for the host test.
inline size_t GcArenaUsed() { return (size_t)(_gcBrk - _gcBase); }
inline unsigned GcLiveCount()
{
    unsigned live = 0;
    for (char* b = _gcBase; b < _gcBrk; )
    {
        gcword_t h = *(gcword_t*)b;
        if (!(h & GC_FREE)) live++;
        b += _gcBlockStride(h);
    }
    return live;
}
