// What the async surface means on .NET (docs/runs.md): the kernel's own C# runs there, and this stands where minuteos/async.h does.
using System;
using System.Threading.Tasks;
namespace MinuteOS;

public readonly struct Timeout
{
    internal readonly uint raw;
    Timeout(uint raw) { this.raw = raw; }
    public static Timeout Ms(uint ms) => new(ms * 1000);
    public static Timeout Sec(uint sec) => new(sec * 1000000);
    public static Timeout Ticks(uint ticks) => new(ticks);
    public static Timeout Absolute(uint instant) => new(instant | 0x80000000);
    public static Timeout Infinite => default;
}

public static unsafe class Async
{
    sealed class Suspended { public TCB? task; public Suspended? next; public Task? root; public AsyncRes with; public TaskCompletionSource? wake; }
    static Suspended? tasks;

    static Suspended Current()
    {
        var s = tasks!;
        while (s.task != Kernel.CurrentTask()) s = s.next!;
        return s;
    }

    static Task Suspend(Timeout time, AsyncResult type)
    {
        var s = Current();
        s.with = AsyncRes.Of((nint)time.raw, type);
        s.wake = new TaskCompletionSource();
        Kernel._SuspendLeaf(&Resume, null);
        return s.wake.Task;
    }

    // a task's resume: the code after the await runs inside SetResult, up to the task's next suspension or its end
    static AsyncRes Resume(void* frame, AsyncRes res)
    {
        var s = Current();
        var wake = s.wake!;
        s.with = default;
        wake.SetResult();
        return Held(s);
    }

    // a task that has not ended is suspended in the kernel: one .NET suspended by itself (`Task.Yield`, a continuation it put off) runs on outside it
    static AsyncRes Held(Suspended s)
    {
        if (AsyncRes.Type(s.with) != AsyncResult.Complete) return s.with;
        if (!s.root!.IsCompleted) throw new InvalidOperationException("a task is suspended, and not in the kernel");
        s.root.GetAwaiter().GetResult();
        return s.with;
    }

    internal static void Spawn(Func<Task> body)
    {
        var task = Kernel._SpawnBegin()!;
        var spawner = Kernel._CurrentSwap(task);
        var s = tasks = new Suspended { task = task, next = tasks };
        s.root = body();
        Kernel._CurrentSwap(spawner);
        Kernel._SpawnFinish(task, Held(s));
    }

    public static Task DelayMs(uint ms) => Suspend(Timeout.Ms(ms), AsyncResult.Delay);
    public static Task DelaySec(uint sec) => Suspend(Timeout.Sec(sec), AsyncResult.Delay);
    public static Task DelayTicks(uint ticks) => Suspend(Timeout.Ticks(ticks), AsyncResult.Delay);
    public static Task DelayUntil(uint instant) => Suspend(Timeout.Absolute(instant), AsyncResult.Delay);
    public static Task DelayTimeout(Timeout timeout) => Suspend(timeout, AsyncResult.Delay);
    public static Task SleepMs(uint ms) => Suspend(Timeout.Ms(ms), AsyncResult.Sleep);
    public static Task SleepSec(uint sec) => Suspend(Timeout.Sec(sec), AsyncResult.Sleep);
    public static Task SleepTicks(uint ticks) => Suspend(Timeout.Ticks(ticks), AsyncResult.Sleep);
    public static Task SleepUntil(uint instant) => Suspend(Timeout.Absolute(instant), AsyncResult.Sleep);
    public static Task SleepTimeout(Timeout timeout) => Suspend(timeout, AsyncResult.Sleep);
    public static Task Yield() => Suspend(default, AsyncResult.Sleep);
}

public static class KernelTask
{
    public static void Run<T>(T? obj, Func<Task> method) where T : class => Async.Spawn(method);
    public static void Run<T, A>(T? obj, Func<A, Task> method, A arg) where T : class => Async.Spawn(() => method(arg));
    public static void Run<T, A, B>(T? obj, Func<A, B, Task> method, A a, B b) where T : class => Async.Spawn(() => method(a, b));
}
