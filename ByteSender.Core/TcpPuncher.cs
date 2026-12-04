using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace ByteSender.Core;

// TCP hole punching (tzw. "simultaneous open").
//
// Sztuczka: WSZYSTKIE gniazda używają tego samego portu lokalnego (opcja ReuseAddress):
//   - połączenie z serwerem spotkań (NAT tworzy mapowanie, serwer poznaje nasz publiczny port TCP),
//   - nasłuch (gdyby SYN drugiej strony przeszedł przez nasz NAT),
//   - próby łączenia do drugiej strony (nasz SYN otwiera "dziurę" w naszym NAT).
// Obie strony łączą się do siebie jednocześnie. Gdy pakiety SYN miną się w NAT-ach, powstaje zwykłe połączenie TCP.
// Wiele domowych routerów odrzuca obce SYN-y (wysyłają RST), dlatego TCP przez NAT udaje się rzadziej niż UDP –
// to jedna z rzeczy, które mierzymy w rozdziale 4.
internal sealed class TcpPuncher : IAsyncDisposable
{
    private static readonly TimeSpan ConnectAttemptTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);

    private Socket? _serverSocket;
    private TcpFrameConnection? _serverConn;
    private Socket? _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<(TcpFrameConnection Conn, HelloMessage Hello)> _ready = Channel.CreateUnbounded<(TcpFrameConnection, HelloMessage)>();
    private readonly List<TcpFrameConnection> _all = [];
    private readonly object _lock = new();
    private readonly List<Task> _tasks = [];

    public int LocalPort { get; private set; }
    public bool Registered => _serverConn != null;
    public TaskCompletionSource<PeerInfoMessage> PeerInfo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ChannelReader<(TcpFrameConnection Conn, HelloMessage Hello)> Ready => _ready.Reader;

    // Rejestracja na serwerze po TCP. Zwraca false, gdy serwer nie odpowiada (wtedy zostaje UDP).
    public async Task<bool> RegisterAsync(IPEndPoint server, RegisterMessage message, CancellationToken ct)
    {
        var socket = NetUtil.NewReusableTcpSocket();
        try
        {
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            LocalPort = ((IPEndPoint)socket.LocalEndPoint!).Port;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await socket.ConnectAsync(server, timeout.Token);

            _serverSocket = socket;
            _serverConn = new TcpFrameConnection(socket);
            await _serverConn.SendAsync(Json.ToFrame(FrameType.Register, message with { Transport = "tcp", LocalTcp = LocalEndpoints() }), ct);
            _tasks.Add(Task.Run(ServerReadLoopAsync));
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            socket.Dispose();
            Log.Warn($"[TCP] Serwer spotkań nie odpowiada na porcie TCP {server.Port} – TCP tylko w sieci lokalnej");
            if (LocalPort == 0) LocalPort = ReservePort();
            return false;
        }
    }

    public string[] LocalEndpoints() =>
        NetUtil.LocalIPv4Addresses().Select(ip => new IPEndPoint(ip, LocalPort).ToString()).ToArray();

    // Drugie zgłoszenie z Ready=true (gdy zebraliśmy już wyniki STUN i testu NAT)
    public async Task SendRegisterAsync(RegisterMessage message, CancellationToken ct)
    {
        if (_serverConn == null) return;
        try { await _serverConn.SendAsync(Json.ToFrame(FrameType.Register, message with { Transport = "tcp", LocalTcp = LocalEndpoints() }), ct); }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServerReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var frame = await _serverConn!.ReceiveAsync(_cts.Token);
                if (frame == null) return;
                if (frame.Type == FrameType.PeerInfo && Json.FromBytes<PeerInfoMessage>(frame.Payload) is { } info)
                    PeerInfo.TrySetResult(info);
                else if (frame.Type == FrameType.Error)
                    PeerInfo.TrySetException(new ConnectException(Json.FromBytes<ErrorMessage>(frame.Payload)?.Message ?? "Błąd serwera"));
            }
        }
        catch (Exception) { /* serwer zamknął połączenie – to nic, PeerInfo może przyjść po UDP */ }
    }

    // Start dziurkowania: nasłuch + łączenie do wszystkich kandydatów z tego samego portu lokalnego.
    // Każde udane połączenie przechodzi wymianę Hello; jeśli to właściwa osoba, trafia do Ready.
    public void StartPunching(HelloMessage mine, string peerClientId, IReadOnlyCollection<IPEndPoint> candidates, TimeSpan timeout)
    {
        var token = _cts.Token;
        try
        {
            _listener = NetUtil.NewReusableTcpSocket();
            _listener.Bind(new IPEndPoint(IPAddress.Any, LocalPort));
            _listener.Listen(8);
            _tasks.Add(Task.Run(() => AcceptLoopAsync(mine, peerClientId, token)));
        }
        catch (SocketException ex)
        {
            _listener?.Dispose();
            _listener = null;
            Log.Warn($"[TCP] Nie mogę nasłuchiwać na porcie {LocalPort} ({ex.SocketErrorCode}) – tylko połączenia wychodzące");
        }

        foreach (var ep in candidates)
            _tasks.Add(Task.Run(() => ConnectLoopAsync(ep, mine, peerClientId, timeout, token)));
    }

    private async Task AcceptLoopAsync(HelloMessage mine, string peerId, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Socket s;
            try { s = await _listener!.AcceptAsync(token); }
            catch (Exception) { return; }
            _ = HandshakeAsync(s, mine, peerId, "przychodzące", token);
        }
    }

    private async Task ConnectLoopAsync(IPEndPoint target, HelloMessage mine, string peerId, TimeSpan timeout, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + timeout;
        string? lastError = null;
        while (!token.IsCancellationRequested && DateTime.UtcNow < deadline)
        {
            var s = NetUtil.NewReusableTcpSocket();
            try
            {
                s.Bind(new IPEndPoint(IPAddress.Any, LocalPort));
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                attempt.CancelAfter(ConnectAttemptTimeout);
                await s.ConnectAsync(target, attempt.Token);
                await HandshakeAsync(s, mine, peerId, $"wychodzące do {target}", token);
                return;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                s.Dispose();
                string error = ex is SocketException se ? se.SocketErrorCode.ToString() : "timeout";
                if (error != lastError && !token.IsCancellationRequested)
                {
                    Log.Info($"[TCP] {target}: {error} (próbuję dalej)");
                    lastError = error;
                }
            }
            try { await Task.Delay(RetryDelay, token); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task HandshakeAsync(Socket socket, HelloMessage mine, string peerId, string how, CancellationToken token)
    {
        var conn = new TcpFrameConnection(socket);
        try
        {
            var hello = await SessionSetup.ExchangeHelloAsync(conn, mine, token);
            if (hello.ClientId != peerId)
                throw new InvalidDataException("obca osoba");

            lock (_lock) _all.Add(conn);
            Log.Ok($"[TCP] Połączenie {how} {conn.RemoteEndPoint} działa");
            _ready.Writer.TryWrite((conn, hello));
        }
        catch (Exception)
        {
            await conn.DisposeAsync();
        }
    }

    // Wybrane połączenie zostawiamy, resztę zamykamy
    public async Task StopAsync(TcpFrameConnection? keep)
    {
        _cts.Cancel();
        _listener?.Dispose();
        if (_serverConn != null) await _serverConn.DisposeAsync();
        List<TcpFrameConnection> toClose;
        lock (_lock) toClose = _all.Where(c => c != keep).ToList();
        foreach (var c in toClose) await c.DisposeAsync();
        try { await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        // połączenia, które dokończyły Hello już po wyborze
        while (_ready.Reader.TryRead(out var late))
            if (late.Conn != keep) await late.Conn.DisposeAsync();
    }

    public ValueTask DisposeAsync() => new(StopAsync(null));

    private static int ReservePort()
    {
        using var s = NetUtil.NewReusableTcpSocket();
        s.Bind(new IPEndPoint(IPAddress.Any, 0));
        return ((IPEndPoint)s.LocalEndPoint!).Port;
    }
}
