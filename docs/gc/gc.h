#pragma once
/*
 * gc.h - design study: the precise mark-sweep collector for the ownership
 * residue Tier 1 fails loud on (docs/gc.md; the Tier-2 alternative to
 * refcounts in docs/memory.md).
 *
 * NOT WIRED INTO THE KERNEL. This header defines the runtime half of the
 * contract; the tables it consumes (_gcTypes, _gcStatics, the per-frame
 * maps) are what the transpiler would emit from its closed-world view - the
 * tests and the measurement TU fabricate them by hand.
 *
 * Shape (docs/gc.md has the full argument):
 *  - Collected objects live in their OWN arena, so one address-range check
 *    separates them from frames, pools, statics, stack and MMIO. Frames and
 *    Tier-0/1 objects stay manually managed - their lifetimes are already
 *    proven; the collector covers only what the static tiers reject.
 *  - Non-moving: DMA and the dialect's address-taking forbid motion.
 *  - Stop-the-world at scheduler scope: every task is parked in its frames,
 *    so there is no machine stack to scan - roots are the task frame chains
 *    (walked through the same _DrLink linkage the scheduler uses, plus one
 *    added map word) and a static-slot table. All root and field pointers
 *    are BASE pointers: the lowering audit (docs/gc.md) shows no interior
 *    pointer can be frame-resident.
 *  - One header word per object: type index + mark bit (live), or block
 *    size + free bit (free). The header makes the arena linearly sweepable
 *    and gives Free()-less reclamation into per-size-class freelists -
 *    the same recycling discipline MemPool uses, never coalescing.
 */

#include <stdint.h>
#include <stddef.h>

typedef uintptr_t gcword_t;

// Block granularity and the largest recyclable class. GC_CLASSES is a
// transpiler-emitted constant in the real integration: the closed world
// knows the largest [Collected] type, so no block is ever unlisted.
#define GC_GRAN         8u
#define GC_CLASSES      16u             // classes of 8..128 bytes (block stride)

#define GC_MARK         ((gcword_t)1)
#define GC_FREE         ((gcword_t)2)

//! Per-type trace info (transpiler-emitted, indexed by the header's type
//! index): payload size and the byte offsets of fields that may hold
//! collected pointers. Offsets are relative to the payload.
struct GcType
{
    uint16_t size;                      // payload bytes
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

//! The root linkage the collector walks - in the real kernel this is
//! _DrLink's existing parent chain (__retf) plus ONE added word: the map,
//! stored by _drEnter, where the frame's type is statically known.
struct GcFrameLink
{
    GcFrameLink* parent;
    const GcFrameMap* map;
};

// The transpiler-emitted tables (fabricated by the study's TUs).
extern const GcType _gcTypes[];
extern void** const _gcStatics[];       // addresses of static collected-pointer slots
extern const unsigned _gcStaticCount;
// The task registry stand-in: leaf frames of every live task. The real
// kernel walks its TCB lists here (the same lists WakeScan walks).
extern GcFrameLink* const* _gcTaskFrames;
extern unsigned _gcTaskCount;

//! Binds the collected arena. Real integration: linker-script region, bound
//! at reset next to _poolBrk's heap.
void GcInit(void* base, size_t size);

//! Allocates a collected object of the given type: recycled block or arena
//! bump, collecting once on exhaustion (then hanging loudly, the AllocNew
//! discipline). Ref slots come back null - the dialect zero-inits nothing,
//! but a collection between this allocation and the constructor's stores
//! must never trace garbage.
void* GcAlloc(unsigned typeIdx);

//! Stop-the-world mark-sweep. Call from scheduler scope only (no task
//! running); alloc exhaustion calls it itself.
void GcCollect();

// Introspection for the tests.
size_t GcArenaUsed();
unsigned GcLiveCount();
