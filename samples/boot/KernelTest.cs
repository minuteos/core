// Kernel proof: real C# async methods scheduled by the C#-authored kernel.
// Covers the spawn path, tickless delays measured in mono time, mask-wait
// ping-pong between tasks, an ISR-driven wake (a task waiting on a word
// the SysTick wrap handler advances), the ownership tiers, and the collector
// under churn. Each check sets a verdict bit; Main requires all of them plus
// every completion.
using System;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using MinuteOS;
using MinuteOS.Attributes;

public class KernelTest
{
    public static readonly KernelTest inst = new KernelTest();
    public static uint verdict;
    public static uint doneCount;

    uint sigAB;
    uint sigBA;
    uint loopGate;
    uint acqGate;
    uint loopRounds;

    //! Delay precision + reply wait: mono must advance by at least the delay.
    public async Task TaskA()
    {
        uint t0 = Platform.Mono();
        await Async.DelayTicks(50000);
        if (Platform.Mono() - t0 >= 50000) verdict |= 1;
        sigAB = 1;
        await Async.WaitMaskNot(ref sigBA, ~0u, 0u);
        await Async.DelayTicks(sigBA - 1);   // no ticks: comes back on the next pass, as in 1.x
        verdict |= 2;
        doneCount += 1;
    }

    //! Wait on A's signal, then delay and reply.
    public async Task TaskB()
    {
        bool got = await Async.WaitMask(ref sigAB, ~0u, 1u);
        if (got) verdict |= 4;
        await Async.DelayTicks(10000);
        sigBA = 1;
        doneCount += 1;
    }

    //! ISR-driven wake: wait until the SysTick wrap handler moves the pulse word.
    //! That first rollover is mono time's 2^32 wrap, and the wait's deadline lies
    //! beyond it: a wait that ends on the deadline has compared across the wrap wrongly.
    public async Task TaskTick()
    {
        uint snap = Platform.isrPulse;
        if (await Async.WaitMaskNot(ref Platform.isrPulse, ~0u, snap, Timeout.Absolute(Platform.Mono() + 0x01100000)))
            verdict |= 8;
        doneCount += 1;
    }

    //! The crazy case: awaits as loop conditions. The while-condition mask-wait
    //! resolves true each time the feeder moves the gate and false when the feeder
    //! goes quiet (timeout) - the false branch IS the loop exit. The for-condition
    //! acquires a bit the body re-arms once, so it resolves true twice and then
    //! times out; the incrementor counts the acquisitions.
    public async Task TaskLoop()
    {
        uint seen = 0;
        while (await Async.WaitMaskNot(ref loopGate, ~0u, seen, Timeout.Ticks(200000)))
        {
            seen = loopGate;
            loopRounds += 1;
        }
        if (loopRounds == 3) verdict |= 16;

        acqGate = 1;
        uint got = 0;
        for (; await Async.AcquireMaskZero(ref acqGate, 1u, Timeout.Ticks(20000)); got++)
        {
            if (got < 1) acqGate = 1;   // re-arm once -> exactly two acquisitions
        }
        if (got == 2) verdict |= 32;
        doneCount += 1;
    }

    //! The stackful lowering: this body runs LINEARLY on a private worker
    //! stack - locals are real locals; each await bridges through the SVC
    //! context switch. Exercises sync compute, chained delays, an await in a
    //! condition, and a timed mask-wait losing (nothing sets workerGate).
    uint workerGate;
    [Worker] async Task<uint> Crunch(uint seed)
    {
        uint acc = seed;
        for (uint i = 0; i < 3; i++)
        {
            acc = acc * 31 + i;
            await Async.DelayTicks(1000);
        }
        if (!await Async.WaitMaskNot(ref workerGate, ~0u, 0u, Timeout.Ticks(5000)))
            acc |= 0x40000000;
        return acc;
    }

    //! Awaits the worker like any async method (it borrows this task).
    public async Task TaskWorker()
    {
        uint r = await Crunch(7);
        if (r == ((((7u * 31 + 0) * 31 + 1) * 31 + 2) | 0x40000000)) verdict |= 128;
        doneCount += 1;
    }

    uint xCalls, yCalls, zCalls, qCalls;
    uint xv, yv;
    bool zv, qv;
    async Task<uint> GetX() { await Async.DelayTicks(500); xCalls += 1; return xv; }
    async Task<uint> GetY() { await Async.DelayTicks(500); yCalls += 1; return yv; }
    async Task<bool> GetZ() { await Async.DelayTicks(500); zCalls += 1; return zv; }
    async Task<bool> GetQ() { await Async.DelayTicks(500); qCalls += 1; return qv; }

