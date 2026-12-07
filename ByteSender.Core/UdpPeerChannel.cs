using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace ByteSender.Core;

// Jedno gniazdo UDP, przez które idzie WSZYSTKO po stronie UDP:
//   1. rejestracja na serwerze spotkań i test NAT (ramki Register / ProbeRequest),
//   2. zapytania STUN,
//   3. dziurkowanie NAT (hole punching) – wymiana ramek Hello z drugą osobą,
//   4. potem niezawodny transfer ramek (numery sekwencji, ACK, okno, retransmisje).
// Musi to być to samo gniazdo, bo NAT tworzy mapowanie (publiczny port) dla konkretnego gniazda –
// adres, który poznał serwer, jest ważny tylko dla tego gniazda.
//
// Niezawodność (UDP gubi, dubluje i przestawia pakiety):
//  - każda ramka danych dostaje numer sekwencji (1, 2, 3, ...),
//  - odbiorca na każdą ramkę odsyła Ack z jej numerem + "wszystko poniżej N już mam" (ACK skumulowany),
//  - nadawca trzyma kopie niepotwierdzonych ramek; brak ACK przez czas RTO = wysłanie jeszcze raz,
//  - okno (cwnd) ogranicza liczbę ramek "w drodze"; rośnie, gdy wszystko dochodzi,
//    i maleje o połowę, gdy giną pakiety (kontrola przeciążenia w stylu TCP Reno, AIMD),
//  - RTO liczony jak w TCP (RFC 6298) ze zmierzonego czasu RTT,
//  - szybka retransmisja: gdy przyszły ACK-i trzech późniejszych ramek, a najstarszej nie, wysyłamy ją od razu,
//  - odbiorca układa ramki w kolejności i oddaje je wyżej dopiero wtedy, gdy nie ma "dziury".
public sealed class UdpPeerChannel : IFrameChannel
{
    private const int MaxWindow = 4096;                  // maks. liczba niepotwierdzonych ramek (~4,8 MB w drodze)
    private const double InitialWindow = 16;
    private static readonly TimeSpan PunchInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan DeadPeerTimeout = TimeSpan.FromSeconds(15);
    private const double MinRtoMs = 50, MaxRtoMs = 3000;

    private readonly Socket _socket;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<Frame> _incoming = Channel.CreateUnbounded<Frame>();
    private readonly object _lock = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _windowSignal = new(0, int.MaxValue);
    private Task? _receiveLoop, _timerLoop;

    // --- rozdzielanie pakietów ---
    private readonly HashSet<IPEndPoint> _serverEndpoints = [];
    public Channel<(Frame Frame, IPEndPoint From)> ServerInbox { get; } = Channel.CreateUnbounded<(Frame, IPEndPoint)>();
    public Channel<(byte[] Packet, IPEndPoint From)> StunInbox { get; } = Channel.CreateUnbounded<(byte[], IPEndPoint)>();

    // --- dziurkowanie NAT ---
    private HelloMessage? _myHello;
    private string? _expectedPeerId;      // null = przyjmij każdego (testy)
    private IPEndPoint? _peer;            // "zablokowany" adres drugiej strony
    private bool _seenPeer;
    private readonly TaskCompletionSource<IPEndPoint> _established = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public HelloMessage? PeerHello { get; private set; }

    // --- nadawanie ---
    private sealed class SendSlot
    {
        public bool InUse;
        public uint Seq;
        public byte[] Data = [];
        public long SentAt;            // Stopwatch ticks
        public int Retries;
        public bool Retransmitted;     // algorytm Karna: z retransmitowanych ramek nie mierzymy RTT
        public bool FastRetransmitted;
    }
    private readonly SendSlot[] _slots = Enumerable.Range(0, MaxWindow).Select(_ => new SendSlot()).ToArray();
    private uint _nextSeq = 1;          // numer następnej nowej ramki
    private uint _lowestUnacked = 1;    // najstarsza niepotwierdzona
    private uint _highestAcked;
    private double _cwnd = InitialWindow, _ssthresh = MaxWindow;
    private double _srttMs = -1, _rttVarMs, _rtoMs = 300;
    private long _lastLossReduction, _lastProgress = Stopwatch.GetTimestamp();
    private FrameCipher? _cipher;
    private string? _fault;

    // --- odbieranie ---
    private uint _expected = 1;
    private readonly Dictionary<uint, Frame> _outOfOrder = [];

