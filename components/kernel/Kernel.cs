// The minuteOS 2 kernel core: the 1.x cooperative tickless scheduler
// (kernel/Scheduler.cpp) authored in C#. Tasks are transpiled async methods;
// their frames are OPAQUE heap activation records laid out by the emitter -
// the kernel's whole view of an activation is the {fn, arg} resume pair plus
// the result it passes in (res). The runtime shims in minuteos/async.h forward
// the task bookkeeping (_SuspendLeaf/_ResumeWith/_StashWait/spawn) here.
//
// Deliberate 2.0 simplification vs 1.x: every task root is a spawned transpiled
// method, so the native AsyncDelegate<> machinery (arbitrary hand-written C++
// roots) has no callers - a task's resume is a plain {function pointer, frame}
// pair. Not ported (yet): WaitMultiple, onComplete, pre-sleep callbacks, stats.
using MinuteOS;
using MinuteOS.Attributes;


// --- ABI bindings (minuteos/abi.h): referenced by exact name, never emitted ---

//! The packed {value, type} async result (two registers).
[CppName("async_res_t"), Include("minuteos/abi.h")]
public struct AsyncRes { }

//! Result/wait type codes - values mirror minuteos/abi.h (ABI, change together).
//! Every time value is a raw Timeout, encoded at the await site.
[CppName("AsyncResult"), Include("minuteos/abi.h")]
public enum AsyncResult : int
{
    Complete = 0,
    Sleep = 1,      // stay active; the value bounds the idle sleep
    Delay = 2,      // park until the deadline (raw 0: due now)
    Wait = 0x10, _WaitEnd = 0x17,
    Continue = 0x18,
    Collect = 0x19,  // a [Collected] allocation found the arena full: collect at scheduler scope, retry
    Allocated = 0x1A, // the retried block in flight through res, tagged so the root walk marks it
}

//! One kernel task: a resume {fn, arg} pair + the incoming result + queue link
//! + wait bookkeeping. The ONLY kernel-visible activation type - frames are
//! opaque, their linkage lives inside them (_DrLink) and is never read here.
[ByVal] public unsafe class TCB
{
    public TCB? next;
    public delegate*<void*, AsyncRes, AsyncRes> fn;   // current resume
    public void* arg;                                  // its frame (opaque)
    public AsyncRes res;                               // result delivered to fn on resume

    // wait bookkeeping (1.x Task::wait): the whole subscription lives here -
    // the task waits for the stimulus, not the frame (stashed by _drPrepareWait*)
    public uint until;                             // non-zero deadline (mono)
    public uint waitTimeout;                       // raw Timeout value, converted at capture
    public bool invert;
    public bool acquire;
    public nuint mask;
    public nuint expect;
    public nuint* ptr;
}

public static unsafe class Kernel
{
    // packed-result helpers (minuteos/abi.h)
    [CppName("_ASYNC_RES_TYPE")] static AsyncResult ResType(AsyncRes r) => default;
    [CppName("_ASYNC_RES_VALUE")] static nint ResValue(AsyncRes r) => 0;
    [CppName("_ASYNC_RES")] static AsyncRes Res(nint value, AsyncResult type) => default;
    [CppName("MemPoolGet<TCB>")] static MemPool? TaskPool() => null;
    // the collector's scheduler-scope collection + retry: a weak hook a program
    // with [Collected] types links strongly (minuteos/gc_hook.h, docs/gc.md)
    [CppName("_gcCollect"), Include("minuteos/gc_hook.h")] static AsyncRes GcCollect(TCB? active, TCB? parked, nint typeIdx) => default;

    const uint TimeoutAbsoluteBit = 0x80000000;

    // --- queues ---
    // Two, not 1.x's three: a delayed task IS a waiting task without a
    // subscription (ptr == null), so delays and waits share the parked queue.
    static TCB? active;
    static TCB? parked;
    static TCB? current;

    //! The currently running task (used by the wait stash).
    public static TCB? CurrentTask() { return current; }

    // ---- hooks called by the direct-resume runtime (minuteos/async.h) ----

    //! A transpiled frame suspended: register its resume state as the task's.
    //! The resume rides in as an argument - the kernel never reads frame fields.
    [Inline] public static void _SuspendLeaf(delegate*<void*, AsyncRes, AsyncRes> fn, void* frame)
    {
        var t = current;
        t.fn = fn;
        t.arg = frame;
    }

    //! A frame completed after suspending: trampoline the task to its linkage
    //! target with the result riding res (delivered as the state's `in` argument).
    [Inline] public static void _ResumeWith(delegate*<void*, AsyncRes, AsyncRes> fn, void* frame, AsyncRes res)
    {
        var t = current;
        t.fn = fn;
        t.arg = frame;
        t.res = res;
    }

