using System.Threading.Tasks;

//! A USART as a serial port between two pipes. Its owner routes the peripheral's interrupt to `OnInterrupt`, enables it, and runs `Receive` and `Transmit` as tasks.
public class Usart
{
    readonly USARTRegs? regs;
    readonly ByteRing rx = new ByteRing();
    readonly ByteRing tx = new ByteRing();
    volatile uint overruns = 0;

    public Usart(USARTRegs? regs) { this.regs = regs; }

    //! Overruns: a byte dropped because the receive ring was full, or the peripheral's own flag, which may stand for several.
    public uint Overruns => overruns;

    //! Starts the port, once: `divider` is the peripheral clock over the baud rate.
    public void Open(uint divider)
    {
        regs.BRR = divider;
        regs.CR1 |= USARTRegs.CR1_UE | USARTRegs.CR1_RE | USARTRegs.CR1_TE | USARTRegs.CR1_RXNEIE;     // not `=`: a transmit task may have asked for its interrupt already
    }

    public void OnInterrupt()
    {
        uint status = regs.ISR;
        if ((status & USARTRegs.ISR_ORE) != 0) { regs.ICR = USARTRegs.ICR_ORECF; overruns += 1; }
        if ((status & USARTRegs.ISR_RXNE) != 0 && !rx.Put((byte)regs.RDR)) overruns += 1;
        if ((status & USARTRegs.ISR_TXE) != 0)
        {
            if (tx.Count != 0) regs.TDR = tx.Take();
            else regs.CR1 &= ~USARTRegs.CR1_TXEIE;
        }
    }

    //! Runs until `to` is closed, which it sees at the next byte (`ByteRing.DrainTo`).
    public async Task Receive(PipeWriter to)
    {
        while (await rx.DrainTo(to)) { }
    }

    //! Runs until `from` is completed.
    public async Task Transmit(PipeReader from)
    {
        while (await tx.FillFrom(from)) regs.CR1 |= USARTRegs.CR1_TXEIE;
    }
}