    //! The escalated crazy case: multiple awaits inside one condition with
    //! comparison and short-circuit operators. Round 1: x<y decides true, so Z and
    //! Q must NOT run (|| short-circuit). Round 2: x<y false, Z true, Q true.
    //! Round 3: x<y false, Z true, Q false - the whole condition is false, exit.
    //! The call counters prove both the left-to-right order and the skipping.
    public async Task TaskExpr()
    {
        uint body = 0;
        xv = 1; yv = 2;
        for (; await GetX() < await GetY() || await GetZ() && await GetQ(); )
        {
            body += 1;
            if (body == 1) { xv = 5; zv = true; qv = true; }
            else { qv = false; }
        }
        if (body == 2 && xCalls == 3 && yCalls == 3 && zCalls == 2 && qCalls == 2) verdict |= 64;
        doneCount += 1;
    }

    //! The collector (docs/gc.md): one list reachable only through a static
    //! root, one only through this task's frame, then a child that churns
    //! dropped cycles through the 2 KB arena (128 blocks of this node) while
    //! this frame sits in its chain. The churn completes only if collections
    //! run and reclaim cycles - an arena still exhausted after a full
    //! collection ends the task with GcExhausted, and the completion count
    //! falls short - and both lists must come back intact.
    public static GcNode? keep;
    [CppName("_gcCollectionCount"), Include("minuteos/async.h")] static uint GcCollections() => 0;

    async Task Churn(uint rounds)
    {
        for (uint i = 0; i < rounds; i++)
        {
            GcNode? a = new GcNode(i);
            GcNode? b = new GcNode(i);
            a.next = b;
            b.next = a;   // a dropped cycle: refcounts would leak it
        }
    }

    public async Task TaskGc()
    {
        GcNode? head = null;
        for (uint i = 1; i <= 3; i++) { GcNode? n = new GcNode(i); n.next = head; head = n; }
        keep = head;
        head = null;
        for (uint i = 10; i <= 30; i += 10) { GcNode? n = new GcNode(i); n.next = head; head = n; }
        GcNode? mine = head;
        await Churn(200);
        uint a = 0;
        for (GcNode? c = keep; c != null; c = c.next) a += c.v;
        uint b = 0;
        for (GcNode? c = mine; c != null; c = c.next) b += c.v;
        if (a == 6 && b == 60 && GcCollections() >= 3) verdict |= 256;
        KernelTask.Run(this, Spawned);
        doneCount += 1;
    }

    //! A spawn whose synchronous first run hits a full arena: the loop allocates
    //! until a collection happens, so the first run necessarily ends on a Collect
    //! result returned through the spawn path, not the scheduler's run loop. The
    //! request must survive the park and be dispatched at scheduler scope.
    public async Task Spawned()
    {
        uint before = GcCollections();
        while (GcCollections() == before) new GcNode(0);
        if (GcCollections() == before + 1) verdict |= 512;

        // Exhaustion: by the time the delay elapses Hog has filled the arena
        // with live nodes and been ended by GcExhausted. The count stopped
        // short of the arena's 128 blocks (three stay rooted in `keep`), the
        // line after Hog's await never ran, and - the list having died with
        // Hog's frames - the arena serves this task again.
        KernelTask.Run(this, Hog);
        await Async.DelayUntil(Platform.Mono() + 20000);   // DelayTicks would chain off the due-now park (docs/gc.md)
        GcNode? again = new GcNode(7);
        if (hogged > 100 && hogged < 128 && hogDone == 0 && again.v == 7) verdict |= 1024;
        doneCount += 1;
    }

    //! Keeps every node it allocates, so the arena fills with LIVE objects and
    //! a full collection cannot make room: the kernel resumes the allocation
    //! with the GcExhausted exception, which unwinds this frame and - through
    //! the await - Hog's, and ends the task. No other task is disturbed.
    static uint hogged, hogDone;
    async Task HogInner()
    {
        GcNode? all = null;
        for (; ; ) { GcNode? n = new GcNode(hogged); n.next = all; all = n; hogged += 1; }
    }

    public async Task Hog()
    {
        await HogInner();
        hogDone = 1;   // unreachable: the exception propagates through the await
    }

    //! Tiers 0 and 1 (docs/memory.md), executed: a stack backing, a producer
    //! with its placed release, a container that releases its own members, and
    //! an owner handed to a callee - then the same in an async body, where the
    //! backing and the owner live in the frame. The values prove the objects
    //! are real; the proof that every release RAN is the pool watermark: the
    //! pools only ever grow, so a round that leaked a single block would move
    //! it. The rounds never suspend (the async one awaits a wait that is
    //! already satisfied), so no other task allocates in between.
    //! Inline members (docs/byref.md) ride the same rounds: a stack object and
    //! a pool object with embedded parts, the pool one's drop descending into
    //! an embedded container, and a static object constructed by minuteos_init.
    [CppName("(uintptr_t)_poolBrk"), Include("minuteos/abi.h")] static nuint PoolMark => 0;
    uint tierGate;

