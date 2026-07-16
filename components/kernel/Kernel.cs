// The minuteOS 2 kernel core: the 1.x cooperative tickless scheduler
// (kernel/Scheduler.cpp) authored in C#. Tasks are transpiled async methods;
// their frames and results ride the direct-resume ABI (minuteos/abi.h), and the
// runtime shims in minuteos/async.h forward the task bookkeeping
// (_SuspendLeaf/_CompleteInto/_StashWait/spawn) into this class.
//
// Deliberate 2.0 simplification vs 1.x: every task root is a spawned transpiled
// method, so the native AsyncDelegate<> machinery (arbitrary hand-written C++
// roots) has no callers - a task's resume is a plain {function pointer, frame}
// pair. Not ported (yet): WaitMultiple, onComplete, pre-sleep callbacks, stats.
using System.Runtime.CompilerServices;
using MinuteOS;
using MinuteOS.Attributes;


// --- ABI bindings (minuteos/abi.h): referenced by exact name, never emitted ---

//! The async frame header (1.x layout). Union members go through _abi* helpers.
[CppName("AsyncFrame"), Include("minuteos/abi.h")]
public unsafe class AsyncFrame
{
    public AsyncSpec? spec;
}

//! Static definition of an async function; resume != null marks a transpiled frame.
[CppName("AsyncSpec"), Include("minuteos/abi.h")]
public unsafe class AsyncSpec
{
    public delegate*<AsyncFrame?, AsyncRes> resume;
}

//! The packed {value, type} async result (two registers).
[CppName("async_res_t"), Include("minuteos/abi.h")]
public struct AsyncRes { }

//! Result/wait type codes - values mirror minuteos/abi.h (ABI, change together).
[CppName("AsyncResult"), Include("minuteos/abi.h")]
public enum AsyncResult : int
{
    Complete = 0,
    SleepTimeout = 1, SleepUntil = 2, SleepTicks = 3, SleepSeconds = 4, SleepMilliseconds = 5,
    DelayTimeout = 6, DelayUntil = 7, DelayTicks = 8, DelaySeconds = 9, DelayMilliseconds = 10,
    WaitMultiple = 11,
    Wait = 0x10, _WaitEnd = 0x17,
    Continue = 0x18,
}

//! One kernel task: a resume {fn, frame} pair + queue link + wait bookkeeping.
//! Combines 1.x kernel::Task with the DirectTask spawn bookkeeping (root frame,
//! captured first result, return-to-top resume).
public unsafe class TCB
{
    public TCB? next;
    public delegate*<AsyncFrame?, AsyncRes> fn;   // current resume
    public AsyncFrame? arg;                        // its argument (leaf frame or task-as-frame)

    // spawn bookkeeping (1.x DirectTask)
    public AsyncFrame root;                        // synthetic parent the method completes into
    public AsyncRes firstResult;                   // first wait, captured synchronously, replayed once
    public delegate*<AsyncFrame?, AsyncRes> realFn;
    public AsyncFrame? realArg;

    // the "return to top" resume captured on first suspend (1.x drReturn)
    public delegate*<AsyncFrame?, AsyncRes> retFn;
    public AsyncFrame? retArg;
    public bool retSet;

    // wait bookkeeping (1.x Task::wait)
    public uint until;                             // non-zero deadline (mono)
    public bool invert;
    public bool acquire;
    public nuint mask;
    public nuint expect;
    public nuint* ptr;
    public AsyncFrame? frame;                      // leaf frame that initiated the wait
}

public static unsafe class Kernel
{
    // packed-result helpers + union accessors (minuteos/abi.h)
    [CppName("_ASYNC_RES_TYPE")] static AsyncResult ResType(AsyncRes r) => default;
    [CppName("_ASYNC_RES_VALUE")] static nint ResValue(AsyncRes r) => 0;
    [CppName("_ASYNC_RES")] static AsyncRes Res(nint value, AsyncResult type) => default;
    [CppName("_abiSetWaitResult")] static void SetWaitResult(AsyncFrame? f, nint value, AsyncResult type) { }
    [CppName("_abiWaitTimeout")] static uint WaitTimeoutOf(AsyncFrame? f) => 0;
    [CppName("_abiWaitPtr")] static nuint* WaitPtrOf(AsyncFrame? f) => null;
    [CppName("_abiClearWaitPtr")] static void ClearWaitPtr(AsyncFrame? f) { }
    [CppName("&_abiRootSpec")] static AsyncSpec? RootSpec => null;
    [CppName("_abiCont")] static delegate*<AsyncFrame?, AsyncRes> ContOf(AsyncFrame? f) => null;
    [CppName("MemPoolGet<TCB>")] static MemPool? TaskPool() => null;

    const uint TimeoutAbsoluteBit = 0x80000000;

    // --- queues (1.x Scheduler fields) ---
    static TCB? active;
    static TCB? delayed;
    static TCB? waiting;
    static TCB? current;

    //! The currently running task (used by the wait stash).
    public static TCB? CurrentTask() { return current; }

