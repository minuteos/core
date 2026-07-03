/*
 * Copyright (c) 2025 triaxis s.r.o.
 * Licensed under the MIT license. See LICENSE.txt file in the repository root
 * for full license information.
 *
 * kernel/tests/sanity/GeneratedTransmitter.cpp
 *
 * Validates the transpiled io/Transmitter port and the _drTaskRun bridge:
 * a native mock subclass implements the pure virtual strategy surface, the
 * ported TransmitFromPipe pumps a pipe into it under the real scheduler.
 */

#include <testrunner/TestCase.h>

#include <kernel/kernel.h>
#include <ported/io/Transmitter.h>

namespace
{

// instantly-sending sink: accepts blocks in full, read pointer is always
// at the end of the accepted block (everything sent)
struct InstantSink : ported::io::Transmitter
{
    char sent[128] = {};
    size_t total = 0;
    const uint8_t* rp = NULL;

    size_t TryAddBlock(ported::Span block) override
    {
        memcpy(sent + total, block.Pointer(), block.Length());
        total += block.Length();
        rp = block.Pointer() + block.Length();
        return block.Length();
    }

    uint8_t* GetReadPointer() override { return (uint8_t*)rp; }

    async_once(Wait, const char* current, Timeout timeout = Timeout::Infinite) override
    {
        async_once_return(true);
    }
};

TEST_CASE("49 Ported transmitter pumps a pipe through the task bridge")
async_test
{
    NO_INLINE async(Run)
    async_def()
    {
        static ported::io::Pipe pipe;
        static InstantSink sink;
        static const char msg[] = "transmit me!";

        sink.StartTransmitFromPipe(ported::io::PipeReader(&pipe));

        await(pipe.WriterWrite, msg, sizeof(msg) - 1, Timeout::Infinite);
        pipe.WriterClose();

        auto done = await(pipe.Completed, Timeout::Infinite);
        Assert(done);

        // let the monitor task drain
        async_yield();
        AssertEqual(sink.total, sizeof(msg) - 1);
        Assert(!memcmp(sink.sent, msg, sizeof(msg) - 1));
    }
    async_end
}
async_test_end

}
