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

    [Owned] Segment? s0;
    [Owned] Segment? s1;
    [Owned] Segment? s2;
    [Owned] Segment? s3;

    Segment? At(uint position)
    {
        uint index = position / SegmentSize % Segments;
        if (index == 0) return s0;
        if (index == 1) return s1;
        if (index == 2) return s2;
        return s3;
    }

    //! Makes the segment `position` lies in, unless it is there.
    public void Need(uint position)
    {
        uint index = position / SegmentSize % Segments;
        if (index == 0) { if (s0 == null) s0 = new Segment(); }
        else if (index == 1) { if (s1 == null) s1 = new Segment(); }
        else if (index == 2) { if (s2 == null) s2 = new Segment(); }
        else if (s3 == null) s3 = new Segment();
    }

    void Release(uint position)
    {
        uint index = position / SegmentSize % Segments;
        if (index == 0) s0 = null;
        else if (index == 1) s1 = null;
        else if (index == 2) s2 = null;
        else s3 = null;
    }

    //! Releases what a reader that moves from `read` to `to` leaves behind, and the segment it stands in once it has read all that was `written`.
    public void Leave(uint read, uint to, uint written)
    {
        for (uint at = read - read % SegmentSize; at != to - to % SegmentSize; at += SegmentSize)
            if (written - at <= Capacity) Release(at);     // not one the writer has come round into
        if (to == written) Release(to);
    }

    //! The bytes from `position` to the end of its segment, which is there.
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

    //! Waits until `count` bytes (at most the capacity) can be read; returns how many can: fewer once the pipe closed or nothing changed for `idle`.
    public async Task<uint> Require(uint count, Timeout idle = default)
    {
        while (written - read < count && !closed)
        {
            uint seen = state;
            if (!await Async.WaitMaskNot(ref state, ~0u, seen, idle)) break;
        }
        return written - read;
    }

    //! The readable bytes that lie in one segment: fewer than `Require` counted when they cross its end.
    public ReadOnlySpan<byte> Readable()
    {
        uint count = written - read;
        if (count == 0) return default;
        Span<byte> bytes = ring.From(read);
        return count < bytes.Length ? bytes.Slice(0, count) : bytes;
    }

    public void Advance(uint count)
    {
        ring.Leave(read, read + count, written);
        read += count;
        state += 1;
    }

    public uint Position => read;
    public uint Available => written - read;
    //! The byte at `offset`, which the caller has required.
    public byte Peek(uint offset) { return ring.From(read + offset)[0]; }

    //! Whether the readable bytes from `offset` on begin with `text`.
    public bool Matches(string text, uint offset = 0)
    {
        if (offset + text.Length > written - read) return false;
        for (uint k = 0; k < text.Length; k++) if (Peek(offset + k) != text[(int)k]) return false;
        return true;
    }
    public void AdvanceTo(uint position) { Advance(position - read); }

    //! Waits until `end` can be read; returns the count up to and including it, none when it never comes: the pipe closed, or a whole ring holds none.
    public async Task<uint> RequireUntil(byte end)
    {
        uint searched = 0;
        while (true)
        {
            while (searched < written - read)
            {
                searched += 1;
                if (Peek(searched - 1) == end) return searched;
            }
            if (closed || searched == SegmentRing.Capacity) return 0;
            uint seen = state;
            await Async.WaitMaskNot(ref state, ~0u, seen);
        }
    }

    //! Moves up to `count` readable bytes into `to`, waiting for its room; fewer when the source runs out or `to` is closed.
    public async Task<uint> MoveTo(PipeWriter to, uint count)
    {
        uint moved = 0;
        while (moved < count && written != read && await to.Room())
        {
            Span<byte> room = to.Writable();
            ReadOnlySpan<byte> from = Readable();
            uint n = count - moved;
            if (n > from.Length) n = (uint)from.Length;
            if (n > room.Length) n = (uint)room.Length;
            from.Slice(0, n).CopyTo(room);
            to.Commit(n);
            Advance(n);
            moved += n;
        }
        return moved;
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
        ring.Need(written);
        Span<byte> bytes = ring.From(written);
        uint room = SegmentRing.Capacity - (written - read);
        return room < bytes.Length ? bytes.Slice(0, room) : bytes;
    }

    public void Commit(uint count)
    {
        written += count;
        state += 1;
    }

    //! Writes all of `text`, a byte for each character (ASCII), waiting for room; false once closed.
    public async Task<bool> Write(string text)
    {
        uint sent = 0;
        while (sent < text.Length)
        {
            if (!await Room()) return false;
            Span<byte> room = Writable();
            uint n = (uint)text.Length - sent;
            if (n > room.Length) n = (uint)room.Length;
            for (uint k = 0; k < n; k++) room[k] = (byte)text[(int)(sent + k)];
            Commit(n);
            sent += n;
        }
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
    public async Task<bool> Room() { return await pipe.Room(); }
    public async Task<bool> Write(string text) { return await pipe.Write(text); }
    public Span<byte> Writable() => pipe.Writable();
    public void Commit(uint count) { pipe.Commit(count); }
    public void Close() { pipe.Close(); }
}

public class PipeReader
{
    Pipe pipe;
    public PipeReader(Pipe pipe) { this.pipe = pipe; }
    public async Task<uint> Require(uint count, Timeout idle = default) { return await pipe.Require(count, idle); }
    public bool Matches(string text, uint offset = 0) { return pipe.Matches(text, offset); }
    public ReadOnlySpan<byte> Readable() => pipe.Readable();
    public void Advance(uint count) { pipe.Advance(count); }
    public bool IsCompleted => pipe.IsCompleted;
    public uint Position => pipe.Position;
    public uint Available => pipe.Available;
    public byte Peek(uint offset) { return pipe.Peek(offset); }
    public void AdvanceTo(uint position) { pipe.AdvanceTo(position); }
    public async Task<uint> RequireUntil(byte end) { return await pipe.RequireUntil(end); }
    public async Task<uint> MoveTo(PipeWriter to, uint count) { return await pipe.MoveTo(to, count); }
}

public static class Pipes
{
    public static readonly Pipe shared = new Pipe();
    public static readonly Pipe wire = new Pipe();
    public static readonly Pipe socket = new Pipe();
    public static Pipe Make() { return new Pipe(); }
}
