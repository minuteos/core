/*
 * test_host.cpp - host-run correctness check for the gc.cpp study.
 * Fabricates the tables the transpiler would emit and exercises the cases
 * that motivated the design (docs/gc.md): shared lifetimes, cycles (the
 * shape refcounts cannot reclaim), frame-chain roots, recycling, and
 * collection triggered by exhaustion.
 *
 *   g++ -std=gnu++17 -O2 -fno-exceptions -fno-rtti gc.cpp test_host.cpp && ./a.out
 */

#include "gc.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define CHECK(cond) do { if (!(cond)) { printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); exit(1); } } while (0)

// Two fabricated [Collected] types:
//   Node { Node* next; int v; }      - type 0
//   Pair { Node* a; Node* b; int t; } - type 1
struct Node { Node* next; int v; };
struct Pair { Node* a; Node* b; int t; };
static const uint16_t nodeRefs[] = { offsetof(Node, next) };
static const uint16_t pairRefs[] = { offsetof(Pair, a), offsetof(Pair, b) };
const GcType _gcTypes[] = {
    { sizeof(Node), 1, nodeRefs },
    { sizeof(Pair), 2, pairRefs },
};

// One static root slot.
static Node* s_root;
void** const _gcStatics[] = { (void**)&s_root };
const unsigned _gcStaticCount = 1;

// One fake suspended task: a two-frame chain, the leaf holding one
// collected slot, the parent holding another.
struct FakeFrame { GcFrameLink link; void* slot; int other; };
static const uint16_t frameRefs[] = { offsetof(FakeFrame, slot) };
static const GcFrameMap frameMap = { 1, frameRefs };
static FakeFrame leaf, parent;
static GcFrameLink* taskLeaves[] = { &leaf.link };
GcFrameLink* const* _gcTaskFrames = taskLeaves;
unsigned _gcTaskCount = 1;

static Node* NewNode(int v) { Node* n = (Node*)GcAlloc(0); n->v = v; return n; }

static char arena[2048];

int main()
{
    GcInit(arena, sizeof arena);
    leaf.link = { &parent.link, &frameMap };
    parent.link = { nullptr, &frameMap };

    // 1. Live list through a static root survives; garbage does not.
    s_root = NewNode(1);
    s_root->next = NewNode(2);
    s_root->next->next = NewNode(3);
    NewNode(90); NewNode(91);                       // garbage
    size_t used = GcArenaUsed();
    GcCollect();
    CHECK(GcLiveCount() == 3);
    CHECK(s_root->v == 1 && s_root->next->v == 2 && s_root->next->next->v == 3);

    // 2. Recycling: same-class allocation reuses a reclaimed block, no growth.
    NewNode(92);
    CHECK(GcArenaUsed() == used);

    // 3. A diamond (shared object) marks once and survives once.
    Pair* p = (Pair*)GcAlloc(1);
    leaf.slot = p;                                  // frame-rooted
    Node* shared = NewNode(7);
    p->a = shared; p->b = shared;
    GcCollect();
    CHECK(p->a == p->b && p->a->v == 7);

    // 4. An unreachable CYCLE is reclaimed - the case refcounts cannot handle
    //    and the reason memory.md demands static acyclicity from Tier 1.
    unsigned before = GcLiveCount();
    Node* c1 = NewNode(10); Node* c2 = NewNode(11);
    c1->next = c2; c2->next = c1;                   // reachable from nothing
    GcCollect();
    CHECK(GcLiveCount() == before);

    // 5. A parent-frame slot is a root too (the chain walk).
    parent.slot = NewNode(20);
    GcCollect();
    CHECK(((Node*)parent.slot)->v == 20);

    // 6. Exhaustion collects from inside GcAlloc: allocating garbage far past
    //    the arena size must neither hang nor grow past the arena.
    for (int i = 0; i < 4000; i++) NewNode(i);
    CHECK(GcArenaUsed() <= sizeof arena);
    CHECK(s_root->next->next->v == 3 && ((Node*)parent.slot)->v == 20);

    // 7. Ref slots come back null from GcAlloc (never trace garbage).
    Node* fresh = (Node*)GcAlloc(0);
    CHECK(fresh->next == nullptr);

    printf("gc study: all checks pass; arena high water %zu of %zu bytes\n",
        GcArenaUsed(), sizeof arena);
    return 0;
}