    static uint TierRound(uint i)
    {
        Part local = new Part(i);              // Tier 0: lives on this stack
        Part made = Parts.Make(i + 1);         // Tier 1: pool block, freed at every exit
        Pair pair = Parts.MakePair(i);         // its members free through Pair's own release
        uint sunk = Parts.Sink(new Part(i + 2));   // the callee owns - and frees - the argument
        Twin twin = new Twin(i);               // Tier 0 with embedded parts: one stack object
        Rig rig = Parts.MakeRig(i);            // one pool block; its release reaches the embedded Pair's parts
        return local.v + made.v + pair.Sum() + sunk + twin.Sum() + rig.Sum();   // 9i + 9
    }

    async Task<uint> TierRoundAsync(uint i)
    {
        Part local = new Part(i);              // Tier 0: a frame-resident backing
        Part made = Parts.Make(i + 1);         // Tier 1: freed when the frame completes
        Part again = local;                    // the only name live across the await: the backing follows it
        Part swap = new Part(i + 3);
        Part lent = new Part(i + 5);
        Probe watch = new Probe(lent);         // a holder: it keeps a borrow of lent, and both sit in the frame
        uint late = await PeekLater(lent);      // lent to a callee that parks: the object is in this frame, not on its stack
        uint inner;
        {
            Part scoped = Parts.Make(i + 2);   // received in a block: released at its end, past the await inside it
            await Async.WaitMaskNot(ref tierGate, ~0u, 0u);
            inner = scoped.v;
        }
        swap = new Part(swap.v + 1);            // rebound past the await: its site's storage is in the frame too
        return again.v + made.v + inner + swap.v + late + watch.Read();   // 6i + 17
    }

    //! Everyday borrow flow (docs/byref.md, mechanism C), in the same rounds.
    static uint FlowRound(uint i)
    {
        Gauge g = new Dial(i);                 // a virtual call borrows: no override keeps its receiver
        Rig rig = Parts.MakeRig(i);
        uint first = rig.First.v;               // an accessor hands out part of the rig: a borrow of the rig
        Part spare = Parts.Make(i);
        Part same = spare;                     // a borrow local: a second name, read before the owner's release
        uint seen = Parts.Peek(new Part(i));    // a temporary: the callee only borrows it
        uint scoped = 0;
        for (uint k = 0; k < 3; k++)
        {
            Part p = Parts.Make(i + k);        // received in the loop body: released at continue, at break, at its end
            if (k == 0) continue;
            scoped += p.v;                      // k = 1: i + 1
            if (k == 1) break;
        }
        Gauge pick = (i & 1) == 0 ? new Gauge(i) : new Dial(i);   // a choice: each arm in storage of its own
        uint chosen = pick.Read();              // i + 1, or i + 2 when odd
        pick = new Dial(i);                     // rebound: a third site, the first object abandoned
        Probe probe = new Probe(spare);        // a holder: what it keeps is in scope where it is declared, so outlives it
        spare.v += 1;                           // seen through the holder: it kept the object, not a copy
        return g.Read() + first + same.v + seen + scoped + chosen + pick.Read() + probe.Read();   // 8i + 8 (+1 when odd)
    }

    //! Order and lifetime the analysis must keep (docs/memory.md, Tier 0;
    //! docs/tac-ir.md, evaluation order).
    static uint OrderRound(uint i)
    {
        uint s = Parts.Step();
        uint weighed = Parts.Weigh(new Part(Parts.Step()), Parts.Step()) - 17 * s;   // 18: the constructor's argument runs first
        uint read = Parts.Mix(Parts.Seen, Parts.Step()) - 17 * (s + 2);            // 1: a read comes before the call that moves it
        uint held = Parts.Mix(Parts.Hold(Parts.Step()).v, Parts.Step()) - 17 * (s + 3);   // 18: so does a call inside a member access
        uint stamped = Parts.Weigh(new Stamp(), Parts.Step()) - 17 * (s + 5);       // 1: and a constructor's own body
        uint inlined = Parts.Both() - 17 * (s + 6);                                // 1: and a one-line body the header inlines
        Part spare = Parts.Make(i + weighed);
        spare.v += Parts.Shift(spare);          // the old value is read before the call that changes it: + 1, not + 101
        ref uint r = ref spare.v;               // a ref into an owner is one more name: read before the release
        return r + read + held + stamped + inlined;   // i + 40
    }

    //! An owned slot (docs/handoff.md) rides the same rounds: a release a slot skipped would move the watermark.
    static uint SlotRound(uint i)
    {
        Tray tray = Parts.MakeTray();
        Tray spare = Parts.MakeTray();
        uint none = tray.Read() + tray.Sum();   // 0: a slot is empty at birth, whatever its recycled block held
        tray.Put(i);
        tray.Put(i + 1);                        // refilled: the slot releases the part it held
        Part? got = tray.Take();
        uint taken = got == null ? 100u : got.v;    // i + 1
        Part? nothing = tray.Take();           // an empty slot hands back nothing: this owner's release is checked
        uint empty = nothing == null ? 0u : 100u;
        tray.Put(i + 2);
        spare.From(tray);                       // from one slot to another: nothing is released
        uint moved = spare.Read() + tray.Read();    // i + 2
        spare.Clear();
        spare.Clear();                          // already empty: nothing to release
        tray.Put(i + 3);                        // left full: the tray's own release frees it
        tray.Load(i);
        tray.Load(i + 1);                       // a pair replaced: its two parts go with it
        return none + taken + empty + moved + tray.Read() + tray.Sum() + tray.Puts;     // 5i + 13
    }

