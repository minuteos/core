/*
 * Copyright (c) 2025 triaxis s.r.o.
 * Licensed under the MIT license. See LICENSE.txt file in the repository root
 * for full license information.
 *
 * kernel/tests/sanity/GeneratedPipe.cpp
 *
 * Validates the transpiled io/Pipe port (minute-cs output, vendored under
 * ported/) against the real scheduler: write/read roundtrip across segments,
 * close/completion, move between pipes, timeout exception.
 */

#include <testrunner/TestCase.h>

#include <kernel/kernel.h>
#include <ported/io/Pipe.h>

namespace
{

using ported::io::Pipe;

TEST_CASE("46 Ported pipe write/read roundtrip under scheduler")
async_test
{
    NO_INLINE async(Run)
    async_def(int i)
    {
        static Pipe pipe;
        static const char msg[] = "hello ported pipe, delivering bytes across segment boundaries!";
        static char rd[sizeof(msg)];

        AssertEqual((int)pipe.Unprocessed(), 0);
        Assert(pipe.IsEmpty());
        Assert(!pipe.IsClosed());

        auto written = await(pipe.WriterWrite, msg, sizeof(msg) - 1, Timeout::Infinite);
        AssertEqual((size_t)written, sizeof(msg) - 1);
        AssertEqual(pipe.Unprocessed(), sizeof(msg) - 1);

        auto req = await(pipe.ReaderRequire, sizeof(msg) - 1, Timeout::Infinite);
        AssertEqual((size_t)req, sizeof(msg) - 1);

        auto got = await(pipe.ReaderRead, rd, sizeof(rd), Timeout::Infinite);
        AssertEqual((size_t)got, sizeof(msg) - 1);
        Assert(!memcmp(rd, msg, sizeof(msg) - 1));
        Assert(pipe.IsEmpty());

        pipe.WriterClose();
        Assert(pipe.IsClosed());
        auto done = await(pipe.Completed, Timeout::Infinite);
        Assert(done);
    }
    async_end
}
async_test_end

TEST_CASE("47 Ported pipe move between pipes")
async_test
{
    NO_INLINE async(Run)
    async_def()
    {
        static Pipe a, b;
        static const char msg[] = "move me";
        static char rd[16];

        await(a.WriterWrite, msg, 7, Timeout::Infinite);
        auto moved = await(Pipe::Move, &a, &b, 7, Timeout::Infinite);
        AssertEqual((intptr_t)moved, 7);
        Assert(a.IsEmpty());
        AssertEqual((int)b.Unprocessed(), 7);

        auto got = await(b.ReaderRead, rd, sizeof(rd), Timeout::Infinite);
        AssertEqual((intptr_t)got, 7);
        Assert(!memcmp(rd, msg, 7));
    }
    async_end
}
async_test_end

TEST_CASE("48 Ported pipe reader timeout throws")
async_test
{
    NO_INLINE async(Run)
    async_def()
    {
        static Pipe pipe;
        auto res = await_catch(pipe.ReaderRequire, 5, Timeout::Milliseconds(2));
        AssertException(res, ported::io::TimeoutError, 0);
    }
    async_end
}
async_test_end

}
