// The driver gate's payload (eng/check-usart.sh): what USART2 receives goes out again, each byte one higher.
using System;
using System.Threading.Tasks;
using MinuteOS;
using MinuteOS.Attributes;

public class Echo
{
    static readonly Echo inst = new Echo();
    static readonly Usart port = new Usart(USARTRegs.USART2);
    static readonly Pipe input = new Pipe();
    static readonly Pipe output = new Pipe();
    static uint echoed, overruns;       // read out of RAM by the gate

    [Handler(Vec.Irq0 + USARTRegs.USART2_IRQ)] public static void Usart2Handler() { port.OnInterrupt(); }

    async Task Rx() { PipeWriter to = new PipeWriter(input); await port.Receive(to); }
    async Task Tx() { PipeReader from = new PipeReader(output); await port.Transmit(from); }

    async Task Turn()
    {
        PipeReader r = new PipeReader(input);
        PipeWriter w = new PipeWriter(output);
        while (await r.Require(1) != 0 && await w.Room())
        {
            Span<byte> room = w.Writable();
            ReadOnlySpan<byte> bytes = r.Readable();
            uint n = (uint)(bytes.Length < room.Length ? bytes.Length : room.Length);
            for (uint k = 0; k < n; k++) room[k] = (byte)(bytes[k] + 1);
            w.Commit(n);
            r.Advance(n);
            echoed += n;
            overruns = port.Overruns;
        }
    }

    public static void Run()
    {
        port.Open(72000000 / 115200);
        Nvic.Enable(USARTRegs.USART2_IRQ);
        KernelTask.Run(inst, inst.Rx);
        KernelTask.Run(inst, inst.Tx);
        KernelTask.Run(inst, inst.Turn);
        Kernel.Run();
    }
}

public static class Program
{
    public static void Main() { Echo.Run(); }
}
