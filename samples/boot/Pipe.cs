using System;
using System.Runtime.CompilerServices;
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

    //! The bytes from `position` to the end of its segment.
    public unsafe Span<byte> From(uint position)
    {
        uint offset = position % SegmentSize;
        return new Span<byte>(Unsafe.AsPointer(ref At(position).bytes.at[offset]), SegmentSize - offset);
    }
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

    //! The readable bytes that lie in one segment: fewer than `Require` counted when they cross its end.
    public ReadOnlySpan<byte> Readable()
    {
        Span<byte> bytes = ring.From(read);
        uint count = written - read;
        return count < bytes.Length ? bytes.Slice(0, count) : bytes;
    }

    public void Advance(uint count)
    {
        read += count;
        state += 1;
    }

    //! Waits while the reader is a whole ring behind (the 1.x throttle); false once closed.
    public async Task<bool> Room()
    {
        while (written - read == SegmentRing.Capacity)
        {
            uint seen = state;
            await Async.WaitMaskNot(ref state, ~0u, seen);
        }
        return !closed;
    }

    //! The room that lies in one segment, for a writer `Room` let in.
    public Span<byte> Writable()
    {
        Span<byte> bytes = ring.From(written);
        uint room = SegmentRing.Capacity - (written - read);
        return room < bytes.Length ? bytes.Slice(0, room) : bytes;
    }

    public void Commit(uint count)
    {
        written += count;
        state += 1;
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
    public async Task<bool> Room() { return await pipe.Room(); }
    public Span<byte> Writable() => pipe.Writable();
    public void Commit(uint count) { pipe.Commit(count); }
    public void Close() { pipe.Close(); }
}

public class PipeReader
{
    Pipe pipe;
    public PipeReader(Pipe pipe) { this.pipe = pipe; }
    public async Task<uint> Require(uint count) { return await pipe.Require(count); }
    public ReadOnlySpan<byte> Readable() => pipe.Readable();
    public void Advance(uint count) { pipe.Advance(count); }
    public bool IsCompleted => pipe.IsCompleted;
}

public static class Pipes
{
    public static readonly Pipe shared = new Pipe();
    public static Pipe Make() { return new Pipe(); }
}
