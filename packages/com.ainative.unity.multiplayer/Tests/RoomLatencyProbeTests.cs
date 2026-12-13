using NUnit.Framework;

namespace AiNative.Unity.Multiplayer.Tests
{
    public sealed class RoomLatencyProbeTests
    {
        [Test]
        public void IgnoresStaleRepliesAndUsesMonotonicTimeoutAcrossReconnect()
        {
            var probe = new RoomLatencyProbe();
            Assert.True(probe.IsDue(0));
            Assert.False(probe.Begin(0, 100));
            Assert.True(probe.Receive(.125, 100, 150));
            Assert.AreEqual(50, probe.UplinkMilliseconds);
            Assert.AreEqual(125, probe.RoundTripMilliseconds);
            Assert.False(probe.IsDue(2));
            Assert.True(probe.IsDue(2.125));
            Assert.False(probe.Begin(3, 200));
            Assert.False(probe.Receive(8, 200, 250));
            Assert.True(probe.Begin(8, 300));
            Assert.Null(probe.RoundTripMilliseconds);
            Assert.False(probe.Receive(8.1, 200, 250));
            Assert.True(probe.Receive(8.125, 300, 299));
            Assert.Null(probe.UplinkMilliseconds);
            Assert.False(probe.TimedOut);
            Assert.AreEqual(125, probe.RoundTripMilliseconds);
            probe.Begin(11, 400);
            probe.Reset();
            Assert.False(probe.Receive(11.1, 400, null));
            Assert.True(probe.IsDue(11.1));
        }
    }
}
