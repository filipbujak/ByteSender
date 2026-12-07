using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ByteSender.Core;

public sealed record LanDevice(string ClientId, string Name, IPAddress Address, int TcpPort)
{
    public DateTime LastSeen { get; set; } = DateTime.UtcNow;
}

// Tryb "W pobliżu" (rozdział 2.9 pracy): urządzenia w tej samej sieci lokalnej znajdują się same,
// bez serwera spotkań i bez kodu.
//  - co 2 s rozgłaszamy (UDP broadcast, port 47004) ramkę LanAnnounce: id, nazwa, port TCP,
//  - słuchamy rozgłoszeń innych i trzymamy listę urządzeń (znikają po 7 s ciszy),
//  - nasłuchujemy na TCP (port 47005); kliknięcie urządzenia = zwykłe połączenie TCP + Hello + Select + ECDH.
// W sieci lokalnej nie ma NAT-u, więc wystarcza TCP. Bez kodu nic nie wiąże kluczy z parowaniem,
// dlatego kod bezpieczeństwa na obu ekranach jest tu szczególnie ważny.
public sealed class LanService : IAsyncDisposable
{
    private static readonly TimeSpan AnnounceInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DeviceTimeout = TimeSpan.FromSeconds(7);
    // Tyle czasu druga osoba ma na kliknięcie "Przyjmij"
    public static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(60);

    private readonly string _clientId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    private readonly Dictionary<string, LanDevice> _devices = [];
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private Socket? _udp;
    private Socket? _listener;
    private readonly List<Task> _tasks = [];

    public string DeviceName { get; set; }
    public bool Encrypt { get; set; }
    public int TcpPort { get; private set; }
    public bool AcceptIncoming { get; set; } = true;

    public event Action? DevicesChanged;
    public event Action<PeerConnection>? IncomingConnection;

    // Pytanie do użytkownika: "„nazwa” (adres) chce się połączyć – przyjąć?".
    // Brak obsługi = przyjmujemy automatycznie. Token kończy się po ConfirmTimeout.
    public Func<string, IPAddress, CancellationToken, Task<bool>>? ConfirmIncoming { get; set; }

    public LanService(string deviceName, bool encrypt)
    {
        DeviceName = deviceName;
        Encrypt = encrypt;
    }

    public IReadOnlyList<LanDevice> Devices
    {
        get { lock (_lock) return _devices.Values.OrderBy(d => d.Name).ToList(); }
    }

    public void Start()
    {
        // TCP: najpierw próbujemy stały port, a gdy zajęty (np. drugi program na tym samym komputerze) – dowolny
        _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { _listener.Bind(new IPEndPoint(IPAddress.Any, Protocol.LanTcpPort)); }
        catch (SocketException) { _listener.Bind(new IPEndPoint(IPAddress.Any, 0)); }
        _listener.Listen(8);
        TcpPort = ((IPEndPoint)_listener.LocalEndPoint!).Port;

        // UDP broadcast: kilka programów może słuchać na tym samym porcie (ReuseAddress)
        _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _udp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.EnableBroadcast = true;
        NetUtil.DisableUdpConnectionReset(_udp);
        _udp.Bind(new IPEndPoint(IPAddress.Any, Protocol.LanDiscoveryPort));

        _tasks.Add(Task.Run(AnnounceLoopAsync));
        _tasks.Add(Task.Run(ListenLoopAsync));
        _tasks.Add(Task.Run(AcceptLoopAsync));
        Log.Info($"„W pobliżu”: rozgłaszam się w sieci lokalnej (UDP {Protocol.LanDiscoveryPort}, TCP {TcpPort})");
    }

    private async Task AnnounceLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var frame = Json.ToFrame(FrameType.LanAnnounce, new LanAnnounceMessage(_clientId, DeviceName, TcpPort)).ToBytes();
                foreach (var bc in NetUtil.BroadcastAddresses())
                {
                    try { await _udp!.SendToAsync(frame, SocketFlags.None, new IPEndPoint(bc, Protocol.LanDiscoveryPort), _cts.Token); }
                    catch (SocketException) { }
                }

                // Przy okazji usuwamy urządzenia, które dawno się nie odzywały
                bool changed;
                lock (_lock)
                {
                    var stale = _devices.Values.Where(d => DateTime.UtcNow - d.LastSeen > DeviceTimeout).ToList();
                    foreach (var d in stale) _devices.Remove(d.ClientId);
                    changed = stale.Count > 0;
                }
                if (changed) DevicesChanged?.Invoke();