    //! An owner that exists is handed on (docs/handoff.md, A): into a slot, into a constructor, back from a producer.
    static uint HandRound(uint i)
    {
        Tray tray = Parts.MakeTray();
        tray.Give(Parts.Make(i));               // an [Owned] parameter fills the slot
        Part? old = tray.Swap(i + 1);           // handed back by name: this body's to release
        uint first = old == null ? 100u : old.v;    // i
        tray.Stock(i + 2);                      // a received owner fills it: the part it held is released
        Chest chest = Parts.MakeChest(i + 3);   // a constructor takes an owner into its field
        return first + tray.Read() + chest.Read();   // 3i + 5
    }

    async Task<uint> SlotRoundAsync(uint i)
    {
        Tray tray = Parts.MakeTray();
        tray.Put(i);
        Part? got = tray.Take();               // a checked owner that lives in the frame
        Part? nothing = tray.Take();
        await Async.WaitMaskNot(ref tierGate, ~0u, 0u);
        tray.Put(i + 1);
        return (got == null ? 100u : got.v) + (nothing == null ? 0u : 100u) + tray.Read() + tray.Puts;   // 2i + 3
    }

    async Task<uint> PeekLater(Part p)
    {
        await Async.WaitMaskNot(ref tierGate, ~0u, 0u);
        return p.v;
    }

    public async Task TaskTiers()
    {
        tierGate = 1;   // open (set here: a field initializer on a static object is a dynamic initializer)
        uint warm = TierRound(0) + FlowRound(0) + OrderRound(0) + await TierRoundAsync(0);   // first use carves the blocks
        warm += SlotRound(0) + await SlotRoundAsync(0) + HandRound(0);
        nuint mark = PoolMark;
        uint sum = 0, flow = 0, slots = 0;
        for (uint i = 0; i < 50; i++) { sum += TierRound(i); flow += FlowRound(i) + OrderRound(i); slots += SlotRound(i) + HandRound(i); }
        for (uint i = 0; i < 20; i++) { sum += await TierRoundAsync(i); slots += await SlotRoundAsync(i); }
        bool steady = mark == PoolMark;
        // once more across a real suspension: the frame, its backing and its
        // owner survive the park and the resume
        tierGate = 0;
        KernelTask.Run(this, OpenTierGate);
        uint parked = await TierRoundAsync(7);
        // the static object holds its constructor's 100 only if minuteos_init built it
        bool tallied = Parts.Tick() == 101 && Parts.Tick() == 102;
        if (warm == 9 + 8 + 40 + 17 + 13 + 3 + 5 && sum == 11475 + 1480 && flow == 10225 + 3225 && slots == 6775 + 440 + 3925 && steady && parked == 59 && tallied) verdict |= 2048;
        doneCount += 1;
    }

    async Task OpenTierGate()
    {
        await Async.DelayTicks(2000);
        tierGate = 1;
    }

    //! Drives TaskLoop's while-gate three times, then goes quiet. Each move
    //! waits for the loop to count it: two moves before it runs wake it once.
    public async Task Feeder()
    {
        for (uint i = 0; i < 3; i++)
        {
            await Async.DelayTicks(30000);
            loopGate += 1;
            await Async.WaitMask(ref loopRounds, ~0u, i + 1, Timeout.Ticks(200000));
        }
        doneCount += 1;
    }

    async Task<KernelTest> Same(KernelTest t, uint ticks) { if (ticks != 0) await Async.DelayTicks(ticks); return t; }
    async Task<Grade> Rate(uint ticks) { if (ticks != 0) await Async.DelayTicks(ticks); return Grade.High; }

    //! A pointer and an enum come back through the result word: with no ticks inline, else across a suspension.
    public async Task TaskResults()
    {
        KernelTest me = this;
        KernelTest here = await Same(me, 0);
        KernelTest there = await Same(me, 1);
        Grade now = await Rate(0);
        Grade later = await Rate(1);
        if (here == me && there == me && now == Grade.High && later == Grade.High) verdict |= 4096;
        doneCount += 1;
    }

    //! The pipe (components/io): two tasks share the static one, each through a holder of its own.
    static uint piped;

