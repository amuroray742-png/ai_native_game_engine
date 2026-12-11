using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using NUnit.Framework;

namespace AiNative.Unity.Multiplayer.EditTests
{
    public sealed class RoomLatencySimulatorTests
    {
        [Test]
        public void EachMessageSamplesItsOwnDelayAndCannotPassTheQueueHead()
        {
            var samples = new Queue<double>(new[] { .25, .75, .75, .25, 0, .75 });
            double now = 0;
            var received = new List<byte>();
            var simulator = new RoomLatencySimulator((_, bytes) => received.Add(bytes[0]), () => now, samples.Dequeue)
                { UplinkMilliseconds = 60, DownlinkMilliseconds = 80, JitterMilliseconds = 20 };
            var first = simulator.WaitForUplinkAsync();  // 50 ms
            var second = simulator.WaitForUplinkAsync(); // 70 ms
            simulator.ReceiveFrame(1, new byte[] { 1 }); // 90 ms
            simulator.ReceiveFrame(1, new byte[] { 2 }); // 70 ms，等上一条先走
            void AdvanceTo(double seconds)
            {
                now = seconds;
                simulator.ProcessDueFrames();
            }

            AdvanceTo(.049);
            Assert.AreEqual(UniTaskStatus.Pending, first.Status);
            AdvanceTo(.051);
            Assert.AreEqual(UniTaskStatus.Succeeded, first.Status);
            Assert.AreEqual(UniTaskStatus.Pending, second.Status);
            AdvanceTo(.071);
            Assert.AreEqual(UniTaskStatus.Succeeded, second.Status);
            AdvanceTo(.089);
            Assert.IsEmpty(received);
            AdvanceTo(.091);
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, received);

            simulator.UplinkMilliseconds = simulator.DownlinkMilliseconds = 0;
            Assert.AreEqual(UniTaskStatus.Succeeded, simulator.WaitForUplinkAsync().Status);
            simulator.ReceiveFrame(1, new byte[] { 3 }); // 零基础延迟仍可抽到 +10 ms
            AdvanceTo(.100);
            Assert.AreEqual(2, received.Count);
            AdvanceTo(.102);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, received);
            Assert.IsEmpty(samples);
            simulator.JitterMilliseconds = 0;
            Assert.AreEqual(UniTaskStatus.Succeeded, simulator.WaitForUplinkAsync().Status);
        }
    }
}
