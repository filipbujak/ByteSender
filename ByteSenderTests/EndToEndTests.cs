using System.Security.Cryptography;
using ByteSender.Core;
using ByteSender.Server;

namespace ByteSenderTests
{
    // Testy całego systemu na jednym komputerze: serwer spotkań + dwóch klientów + przesłanie pliku
    public class EndToEndTests : IAsyncLifetime
    {
        private RendezvousServer _server = null!;
        private string _dir = null!;

        public Task InitializeAsync()
        {
            _server = new RendezvousServer(0, 0, 0); // 0 = dowolne wolne porty
            _server.Start();
            _dir = Path.Combine(Path.GetTempPath(), "bs-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(_dir);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            await _server.DisposeAsync();
            try { Directory.Delete(_dir, true); } catch { }
        }

        private ConnectOptions Options(string name, TransportMode mode, bool encrypt = true) => new()
        {
            ServerHost = "127.0.0.1",
            ServerUdpPort = _server.UdpPort,
            ServerTcpPort = _server.TcpPort,
            ServerProbePort = _server.ProbePort,
            DeviceName = name,
            Mode = mode,
            Encrypt = encrypt,
            StunServer = null, // testy bez internetu
            WaitForPeer = TimeSpan.FromSeconds(20),
            PunchTimeout = TimeSpan.FromSeconds(8),
        };

        private async Task<(PeerConnection A, PeerConnection B)> ConnectBothAsync(TransportMode mode, bool encrypt = true)
        {
            string code = PairingCode.Generate();
            var a = Connector.ConnectAsync(code, Options("Ala", mode, encrypt));
            await Task.Delay(300); // druga osoba wpisuje kod chwilę później
            var b = Connector.ConnectAsync(code.ToLowerInvariant(), Options("Bartek", mode, encrypt));
            await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(30));
            return (await a, await b);
        }

        [Theory]
        [InlineData(TransportMode.Udp)]
        [InlineData(TransportMode.Tcp)]
        [InlineData(TransportMode.Auto)]
        public async Task TwoClients_Connect_AndAgreeOnTransportAndSecurityCode(TransportMode mode)
        {
            var (a, b) = await ConnectBothAsync(mode);
            await using var _ = a;
            await using var __ = b;

            Assert.Equal("Bartek", a.PeerName);
            Assert.Equal("Ala", b.PeerName);
            Assert.Equal(a.TransportName, b.TransportName);
            if (mode != TransportMode.Auto) Assert.Equal(mode.ToString().ToUpperInvariant(), a.TransportName);
            Assert.NotNull(a.SecurityCode);
            Assert.Equal(a.SecurityCode, b.SecurityCode);
            Assert.NotEqual(a.IsInitiator, b.IsInitiator);
        }

        [Theory]
        [InlineData(TransportMode.Udp, true)]
        [InlineData(TransportMode.Tcp, true)]
        [InlineData(TransportMode.Udp, false)]
        public async Task FileTransfer_DeliversIdenticalFile(TransportMode mode, bool encrypt)
        {
            var (a, b) = await ConnectBothAsync(mode, encrypt);
            await using var sessionA = new PeerSession(a, Path.Combine(_dir, "a"));
            await using var sessionB = new PeerSession(b, Path.Combine(_dir, "b"));
            sessionA.Start();
            sessionB.Start();

            var received = new TaskCompletionSource<TransferInfo>();
            sessionB.TransferUpdated += t => { if (t.IsFinished) received.TrySetResult(t); };

            string source = Path.Combine(_dir, "dane.bin");
            byte[] data = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 123); // nie wielokrotność kawałka
            await File.WriteAllBytesAsync(source, data);

            var sent = await sessionA.SendFileAsync(source).WaitAsync(TimeSpan.FromSeconds(60));
            var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TransferState.Completed, sent.State);
            Assert.Equal(TransferState.Completed, got.State);
            Assert.Equal(data, await File.ReadAllBytesAsync(got.FilePath!));
            Assert.False(File.Exists(got.FilePath + ".part"));
        }

        [Fact]
        public async Task RejectedOffer_IsReportedToSender()
        {
            var (a, b) = await ConnectBothAsync(TransportMode.Tcp);
            await using var sessionA = new PeerSession(a, Path.Combine(_dir, "a"));
            await using var sessionB = new PeerSession(b, Path.Combine(_dir, "b")) { OfferHandler = _ => Task.FromResult(false) };
            sessionA.Start();
            sessionB.Start();
            string source = Path.Combine(_dir, "nie.txt");
            await File.WriteAllTextAsync(source, "nie chcę");

            var result = await sessionA.SendFileAsync(source).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TransferState.Rejected, result.State);
        }

        [Fact]
        public async Task ReceiverCancel_StopsSender_AndDeletesPartFile()
        {
            var (a, b) = await ConnectBothAsync(TransportMode.Udp);
            await using var sessionA = new PeerSession(a, Path.Combine(_dir, "a"));
            await using var sessionB = new PeerSession(b, Path.Combine(_dir, "b"));
            sessionA.Start();
            sessionB.Start();
            sessionB.TransferUpdated += t =>
            {
                if (t.State == TransferState.InProgress && t.Transferred > 100_000) sessionB.Cancel(t.Id);
            };
            string source = Path.Combine(_dir, "duzy.bin");
            await File.WriteAllBytesAsync(source, new byte[30 * 1024 * 1024]);

            var result = await sessionA.SendFileAsync(source).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(TransferState.Cancelled, result.State);
            await Task.Delay(300);
            Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "b"), "*.part"));
        }

        [Fact]
        public async Task ServerDown_ConnectFailsQuickly_InsteadOfHanging()
        {
            // Serwer spotkań nie działa: aplikacja ma szybko zgłosić błąd, a nie zawiesić się w teście NAT
            var opts = Options("Ala", TransportMode.Auto);
            opts.ServerUdpPort = 9;  // nikt tu nie słucha
            opts.ServerTcpPort = 9;
            opts.ServerProbePort = 10;
            var ex = await Assert.ThrowsAsync<ConnectException>(() =>
                Connector.ConnectAsync(PairingCode.Generate(), opts).WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Contains("nie odpowiada", ex.Message);
        }

        [Fact]
        public async Task AfterPairing_SameCodeStartsNewRoom()
        {
            string code = PairingCode.Generate();
            var opts1 = Options("1", TransportMode.Udp);
            opts1.PunchTimeout = TimeSpan.FromSeconds(1);
            // dwaj pierwsi łączą się normalnie
            var first = Connector.ConnectAsync(code, opts1);
            var second = Connector.ConnectAsync(code, Options("2", TransportMode.Udp));
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(20));
            await using var c1 = await first;
            await using var c2 = await second;

            // po sparowaniu pokój jest zwalniany – trzeci klient nie dostaje błędu "kod zajęty", tylko czeka na kogoś nowego
            var opts3 = Options("3", TransportMode.Udp);
            opts3.WaitForPeer = TimeSpan.FromSeconds(2);
            var ex = await Assert.ThrowsAsync<ConnectException>(() => Connector.ConnectAsync(code, opts3));
            Assert.Contains("Nikt", ex.Message);
        }
    }
}