    public async Task TaskPipeWrite()
    {
        PipeWriter w = new PipeWriter(Pipes.shared);
        uint sent = 0;
        while (sent < 200 && await w.Room())
        {
            Span<byte> room = w.Writable();
            uint n = 200 - sent;
            if (n > room.Length) n = (uint)room.Length;
            for (uint k = 0; k < n; k++) room[k] = (byte)((sent + k) * 7 + 3);
            w.Commit(n);
            sent += n;
        }
        await Async.WaitMask(ref piped, ~0u, 200u);     // the reader has parked on the empty pipe: the close has to wake it
        w.Close();
        doneCount += 1;
    }

    public async Task TaskPipeRead()
    {
        PipeReader r = new PipeReader(Pipes.shared);
        uint bad = 0;
        uint ready = await r.Require(1);
        while (ready != 0)
        {
            ReadOnlySpan<byte> bytes = r.Readable();
            uint n = bytes.Length > 20 ? 20 : (uint)bytes.Length;
            for (uint k = 0; k < n; k++) if (bytes[k] != (byte)((piped + k) * 7 + 3)) bad += 1;
            r.Advance(n);
            piped += n;
            ready = await r.Require(piped == 20 ? SegmentRing.Capacity : 1);    // once a full ring: the writer has to fit room that ends mid-segment
        }
        // The pool's mark moves only when no freed block fits: two full pipes hold every freed block of a segment's size.
        nuint slack = PoolMark;
        Pipe hold = Pipes.Make();
        Pipe more = Pipes.Make();
        Fill(hold, SegmentRing.Capacity);
        Fill(more, SegmentRing.Capacity);
        bool exact = slack != PoolMark;
        bool elastic = ElasticRound();
        uint warm = await PipeRound(3);        // first use carves the blocks
        nuint mark = PoolMark;
        elastic = elastic && ElasticRound();
        uint again = await PipeRound(5);
        if (piped == 200 && bad == 0 && r.IsCompleted && exact && elastic && warm == 106 && again == 115 && mark == PoolMark) verdict |= 8192;
        doneCount += 1;
    }

    //! The ring is elastic (docs/handoff.md, sequence 2): a pipe read empty holds no segment, so a second one fills its whole ring from the blocks the first gave back.
    static bool ElasticRound()
    {
        Pipe a = Pipes.Make();
        Pipe b = Pipes.Make();
        Fill(a, SegmentRing.Capacity - 1);      // off the segment's end: the last one goes only because nothing is left to read
        for (uint n = (uint)a.Readable().Length; n != 0; n = (uint)a.Readable().Length) a.Advance(n);
        nuint mark = PoolMark;
        Fill(b, SegmentRing.Capacity);          // dies full: its release frees the segments it holds
        return mark == PoolMark;
    }

    //! Writes `count` bytes, for which the pipe has room.
    static void Fill(Pipe p, uint count)
    {
        while (count != 0)
        {
            uint n = (uint)p.Writable().Length;
            if (n > count) n = count;
            p.Commit(n);
            count -= n;
        }
    }

    //! A pipe of this scope: a pool block, released with the segments it holds.
    async Task<uint> PipeRound(uint n)
    {
        Pipe p = Pipes.Make();
        PipeWriter w = new PipeWriter(p);
        PipeReader r = new PipeReader(p);
        await w.Room();
        Span<byte> room = w.Writable();
        for (uint i = 0; i < n; i++) room[i] = (byte)(i + 1);
        w.Commit(n);
        w.Close();
        bool late = await w.Room();
        uint ready = await r.Require(n + 1);    // closed, so what there is: n
        ReadOnlySpan<byte> bytes = r.Readable();
        uint sum = 0;
        for (uint k = 0; k < bytes.Length; k++) sum += bytes[k];
        r.Advance((uint)bytes.Length);
        return sum + (r.IsCompleted && !late && ready == n ? 100u : 0u);
    }

    static uint wireSent, wireLate, modemLines, modemIdle, modemSeen;

    public async Task TaskWire()
    {
        PipeWriter w = new PipeWriter(Pipes.wire);
        await w.Write(">A:O");
        await Async.WaitMaskNot(ref modemLines, ~0u, 0u);       // the receiver is waiting for the rest of this line
        await w.Write("K\r\nA:NO\r\nA:OK\r\nA:OK\r\nA:NO\r\n:300\r\n");      // across a segment's end
        uint sent = 0;
        while (sent < 300 && await w.Room())      // more than twice the ring
        {
            Span<byte> room = w.Writable();
            uint n = 300 - sent;
            if (n > room.Length) n = (uint)room.Length;
            for (uint k = 0; k < n; k++) room[k] = (byte)((sent + k) * 5 + 1);
            w.Commit(n);
            sent += n;
            wireSent = sent;
        }
        await w.Write("A:OK\r\n");        // right behind the data: a move must stop at its count
        await Async.WaitMaskNot(ref modemIdle, ~0u, 0u);        // a silent wire, until the receiver's wait has given up
        for (uint i = 0; i < 9; i++) await w.Write("xxxxxxxxxxxxxxxx");     // a line longer than the ring
        await w.Write("\r\n >");
        Span<byte> tail = w.Writable();
        tail[0] = (byte)'N'; tail[1] = (byte)'O'; tail[2] = (byte)'x';     // an `x` behind the last byte: only what is committed matches
        w.Commit(2);
        w.Close();
        wireLate = await w.Write("!") ? 1u : 0u;
        doneCount += 1;
    }

