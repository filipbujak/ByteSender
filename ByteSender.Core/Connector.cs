using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace ByteSender.Core;

public enum TransportMode { Auto, Tcp, Udp }

public sealed class ConnectOptions
{
    public string ServerHost { get; set; } = Protocol.DefaultServer;
    public int ServerUdpPort { get; set; } = Protocol.DefaultUdpPort;
    public int ServerTcpPort { get; set; } = Protocol.DefaultTcpPort;
    public int ServerProbePort { get; set; } = Protocol.DefaultProbePort;
    public string DeviceName { get; set; } = Environment.MachineName;
    public TransportMode Mode { get; set; } = TransportMode.Auto;
    public bool Encrypt { get; set; } = true;
    public string? StunServer { get; set; } = "stun.l.google.com:19302";
    public TimeSpan WaitForPeer { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan PunchTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public double SimulatedLoss { get; set; }   // tylko UDP, do badań odporności
}

public sealed class ConnectException(string message, Exception? inner = null) : Exception(message, inner);

// Nawiązywanie połączenia przez serwer spotkań (rozdział 2.7 pracy):
//
//  1. Równolegle: test NAT + STUN (UDP), rejestracja TCP (serwer poznaje nasz publiczny port TCP).
//  2. Rejestracja UDP co 1 s z kodem (pokojem), aż serwer odeśle PeerInfo – adresy drugiej osoby.
//  3. Równolegle: hole punching UDP i hole punching TCP do wszystkich adresów kandydatów.
//  4. Inicjator (wskazany przez serwer) bierze PIERWSZE działające połączenie i wysyła na nim Select.
//     Druga strona używa tego połączenia, na którym dostała Select. Pozostałe są zamykane.
//  5. Wymiana kluczy ECDH na wybranym połączeniu -> szyfrowanie AES-GCM.
// Serwer pośredniczy tylko w wymianie adresów – dane plików idą bezpośrednio między komputerami.
public static class Connector
{
    public static async Task<PeerConnection> ConnectAsync(string code, ConnectOptions options,
        IProgress<string>? status = null, CancellationToken ct = default)
    {
        if (!PairingCode.IsValid(code))
            throw new ConnectException("Kod połączenia jest za krótki");

        var sw = Stopwatch.StartNew();
        string normalized = PairingCode.Normalize(code);
        string room = PairingCode.RoomId(normalized);
        string clientId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var hello = new HelloMessage(clientId, options.DeviceName, options.Encrypt);

        status?.Report("Łączenie z serwerem spotkań...");
        IPAddress serverIp;
        try
        {
            serverIp = await NetUtil.ResolveIPv4Async(options.ServerHost, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ConnectException($"Nie znam adresu serwera „{options.ServerHost}”. Sprawdź ustawienia.", ex);
        }
        var serverMain = new IPEndPoint(serverIp, options.ServerUdpPort);
        var serverProbe = new IPEndPoint(serverIp, options.ServerProbePort);

        var udp = new UdpPeerChannel { SimulatedLoss = options.SimulatedLoss };
        udp.AddServerEndpoint(serverMain);
        udp.AddServerEndpoint(serverProbe);
        var tcp = options.Mode != TransportMode.Udp ? new TcpPuncher() : null;

        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = attemptCts.Token;
        IFrameChannel? chosen = null;

        // Jeden "listonosz" czyta wszystko, co przychodzi od serwera po UDP, i rozdziela dalej
        var probeReplies = Channel.CreateUnbounded<(Frame, IPEndPoint)>();
        var udpPeerInfo = new TaskCompletionSource<PeerInfoMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = Task.Run(async () =>
        {
            try
            {
                await foreach (var (frame, from) in udp.ServerInbox.Reader.ReadAllAsync(token))
                {
                    switch (frame.Type)
                    {
                        case FrameType.ProbeReply: probeReplies.Writer.TryWrite((frame, from)); break;
                        case FrameType.Ack: serverSeen.TrySetResult(); break;
                        case FrameType.PeerInfo when Json.FromBytes<PeerInfoMessage>(frame.Payload) is { } info:
                            udpPeerInfo.TrySetResult(info); break;
                        case FrameType.Error:
                            udpPeerInfo.TrySetException(new ConnectException(Json.FromBytes<ErrorMessage>(frame.Payload)?.Message ?? "Błąd serwera"));
                            break;
                    }
                }
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            string[] localUdp = NetUtil.LocalIPv4Addresses().Select(ip => new IPEndPoint(ip, udp.LocalEndPoint.Port).ToString()).ToArray();
            var register = new RegisterMessage(room, clientId, options.DeviceName, "udp", localUdp, [], null, false);

            // ---- 1. test NAT/STUN i rejestracja TCP równolegle ----
            var stunServer = options.StunServer is { Length: > 0 } s ? await Stun.ResolveAsync(s, token) : null;
            var natTask = NatDetector.DetectAsync(udp, probeReplies.Reader, serverMain, serverProbe, stunServer,
                TimeSpan.FromSeconds(1.5), token);
            var tcpRegisterTask = tcp?.RegisterAsync(new IPEndPoint(serverIp, options.ServerTcpPort), register, token)
                                  ?? Task.FromResult(false);

            // Dopóki zbieramy adresy, rejestrujemy się z Ready=false (serwer wie, że żyjemy, ale jeszcze nie paruje)
            await udp.SendUnreliableAsync(Json.ToFrame(FrameType.Register, register), serverMain, token);
            var nat = await natTask;
            bool tcpRegistered = await tcpRegisterTask;
            Log.Info($"NAT: {nat.Type}. Serwer widzi mnie jako {nat.MappedMain?.ToString() ?? "-"}, STUN: {nat.StunEndpoint?.ToString() ?? "-"}");
            if (nat.MappedMain == null && !tcpRegistered)
                throw new ConnectException($"Serwer spotkań {options.ServerHost} nie odpowiada ani po UDP, ani po TCP. Sprawdź adres i porty w ustawieniach.");

            register = register with
            {
                StunUdp = nat.StunEndpoint?.ToString(),
                LocalTcp = tcp?.LocalEndpoints() ?? [],
                Ready = true,
            };
            if (tcp != null) await tcp.SendRegisterAsync(register, token);

            // ---- 2. czekamy na drugą osobę ----
            status?.Report("Czekam na drugą osobę z tym samym kodem...");
            Log.Info($"Rejestracja z kodem {code} (pokój {room[..8]}…). Czekam na drugą osobę...");
            // Jeśli jedna droga (np. UDP) zawiedzie błędem, czekamy dalej na drugą
            PeerInfoMessage peerInfo = await WaitForPeerInfoAsync(udp, serverMain, register, udpPeerInfo.Task, tcp?.PeerInfo.Task,
                options.WaitForPeer, token);

            status?.Report($"Łączenie z „{peerInfo.PeerName}”...");
            Log.Info($"Druga strona: {peerInfo.PeerName}. UDP: [{string.Join(", ", peerInfo.PeerUdpEndpoints)}], TCP: [{string.Join(", ", peerInfo.PeerTcpEndpoints)}]. Jestem {(peerInfo.IsInitiator ? "inicjatorem" : "stroną odpowiadającą")}.");

            // ---- 3. hole punching UDP i TCP równolegle ----
            var udpCandidates = Parse(peerInfo.PeerUdpEndpoints);
            var tcpCandidates = Parse(peerInfo.PeerTcpEndpoints);
            var punchStart = Stopwatch.StartNew();

            Task<IPEndPoint>? udpPunch = options.Mode != TransportMode.Tcp && udpCandidates.Count > 0
                ? udp.PunchAsync(hello, peerInfo.PeerClientId, udpCandidates, options.PunchTimeout, token)
                : null;
            if (tcp != null && tcpCandidates.Count > 0)
                tcp.StartPunching(hello, peerInfo.PeerClientId, tcpCandidates, options.PunchTimeout);

            // ---- 4. wybór połączenia ----
            HelloMessage peerHello;
            (chosen, peerHello) = peerInfo.IsInitiator
                ? await ChooseAsInitiatorAsync(udp, udpPunch, tcp, options.PunchTimeout, token)
                : await ChooseAsResponderAsync(udp, udpPunch, tcp, options.PunchTimeout, token);
            Log.Ok($"Połączono przez {chosen.TransportName} z {chosen.RemoteEndPoint} po {punchStart.ElapsedMilliseconds} ms dziurkowania");

            // Sprzątamy przegranego
            if (tcp != null) await tcp.StopAsync(chosen as TcpFrameConnection);
            if (chosen != udp) await udp.DisposeAsync();

            // ---- 5. szyfrowanie ----
            status?.Report("Wymiana kluczy...");
            bool encrypt = options.Encrypt || peerHello.WantsEncryption;
            string? securityCode = await SessionSetup.SecureAsync(chosen, encrypt, normalized, token);

            var route = NetUtil.IsPrivate(chosen.RemoteEndPoint.Address)
                ? "bezpośrednio (sieć lokalna)"
                : "bezpośrednio przez internet (hole punching)";
            return new PeerConnection
            {
                Channel = chosen,
                PeerName = peerHello.Name,
                IsInitiator = peerInfo.IsInitiator,
                SecurityCode = securityCode,
                Route = route,
                Nat = nat,
                ConnectTime = sw.Elapsed,
                PairingSecret = normalized,
            };
        }
        catch (Exception ex)
        {
            attemptCts.Cancel();
            if (tcp != null) await tcp.DisposeAsync();
            await udp.DisposeAsync();
            if (chosen != null && chosen != udp) await chosen.DisposeAsync();
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (ex is ConnectException) throw;
            if (ex is TimeoutException or OperationCanceledException)
                throw new ConnectException("Nie udało się nawiązać bezpośredniego połączenia (UDP i TCP). Możliwe przyczyny: NAT symetryczny po obu stronach albo zapora.", ex);
            throw new ConnectException($"Błąd połączenia: {ex.Message}", ex);
        }
        finally
        {
            attemptCts.Cancel();
            try { await dispatcher; } catch { }
        }
    }

    // Ponawiamy rejestrację UDP co 1 s: pakiet mógł zginąć, a przy okazji podtrzymujemy mapowanie w NAT
    private static async Task<PeerInfoMessage> WaitForPeerInfoAsync(UdpPeerChannel udp, IPEndPoint server, RegisterMessage register,
        Task<PeerInfoMessage> viaUdp, Task<PeerInfoMessage>? viaTcp, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        var frame = Json.ToFrame(FrameType.Register, register);
        Exception? lastError = null;

        while (deadline.Elapsed < timeout)
        {
            if (viaUdp.IsCompletedSuccessfully) return viaUdp.Result;
            if (viaTcp is { IsCompletedSuccessfully: true }) return viaTcp.Result;
            if (viaUdp.IsFaulted) lastError = viaUdp.Exception!.InnerException;
            if (viaTcp is { IsFaulted: true }) lastError = viaTcp.Exception!.InnerException;
            if (lastError is ConnectException) throw lastError; // np. "kod zajęty"

            await udp.SendUnreliableAsync(frame, server, ct);
            var tasks = new List<Task> { viaUdp, Task.Delay(1000, ct) };
            if (viaTcp != null) tasks.Add(viaTcp);
            await Task.WhenAny(tasks);
            ct.ThrowIfCancellationRequested();
        }
        throw new ConnectException($"Nikt nie połączył się z tym kodem w ciągu {timeout.TotalMinutes:0} min.");
    }

    // Inicjator: pierwsze działające połączenie wygrywa (UDP albo TCP)
    private static async Task<(IFrameChannel, HelloMessage)> ChooseAsInitiatorAsync(
        UdpPeerChannel udp, Task<IPEndPoint>? udpPunch, TcpPuncher? tcp, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout + TimeSpan.FromSeconds(2));

        Task<(TcpFrameConnection Conn, HelloMessage Hello)>? tcpNext = tcp != null
            ? tcp.Ready.ReadAsync(linked.Token).AsTask() : null;
        var pending = new List<Task>();
        if (udpPunch != null) pending.Add(udpPunch);
        if (tcpNext != null) pending.Add(tcpNext);

        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending);
            pending.Remove(done);
            if (done == udpPunch && udpPunch.IsCompletedSuccessfully)
            {
                await udp.SendAsync(new Frame { Type = FrameType.Select }, ct);
                return (udp, udp.PeerHello!);
            }
            if (done == tcpNext && tcpNext.IsCompletedSuccessfully)
            {
                var (conn, hello) = tcpNext.Result;
                try
                {
                    await conn.SendAsync(new Frame { Type = FrameType.Select }, ct);
                    return (conn, hello);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // to połączenie padło – czekamy na następne
                    tcpNext = tcp!.Ready.ReadAsync(linked.Token).AsTask();
                    pending.Add(tcpNext);
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        throw new TimeoutException();
    }

    // Strona odpowiadająca: czekamy na Select na którymkolwiek działającym połączeniu
    private static async Task<(IFrameChannel, HelloMessage)> ChooseAsResponderAsync(
        UdpPeerChannel udp, Task<IPEndPoint>? udpPunch, TcpPuncher? tcp, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout + TimeSpan.FromSeconds(5));
        if (udpPunch == null && tcp == null) throw new TimeoutException();
        var token = linked.Token;
        var selected = new TaskCompletionSource<(IFrameChannel, HelloMessage)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchers = new List<Task>();

        async Task WatchAsync(IFrameChannel channel, Func<HelloMessage?> hello)
        {
            try
            {
                var frame = await channel.ReceiveAsync(token);
                if (frame?.Type == FrameType.Select && hello() is { } h)
                    selected.TrySetResult((channel, h));
            }
            catch (Exception) { }
        }

        if (udpPunch != null)
        {
            // Inicjator może wysłać Select po UDP zanim nasze dziurkowanie "oficjalnie" się zakończy –
            // dlatego czytamy kanał od razu (UdpPeerChannel przyjmuje dane od zablokowanego adresu)
            watchers.Add(Task.Run(async () =>
            {
                try { await udpPunch; } catch { }
                await WatchAsync(udp, () => udp.PeerHello);
            }, token));
        }
        if (tcp != null)
        {
            watchers.Add(Task.Run(async () =>
            {
                try
                {
                    await foreach (var (conn, hello) in tcp.Ready.ReadAllAsync(token))
                        _ = WatchAsync(conn, () => hello);
                }
                catch (OperationCanceledException) { }
            }, token));
        }

        try
        {
            return await selected.Task.WaitAsync(token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    private static List<IPEndPoint> Parse(IEnumerable<string> endpoints) =>
        endpoints.Select(NetUtil.ParseOrNull).OfType<IPEndPoint>().Distinct().ToList();
}
