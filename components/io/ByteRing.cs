using System;
using System.Threading.Tasks;
using MinuteOS;

//! Bytes between an interrupt handler and a task: one side only puts and the other only takes, so each count has one writer.
public class ByteRing
{
    //! A power of two: the counts run free, and wrap.
    public const uint Size = SegmentBytes.Size;

    SegmentBytes bytes;
    volatile uint put = 0, taken = 0;

    public uint Count => put - taken;

    //! False when the ring is full: the byte is dropped.
    public unsafe bool Put(byte b)
    {
        if (Count == Size) return false;
        bytes.at[put % Size] = b;
        Order.Barrier();        // the byte is there before the count says so
        put += 1;
        return true;
    }

    //! The oldest byte, of a ring that is not empty.
    public unsafe byte Take()
    {
        byte b = bytes.at[taken % Size];
        Order.Barrier();        // the byte is read before the count gives its place away
        taken += 1;
        return b;
    }

    //! Moves bytes into the room `to` has in one segment, waiting for a byte and then for room. False once `to` is closed, which it sees only when a byte has come.
    public async Task<bool> DrainTo(PipeWriter to)
    {
        await Async.WaitMaskNot(ref put, ~0u, taken);
        if (!await to.Room()) return false;
        Span<byte> room = to.Writable();
        uint n = 0;
        while (n < room.Length && Count != 0) { room[n] = Take(); n += 1; }
        to.Commit(n);
        return true;
    }

    //! Puts what fits of the bytes `from` has in one segment, waiting for a byte and then for room; false once `from` is completed.
    public async Task<bool> FillFrom(PipeReader from)
    {
        if (await from.Require(1) == 0) return false;
        await Async.WaitMaskNot(ref taken, ~0u, put - Size);
        ReadOnlySpan<byte> ready = from.Readable();
        uint n = 0;
        while (n < ready.Length && Put(ready[n])) n += 1;
        from.Advance(n);
        return true;
    }
}