    // --- statystyki (do rozdziału 4) ---
    public long DatagramsSent, DatagramsReceived, Retransmissions;

    // Symulowana utrata pakietów (0.0–1.0) – do testów odporności bez specjalnych narzędzi
    public double SimulatedLoss { get; set; }

    public string TransportName => "UDP";
    public IPEndPoint RemoteEndPoint => _peer ?? new IPEndPoint(IPAddress.Any, 0);
    public IPEndPoint LocalEndPoint => NetUtil.Normalize((IPEndPoint)_socket.LocalEndPoint!);
    public int MaxPayloadSize => Protocol.MaxUdpFrameSize - Protocol.HeaderSize - Protocol.CipherOverhead;
    public bool IsEncrypted => _cipher != null;
    public Task<IPEndPoint> Established => _established.Task;
    public double CurrentWindow { get { lock (_lock) return _cwnd; } }
    public double SmoothedRttMs { get { lock (_lock) return _srttMs; } }

    public UdpPeerChannel(int localPort = 0)
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        NetUtil.DisableUdpConnectionReset(_socket);
        _socket.ReceiveBufferSize = 4 * 1024 * 1024; // duży bufor = mniej gubienia przy szybkim transferze
        _socket.SendBufferSize = 4 * 1024 * 1024;
        _socket.Bind(new IPEndPoint(IPAddress.Any, localPort));
        _receiveLoop = Task.Run(ReceiveLoopAsync);
        _timerLoop = Task.Run(TimerLoopAsync);
    }

    public void AddServerEndpoint(IPEndPoint ep)
    {
        lock (_lock) _serverEndpoints.Add(NetUtil.Normalize(ep));
    }

    // Wysyłka "surowej" ramki poza niezawodnym kanałem (do serwera, Hello, Ack)
    public Task SendUnreliableAsync(Frame frame, IPEndPoint to, CancellationToken ct = default) =>
        SendDatagramAsync(frame.ToBytes(), to, simulateLoss: false, ct);

    public Task SendRawAsync(byte[] packet, IPEndPoint to, CancellationToken ct = default) =>
        SendDatagramAsync(packet, to, simulateLoss: false, ct);

    // ================= hole punching =================

    // Wysyłamy Hello co 150 ms na wszystkie znane adresy drugiej strony (publiczny, ze STUN, lokalne).
    // Nasz pakiet wychodzący otwiera "dziurę" w naszym NAT; pakiet drugiej strony – w jej NAT.
    // Gdy pakiety miną się w obu kierunkach, połączenie działa.
    // Hello zawiera "SeenYou": true oznacza "dostałem już coś od ciebie". Połączenie uznajemy za gotowe,
    // gdy dostaniemy Hello z SeenYou=true – wtedy wiemy, że działają OBA kierunki.
    public async Task<IPEndPoint> PunchAsync(HelloMessage myHello, string? expectedPeerId,
        IReadOnlyCollection<IPEndPoint> candidates, TimeSpan timeout, CancellationToken ct)
    {
        lock (_lock)
        {
            _myHello = myHello;
            _expectedPeerId = expectedPeerId;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        linked.CancelAfter(timeout);
        try
        {
            while (!_established.Task.IsCompleted)
            {
                linked.Token.ThrowIfCancellationRequested(); // Task.Delay z anulowanym tokenem nie czeka – bez tego pętla by się kręciła
                IPEndPoint? peer;
                bool seen;
                lock (_lock) { peer = _peer; seen = _seenPeer; }

                var hello = Json.ToFrame(FrameType.Hello, myHello with { SeenYou = seen });
                // Zanim zobaczymy drugą stronę – strzelamy na wszystkie adresy; potem tylko na ten, który działa
                foreach (var ep in peer != null ? [peer] : candidates)
                    await SendDatagramAsync(hello.ToBytes(), ep, simulateLoss: false, linked.Token);

                await Task.WhenAny(_established.Task, Task.Delay(PunchInterval, linked.Token));
            }
            return await _established.Task;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Hole punching UDP nie udał się w wyznaczonym czasie");
        }
    }

    private void HandleHello(Frame frame, IPEndPoint from)
    {
        var hello = Json.FromBytes<HelloMessage>(frame.Payload);
        HelloMessage? mine;
        IPEndPoint target;
        lock (_lock)
        {
            mine = _myHello;
            if (hello == null || mine == null || hello.ClientId == mine.ClientId)
                return; // jeszcze nie dziurkujemy albo to nasz własny pakiet (np. odbity w LAN)
            if (_expectedPeerId != null && hello.ClientId != _expectedPeerId)
                return; // ktoś obcy

            if (_peer == null)
            {
                _peer = from; // pierwszy działający adres wygrywa
                PeerHello = hello;
                Log.Info($"[UDP] Pierwszy pakiet od drugiej strony z {from}");
            }
            else if (!_peer.Equals(from))
            {
                return; // ta sama osoba inną drogą – zostajemy przy pierwszej
            }
            _seenPeer = true;
            target = _peer;
        }

        // Odpowiadamy od razu, żeby druga strona też dowiedziała się, że jej pakiety dochodzą
        _ = SendDatagramAsync(Json.ToFrame(FrameType.Hello, mine with { SeenYou = true }).ToBytes(), target, false, _cts.Token);

        if (hello.SeenYou)
            _established.TrySetResult(target);
    }

    // ================= niezawodne wysyłanie =================

    public void EnableEncryption(SessionKeys keys) => _cipher = new FrameCipher(keys);

    public async Task SendAsync(Frame frame, CancellationToken ct = default)
    {
        ThrowIfFaulted();
        if (_peer == null)
            throw new InvalidOperationException("Kanał UDP nie jest jeszcze połączony");

        await _sendLock.WaitAsync(ct);
        try
        {
            // Czekamy na miejsce w oknie (aż przyjdą ACK-i starszych ramek)
            while (true)
            {
                lock (_lock)
                {
                    uint inFlight = _nextSeq - _lowestUnacked;
                    if (inFlight < (uint)Math.Min(_cwnd, MaxWindow))
                        break;
                }
                await _windowSignal.WaitAsync(TimeSpan.FromMilliseconds(50), ct);
                ThrowIfFaulted();
            }

            uint seq;
            lock (_lock) seq = _nextSeq;
            frame.Sequence = seq;
            _cipher?.Seal(frame);
            byte[] data = frame.ToBytes();
            if (data.Length > Protocol.MaxUdpFrameSize)
                throw new InvalidOperationException($"Ramka UDP ma {data.Length} B, maks. {Protocol.MaxUdpFrameSize} B");

            lock (_lock)
            {
                var slot = _slots[seq % MaxWindow];
                slot.InUse = true;
                slot.Seq = seq;
                slot.Data = data;
                slot.SentAt = Stopwatch.GetTimestamp();
                slot.Retries = 0;
                slot.Retransmitted = false;
                slot.FastRetransmitted = false;
                if (_nextSeq == _lowestUnacked) _lastProgress = slot.SentAt; // pierwsza ramka po przerwie
                _nextSeq++;
            }

            await SendDatagramAsync(data, _peer, simulateLoss: true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void HandleAck(Frame frame)
    {
        if (frame.Payload.Length < 4) return;
        uint seq = frame.Sequence;
        uint cumulative = BinaryPrimitives.ReadUInt32BigEndian(frame.Payload); // "mam wszystko poniżej tego numeru"
        byte[]? fastRetransmit = null;

        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            bool progress = false;

            if (seq >= _lowestUnacked && seq < _nextSeq)
                progress |= AckSlot(seq, now, sampleRtt: true);

            for (uint s = _lowestUnacked; s < cumulative && s < _nextSeq; s++)
                progress |= AckSlot(s, now, sampleRtt: false);

            while (_lowestUnacked < _nextSeq && !_slots[_lowestUnacked % MaxWindow].InUse)
                _lowestUnacked++;

            if (seq > _highestAcked && seq < _nextSeq) _highestAcked = seq;

            // Szybka retransmisja: późniejsze ramki doszły, a najstarsza nie – pewnie zginęła
            if (_lowestUnacked < _nextSeq && _highestAcked >= _lowestUnacked + 3)
            {
                var slot = _slots[_lowestUnacked % MaxWindow];
                if (slot.InUse && !slot.FastRetransmitted)
                {
                    slot.FastRetransmitted = true;
                    slot.Retransmitted = true;
                    slot.SentAt = now;
                    fastRetransmit = slot.Data;
                    Retransmissions++;
                    OnLoss(now);
                }
            }

            if (progress) _lastProgress = now;
        }

        _windowSignal.Release();
        if (fastRetransmit != null && _peer != null)
            _ = SendDatagramAsync(fastRetransmit, _peer, true, _cts.Token);
    }

    // Wywoływane pod _lock
    private bool AckSlot(uint seq, long now, bool sampleRtt)
    {
        var slot = _slots[seq % MaxWindow];
        if (!slot.InUse || slot.Seq != seq)
            return false;

        if (sampleRtt && !slot.Retransmitted)
            UpdateRtt(Stopwatch.GetElapsedTime(slot.SentAt, now).TotalMilliseconds);

        slot.InUse = false;
        slot.Data = [];

        // Wzrost okna: "slow start" (+1 za każdy ACK = podwojenie co RTT), potem liniowo (+1 na RTT)
        if (_cwnd < _ssthresh) _cwnd += 1;
        else _cwnd += 1.0 / _cwnd;
        if (_cwnd > MaxWindow) _cwnd = MaxWindow;
        return true;
    }

    // RFC 6298: wygładzony RTT (SRTT) i jego zmienność (RTTVAR) -> RTO = SRTT + 4·RTTVAR
    private void UpdateRtt(double sampleMs)
    {
        if (_srttMs < 0)
        {
            _srttMs = sampleMs;
            _rttVarMs = sampleMs / 2;
        }
        else
        {
            _rttVarMs = 0.75 * _rttVarMs + 0.25 * Math.Abs(_srttMs - sampleMs);
            _srttMs = 0.875 * _srttMs + 0.125 * sampleMs;
        }
        _rtoMs = Math.Clamp(_srttMs + Math.Max(10, 4 * _rttVarMs), MinRtoMs, MaxRtoMs);
    }

    // Strata pakietu = sygnał przeciążenia: okno o połowę (najwyżej raz na RTT)
    private void OnLoss(long now)
    {
        double sinceLast = Stopwatch.GetElapsedTime(_lastLossReduction, now).TotalMilliseconds;
        if (_lastLossReduction != 0 && sinceLast < Math.Max(_srttMs, 10))
            return;
        _ssthresh = Math.Max(_cwnd / 2, 4);
        _cwnd = _ssthresh;
        _lastLossReduction = now;
    }

    // Co 10 ms: retransmisja ramek bez ACK dłużej niż RTO i wykrywanie "martwego" połączenia
    private async Task TimerLoopAsync()
    {
        var resend = new List<byte[]>();
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(10, _cts.Token);
                resend.Clear();
                IPEndPoint? peer;

                lock (_lock)
                {
                    peer = _peer;
                    long now = Stopwatch.GetTimestamp();
                    bool lost = false;

                    for (uint s = _lowestUnacked; s < _nextSeq; s++)
                    {
                        var slot = _slots[s % MaxWindow];
                        if (!slot.InUse) continue;
                        // Każda kolejna retransmisja tej samej ramki czeka dwa razy dłużej (exponential backoff)
                        double timeout = _rtoMs * (1 << Math.Min(slot.Retries, 5));
                        if (Stopwatch.GetElapsedTime(slot.SentAt, now).TotalMilliseconds < timeout) continue;

                        slot.Retries++;
                        slot.Retransmitted = true;
                        slot.SentAt = now;
                        resend.Add(slot.Data);
                        Retransmissions++;
                        lost = true;
                        if (resend.Count >= 256) break; // nie zalewamy sieci jednym rzutem
                    }
                    if (lost) OnLoss(now);

                    if (_nextSeq != _lowestUnacked && Stopwatch.GetElapsedTime(_lastProgress, now) > DeadPeerTimeout)
                    {
                        Fault($"Brak odpowiedzi od drugiej strony przez {DeadPeerTimeout.TotalSeconds:0} s");
                        return;
                    }
                }

                if (peer != null)
                    foreach (var data in resend)
                        await SendDatagramAsync(data, peer, simulateLoss: true, _cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    // ================= odbieranie =================

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[65536];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);

        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; } // np. ICMP "port unreachable" – przy punchingu to normalne

            var from = NetUtil.Normalize((IPEndPoint)result.RemoteEndPoint);
            var packet = buffer.AsSpan(0, result.ReceivedBytes);
            Interlocked.Increment(ref DatagramsReceived);

            if (Stun.IsResponse(packet))
            {
                StunInbox.Writer.TryWrite((packet.ToArray(), from));
                continue;
            }

            if (!Frame.TryParse(packet, out var frame))
                continue; // śmieci z sieci – ignorujemy

            bool fromServer;
            IPEndPoint? peer;
            lock (_lock)
            {
                fromServer = _serverEndpoints.Contains(from);
                peer = _peer;
            }

            if (fromServer && frame!.Type is FrameType.PeerInfo or FrameType.ProbeReply or FrameType.Error or FrameType.Ack)
            {
                ServerInbox.Writer.TryWrite((frame, from));
                continue;
            }

            switch (frame!.Type)
            {
                case FrameType.Hello:
                    HandleHello(frame, from);
                    break;
                case FrameType.Ack when from.Equals(peer):
                    HandleAck(frame);
                    break;
                default:
                    if (from.Equals(peer) && frame.Sequence > 0)
                        HandleData(frame, from);
                    break;
            }
        }
    }

    private void HandleData(Frame frame, IPEndPoint from)
    {
        uint cumulative;
        lock (_lock)
        {
            uint seq = frame.Sequence;
            if (seq == _expected)
            {
                _incoming.Writer.TryWrite(frame);
                _expected++;
                // Może czekały już ramki "z przyszłości" – oddajemy wszystkie po kolei
                while (_outOfOrder.Remove(_expected, out var next))
                {
                    _incoming.Writer.TryWrite(next);
                    _expected++;
                }
            }
            else if (seq > _expected && seq - _expected < MaxWindow * 2)
            {
                _outOfOrder.TryAdd(seq, frame); // dziura przed nią – czekamy na brakującą
            }
            // seq < _expected: duplikat (nasz ACK zginął) – potwierdzamy jeszcze raz, ale nie oddajemy
            cumulative = _expected;
        }

        // Dane od drugiej strony = oba kierunki na pewno działają
        _established.TrySetResult(from);

        var ack = new Frame { Type = FrameType.Ack, Sequence = frame.Sequence, Payload = new byte[4] };
        BinaryPrimitives.WriteUInt32BigEndian(ack.Payload, cumulative);
        _ = SendDatagramAsync(ack.ToBytes(), from, simulateLoss: true, _cts.Token);
    }

    public async Task<Frame?> ReceiveAsync(CancellationToken ct = default)
    {
        Frame frame;
        try
        {
            frame = await _incoming.Reader.ReadAsync(ct);
        }
        catch (ChannelClosedException ex)
        {
            if (ex.InnerException != null) throw new IOException(ex.InnerException.Message, ex.InnerException);
            return null;
        }

        // Odszyfrowujemy dopiero tutaj (a nie przy odbiorze pakietu), bo ramki przychodzą
        // w kolejności – klucze są już ustawione, gdy dochodzimy do pierwszej zaszyfrowanej
        if (_cipher != null)
        {
            if (!_cipher.TryOpen(frame))
                throw new InvalidDataException("Ramka nie przeszła weryfikacji AES-GCM (podrobiona albo uszkodzona)");
        }
        else if (frame.IsEncrypted)
        {
            throw new InvalidDataException("Zaszyfrowana ramka przed wymianą kluczy");
        }
        return frame;
    }

    // ================= pomocnicze =================

    private async Task SendDatagramAsync(byte[] data, IPEndPoint to, bool simulateLoss, CancellationToken ct)
    {
        if (simulateLoss && SimulatedLoss > 0 && Random.Shared.NextDouble() < SimulatedLoss)
            return; // "zgubiony" pakiet
        try
        {
            await _socket.SendToAsync(data, SocketFlags.None, to, ct);
            Interlocked.Increment(ref DatagramsSent);
        }
        catch (SocketException) { }          // np. brak trasy do jednego z kandydatów – próbujemy dalej
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
    }

    private void Fault(string reason)
    {
        _fault ??= reason;
        _incoming.Writer.TryComplete(new IOException(reason));
        _windowSignal.Release();
    }

    private void ThrowIfFaulted()
    {
        if (_fault != null) throw new IOException(_fault);
        if (_cts.IsCancellationRequested) throw new ObjectDisposedException(nameof(UdpPeerChannel));
    }

    // Czeka, aż wszystkie wysłane ramki zostaną potwierdzone (np. przed zamknięciem po Bye)
    public async Task FlushAsync(TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && _fault == null)
        {
            lock (_lock)
                if (_lowestUnacked == _nextSeq) return;
            await Task.Delay(10);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        _incoming.Writer.TryComplete();
        _socket.Dispose();
        try { await Task.WhenAll(_receiveLoop!, _timerLoop!); } catch { }
        _cipher?.Dispose();
        _cts.Dispose();
    }
}
