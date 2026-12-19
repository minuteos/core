using System.Threading.Tasks;
using MinuteOS;
using MinuteOS.Attributes;

//! The 1.x pipe (lib/targets/all/io/Pipe.h) in reference style: docs/byref.md, step 5.

public unsafe struct SegmentBytes
{
    public const int Size = 32;
    public fixed byte at[Size];
}

public class Segment
{
    public SegmentBytes bytes;
}

public class SegmentRing
{
    public const uint SegmentSize = SegmentBytes.Size, Segments = 4, Capacity = Segments * SegmentSize;

    [Owned] Segment s0;
    [Owned] Segment s1;
    [Owned] Segment s2;
    [Owned] Segment s3;

    public SegmentRing() { s0 = new Segment(); s1 = new Segment(); s2 = new Segment(); s3 = new Segment(); }

    Segment At(uint position)
    {
        uint index = position / SegmentSize % Segments;
        if (index == 0) return s0;
        if (index == 1) return s1;
        if (index == 2) return s2;
        return s3;
    }

    public unsafe byte Get(uint position) { return At(position).bytes.at[position % SegmentSize]; }
    public unsafe void Set(uint position, byte value) { At(position).bytes.at[position % SegmentSize] = value; }
}

public class Pipe
{
    readonly SegmentRing ring = new SegmentRing();
    uint read = 0, written = 0;
    uint state = 0;     // counts every change: the one word a reader or a writer waits on
    bool closed = false;

    public bool IsCompleted => closed && written == read;

    //! Waits until `count` bytes (at most the capacity) can be read or the pipe is closed; returns how many can.
    public async Task<uint> Require(uint count)
    {
        while (written - read < count && !closed)
        {
            uint seen = state;
            await Async.WaitMaskNot(ref state, ~0u, seen);
        }
        return written - read;
    }

    public byte Peek(uint offset) { return ring.Get(read + offset); }

    public void Advance(uint count)
    {
        read += count;
        state += 1;
    }

    //! Waits while the reader is a whole ring behind (the 1.x throttle); false once closed.
    public async Task<bool> Write(byte value)
    {
        while (written - read == SegmentRing.Capacity)
        {
            uint seen = state;
            await Async.WaitMaskNot(ref state, ~0u, seen);
        }
        if (closed) return false;
        ring.Set(written, value);
        written += 1;
        state += 1;
        return true;
    }

    public void Close()
    {
        closed = true;
        state += 1;
    }
}

//! The two ends: each keeps a borrow of its pipe, so it lives in a scope that uses the pipe.
public class PipeWriter
{
    Pipe pipe;
    public PipeWriter(Pipe pipe) { this.pipe = pipe; }
    public async Task<bool> Write(byte value) { return await pipe.Write(value); }
    public void Close() { pipe.Close(); }
}

public class PipeReader
{
    Pipe pipe;
    public PipeReader(Pipe pipe) { this.pipe = pipe; }
    public async Task<uint> Require(uint count) { return await pipe.Require(count); }
    public byte Peek(uint offset) { return pipe.Peek(offset); }
    public void Advance(uint count) { pipe.Advance(count); }
    public bool IsCompleted => pipe.IsCompleted;
}

public static class Pipes
{
    public static readonly Pipe shared = new Pipe();
    public static Pipe Make() { return new Pipe(); }
}