    // ---- hooks called by the direct-resume runtime (minuteos/async.h) ----

    //! A transpiled frame suspended: register its resume as the task's, capturing
    //! the return-to-top resume the first time (1.x _drSuspend body). Both emission
    //! modes are served: the split emission leaves spec.resume null and the frame's
    //! cont IS the resume (a real continuation); the switch emission (the -Og/debug
    //! profile - it has no tail-call dependence) provides the per-method step there.
    [Inline] public static void _SuspendLeaf(AsyncFrame? leaf)
    {
        var t = current;
        if (!t.retSet) { t.retFn = t.fn; t.retArg = t.arg; t.retSet = true; }
        t.fn = leaf.spec.resume != null ? leaf.spec.resume : ContOf(leaf);
        t.arg = leaf;
    }

    //! A transpiled frame completed into its parent: resume the parent's
    //! continuation (or its step, in switch mode), or restore the captured top at
    //! the root boundary.
    [Inline] public static void _CompleteInto(AsyncFrame? parent)
    {
        var t = current;
        if (parent.spec == RootSpec) { t.fn = t.retFn; t.arg = t.retArg; }
        else { t.fn = parent.spec.resume != null ? parent.spec.resume : ContOf(parent); t.arg = parent; }
    }

    //! Stashes the wait mask/expect for the task (1.x _prepare_wait side effect).
    [Inline] public static void _StashWait(nuint mask, nuint expect)
    {
        current.mask = mask;
        current.expect = expect;
    }

    // ---- spawn (1.x _DrSpawn/DirectTask) ----

    //! Allocates and seeds a task for a synchronous spawn call.
    public static TCB? _SpawnBegin()
    {
        var t = Ptr.Construct<TCB>(TaskPool().Alloc());
        t.root.spec = RootSpec;
        t.fn = &_Terminate;                 // captured as the return-to-top resume
        t.arg = null;
        return t;
    }

    //! Swaps the current task (suspends during the spawn call register on it).
    public static TCB? _CurrentSwap(TCB? t) { var prev = current; current = t; return prev; }

    //! The synthetic parent frame the spawned method completes into.
    public static AsyncFrame? _TaskRoot(TCB? t)
        => Ptr.Cast<AsyncFrame>(Unsafe.AsPointer(ref t.root));

    //! Finishes a spawn: drop the task if the method ran to completion inline,
    //! otherwise stand in the one-shot replay and schedule it.
    public static TCB? _SpawnFinish(TCB? t, AsyncRes res)
    {
        if (ResType(res) <= AsyncResult.Complete)
        {
            TaskPool().Free(Ptr.Of(t));    // completed (or threw) inline
            return t;
        }
        t.firstResult = res;
        t.realFn = t.fn;                    // the leaf resume _SuspendLeaf registered
        t.realArg = t.arg;
        t.fn = &_Replay;
        t.arg = Ptr.Cast<AsyncFrame>(Ptr.Of(t));   // smuggle the task through the frame arg
        Add(t);
        return t;
    }

    //! Delivers the captured first wait to the scheduler once, then steps aside.
    static AsyncRes _Replay(AsyncFrame? opaque)
    {
        var t = Ptr.Cast<TCB>(Ptr.Of(opaque));
        t.fn = t.realFn;
        t.arg = t.realArg;
        return t.firstResult;
    }

    //! Final step of a spawned task: the method completed into the root.
    static AsyncRes _Terminate(AsyncFrame? opaque)
    {
        return Res(0, AsyncResult.Complete);
    }

    //! Queues a task (1.x Scheduler::Add: onto delayed, due immediately).
    static void Add(TCB? t)
    {
        uint now = Platform.Mono();
        t.until = now == 0 ? 1u : now;
        t.next = delayed;
        delayed = t;
    }

    // ---- the scheduler loop (1.x Scheduler::Run, minus stats/pre-sleep) ----

    //! Executes scheduled tasks; returns the tick time once none remain.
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
                        AsyncRes res = task.fn(task.arg);
                // direct-resume trampoline: Continue re-invokes the repointed fn
                while (ResType(res) == AsyncResult.Continue) res = task.fn(task.arg);
                var type = ResType(res);
                nint value = ResValue(res);
                int sleep = 0x7FFFFFFF;

