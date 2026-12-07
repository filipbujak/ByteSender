using System.Net;
using ByteSender.Core;

namespace ByteSenderTests
{
    // Połączenie "W pobliżu" wymaga potwierdzenia przez odbiorcę
    public class LanConfirmTests
    {
        private static async Task<(LanService Receiver, LanService Sender)> StartPairAsync(Func<string, IPAddress, CancellationToken, Task<bool>> confirm)
        {
            var receiver = new LanService("Odbiorca", true) { ConfirmIncoming = confirm };
            receiver.Start();
            var sender = new LanService("Nadawca", true) { AcceptIncoming = false };
            sender.Start();
            await Task.Yield();
            return (receiver, sender);
        }

        [Fact]
        public async Task Accepted_ConnectionIsEstablished()
        {
            string? askedName = null;
            var (receiver, sender) = await StartPairAsync((name, _, _) => { askedName = name; return Task.FromResult(true); });
            await using var _r = receiver;
            await using var _s = sender;
            var incoming = new TaskCompletionSource<PeerConnection>();
            receiver.IncomingConnection += c => incoming.TrySetResult(c);

            await using var conn = await sender.ConnectAsync(new LanDevice("x", "Odbiorca", IPAddress.Loopback, receiver.TcpPort))
                .WaitAsync(TimeSpan.FromSeconds(15));
            await using var other = await incoming.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("Nadawca", askedName);
            Assert.Equal("Odbiorca", conn.PeerName);
            Assert.Equal(conn.SecurityCode, other.SecurityCode);
        }

        [Fact]
        public async Task Rejected_SenderGetsClearError()
        {
            var (receiver, sender) = await StartPairAsync((_, _, _) => Task.FromResult(false));
            await using var _r = receiver;
            await using var _s = sender;
            bool connected = false;
            receiver.IncomingConnection += _ => connected = true;

            var ex = await Assert.ThrowsAsync<ConnectException>(() =>
                sender.ConnectAsync(new LanDevice("x", "Odbiorca", IPAddress.Loopback, receiver.TcpPort)).WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Contains("nie przyjął", ex.Message);
            Assert.False(connected);
        }
    }
}