    //! Stashes the whole wait subscription on the current task (1.x staged the
    //! word/timeout through the frame and decoded the mode bits at capture).
    [Inline] public static void _StashWait(nuint* ptr, nuint mask, nuint expect, uint timeout, bool invert, bool acquire)
    {
        var t = current;
        t.ptr = ptr;
        t.mask = mask;
        t.expect = expect;
        t.waitTimeout = timeout;
        t.invert = invert;
        t.acquire = acquire;
    }

    // ---- spawn (1.x _DrSpawn/DirectTask) ----

    //! Allocates a task for a synchronous spawn call. The spawned method's
    //! linkage target is &_Terminate - no synthetic root frame exists.
    public static TCB? _SpawnBegin()
    {
        var t = Ptr.Construct<TCB>(TaskPool().Alloc());
        t.res = Res(0, AsyncResult.Complete);   // defined value for the first resume
        // a frameless method that suspends registers no resume (docs/async-lowering/README.md): the task resumes into its own end
        t.fn = &_Terminate;
        t.arg = Ptr.Of(t);
        t.until = 0;                            // first relative deadline chains from now
        return t;
    }

    //! Swaps the current task (suspends during the spawn call register on it).
    public static TCB? _CurrentSwap(TCB? t) { var prev = current; current = t; return prev; }

    //! Finishes a spawn: drop the task if the method ran to completion inline,
    //! else park it exactly as the scheduler would - the resume is already on
    //! the task (_SuspendLeaf, or _SpawnBegin's for a method with no frame) and
    //! the wake path delivers the result into it.
    public static TCB? _SpawnFinish(TCB? t, AsyncRes res)
    {
        var type = ResType(res);
        if (type <= AsyncResult.Complete)
            TaskPool().Free(Ptr.Of(t));    // completed (or threw) inline
        else
        {
            // a Collect from the first run stays pending in res: the spawner's
            // own registers may hold collected pointers, so the collection waits
            // for the scheduler loop (docs/gc.md); the task parks due-now
            if (type == AsyncResult.Collect) t.res = res;
            ParkFor(t, type, ResValue(res), Platform.Mono());
        }
        return t;
    }

    //! The spawned method's linkage target: its completion result (or unhandled
    //! exception) is terminal - hand it to the scheduler as-is. Also a frameless
    //! root's resume, which ends the task only because a wake delivers Complete.
    public static AsyncRes _Terminate(void* opaque, AsyncRes res)
    {
        return res;
    }

    //! Parks a task at the queue tail (subscription-order fairness for waits).
    static void ParkAppend(TCB? t)
    {
        t.next = null;
        if (parked == null) parked = t;
        else { var w = parked; while (w.next != null) w = w.next; w.next = t; }
    }

    //! Parks a task for a suspension result: a wait's subscription is already
    //! in the TCB with its raw timeout, a delay carries its raw deadline in the
    //! value (none, raw 0, is due now: a delay has nothing else to end it), and a
    //! first-suspension sleep parks due-now (it stays conceptually runnable; the
    //! scheduler re-runs it next pass).
    static void ParkFor(TCB? t, AsyncResult type, nint value, uint now)
    {
        if (type >= AsyncResult.Wait && type <= AsyncResult._WaitEnd)
            t.until = DeadlineOf(t, t.waitTimeout, now);
        else
        {
            t.ptr = null;                  // no subscription
            t.until = type == AsyncResult.Delay && value != 0
                ? DeadlineOf(t, (uint)value, now)
                : (now == 0 ? 1u : now);
        }
        ParkAppend(t);
    }

    //! Ticks from `now` to an absolute Timeout: the tag bit takes the instant's top bit, so only its distance within 2^30 either way is kept (1.x Timeout::Relative).
    static int FromNow(uint raw, uint now) => (int)((raw - now) << 1) >> 1;

    //! Decodes a raw Timeout into an absolute deadline: 0 = none (park until a
    //! subscription fires), absolute is taken from now, relative chains off the
    //! task's previous deadline (or now), never lands in the past or on 0.
    static uint DeadlineOf(TCB? t, uint raw, uint now)
    {
        if (raw == 0) return 0;
        uint until = (raw & TimeoutAbsoluteBit) != 0
            ? now + (uint)FromNow(raw, now)
            : (t.until != 0 ? t.until + raw : now + raw);
        if ((int)(until - now) < 0) until = now;
        return until == 0 ? 1u : until;
    }