                await Task.Delay(AnnounceInterval, _cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task ListenLoopAsync()
    {
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try { r = await _udp!.ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }

            if (!Frame.TryParse(buffer.AsSpan(0, r.ReceivedBytes), out var frame) || frame!.Type != FrameType.LanAnnounce)
                continue;
            var msg = Json.FromBytes<LanAnnounceMessage>(frame.Payload);
            if (msg == null || msg.ClientId == _clientId || msg.TcpPort is <= 0 or > 65535)
                continue; // to my sami

            var from = NetUtil.Normalize((IPEndPoint)r.RemoteEndPoint);
            bool changed;
            lock (_lock)
            {
                changed = !_devices.TryGetValue(msg.ClientId, out var existing)
                          || existing.Name != msg.Name || !existing.Address.Equals(from.Address) || existing.TcpPort != msg.TcpPort;
                if (changed)
                    _devices[msg.ClientId] = new LanDevice(msg.ClientId, msg.Name, from.Address, msg.TcpPort);
                else
                    existing!.LastSeen = DateTime.UtcNow;
            }
            if (changed) DevicesChanged?.Invoke();
        }
    }

    // Ktoś z sieci lokalnej łączy się z nami
    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            Socket s;
            try { s = await _listener!.AcceptAsync(_cts.Token); }
            catch (Exception) { return; }

            _ = Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                var conn = new TcpFrameConnection(s);
                try
                {
                    if (!AcceptIncoming) throw new InvalidOperationException("już połączony");
                    var hello = await SessionSetup.ExchangeHelloAsync(conn, new HelloMessage(_clientId, DeviceName, Encrypt), _cts.Token);

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    var select = await conn.ReceiveAsync(timeout.Token);
                    if (select?.Type != FrameType.Select) throw new InvalidDataException("brak Select");

                    // Użytkownik musi potwierdzić połączenie
                    bool accepted = true;
                    if (ConfirmIncoming is { } confirm)
                    {
                        using var ask = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                        ask.CancelAfter(ConfirmTimeout);
                        try { accepted = await confirm(hello.Name, conn.RemoteEndPoint.Address, ask.Token); }
                        catch (OperationCanceledException) when (!_cts.IsCancellationRequested) { accepted = false; }
                    }
                    if (!accepted)
                    {
                        Log.Info($"„W pobliżu”: odrzucono połączenie od {hello.Name} ({conn.RemoteEndPoint})");
                        try { await conn.SendAsync(Json.ToFrame(FrameType.Error, new ErrorMessage($"„{DeviceName}” nie przyjął połączenia.")), _cts.Token); }
                        catch (Exception) { }
                        throw new OperationCanceledException("odrzucono");
                    }
                    await conn.SendAsync(new Frame { Type = FrameType.LanAccept }, _cts.Token);

                    string? code = await SessionSetup.SecureAsync(conn, Encrypt || hello.WantsEncryption, "lan", _cts.Token);
                    Log.Ok($"„W pobliżu”: {hello.Name} połączył się z nami ({conn.RemoteEndPoint})");
                    IncomingConnection?.Invoke(new PeerConnection
                    {
                        Channel = conn,
                        PeerName = hello.Name,
                        IsInitiator = false,
                        SecurityCode = code,
                        Route = "sieć lokalna (W pobliżu)",
                        ConnectTime = sw.Elapsed,
                        PairingSecret = "lan",
                    });
                }
                catch (Exception)
                {
                    await conn.DisposeAsync();
                }
            });
        }
    }

    // My łączymy się z urządzeniem z listy
    public async Task<PeerConnection> ConnectAsync(LanDevice device, IProgress<string>? status = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        TcpFrameConnection? conn = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            conn = await TcpFrameConnection.ConnectAsync(device.Address.ToString(), device.TcpPort, timeout.Token);
            var hello = await SessionSetup.ExchangeHelloAsync(conn, new HelloMessage(_clientId, DeviceName, Encrypt), timeout.Token);
            await conn.SendAsync(new Frame { Type = FrameType.Select }, timeout.Token);

            // Czekamy, aż druga osoba kliknie "Przyjmij"
            status?.Report($"Czekam, aż „{hello.Name}” przyjmie połączenie…");
            using (var answerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                answerTimeout.CancelAfter(ConfirmTimeout + TimeSpan.FromSeconds(5));
                Frame? answer;
                try { answer = await conn.ReceiveAsync(answerTimeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new ConnectException($"„{hello.Name}” nie odpowiedział na prośbę o połączenie.");
                }
                if (answer?.Type == FrameType.Error)
                    throw new ConnectException(Json.FromBytes<ErrorMessage>(answer.Payload)?.Message ?? $"„{hello.Name}” nie przyjął połączenia.");
                if (answer?.Type != FrameType.LanAccept)
                    throw new ConnectException($"„{hello.Name}” nie przyjął połączenia.");
            }

            using var secureTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            secureTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            string? code = await SessionSetup.SecureAsync(conn, Encrypt || hello.WantsEncryption, "lan", secureTimeout.Token);
            return new PeerConnection
            {
                Channel = conn,
                PeerName = hello.Name,
                IsInitiator = true,
                SecurityCode = code,
                Route = "sieć lokalna (W pobliżu)",
                ConnectTime = sw.Elapsed,
                PairingSecret = "lan",
            };
        }
        catch (Exception ex)
        {
            if (conn != null) await conn.DisposeAsync();
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (ex is ConnectException) throw;
            throw new ConnectException($"Nie mogę połączyć się z „{device.Name}” ({device.Address}): {ex.Message}", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _udp?.Dispose();
        _listener?.Dispose();
        try { await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }
}
