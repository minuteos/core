// Kernel proof: real C# async methods scheduled by the C#-authored kernel.
// Covers the spawn path, tickless delays measured in mono time, mask-wait
// ping-pong between tasks, and an ISR-driven wake (a task waiting on a word
// the SysTick wrap handler advances). Each check sets a verdict bit; Main
// requires all of them plus all three completions.
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using MinuteOS;
using MinuteOS.Attributes;

public class KernelTest
{
    public static KernelTest inst = new KernelTest();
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
    public async Task TaskTick()
    {
        uint snap = Platform.isrPulse;
        await Async.WaitMaskNot(ref Platform.isrPulse, ~0u, snap);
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

    //! Drives TaskLoop's while-gate three times, then goes quiet.
    public async Task Feeder()
    {
        for (uint i = 0; i < 3; i++)
        {
            await Async.DelayTicks(30000);
            loopGate += 1;
        }
        doneCount += 1;
    }

    //! Spawns the tasks and runs the kernel until they all complete.
    public static unsafe bool RunAll()
    {
        var p = Ptr.Cast<KernelTest>(Unsafe.AsPointer(ref inst));
        KernelTask.Run(p, p.TaskA);
        KernelTask.Run(p, p.TaskB);
        KernelTask.Run(p, p.TaskTick);
        KernelTask.Run(p, p.TaskLoop);
        KernelTask.Run(p, p.Feeder);
        KernelTask.Run(p, p.TaskExpr);
        KernelTask.Run(p, p.TaskWorker);
        Kernel.Run();
        return verdict == 0xFF && doneCount == 7;
    }
}
