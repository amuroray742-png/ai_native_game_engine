using System;
using System.Collections.Generic;
using AiNative.Hosting;
using Xunit;

namespace AiNative.Tests;

public sealed class ButtonInputSenderTests
{
    [Fact]
    public void MissedReleaseStopsServerMovementAndPeriodicSamplesNeverRepeatPush()
    {
        const ulong forward = 1, push = 2;
        var sender = new ButtonInputSender();
        var server = new ButtonInputHistory<string>(holdMask: forward);
        var packets = new List<(long Tick, ulong Buttons)>();
        long sequence = 1;
        int position = 0, impulses = 0;
        for (long tick = 1; tick <= 40; tick++)
        {
            ulong physicalKeys = tick < 9 ? forward : 0;
            ulong clicks = tick == 1 ? push : 0;
            if (sender.TrySample(tick, sequence, physicalKeys, clicks, out ulong buttons))
            {
                packets.Add((tick, buttons));
                // Drop the first release before it reaches the simulated room. Delay the recovery receipt.
                if (tick != 9)
                { server.Record(tick, buttons, "player"); }
                sequence++;
            }
            ulong applied = server.At(tick, out _);
            if ((applied & forward) != 0)
            { position++; }
            if ((applied & push) != 0)
            { impulses++; }
            if (tick == 22)
            { sender.Confirm(4, accepted: true); }
            if (tick >= 15)
            { Assert.Equal(14, position); }
        }
        Assert.Equal([(1L, forward | push), (7L, forward), (9L, 0UL), (15L, 0UL), (21L, 0UL)], packets);
        Assert.Equal(1, impulses);
    }

    [Fact]
    public void ReconnectAndReusedSequenceRequireARealReleaseReceipt()
    {
        var sender = new ButtonInputSender(12);
        Assert.True(sender.TrySample(100, 1, 1, 0, out _));
        Assert.True(sender.TrySample(101, 2, 0, 0, out _));
        sender.Resynchronize();
        sender.Confirm(2, true);
        Assert.True(sender.TrySample(102, 2, 0, 0, out _));
        // The gateway did not consume the release sequence. A click reuses it after resynchronization.
        Assert.True(sender.TrySample(103, 2, 0, 2, out _));
        sender.Confirm(2, true);
        Assert.True(sender.TrySample(115, 3, 0, 0, out _));
        sender.Confirm(3, true);
        Assert.False(sender.TrySample(127, 4, 0, 0, out _));
        sender.Reset();
        Assert.True(sender.TrySample(1, 1, 1, 0, out _));
        sender.Resynchronize();
        Assert.True(sender.TrySample(2, 2, 1, 0, out _));
    }

    [Fact]
    public void RejectedAndObsoleteReceiptsCannotSilenceANewerRelease()
    {
        var sender = new ButtonInputSender(resendIntervalSteps: 3);
        Assert.False(sender.TrySample(0, 1, 0, 0, out _));
        Assert.True(sender.TrySample(1, 1, 1, 0, out _));
        Assert.True(sender.TrySample(2, 2, 0, 0, out _));
        Assert.True(sender.TrySample(3, 3, 2, 0, out _));
        Assert.True(sender.TrySample(4, 4, 0, 0, out _));
        sender.Confirm(2, true);
        sender.Confirm(4, false);
        Assert.False(sender.TrySample(6, 5, 0, 0, out _));
        Assert.True(sender.TrySample(7, 5, 0, 0, out _));
        Assert.True(sender.TrySample(10, 6, 0, 0, out _));
        sender.Confirm(5, true);
        Assert.False(sender.TrySample(20, 7, 0, 0, out _));
        Assert.True(sender.TrySample(21, 7, 0, 4, out ulong pulse));
        Assert.Equal(4UL, pulse);
        Assert.False(sender.TrySample(30, 8, 0, 0, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ButtonInputSender(0));
    }
}
