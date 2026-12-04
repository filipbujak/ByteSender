using System.Net;
using ByteSender.Core;

namespace ByteSenderTests
{
    public class UdpChannelTests
    {
        // Dwa kanały UDP na tym samym komputerze "dziurkują" się nawzajem (adres 127.0.0.1)
        internal static async Task<(UdpPeerChannel A, UdpPeerChannel B)> ConnectedPairAsync(double loss = 0)
        {
            var a = new UdpPeerChannel { SimulatedLoss = loss };
            var b = new UdpPeerChannel { SimulatedLoss = loss };
            var epA = new IPEndPoint(IPAddress.Loopback, a.LocalEndPoint.Port);
            var epB = new IPEndPoint(IPAddress.Loopback, b.LocalEndPoint.Port);

            var punchA = a.PunchAsync(new HelloMessage("A", "Komputer A", false), "B", [epB], TimeSpan.FromSeconds(5), default);
            var punchB = b.PunchAsync(new HelloMessage("B", "Komputer B", false), "A", [epA], TimeSpan.FromSeconds(5), default);
            await Task.WhenAll(punchA, punchB);
            return (a, b);
        }

        [Fact]
        public async Task Punching_SetsPeerHello()
        {
            var (a, b) = await ConnectedPairAsync();
            await using var _ = a;
            await using var __ = b;

            Assert.Equal("Komputer B", a.PeerHello!.Name);
            Assert.Equal("Komputer A", b.PeerHello!.Name);
        }

        [Theory]
        [InlineData(0.0)]
        [InlineData(0.10)] // 10% pakietów ginie – dane i tak muszą dojść w całości i w kolejności
        [InlineData(0.30)]
        public async Task Frames_ArriveInOrder_EvenWithPacketLoss(double loss)
        {
            var (a, b) = await ConnectedPairAsync(loss);
            await using var _ = a;
            await using var __ = b;
            const int count = 1500;

            var sending = Task.Run(async () =>
            {
                for (int i = 0; i < count; i++)
                    await a.SendAsync(new Frame { Type = FrameType.FileChunk, Payload = BitConverter.GetBytes(i) });
            });

            for (int i = 0; i < count; i++)
            {
                var frame = await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.NotNull(frame);
                Assert.Equal(i, BitConverter.ToInt32(frame!.Payload));
            }
            await sending;
            if (loss > 0) Assert.True(a.Retransmissions > 0);
        }

        [Fact]
        public async Task Encryption_WorksOverUdp()
        {
            var (a, b) = await ConnectedPairAsync(0.05);
            await using var _ = a;
            await using var __ = b;

            var keysTask = SessionSetup.SecureAsync(a, true, "x", default);
            var keysTask2 = SessionSetup.SecureAsync(b, true, "x", default);
            Assert.Equal(await keysTask, await keysTask2);

            await a.SendAsync(new Frame { Type = FrameType.Ping, Payload = [42] });
            var f = await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal([42], f!.Payload);
        }
    }
}
