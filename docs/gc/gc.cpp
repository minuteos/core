/*
 * gc.cpp - the collector runtime (design study; see gc.h and docs/gc.md).
 *
 * Header word, one per block, immediately before the payload:
 *   live:  (typeIndex << 2)          | mark?GC_MARK
 *   free:  (block stride bytes << 2) | GC_FREE
 * Stride includes the header and rounds to GC_GRAN, so the arena walks
 * linearly from either form. Freelists hold BLOCK bases, the next link in
 * the first payload word (dead payloads are done being data).
 */

#include "gc.h"

static char* _base;
static char* _brk;
static char* _end;
static void* _free[GC_CLASSES];

static inline size_t Stride(size_t payload)
    { return (payload + sizeof(gcword_t) + (GC_GRAN - 1)) & ~(size_t)(GC_GRAN - 1); }

void GcInit(void* base, size_t size)
{
    _base = _brk = (char*)base;
    _end = (char*)base + size;
    for (unsigned c = 0; c < GC_CLASSES; c++) _free[c] = 0;
}

// A collected-object pointer is always a BASE pointer (the lowering audit,
// docs/gc.md), so membership is one range check - frames, pools, statics,
// stack and MMIO all fall outside the arena.
static inline bool InArena(const void* p)
    { return (const char*)p > _base && (const char*)p < _brk; }

// Depth-first over the typed edges. Recursion is the study's choice (depth =
// object-graph depth on the scheduler's otherwise-empty stack); production
// would bound it with a small mark stack - docs/gc.md, open items.
static void Mark(void* p)
{
    if (!InArena(p))
        return;
    gcword_t* h = (gcword_t*)p - 1;
    if (*h & (GC_MARK | GC_FREE))
        return;
    *h |= GC_MARK;
    const GcType& t = _gcTypes[*h >> 2];
    for (unsigned i = 0; i < t.nrefs; i++)
        Mark(*(void**)((char*)p + t.refs[i]));
}

// Freelists rebuild from scratch each sweep - a surviving stale entry would
// double-list a block. Never coalesces, the MemPool discipline: a class's
// blocks recycle within the class.
static void Sweep()
{
    for (unsigned c = 0; c < GC_CLASSES; c++) _free[c] = 0;
    for (char* b = _base; b < _brk; )
    {
        gcword_t h = *(gcword_t*)b;
        size_t n = (h & GC_FREE) ? (size_t)(h >> 2) : Stride(_gcTypes[h >> 2].size);
        if ((h & (GC_FREE | GC_MARK)) == GC_MARK)
            *(gcword_t*)b = h & ~GC_MARK;           // live: unmark for the next cycle
        else
        {
            *(gcword_t*)b = ((gcword_t)n << 2) | GC_FREE;
            unsigned cls = (unsigned)(n / GC_GRAN);
            if (cls < GC_CLASSES)                   // GC_CLASSES covers the largest type
            {
                *(void**)(b + sizeof(gcword_t)) = _free[cls];
                _free[cls] = b;
            }
        }
        b += n;
    }
}

void GcCollect()
{
    for (unsigned i = 0; i < _gcStaticCount; i++)
        Mark(*_gcStatics[i]);
    // Every task is parked: its whole state is the frame chain, walked by the
    // same linkage the scheduler resumes through.
    for (unsigned i = 0; i < _gcTaskCount; i++)
        for (GcFrameLink* f = _gcTaskFrames[i]; f; f = f->parent)
            for (unsigned r = 0; r < f->map->nrefs; r++)
                Mark(*(void**)((char*)f + f->map->refs[r]));
    Sweep();
}

void* GcAlloc(unsigned typeIdx)
{
    // SAFEPOINT CONTRACT (docs/gc.md): the no-stack-to-scan premise means a
    // collection may only run where every collected pointer is framed or
    // static. The retry loop below models the scheduler-scope safepoint; the
    // real integration makes exhausted allocation AWAITABLE - the suspension
    // is the safepoint, and the framing analysis then places every live
    // collected local in the frame, making the root set complete by
    // construction. A sync-only alloc may bump but must never collect.
    const GcType& t = _gcTypes[typeIdx];
    size_t n = Stride(t.size);
    unsigned cls = (unsigned)(n / GC_GRAN);
    char* b;
    for (unsigned attempt = 0; ; attempt++)
    {
        if (cls < GC_CLASSES && _free[cls])
        {
            b = (char*)_free[cls];
            _free[cls] = *(void**)(b + sizeof(gcword_t));
            break;
        }
        if ((size_t)(_end - _brk) >= n) { b = _brk; _brk += n; break; }
        if (attempt) for (;;) { }   // exhausted after a full collection - hang loudly
        GcCollect();
    }
    *(gcword_t*)b = (gcword_t)typeIdx << 2;
    void* obj = b + sizeof(gcword_t);
    // Null the ref slots: a collection between here and the constructor's
    // stores must never trace garbage (the GC-land analog of the [Owned]
    // definite-assignment rule).
    for (unsigned i = 0; i < t.nrefs; i++)
        *(void**)((char*)obj + t.refs[i]) = 0;
    return obj;
}

size_t GcArenaUsed() { return (size_t)(_brk - _base); }

unsigned GcLiveCount()
{
    unsigned live = 0;
    for (char* b = _base; b < _brk; )
    {
        gcword_t h = *(gcword_t*)b;
        size_t n = (h & GC_FREE) ? (size_t)(h >> 2) : Stride(_gcTypes[h >> 2].size);
        if (!(h & GC_FREE)) live++;
        b += n;
    }
    return live;
}