                if (type == AsyncResult.Complete || (nint)type < 0)
                {
                            // finished (or unhandled exception - 1.x logs and completes)
                    var dead = task;
                    task = task.next;
                    if (prev == null) active = task; else prev.next = task;
                    TaskPool().Free(Ptr.Of(dead));
                    continue;
                }
                else if (type == AsyncResult.SleepTicks) { sleep = (int)value; }
                else if (type == AsyncResult.SleepUntil) { sleep = (int)((uint)value - t); }
                else if (type >= AsyncResult.DelayTimeout && type <= AsyncResult.DelayMilliseconds)
                {
                    // unconditional delay: compute the deadline (ticks/until/timeout)
                    bool relative = true;
                    uint v = (uint)value;
                    if (type == AsyncResult.DelayUntil) relative = false;
                    else if (type == AsyncResult.DelayTimeout)
                    {
                        if (v == 0) v = 0x7FFFFFFF;                     // infinite: effectively forever
                        else if ((v & TimeoutAbsoluteBit) != 0) { relative = false; v &= ~TimeoutAbsoluteBit; }
                    }
                    // DelayTicks stays relative as-is

                            uint until = v;
                    if (relative)
                    {
                        // continue where the previous delay ended, or from now
                        until = task.until != 0 ? task.until + v : t + v;
                    }
                    if ((int)(until - t) < 0) until = t;                // never in the past
                    task.until = until == 0 ? 1u : until;

                    var moved = task;
                    task = task.next;
                    if (prev == null) active = task; else prev.next = task;
                    moved.next = delayed;
                    delayed = moved;
                    continue;
                }
                else if (type >= AsyncResult.Wait && type <= AsyncResult._WaitEnd)
                {
                    // wait for a value to change; mask/expect were stashed by _prepare_wait
                            var f = Ptr.Cast<AsyncFrame>((void*)value);
                    task.ptr = WaitPtrOf(f);
                    nint tv = (nint)type;
                    if ((tv & 0x4) != 0)
                    {
                        // signal (byte) wait: watch the whole word, mask the byte
                        task.expect = 0;
                        nint align = (nint)task.ptr & (nint)(sizeof(nuint) - 1);
                        task.ptr = (nuint*)((nint)task.ptr & ~(nint)(sizeof(nuint) - 1));
                        task.mask = (nuint)0xFF << (int)(align << 3);
                    }
                    task.invert = (tv & 0x1) != 0;
                    task.acquire = (tv & 0x2) != 0;
                    task.frame = f;

                    uint rawTimeout = WaitTimeoutOf(f);
                    if (rawTimeout == 0) task.until = 0;                // infinite
                    else
                    {
                        uint until = (rawTimeout & TimeoutAbsoluteBit) != 0
                            ? rawTimeout & ~TimeoutAbsoluteBit
                            : (task.until != 0 ? task.until + rawTimeout : t + rawTimeout);
                        if ((int)(until - t) < 0) until = t;
                        task.until = until == 0 ? 1u : until;
                    }
                    ClearWaitPtr(f);

                    var movedW = task;
                    task = task.next;
                    if (prev == null) active = task; else prev.next = task;
                    // append to the waiting queue (order preserved, 1.x nextWaiting)
                    movedW.next = null;
                    if (waiting == null) waiting = movedW;
                    else { var w = waiting; while (w.next != null) w = w.next; w.next = movedW; }
                    continue;
                }
                // Sleep*/unknown fall through: bound the sleep, task stays active

                task.until = 0;   // no continuation deadline unless it delayed again
                if (maxSleep > sleep) maxSleep = sleep;
                prev = task;
                task = task.next;
            }

            // adjust for time spent running tasks
            uint spent = Platform.Mono() - t;
            t += spent;
            maxSleep -= (int)spent;

            // promote due delayed tasks
            prev = null;
            task = delayed;
            while (task != null)
            {
                int sleep = (int)(task.until - t);
                var nxt = task.next;
                if (sleep <= 0)
                {
                            if (prev == null) delayed = nxt; else prev.next = nxt;
                    task.next = active;
                    active = task;
                }
                else prev = task;
                if (maxSleep > sleep) maxSleep = sleep;
                task = nxt;
            }

            if (maxSleep > 0)
            {
                // going quiet: if nothing remains anywhere, the kernel is done
                if (active == null && delayed == null && waiting == null)
                    return t;
                Platform.PreSleep();
            }

            // check waiting tasks (after PreSleep so no wake is lost, 1.x ordering)
            prev = null;
            task = waiting;
            while (task != null)
            {
                var nxt = task.next;
                bool matched = ((*task.ptr & task.mask) == task.expect) != task.invert;
                if (matched)
                {
                            maxSleep = 0;
                    if (task.acquire) *task.ptr ^= task.mask;
                    if (prev == null) waiting = nxt; else prev.next = nxt;
                    task.next = active;
                    active = task;
                    task.until = 0;
                    SetWaitResult(task.frame, 1, AsyncResult.Complete);   // wait satisfied -> true
                }
                else if (task.until != 0 && (int)(task.until - t) <= 0)
                {
                    maxSleep = 0;
                    if (prev == null) waiting = nxt; else prev.next = nxt;
                    task.next = active;
                    active = task;
                    SetWaitResult(task.frame, 0, AsyncResult.Complete);   // timed out -> false
                }
                else
                {
                    if (task.until != 0)
                    {
                        int sleep = (int)(task.until - t);
                        if (maxSleep > sleep) maxSleep = sleep;
                    }
                    prev = task;
                }
                task = nxt;
            }

            if (maxSleep > 0)
                Platform.Sleep(t, maxSleep);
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