    //! One pass over the parked queue: wakes satisfied subscriptions and due
    //! deadlines (delay elapsed or wait timed out). Returns 0 when anything
    //! woke, else the nearest deadline as a sleep bound.
    static int WakeScan(uint t)
    {
        int bound = 0x7FFFFFFF;
        TCB? prev = null;
        var task = parked;
        while (task != null)
        {
            var nxt = task.next;
            if (task.ptr != null && ((*task.ptr & task.mask) == task.expect) != task.invert)
            {
                if (task.acquire) *task.ptr ^= task.mask;
                task.until = 0;                            // satisfied: chain resets
                task.res = Res(1, AsyncResult.Complete);   // wait result -> true
            }
            else if (task.until != 0 && (int)(task.until - t) <= 0)
            {
                // due: delay elapsed, or wait timed out (the deadline stays,
                // so a following relative timeout chains without drift); a
                // pending collection request (a spawn's first run) is kept
                if (ResType(task.res) != AsyncResult.Collect)
                    task.res = Res(0, AsyncResult.Complete);   // wait result -> false
            }
            else
            {
                if (task.until != 0)
                {
                    int sleep = (int)(task.until - t);
                    if (bound > sleep) bound = sleep;
                }
                prev = task;
                task = nxt;
                continue;
            }

            bound = 0;
            if (prev == null) parked = nxt; else prev.next = nxt;
            task.next = active;
            active = task;
            task = nxt;
        }
        return bound;
    }

    // ---- the scheduler loop ----

    //! Executes scheduled tasks; returns the tick time once none remain.
    //! Per pass: run every active task and dispatch its result (free / park /
    //! sleep-bound), then one wake scan; when nothing is runnable, arm the
    //! platform (PreSleep) and re-scan so an ISR wake between the check and
    //! the sleep is never lost, then sleep until the nearest deadline.
    public static uint Run()
    {
        for (; ; )
        {
            uint t = Platform.Mono();
            int maxSleep = 0x7FFFFFFF;

            // run active tasks
            TCB? prev = null;
            var task = active;
            while (task != null)
            {
                current = task;
                // a pending collection request: dispatched here, at scheduler
                // scope - every task parked in its frames - and the block it
                // yields is what the task resumes with (docs/gc.md)
                if (ResType(task.res) == AsyncResult.Collect)
                {
                    nint typeIdx = ResValue(task.res);
                    task.res = GcCollect(active, parked, typeIdx);
                }
                AsyncRes res = task.fn(task.arg, task.res);
                // direct-resume trampoline: Continue re-invokes the repointed fn,
                // delivering the completion result _ResumeWith parked in res
                while (ResType(res) == AsyncResult.Continue) res = task.fn(task.arg, task.res);
                var type = ResType(res);

                if (type == AsyncResult.Sleep)
                {
                    // stays active (re-runs every pass); the value only bounds
                    // the idle sleep - raw 0 (= Yield) forces an immediate pass
                    uint raw = (uint)ResValue(res);
                    int sleep = raw == 0 ? 0
                        : (raw & TimeoutAbsoluteBit) != 0 ? FromNow(raw, t)
                        : (int)raw;
                    if (maxSleep > sleep) maxSleep = sleep;
                    task.until = 0;
                    prev = task;
                    task = task.next;
                    continue;
                }

                if (type == AsyncResult.Collect)
                {
                    // a [Collected] allocation found the arena full: the task
                    // stays active with the request pending in res - the next
                    // pass collects for it at its head and resumes it with the
                    // block (docs/gc.md). Runnable, so the pass must not sleep.
                    task.res = res;
                    maxSleep = 0;
                    prev = task;
                    task = task.next;
                    continue;
                }

                // everything else leaves the active queue
                var moved = task;
                task = task.next;
                if (prev == null) active = task; else prev.next = task;

                if (type == AsyncResult.Complete || (nint)type < 0)
                {
                    // finished (or unhandled exception - 1.x logs and completes)
                    TaskPool().Free(Ptr.Of(moved));
                }
                else
                    ParkFor(moved, type, ResValue(res), t);
            }

            // adjust for time spent running tasks
            uint spent = Platform.Mono() - t;
            t += spent;
            maxSleep -= (int)spent;

            int bound = WakeScan(t);
            if (maxSleep > bound) maxSleep = bound;

            if (maxSleep > 0)
            {
                // going quiet: if nothing remains anywhere, the kernel is done
                if (active == null && parked == null)
                    return t;
                Platform.PreSleep();
                bound = WakeScan(t);   // after PreSleep, so no ISR wake is lost
                if (maxSleep > bound) maxSleep = bound;
                if (maxSleep > 0)
                    Platform.Sleep(t, maxSleep);
            }
        }
    }
}

//! The fixed-arena pool from minuteos/abi.h (also allocates tasks).
[CppName("MemPool"), Include("minuteos/abi.h")]
public unsafe class MemPool
{
    public void* Alloc() => null;
    public void Free(void* p) { }
}