    //! Two 1.x receive loops (lib-gsm Modem::RxTask, a live project's Bluetooth module) reduced to what they ask of a pipe.
    public async Task TaskModem()
    {
        PipeReader rx = new PipeReader(Pipes.wire);
        PipeWriter socket = new PipeWriter(Pipes.socket);
        uint prompts = 0, acks = 0, moved = 0, dropped = 0;
        while (true)
        {
            if (await rx.Require(1, Timeout.Ticks(1000)) == 0)
            {
                if (rx.IsCompleted) break;
                modemIdle += 1;
                continue;
            }
            byte first = rx.Peek(0);
            if (first == '>') { rx.Advance(1); prompts += 1; continue; }
            if (first == '\r' || first == '\n' || first == ' ') { rx.Advance(1); continue; }
            modemLines += 1;
            uint len = await rx.RequireUntil((byte)'\r');
            if (len == 0)
            {
                if (rx.Available < SegmentRing.Capacity) break;     // closed: the tail stays unread
                dropped += rx.Available;
                rx.Advance(rx.Available);
                continue;
            }
            uint lineEnd = rx.Position + len;
            uint incoming = 0;
            if (rx.Matches("A:")) acks += rx.Matches("OK", 2) ? 1u : 0u;
            else if (rx.Matches(":")) for (uint k = 1; k < len - 1; k++) incoming = incoming * 10 + (uint)(rx.Peek(k) - '0');
            rx.AdvanceTo(lineEnd);
            if (incoming != 0 && await rx.Require(1) != 0) rx.Advance(1);       // the LF before the data
            while (incoming != 0)
            {
                if (await rx.Require(1) == 0) break;
                uint n = await rx.MoveTo(socket, incoming);
                incoming -= n;
                moved += n;
            }
        }
        bool tail = rx.Matches("NO") && !rx.Matches("NOx");     // the segment still holds an `x` behind the last byte
        socket.Close();
        uint late = await rx.MoveTo(socket, 2);
        bool seen = prompts == 2 && acks == 4 && moved == 300 && dropped == 128 && tail && late == 0 && rx.Available == 2 && wireLate == 0;
        modemSeen = seen ? 2u : 1u;
        doneCount += 1;
    }

    public async Task TaskSocket()
    {
        PipeReader r = new PipeReader(Pipes.socket);
        await Async.WaitMask(ref wireSent, ~0u, 256u);      // both rings are full: the receiver's move is waiting for room
        uint count = 0, bad = 0;
        while (await r.Require(1) != 0)
        {
            ReadOnlySpan<byte> bytes = r.Readable();
            uint n = (uint)bytes.Length;
            for (uint k = 0; k < n; k++) if (bytes[k] != (byte)((count + k) * 5 + 1)) bad += 1;
            r.Advance(n);
            count += n;
        }
        await Async.WaitMaskNot(ref modemSeen, ~0u, 0u);        // the receiver sets it last
        if (count == 300 && bad == 0 && modemSeen == 2) verdict |= 16384;
        doneCount += 1;
    }

    //! A UART looped back: the handler of an interrupt raised from software moves the bytes one pump put to where the other takes them.
    static readonly ByteRing loopTx = new ByteRing();
    static readonly ByteRing loopRx = new ByteRing();

    [Handler(Vec.Irq0)] public static void LoopHandler()
    {
        while (loopTx.Count != 0 && loopRx.Count != ByteRing.Size) loopRx.Put(loopTx.Take());
    }

    public async Task TaskLoopTx()
    {
        PipeReader from = new PipeReader(Pipes.loopOut);
        while (await loopTx.FillFrom(from)) Nvic.Pend(0);
        doneCount += 1;
    }

    public async Task TaskLoopRx()
    {
        PipeWriter to = new PipeWriter(Pipes.loopIn);
        while (await loopRx.DrainTo(to)) Nvic.Pend(0);     // the handler stopped where this ring was full
        doneCount += 1;
    }

    public async Task TaskLoopEnds()
    {
        PipeWriter w = new PipeWriter(Pipes.loopOut);
        PipeReader r = new PipeReader(Pipes.loopIn);
        Nvic.Enable(0);
        Send(w, 0, 5);          // puts the pipe's segments out of step with the ring, so a pump meets a full ring mid-segment
        uint bad = await Expect(r, 0, 5);
        Send(w, 5, 125);
        await r.Require(125);
        Send(w, 130, 40);
        await r.Require(SegmentRing.Capacity);
        await Async.Yield();    // the reader lags a whole ring: the pump has bytes and waits for room
        bad += await Expect(r, 5, 165);
        Pipes.loopIn.Close();
        Send(w, 170, 1);        // a pump sees its pipe closed only when a byte has come
        w.Close();
        if (bad == 0 && r.Available == 0) verdict |= 32768;
        doneCount += 1;
    }

