using System.Net;
using System.Net.Sockets;
using ByteSender.Core;

namespace ByteSender.Server;

// Serwer spotkań (rendezvous). Robi tylko trzy rzeczy:
//  1. Odpowiada "widzę cię jako 1.2.3.4:5678" (ProbeReply) – do wykrywania typu NAT.
//  2. Przyjmuje rejestracje z kodem (pokojem) po UDP i TCP i zapamiętuje, z jakiego adresu publicznego przyszły.
//  3. Gdy w pokoju są dwie gotowe osoby – wysyła każdej adresy drugiej (PeerInfo).
// Danych plików serwer NIGDY nie widzi – po wymianie adresów klienci łączą się bezpośrednio.
// Nie zna też samego kodu, tylko jego skrót SHA-256 (pokój).
public sealed class RendezvousServer : IAsyncDisposable
{
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(30); // klient ponawia rejestrację co 1 s
    private static readonly TimeSpan PairedGrace = TimeSpan.FromSeconds(15);   // po sparowaniu – jeszcze chwilę odpowiadamy na powtórki

    private sealed class Client
    {
        public required string Id;
        public required string Room;
        public string Name = "";
        public IPEndPoint? UdpPublic, TcpPublic;
        public string[] LocalUdp = [], LocalTcp = [];
        public string? Stun;
        public bool Ready;
        public DateTime LastSeen = DateTime.UtcNow;
        public DateTime? PairedAt;
        public TcpFrameConnection? Tcp;
    }

    private readonly Dictionary<string, Dictionary<string, Client>> _rooms = [];
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _tasks = [];
    private readonly Socket _udpMain, _udpProbe, _tcpListener;

    public int UdpPort { get; }
    public int TcpPort { get; }
    public int ProbePort { get; }

    public RendezvousServer(int udpPort = Protocol.DefaultUdpPort, int tcpPort = Protocol.DefaultTcpPort, int probePort = Protocol.DefaultProbePort)
    {
        _udpMain = BindUdp(udpPort);
        _udpProbe = BindUdp(probePort);
        _tcpListener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _tcpListener.Bind(new IPEndPoint(IPAddress.Any, tcpPort));
        _tcpListener.Listen(64);

        UdpPort = ((IPEndPoint)_udpMain.LocalEndPoint!).Port;
        ProbePort = ((IPEndPoint)_udpProbe.LocalEndPoint!).Port;
        TcpPort = ((IPEndPoint)_tcpListener.LocalEndPoint!).Port;
    }

