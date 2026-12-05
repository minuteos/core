/*
 * test_host.cpp - host-run correctness check for the kernel's collector
 * (components/kernel/native/minuteos/gc.h, docs/gc.md). Fabricates the tables
 * the transpiler emits and the orchestration the scheduler glue performs
 * (minuteos/async.h _gcDispatch), and exercises the cases that motivated the
 * design: shared lifetimes, cycles (the shape refcounts cannot reclaim),
 * frame-chain roots walked to a sentinel, recycling, exhaustion, and marking
 * that stays correct when the graph outgrows the mark stack.
 *
 *   g++ -std=gnu++17 -O2 -fno-exceptions -fno-rtti -I components/kernel/native \
 *       docs/gc/test_host.cpp && ./a.out
 *
 * Run it a second time with -DGC_MARK_STACK=1: the default stack never
 * overflows on these graphs, so only the shrunk build exercises the drain.
 */

#include <minuteos/gc.h>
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
const GcType GcTables::types[] = {
    { sizeof(Node), 1, nodeRefs },
    { sizeof(Pair), 2, pairRefs },
};

// One static root slot.
static Node* s_root;
void* const GcTables::statics[] = { &s_root };
const unsigned GcTables::staticCount = 1;

// One fake parked task: a two-frame chain whose root links to the TCB
// sentinel, exactly as a spawn root's retf does. The leaf and the parent each
// hold one collected slot; a worker-style block (no map) sits between them to
// prove the walk passes through it.
struct FakeFrame { GcFrameLink link; void* slot; int other; };
static const uint16_t frameRefs[] = { offsetof(FakeFrame, slot) };
static const GcFrameMap frameMap = { 1, frameRefs };
static FakeFrame leaf, parent;
static GcFrameLink worker;
static char fakeTcb;

// What _gcDispatch does at scheduler scope.
static void Collect()
{
    GcMarkStatics();
    GcMarkChain(&leaf, &fakeTcb);
    GcSweep();
}

static Node* NewNode(int v)
{
    Node* n = (Node*)GcTryAlloc(0);
    if (!n) { Collect(); n = (Node*)GcTryAlloc(0); }   // the suspend-collect-retry
    CHECK(n != nullptr);
    n->v = v;
    return n;
}

static char arena[2048];

int main()
{
    GcInit(arena, sizeof arena);
    leaf.link = { nullptr, &worker, false, &frameMap };
    worker = { nullptr, &parent, true, nullptr };
    parent.link = { nullptr, &fakeTcb, false, &frameMap };

    // 1. Live list through a static root survives; garbage does not.
    s_root = NewNode(1);
    s_root->next = NewNode(2);
    s_root->next->next = NewNode(3);
    NewNode(90); NewNode(91);                       // garbage
    size_t used = GcArenaUsed();
    Collect();
    CHECK(GcLiveCount() == 3);
    CHECK(s_root->v == 1 && s_root->next->v == 2 && s_root->next->next->v == 3);

    // 2. Recycling: same-class allocation reuses a reclaimed block, no growth.
    NewNode(92);
    CHECK(GcArenaUsed() == used);

    // 3. A diamond (shared object) marks once and survives once.
    Pair* p = (Pair*)GcTryAlloc(1);
    leaf.slot = p;                                  // frame-rooted
    Node* shared = NewNode(7);
    p->a = shared; p->b = shared;
    Collect();
    CHECK(p->a == p->b && p->a->v == 7);

    // 4. An unreachable CYCLE is reclaimed - the case refcounts cannot handle.
    unsigned before = GcLiveCount();
    Node* c1 = NewNode(10); Node* c2 = NewNode(11);
    c1->next = c2; c2->next = c1;                   // reachable from nothing
    Collect();
    CHECK(GcLiveCount() == before);

    // 5. A parent-frame slot is a root too, reached through the worker block.
    parent.slot = NewNode(20);
    Collect();
    CHECK(((Node*)parent.slot)->v == 20);

    // 6. Exhaustion: the retry discipline neither hangs nor grows the arena.
    for (int i = 0; i < 4000; i++) NewNode(i);
    CHECK(GcArenaUsed() <= sizeof arena);
    CHECK(s_root->next->next->v == 3 && ((Node*)parent.slot)->v == 20);

    // 7. Ref slots come back null from an allocation (never trace garbage).
    Node* fresh = (Node*)GcTryAlloc(0);
    CHECK(fresh->next == nullptr);

    // 8. A block in flight in a task's pending result (delivered by an earlier
    //    dispatch, the task not yet resumed) is a root the glue marks
    //    explicitly - it lives in no frame and no static.
    Node* pending = NewNode(30);
    GcMarkStatics(); GcMarkChain(&leaf, &fakeTcb); GcMarkRoot(pending); GcSweep();
    CHECK(pending->v == 30 && GcLiveCount() >= 1);
    unsigned withPending = GcLiveCount();
    Collect();                                      // not marked this time: reclaimed
    CHECK(GcLiveCount() == withPending - 1);

    // 9. A long list: marking is iterative, so its depth costs no stack - and
    //    with the mark stack shrunk to one entry (-DGC_MARK_STACK=1) it still
    //    marks whole.
    //    (A fresh arena: the classes above are exhausted, and the counts below
    //    are sized to fit a 64-bit host's larger blocks too.)
    s_root = nullptr; leaf.slot = nullptr; parent.slot = nullptr;
    GcInit(arena, sizeof arena);
    for (int i = 0; i < 40; i++) { Node* n = NewNode(i); n->next = s_root; s_root = n; }
    Collect();
    CHECK(GcLiveCount() == 40);
    int sum = 0;
    for (Node* n = s_root; n; n = n->next) sum += n->v;
    CHECK(sum == 780);

    // 10. Fan-out past the mark stack: a binary tree of Pairs (15 inner, 16
    //     leaf Nodes) pushes two children per pop, so a shallow stack
    //     overflows - the dropped objects stay marked and the drain rescans
    //     the arena until every one is scanned. Nothing live may be swept,
    //     and dropping the root reclaims all of it.
    s_root = nullptr;
    GcInit(arena, sizeof arena);
    void* tree[31];
    for (int i = 0; i < 15; i++) { tree[i] = GcTryAlloc(1); CHECK(tree[i]); ((Pair*)tree[i])->t = i; }
    for (int i = 15; i < 31; i++) tree[i] = NewNode(1000 + i);
    for (int i = 0; i < 15; i++) { ((Pair*)tree[i])->a = (Node*)tree[2 * i + 1]; ((Pair*)tree[i])->b = (Node*)tree[2 * i + 2]; }
    leaf.slot = tree[0];
    Collect();
    CHECK(GcLiveCount() == 31);
    for (int i = 15; i < 31; i++) CHECK(((Node*)tree[i])->v == 1000 + i);
    Collect();                                      // marks cleared by the sweep: a second cycle agrees
    CHECK(GcLiveCount() == 31);
    leaf.slot = nullptr;
    Collect();
    CHECK(GcLiveCount() == 0);

    printf("gc: all checks pass (mark stack %u); arena high water %zu of %zu bytes\n",
        (unsigned)GC_MARK_STACK, GcArenaUsed(), sizeof arena);
    return 0;
}