    //! Writes `count` bytes of the loop's pattern, which starts at `from`: the pipe has room for them.
    static void Send(PipeWriter w, uint from, uint count)
    {
        uint done = 0;
        while (done < count)
        {
            Span<byte> room = w.Writable();
            uint n = count - done;
            if (n > room.Length) n = (uint)room.Length;
            for (uint k = 0; k < n; k++) room[k] = (byte)((from + done + k) * 3 + 1);
            w.Commit(n);
            done += n;
        }
    }

    //! Reads `count` bytes; how many differ from the loop's pattern at `from`, all of them once the pipe is closed.
    static async Task<uint> Expect(PipeReader r, uint from, uint count)
    {
        uint bad = 0, got = 0;
        while (got < count)
        {
            if (await r.Require(1) == 0) return count;
            ReadOnlySpan<byte> bytes = r.Readable();
            for (uint k = 0; k < bytes.Length; k++) if (bytes[k] != (byte)((from + got + k) * 3 + 1)) bad += 1;
            got += (uint)bytes.Length;
            r.Advance((uint)bytes.Length);
        }
        return bad;
    }

    //! Nothing follows its one suspension, so it has no frame: started as a task, only the task can hold the resume.
    public async Task TailOnly() { await Async.DelayTicks(1000); }

    //! A method with no frame that suspends resumes its awaiter, whichever body ran: a wait returned from a block,
    //! a forwarder with a frameless and a framed end, an override framed where its base is not and the reverse.
    uint leafWord, leafSteps;
    static readonly Pace walk = new Pace();
    static readonly Pace run = new Stride();
    static readonly Stride trot = new Trot();
    Task<bool> LeafWait() { return Async.WaitMask(ref leafWord, 1u, 1u, Timeout.Ticks(300)); }
    Task<bool> LeafPulse(uint seen) { return Async.WaitMaskNot(ref Platform.isrPulse, ~0u, seen); }
    async Task LeafFramed() { await Async.DelayTicks(100); leafSteps += 1; await Async.DelayTicks(100); }
    Task LeafEither(bool tail) { if (tail) return Async.DelayTicks(200); return LeafFramed(); }
    public async Task TaskLeaf()
    {
        if (!await LeafWait()) leafSteps += 1;   // times out
        await LeafEither(true);
        leafSteps += 1;
        await LeafEither(false);                 // LeafFramed steps once
        leafSteps += 1;
        await walk.Go();
        leafSteps += walk.steps + 1;             // 0 + 1
        await run.Go();
        leafSteps += run.steps + 1;              // 1 + 1
        await trot.Go();
        leafSteps += trot.steps + 1;             // 0 + 1
        if (await LeafPulse(Platform.isrPulse)) leafSteps += 1;   // the SysTick wrap satisfies it
        if (leafSteps == 9) doneCount += 1;
    }

    //! Spawns the tasks and runs the kernel until they all complete.
    public static bool RunAll()
    {
        var p = inst;
        KernelTask.Run(p, p.TaskA);
        KernelTask.Run(p, p.TaskB);
        KernelTask.Run(p, p.TaskTick);
        KernelTask.Run(p, p.TaskLoop);
        KernelTask.Run(p, p.Feeder);
        KernelTask.Run(p, p.TaskExpr);
        KernelTask.Run(p, p.TaskWorker);
        KernelTask.Run(p, p.TaskGc);
        KernelTask.Run(p, p.TaskTiers);
        KernelTask.Run(p, p.TaskResults);
        KernelTask.Run(p, p.TaskPipeWrite);
        KernelTask.Run(p, p.TaskPipeRead);
        KernelTask.Run(p, p.TaskWire);
        KernelTask.Run(p, p.TaskModem);
        KernelTask.Run(p, p.TaskSocket);
        KernelTask.Run(p, p.TaskLoopTx);
        KernelTask.Run(p, p.TaskLoopRx);
        KernelTask.Run(p, p.TaskLoopEnds);
        KernelTask.Run(p, p.TailOnly);
        KernelTask.Run(p, p.TaskLeaf);
        Kernel.Run();
        return verdict == 0xFFFF && doneCount == 20;   // Hog never completes: GcExhausted ends it
    }
}

public enum Grade : byte { Low, High }

//! The owned objects the kernel test's tier rounds allocate (docs/memory.md).
public class Part
{
    public uint v;
    public Part(uint v) { this.v = v; }
}

//! A part whose construction reads the step counter where it stands.
public class Stamp : Part
{
    public Stamp() : base(0) { v = Parts.Seen; }
}

