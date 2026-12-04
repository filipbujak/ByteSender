using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace ByteSender.Core;

// Sesja z drugą osobą: jedna pętla odbiera ramki i rozdziela je do właściwych obsług
// (ping, oferty plików, kawałki danych, potwierdzenia). Działa tak samo na TCP i na UDP.
//
// Przesyłanie pliku (rozdział 2.8 pracy):
//   nadawca                               odbiorca
//   FileOffer {id, nazwa, rozmiar}  ->
//                                   <-    FileAccept {id}  /  FileReject {id}
//   FileChunk {id, dane} × N        ->    (zapis do pliku .part + SHA-256 "w locie")
//   FileDone {id, SHA-256}          ->    porównanie skrótu i rozmiaru
//                                   <-    FileResult {id, 1 = OK / 0 = błąd}
//   FileCancel {id} – w dowolnym momencie, w obie strony.
//
// Identyfikatory przesyłań: inicjator używa liczb nieparzystych, druga strona parzystych,
// więc id jednoznacznie wskazuje przesyłanie, nawet gdy obie strony wysyłają naraz.
public sealed class PeerSession : IAsyncDisposable
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    private readonly PeerConnection _connection;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendFileLock = new(1, 1);
    private readonly object _lock = new();
    private Task? _receiveLoop, _pingLoop;
    private uint _nextTransferId;
    private int _closed;

    // wysyłanie (jedno naraz – kolejne pliki czekają w kolejce na _sendFileLock)
    private TransferInfo? _out;
    private TaskCompletionSource<bool>? _outAccepted, _outResult;
    private CancellationTokenSource? _outCts;
    private bool _outCancelledByPeer;

    // odbieranie (jedno naraz)
    private sealed class Incoming
    {
        public required TransferInfo Info;
        public FileStream? Stream;
        public IncrementalHash Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public string TempPath = "";
        public long LastReport;
    }
    private Incoming? _in;

    public PeerConnection Connection => _connection;
    public string DownloadFolder { get; set; }

    // Pytanie do użytkownika: przyjąć plik? Brak obsługi = przyjmujemy automatycznie.
    public Func<FileOfferInfo, Task<bool>>? OfferHandler { get; set; }

    public event Action<TransferInfo>? TransferUpdated;
    public event Action<TimeSpan>? PingMeasured;
    public event Action<string>? Closed;

    public PeerSession(PeerConnection connection, string downloadFolder)
    {
        _connection = connection;
        DownloadFolder = downloadFolder;
        _nextTransferId = connection.IsInitiator ? 1u : 2u;
    }

    public void Start()
    {
        _receiveLoop = Task.Run(ReceiveLoopAsync);
        _pingLoop = Task.Run(PingLoopAsync);
    }

    private IFrameChannel Channel => _connection.Channel;

    // ================= pętla odbioru =================

    private async Task ReceiveLoopAsync()
    {
        string reason = "Druga strona rozłączyła się";
        try
        {
            while (true)
            {
                var frame = await Channel.ReceiveAsync(_cts.Token);
                if (frame == null) break;
                if (frame.Type == FrameType.Bye)
                {
                    reason = "Druga strona zakończyła połączenie";
                    break;
                }
                await HandleFrameAsync(frame);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            reason = "Rozłączono";
        }
        catch (Exception ex)
        {
            reason = $"Połączenie przerwane: {ex.Message}";
        }
        Shutdown(reason);
    }

    private async Task HandleFrameAsync(Frame frame)
    {
        switch (frame.Type)
        {
            case FrameType.Ping:
                await SafeSendAsync(new Frame { Type = FrameType.Pong, Payload = frame.Payload });
                break;

            case FrameType.Pong when frame.Payload.Length == 8:
                long sent = BinaryPrimitives.ReadInt64BigEndian(frame.Payload);
                PingMeasured?.Invoke(Stopwatch.GetElapsedTime(sent));
                break;

            case FrameType.FileOffer:
                HandleOffer(frame);
                break;

            case FrameType.FileChunk:
                await HandleChunkAsync(frame);
                break;

            case FrameType.FileDone:
                await HandleDoneAsync(frame);
                break;

            case FrameType.FileCancel:
                HandleCancel(ReadId(frame));
                break;

            case FrameType.FileAccept:
            case FrameType.FileReject:
                lock (_lock)
                    if (_out?.Id == ReadId(frame))
                        _outAccepted?.TrySetResult(frame.Type == FrameType.FileAccept);
                break;

            case FrameType.FileResult when frame.Payload.Length >= 5:
                lock (_lock)
                    if (_out?.Id == ReadId(frame))
                        _outResult?.TrySetResult(frame.Payload[4] == 1);
                break;

            case FrameType.Error:
                Log.Error($"Druga strona zgłosiła błąd: {Json.FromBytes<ErrorMessage>(frame.Payload)?.Message}");
                break;

            // Hello / Select / KeyExchange po zestawieniu połączenia – spóźnione duplikaty, ignorujemy
        }
    }

    // ================= wysyłanie pliku =================

    public async Task<TransferInfo> SendFileAsync(string path, CancellationToken ct = default)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            throw new FileNotFoundException("Nie ma takiego pliku", path);

        await _sendFileLock.WaitAsync(ct);
        TransferInfo info;
        CancellationToken token;
        lock (_lock)
        {
            info = new TransferInfo
            {
                Id = _nextTransferId,
                Direction = TransferDirection.Send,
                FileName = file.Name,
                Size = file.Length,
                FilePath = file.FullName,
            };
            _nextTransferId += 2;
            _out = info;
            _outAccepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _outResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _outCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            _outCancelledByPeer = false;
            token = _outCts.Token;
        }

        try
        {
            Raise(info);
            // 1. Oferta
            await Channel.SendAsync(Json.ToFrame(FrameType.FileOffer, new FileOfferInfo(info.Id, info.FileName, info.Size)), token);

            // 2. Czekamy na decyzję odbiorcy (bez limitu czasu – człowiek może się zastanawiać)
            if (!await _outAccepted!.Task.WaitAsync(token))
            {
                info.State = TransferState.Rejected;
                return info;
            }

            // 3. Dane. Rozmiar kawałka zależy od kanału: TCP 64 KB, UDP ~1,2 KB (jeden pakiet).
            info.State = TransferState.InProgress;
            info.StartClock();
            Raise(info);

            int chunkSize = Channel.MaxPayloadSize - 4; // 4 B na id przesyłania
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                             1 << 20, FileOptions.SequentialScan | FileOptions.Asynchronous))
            {
                long lastReport = 0;
                while (true)
                {
                    var payload = new byte[4 + chunkSize];
                    int read = await fs.ReadAtLeastAsync(payload.AsMemory(4), chunkSize, throwOnEndOfStream: false, token);
                    if (read == 0) break;
                    if (read < chunkSize) Array.Resize(ref payload, 4 + read); // ostatni, krótszy kawałek

                    BinaryPrimitives.WriteUInt32BigEndian(payload, info.Id);
                    hash.AppendData(payload, 4, read);
                    await Channel.SendAsync(new Frame { Type = FrameType.FileChunk, Payload = payload }, token);

                    info.Transferred += read;
                    if (Stopwatch.GetElapsedTime(lastReport) > ProgressInterval)
                    {
                        lastReport = Stopwatch.GetTimestamp();
                        Raise(info);
                    }
                }
            }

            // 4. Koniec + skrót SHA-256 policzony w trakcie wysyłania
            string sha = Convert.ToHexString(hash.GetHashAndReset());
            await Channel.SendAsync(Json.ToFrame(FrameType.FileDone, new FileDoneMessage(info.Id, sha)), token);
            info.State = TransferState.Verifying;
            Raise(info);

            // 5. Wynik weryfikacji u odbiorcy
            bool ok = await _outResult!.Task.WaitAsync(TimeSpan.FromMinutes(2), token);
            info.StopClock();
            info.State = ok ? TransferState.Completed : TransferState.Failed;
            if (!ok) info.Error = "Odbiorca wykrył niezgodność SHA-256 – plik uszkodzony";
            if (ok) Log.Ok($"Wysłano {info.FileName} ({NetUtil.FormatBytes(info.Size)}) w {info.Elapsed.TotalSeconds:0.0} s, {NetUtil.FormatBytes((long)info.BytesPerSecond)}/s");
        }
        catch (OperationCanceledException)
        {
            info.StopClock();
            if (_outCancelledByPeer)
            {
                info.State = TransferState.Cancelled;
                info.Error = "Anulowane przez odbiorcę";
            }
            else if (_cts.IsCancellationRequested || _closed != 0)
            {
                info.State = TransferState.Failed;
                info.Error = "Połączenie zostało zamknięte";
            }
            else
            {
                info.State = TransferState.Cancelled;
                await SafeSendAsync(IdFrame(FrameType.FileCancel, info.Id));
            }
        }
        catch (Exception ex)
        {
            info.StopClock();
            info.State = TransferState.Failed;
            info.Error = ex.Message;
        }
        finally
        {
            lock (_lock)
            {
                _out = null;
                _outCts?.Dispose();
                _outCts = null;
            }
            Raise(info);
            _sendFileLock.Release();
        }
        return info;
    }

    // Anulowanie przez użytkownika (przycisk "Anuluj" przy pliku)
    public void Cancel(uint transferId)
    {
        lock (_lock)
        {
            if (_out?.Id == transferId)
            {
                try { _outCts?.Cancel(); } catch (ObjectDisposedException) { }
                return;
            }
        }
        if (AbortIncoming(transferId, TransferState.Cancelled, null))
            _ = SafeSendAsync(IdFrame(FrameType.FileCancel, transferId));
    }

    // ================= odbieranie pliku =================

    private void HandleOffer(Frame frame)
    {
        var offer = Json.FromBytes<FileOfferInfo>(frame.Payload);
        if (offer == null || offer.Size < 0)
            return;

        Incoming incoming;
        lock (_lock)
        {
            if (_in != null)
            {
                // Już coś odbieramy – grzecznie odmawiamy (nadawca może spróbować później)
                _ = SafeSendAsync(IdFrame(FrameType.FileReject, offer.TransferId));
                return;
            }
            incoming = new Incoming
            {
                Info = new TransferInfo
                {
                    Id = offer.TransferId,
                    Direction = TransferDirection.Receive,
                    FileName = SafeFileName(offer.Name),
                    Size = offer.Size,
                },
            };
            _in = incoming;
        }
        Raise(incoming.Info);

        // Decyzja użytkownika może potrwać – nie blokujemy pętli odbioru (pingi itd. muszą działać)
        _ = Task.Run(async () =>
        {
            bool accept;
            try { accept = OfferHandler == null || await OfferHandler(offer); }
            catch { accept = false; }

            lock (_lock)
            {
                if (_in != incoming || incoming.Info.IsFinished)
                    return; // w międzyczasie nadawca anulował albo połączenie padło
                if (accept)
                {
                    try
                    {
                        Directory.CreateDirectory(DownloadFolder);
                        string finalPath = UniquePath(Path.Combine(DownloadFolder, incoming.Info.FileName));
                        incoming.Info.FilePath = finalPath;
                        // Najpierw zapis do ".part" – w folderze nigdy nie zostanie "prawdziwie wyglądający", uszkodzony plik
                        incoming.TempPath = finalPath + ".part";
                        incoming.Stream = new FileStream(incoming.TempPath, FileMode.Create, FileAccess.Write,
                            FileShare.None, 1 << 20, FileOptions.Asynchronous);
                        incoming.Info.State = TransferState.InProgress;
                        incoming.Info.StartClock();
                    }
                    catch (Exception ex)
                    {
                        incoming.Info.Error = $"Nie mogę zapisać pliku: {ex.Message}";
                        accept = false;
                    }
                }
                if (!accept)
                {
                    incoming.Info.State = incoming.Info.Error == null ? TransferState.Rejected : TransferState.Failed;
                    _in = null;
                }
            }

            await SafeSendAsync(IdFrame(accept ? FrameType.FileAccept : FrameType.FileReject, incoming.Info.Id));
            Raise(incoming.Info);
        });
    }

    private async Task HandleChunkAsync(Frame frame)
    {
        if (frame.Payload.Length < 4) return;
        uint id = BinaryPrimitives.ReadUInt32BigEndian(frame.Payload);
        Incoming? incoming;
        lock (_lock) incoming = _in;
        if (incoming?.Info.Id != id || incoming.Stream == null)
            return; // kawałek anulowanego przesyłania – ignorujemy

        int length = frame.Payload.Length - 4;
        // Nie pozwalamy nadawcy zapchać dysku większą ilością danych, niż zapowiedział
        if (incoming.Info.Transferred + length > incoming.Info.Size)
        {
            AbortIncoming(id, TransferState.Failed, "Nadawca przysłał więcej danych niż w ofercie");
            await SafeSendAsync(IdFrame(FrameType.FileCancel, id));
            return;
        }

        try
        {
            await incoming.Stream.WriteAsync(frame.Payload.AsMemory(4));
        }
        catch (Exception ex)
        {
            AbortIncoming(id, TransferState.Failed, $"Błąd zapisu: {ex.Message}");
            await SafeSendAsync(IdFrame(FrameType.FileCancel, id));
            return;
        }
        incoming.Hash.AppendData(frame.Payload, 4, length);
        incoming.Info.Transferred += length;

        if (Stopwatch.GetElapsedTime(incoming.LastReport) > ProgressInterval)
        {
            incoming.LastReport = Stopwatch.GetTimestamp();
            Raise(incoming.Info);
        }
    }

    private async Task HandleDoneAsync(Frame frame)
    {
        var done = Json.FromBytes<FileDoneMessage>(frame.Payload);
        Incoming? incoming;
        lock (_lock) incoming = _in;
        if (done == null || incoming?.Info.Id != done.TransferId || incoming.Stream == null)
            return;

        var info = incoming.Info;
        info.State = TransferState.Verifying;
        Raise(info);

        await incoming.Stream.DisposeAsync(); // zamykamy .part, żeby można go było przenieść

        // Weryfikacja: rozmiar i skrót muszą się zgadzać z tym, co wysłał nadawca
        string sha = Convert.ToHexString(incoming.Hash.GetHashAndReset());
        bool ok = info.Transferred == info.Size && string.Equals(sha, done.Sha256, StringComparison.OrdinalIgnoreCase);

        if (ok)
        {
            try
            {
                string finalPath = UniquePath(info.FilePath!);
                File.Move(incoming.TempPath, finalPath);
                info.FilePath = finalPath;
            }
            catch (Exception ex)
            {
                ok = false;
                info.Error = $"Nie mogę zapisać pliku: {ex.Message}";
            }
        }
        else
        {
            info.Error = "Niezgodność SHA-256 – plik uszkodzony, usunięto go";
        }
        if (!ok) TryDelete(incoming.TempPath);

        info.StopClock();
        info.State = ok ? TransferState.Completed : TransferState.Failed;
        lock (_lock) if (_in == incoming) _in = null;
        incoming.Hash.Dispose();

        await SafeSendAsync(new Frame { Type = FrameType.FileResult, Payload = [.. IdBytes(info.Id), ok ? (byte)1 : (byte)0] });
        if (ok) Log.Ok($"Odebrano {info.FileName} ({NetUtil.FormatBytes(info.Size)}), SHA-256 zgodny");
        Raise(info);
    }

    private void HandleCancel(uint id)
    {
        lock (_lock)
        {
            if (_out?.Id == id)
            {
                _outCancelledByPeer = true;
                try { _outCts?.Cancel(); } catch (ObjectDisposedException) { }
                return;
            }
        }
        AbortIncoming(id, TransferState.Cancelled, "Anulowane przez nadawcę");
    }

    // Przerywa odbieranie i sprząta plik .part. true = było co przerwać.
    private bool AbortIncoming(uint id, TransferState state, string? error)
    {
        Incoming? incoming;
        lock (_lock)
        {
            incoming = _in;
            if (incoming?.Info.Id != id) return false;
            _in = null;
        }
        incoming.Info.StopClock();
        incoming.Info.State = state;
        incoming.Info.Error = error;
        try { incoming.Stream?.Dispose(); } catch { }
        if (incoming.TempPath != "") TryDelete(incoming.TempPath);
        incoming.Hash.Dispose();
        Raise(incoming.Info);
        return true;
    }

    // ================= ping i zamykanie =================

    public Task SendPingAsync()
    {
        var payload = new byte[8]; // znacznik czasu wysłania – Pong odsyła go bez zmian
        BinaryPrimitives.WriteInt64BigEndian(payload, Stopwatch.GetTimestamp());
        return SafeSendAsync(new Frame { Type = FrameType.Ping, Payload = payload });
    }

    // Ping co 5 s: mierzy opóźnienie i podtrzymuje mapowanie w NAT (bez ruchu NAT po ~30 s "zapomina" dziurę)
    private async Task PingLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await SendPingAsync();
                await Task.Delay(PingInterval, _cts.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Shutdown(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;

        lock (_lock)
        {
            _outAccepted?.TrySetCanceled();
            _outResult?.TrySetCanceled();
        }
        Incoming? incoming;
        lock (_lock) incoming = _in;
        if (incoming != null)
            AbortIncoming(incoming.Info.Id, TransferState.Failed, "Połączenie zostało zamknięte");

        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        Log.Info(reason);
        Closed?.Invoke(reason);
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed == 0)
        {
            // Grzeczne pożegnanie, żeby druga strona od razu wiedziała, że to koniec
            await SafeSendAsync(new Frame { Type = FrameType.Bye });
            if (Channel is UdpPeerChannel udp)
                await udp.FlushAsync(TimeSpan.FromSeconds(1));
        }
        Shutdown("Rozłączono");
        try { if (_receiveLoop != null) await _receiveLoop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        try { if (_pingLoop != null) await _pingLoop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        await _connection.DisposeAsync();
    }

    // ================= pomocnicze =================

    private async Task SafeSendAsync(Frame frame)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Channel.SendAsync(frame, timeout.Token);
        }
        catch (Exception) { /* połączenie i tak się kończy – pętla odbioru to zgłosi */ }
    }

    private void Raise(TransferInfo info)
    {
        try { TransferUpdated?.Invoke(info); } catch { }
    }

    private static byte[] IdBytes(uint id)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, id);
        return b;
    }

    private static Frame IdFrame(FrameType type, uint id) => new() { Type = type, Payload = IdBytes(id) };

    private static uint ReadId(Frame frame) =>
        frame.Payload.Length >= 4 ? BinaryPrimitives.ReadUInt32BigEndian(frame.Payload) : 0;

    // BEZPIECZEŃSTWO: nadawca mógłby przysłać nazwę "..\..\Windows\coś.exe".
    // Zostawiamy samą nazwę pliku (bez katalogów) i usuwamy znaki niedozwolone w Windows.
    public static string SafeFileName(string name)
    {
        string safe = Path.GetFileName(name.Replace('\\', '/').Split('/').Last());
        var sb = new StringBuilder();
        foreach (char c in safe)
            sb.Append(Array.IndexOf(['<', '>', ':', '"', '/', '\\', '|', '?', '*'], c) >= 0 || char.IsControl(c) ? '_' : c);
        safe = sb.ToString().Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(safe) || safe is "." or ".." ? "plik.bin" : safe;
    }

    // Jeśli "raport.pdf" już istnieje, zapisujemy jako "raport (1).pdf", "raport (2).pdf"...
    private static string UniquePath(string path)
    {
        if (!File.Exists(path) && !File.Exists(path + ".part"))
            return path;

        string dir = Path.GetDirectoryName(path)!;
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate) && !File.Exists(candidate + ".part"))
                return candidate;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }
}