    private static Socket BindUdp(int port)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        NetUtil.DisableUdpConnectionReset(s);
        s.Bind(new IPEndPoint(IPAddress.Any, port));
        return s;
    }

    public void Start()
    {
        _tasks.Add(Task.Run(() => UdpLoopAsync(_udpMain, isProbe: false)));
        _tasks.Add(Task.Run(() => UdpLoopAsync(_udpProbe, isProbe: true)));
        _tasks.Add(Task.Run(TcpAcceptLoopAsync));
        _tasks.Add(Task.Run(CleanupLoopAsync));
    }

    // ================= UDP =================

    private async Task UdpLoopAsync(Socket socket, bool isProbe)
    {
        var buffer = new byte[4096];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try { r = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }

            var from = NetUtil.Normalize((IPEndPoint)r.RemoteEndPoint);
            if (!Frame.TryParse(buffer.AsSpan(0, r.ReceivedBytes), out var frame))
                continue;

            try
            {
                switch (frame!.Type)
                {
                    case FrameType.ProbeRequest:
                        var probe = Json.FromBytes<ProbeRequestMessage>(frame.Payload) ?? new ProbeRequestMessage(false);
                        // Odpowiedź z INNEGO portu sprawdza, jak NAT klienta filtruje pakiety (patrz NatDetector)
                        var replySocket = probe.ReplyFromOtherPort ? (isProbe ? _udpMain : _udpProbe) : socket;
                        await SendUdpAsync(replySocket, Json.ToFrame(FrameType.ProbeReply,
                            new ProbeReplyMessage(from.ToString(), probe.ReplyFromOtherPort)), from);
                        break;

                    case FrameType.Register when !isProbe:
                        if (Json.FromBytes<RegisterMessage>(frame.Payload) is { } reg)
                            await HandleRegisterAsync(reg, from, null);
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"Błąd obsługi pakietu od {from}: {ex.Message}");
            }
        }
    }

    // ================= TCP =================

    private async Task TcpAcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            Socket s;
            try { s = await _tcpListener.AcceptAsync(_cts.Token); }
            catch (Exception) { return; }
            _ = Task.Run(() => TcpClientLoopAsync(s));
        }
    }

    private async Task TcpClientLoopAsync(Socket socket)
    {
        var conn = new TcpFrameConnection(socket);
        var from = conn.RemoteEndPoint;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3)); // nikt nie trzyma połączenia w nieskończoność
        try
        {
            while (true)
            {
                var frame = await conn.ReceiveAsync(timeout.Token);
                if (frame == null) break;
                if (frame.Type == FrameType.Register && Json.FromBytes<RegisterMessage>(frame.Payload) is { } reg)
                    await HandleRegisterAsync(reg, from, conn);
            }
        }
        catch (Exception) { }
        finally
        {
            lock (_lock)
                foreach (var room in _rooms.Values)
                    foreach (var c in room.Values.Where(c => c.Tcp == conn))
                        c.Tcp = null;
            await conn.DisposeAsync();
        }
    }

    // ================= parowanie =================

    private async Task HandleRegisterAsync(RegisterMessage reg, IPEndPoint from, TcpFrameConnection? tcp)
    {
        if (reg.Room.Length is < 8 or > 64 || reg.ClientId.Length is < 4 or > 64)
            return;

        var sends = new List<(Client To, Frame Frame)>();
        Frame? reply = null;

        lock (_lock)
        {
            if (!_rooms.TryGetValue(reg.Room, out var room))
                _rooms[reg.Room] = room = [];

            if (!room.TryGetValue(reg.ClientId, out var client))
            {
                if (room.Count >= 2)
                {
                    // Pokój pełny. Jeśli tamci dwaj już się połączyli – to stara sesja, robimy miejsce.
                    if (room.Values.All(c => c.PairedAt != null))
                    {
                        foreach (var old in room.Values) old.Tcp = null;
                        room.Clear();
                    }
                    else
                    {
                        reply = Json.ToFrame(FrameType.Error, new ErrorMessage("Ten kod jest już używany przez dwa inne urządzenia. Wygeneruj nowy kod."));
                    }
                }
                if (reply == null)
                {
                    client = new Client { Id = reg.ClientId, Room = reg.Room };
                    room[reg.ClientId] = client;
                    Log.Info($"Nowy klient „{reg.Name}” w pokoju {reg.Room[..8]}… ({reg.Transport} {from})");
                }
            }

            if (client != null)
            {
                client.Name = reg.Name.Length > 64 ? reg.Name[..64] : reg.Name;
                client.LastSeen = DateTime.UtcNow;
                if (tcp != null)
                {
                    client.TcpPublic = from;
                    client.Tcp = tcp;
                }
                else
                {
                    client.UdpPublic = from;
                }
                if (reg.LocalUdp.Length > 0) client.LocalUdp = reg.LocalUdp.Take(8).ToArray();
                if (reg.LocalTcp.Length > 0) client.LocalTcp = reg.LocalTcp.Take(8).ToArray();
                client.Stun = reg.StunUdp ?? client.Stun;
                client.Ready |= reg.Ready;

                var others = room!.Values.Where(c => c != client).ToList();
                if (client.Ready && others.Count == 1 && others[0].Ready)
                {
                    var other = others[0];
                    if (client.PairedAt == null)
                        Log.Ok($"Para w pokoju {reg.Room[..8]}…: „{client.Name}” ↔ „{other.Name}”");
                    client.PairedAt ??= DateTime.UtcNow;
                    other.PairedAt ??= DateTime.UtcNow;
                    sends.Add((client, Json.ToFrame(FrameType.PeerInfo, BuildPeerInfo(client, other))));
                    sends.Add((other, Json.ToFrame(FrameType.PeerInfo, BuildPeerInfo(other, client))));
                }
                else if (tcp == null)
                {
                    // "Jesteś zarejestrowany, czekaj" + adres, pod jakim cię widzimy
                    reply = Json.ToFrame(FrameType.Ack, new ProbeReplyMessage(from.ToString(), false));
                }
            }
        }

        if (reply != null)
        {
            if (tcp != null) await TrySendTcpAsync(tcp, reply);
            else await SendUdpAsync(_udpMain, reply, from);
        }

        // PeerInfo wysyłamy obiema drogami – która dojdzie pierwsza, ta wygrywa
        foreach (var (to, frame) in sends)
        {
            if (to.UdpPublic != null) await SendUdpAsync(_udpMain, frame, to.UdpPublic);
            if (to.Tcp != null) await TrySendTcpAsync(to.Tcp, Json.ToFrame(FrameType.PeerInfo, Json.FromBytes<PeerInfoMessage>(frame.Payload)!));
        }
    }

    private static PeerInfoMessage BuildPeerInfo(Client me, Client peer)
    {
        // Kandydaci UDP: adres widziany przez serwer, adres ze STUN, adresy lokalne
        var udp = new List<string>();
        if (peer.UdpPublic != null) udp.Add(peer.UdpPublic.ToString());
        if (peer.Stun != null) udp.Add(peer.Stun);
        udp.AddRange(peer.LocalUdp);

        // Kandydaci TCP: adres widziany przez serwer, "zgadnięty" (IP ze STUN + port lokalny – wiele NAT-ów zachowuje port), lokalne
        var tcp = new List<string>();
        if (peer.TcpPublic != null) tcp.Add(peer.TcpPublic.ToString());
        if (NetUtil.ParseOrNull(peer.Stun) is { } stun && peer.LocalTcp.Select(NetUtil.ParseOrNull).FirstOrDefault() is { } local)
            tcp.Add(new IPEndPoint(stun.Address, local.Port).ToString());
        tcp.AddRange(peer.LocalTcp);

        return new PeerInfoMessage(
            PeerClientId: peer.Id,
            PeerName: peer.Name,
            PeerUdpEndpoints: udp.Distinct().ToArray(),
            PeerTcpEndpoints: tcp.Distinct().ToArray(),
            IsInitiator: string.CompareOrdinal(me.Id, peer.Id) < 0, // stała, ale arbitralna reguła – obie strony wiedzą, kto wybiera
            YourUdpEndpoint: me.UdpPublic?.ToString(),
            YourTcpEndpoint: me.TcpPublic?.ToString());
    }

    // Co 5 s usuwamy klientów, którzy przestali się odzywać, i pary po czasie karencji
    private async Task CleanupLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token);
                var toClose = new List<TcpFrameConnection>();
                lock (_lock)
                {
                    var now = DateTime.UtcNow;
                    foreach (var (roomId, room) in _rooms.ToList())
                    {
                        foreach (var c in room.Values.ToList())
                        {
                            bool expired = now - c.LastSeen > ClientTimeout || (c.PairedAt != null && now - c.PairedAt > PairedGrace);
                            if (!expired) continue;
                            room.Remove(c.Id);
                            if (c.Tcp != null) toClose.Add(c.Tcp);
                        }
                        if (room.Count == 0) _rooms.Remove(roomId);
                    }
                }
                foreach (var c in toClose) await c.DisposeAsync();
            }
        }
        catch (OperationCanceledException) { }
    }

    public int RoomCount { get { lock (_lock) return _rooms.Count; } }

    private async Task SendUdpAsync(Socket socket, Frame frame, IPEndPoint to)
    {
        try { await socket.SendToAsync(frame.ToBytes(), SocketFlags.None, to, _cts.Token); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    private static async Task TrySendTcpAsync(TcpFrameConnection conn, Frame frame)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await conn.SendAsync(frame, timeout.Token);
        }
        catch (Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _udpMain.Dispose();
        _udpProbe.Dispose();
        _tcpListener.Dispose();
        try { await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }
}