//! A holder: it keeps a part it does not own, in a field its type only
//! borrows (docs/byref.md, stored borrows).
public class Probe
{
    Part seen;
    public Probe(Part p) { seen = p; }
    public uint Read() { return seen.v; }
}

//! A container that owns two parts: its fields are private, so only its own
//! release can free them.
public class Pair
{
    [Owned] Part a;
    [Owned] Part b;
    public Pair(uint x) { a = new Part(x); b = new Part(x + 1); }
    public uint Sum() { return a.v + b.v; }
}

//! An async virtual slot: the base has no frame, its override has one, and that one's override has none again.
public class Pace
{
    public uint steps;
    public virtual async Task Go() { await Async.DelayTicks(100); }
}

public class Stride : Pace
{
    public override async Task Go() { await Async.DelayTicks(50); steps += 1; await Async.DelayTicks(50); }
}

public class Trot : Stride
{
    public override async Task Go() { await Async.DelayTicks(100); }
}

//! A virtual slot with two implementations, neither of which keeps `this`.
public class Gauge
{
    public uint v;
    public Gauge(uint v) { this.v = v; }
    public virtual uint Read() { return v + 1; }
}

public class Dial : Gauge
{
    public Dial(uint v) : base(v) { }
    public override uint Read() { return v + 2; }
}

//! Two embedded parts (docs/byref.md): one built by the constructor from its
//! argument, one by its initializer. No pool block, no pointer, no release.
public class Twin
{
    readonly Part a;
    readonly Part b = new Part(1);
    public Twin(uint x) { a = new Part(x); }
    public uint Sum() { return a.v + b.v; }
}

//! An embedded container that owns pool blocks: the rig's release must reach
//! them through the embedded Pair.
public class Rig
{
    readonly Part first;
    readonly Pair fixedPair = new Pair(1);
    readonly Pair pair;
    public Rig(uint x) { first = new Part(x); pair = new Pair(x); }
    public Part First => first;
    public uint Sum() { return first.v + fixedPair.Sum() + pair.Sum(); }
}

//! A class whose constructor and field initializer both do work: as a static
//! it cannot be a C++ static with an initializer (the image runs none).
public class Tally
{
    uint n = 50;
    public Tally(uint by) { n += by; }
    public uint Next() { n += 1; return n; }
}

public class Tray
{
    [Owned] Part? held;
    [Owned] Pair? pair;
    uint puts;
    public Tray() { puts = 0; }     // writes no slot: both are empty before it runs
    public uint Puts => puts;
    public void Put(uint v) { held = new Part(v); puts += 1; }
    public void Load(uint x) { pair = Parts.MakePair(x); }
    public void Clear() { held = null; }
    [Owned] public Part? Take() { return Own.Take(ref held); }
    public void From(Tray other) { held = Own.Take(ref other.held); }
    public void Give([Owned] Part p) { held = p; }
    public void Stock(uint v) { Part? p = Parts.Make(v); held = p; }
    [Owned] public Part? Swap(uint v) { Part? old = Own.Take(ref held); held = new Part(v); return old; }
    public uint Read() { return held == null ? 0 : held.v; }
    public uint Sum() { return pair == null ? 0 : pair.Sum(); }
}

public class Chest
{
    [Owned] Part part;
    public Chest([Owned] Part p) { part = p; }
    public uint Read() { return part.v; }
}

public static class Parts
{
    static readonly Tally tally = new Tally(50);
    static uint step;
    public static Part Make(uint v) { return new Part(v); }
    public static Pair MakePair(uint x) { return new Pair(x); }
    public static Chest MakeChest(uint v) { return new Chest(new Part(v)); }
    public static Rig MakeRig(uint x) { return new Rig(x); }
    public static Tray MakeTray() { return new Tray(); }
    public static uint Sink([Owned] Part p) { return p.v; }
    public static uint Peek(Part p) { return p.v; }
    public static uint Tick() { return tally.Next(); }
    public static uint Step() { step += 1; return step; }
    public static uint Seen => step;
    public static uint Weigh(Part p, uint x) { return p.v * 16 + x; }
    public static uint Mix(uint a, uint b) { return a * 16 + b; }
    public static uint Both() => Mix(Seen, Step());
    static readonly Part kept = new Part(0);
    public static Part Hold(uint v) { kept.v = v; return kept; }   // hands out a static object: a reference, not a copy
    public static uint Shift(Part p) { p.v += 100; return 1; }
}

//! The collected node the kernel test churns (docs/gc.md).
[Collected]
public class GcNode
{
    public GcNode? next;
    public uint v;
    public GcNode(uint v) { this.v = v; }
}

public static class Pipes
{
    public static readonly Pipe shared = new Pipe();
    public static readonly Pipe wire = new Pipe();
    public static readonly Pipe socket = new Pipe();
    public static readonly Pipe loopOut = new Pipe();
    public static readonly Pipe loopIn = new Pipe();
    public static Pipe Make() { return new Pipe(); }
}
