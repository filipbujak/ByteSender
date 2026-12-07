using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using ByteSender.Core;

// ByteSender CLI – to samo co aplikacja okienkowa, ale w konsoli. Przydaje się do testów,
// do pracy na serwerze bez ekranu i do pomiarów w rozdziale 4 (polecenie "bench").
// Ustawienia (adres serwera, nazwa, folder) są wspólne z aplikacją okienkową.

var settings = AppSettings.Load();
var opts = new CliOptions(args, settings);
Console.OutputEncoding = System.Text.Encoding.UTF8;
Log.Written += (level, message) =>
{
    if (level == Log.Level.Info && !opts.Verbose) return;
    Console.ForegroundColor = level switch
    {
        Log.Level.Success => ConsoleColor.Green,
        Log.Level.Warning => ConsoleColor.Yellow,
        Log.Level.Error => ConsoleColor.Red,
        _ => ConsoleColor.DarkGray,
    };
    Console.WriteLine($"  {message}");
    Console.ResetColor();
};

if (opts.Positional.Count == 0)
{
    PrintUsage();
    return 1;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    return opts.Positional[0].ToLowerInvariant() switch
    {
        "code" => NewCode(),
        "send" when opts.Positional.Count >= 3 => await SendAsync(opts, cts.Token),
        "receive" when opts.Positional.Count >= 2 => await ReceiveAsync(opts, cts.Token),
        "nat" => await NatAsync(opts, cts.Token),
        "lan" => await LanListAsync(opts, cts.Token),
        "lan-send" when opts.Positional.Count >= 3 => await LanSendAsync(opts, cts.Token),
        "lan-receive" => await LanReceiveAsync(opts, cts.Token),
        "bench" when opts.Positional.Count >= 2 => await BenchAsync(opts, cts.Token),
        _ => PrintUsage(),
    };
}
catch (OperationCanceledException)
{
    Console.WriteLine("Przerwano.");
    return 2;
}
catch (ConnectException ex)
{
    Error(ex.Message);
    return 1;
}

// ======================= polecenia =======================

static int NewCode()
{
    Console.WriteLine(PairingCode.Generate());
    return 0;
}

static async Task<int> SendAsync(CliOptions o, CancellationToken ct)
{
    var files = o.Positional.Skip(2).ToList();
    foreach (var f in files.Where(f => !File.Exists(f)))
    {
        Error($"Nie ma takiego pliku: {f}");
        return 1;
    }

    await using var session = await ConnectAsync(o, o.Positional[1], ct);
    session.Start();
    bool allOk = true;
    foreach (var file in files)
    {
        var bar = new ConsoleProgress(Path.GetFileName(file));
        session.TransferUpdated += bar.Update;
        Console.WriteLine($"Czekam, aż „{session.Connection.PeerName}” przyjmie {Path.GetFileName(file)}...");
        var result = await session.SendFileAsync(file, ct);
        session.TransferUpdated -= bar.Update;
        bar.Finish(result);
        allOk &= result.State == TransferState.Completed;
    }
    return allOk ? 0 : 1;
}

static async Task<int> ReceiveAsync(CliOptions o, CancellationToken ct)
{
    await using var session = await ConnectAsync(o, o.Positional[1], ct);
    await RunReceiverAsync(session, o, ct);
    return 0;
}

// Odbieramy, dopóki druga strona się nie rozłączy
static async Task RunReceiverAsync(PeerSession session, CliOptions o, CancellationToken ct)
{
    var closed = new TaskCompletionSource();
    session.Closed += _ => closed.TrySetResult();
    session.OfferHandler = offer =>
    {
        if (o.AutoAccept) return Task.FromResult(true);
        Console.Write($"Przyjąć „{offer.Name}” ({NetUtil.FormatBytes(offer.Size)})? [t/n] ");
        return Task.FromResult(Console.ReadLine()?.Trim().ToLowerInvariant() is "t" or "tak" or "y");
    };
    var bars = new Dictionary<uint, ConsoleProgress>();
    session.TransferUpdated += t =>
    {
        lock (bars)
        {
            if (!bars.TryGetValue(t.Id, out var bar)) bars[t.Id] = bar = new ConsoleProgress(t.FileName);
            if (t.IsFinished) bar.Finish(t); else bar.Update(t);
        }
    };
    session.Start();
    Console.WriteLine($"Pliki trafią do: {session.DownloadFolder}. Ctrl+C kończy.");
    await closed.Task.WaitAsync(ct);
}

static async Task<int> NatAsync(CliOptions o, CancellationToken ct)
{
    var connect = o.ToConnectOptions();
    var ip = await NetUtil.ResolveIPv4Async(connect.ServerHost, ct);
    var main = new IPEndPoint(ip, connect.ServerUdpPort);
    var probe = new IPEndPoint(ip, connect.ServerProbePort);
    await using var udp = new UdpPeerChannel();
    udp.AddServerEndpoint(main);
    udp.AddServerEndpoint(probe);
    var stun = connect.StunServer != null ? await Stun.ResolveAsync(connect.StunServer, ct) : null;

    var replies = System.Threading.Channels.Channel.CreateUnbounded<(Frame, IPEndPoint)>();
    _ = Task.Run(async () =>
    {
        await foreach (var item in udp.ServerInbox.Reader.ReadAllAsync(ct))
            if (item.Frame.Type == FrameType.ProbeReply) replies.Writer.TryWrite(item);
    }, ct);

    Console.WriteLine($"Badam NAT przez serwer {connect.ServerHost} i STUN {connect.StunServer ?? "-"}...");
    var report = await NatDetector.DetectAsync(udp, replies.Reader, main, probe, stun, TimeSpan.FromSeconds(3), ct);
    Console.WriteLine();
    Console.WriteLine($"Typ NAT:            {report.Type}");
    Console.WriteLine($"Opis:               {report.Description}");
    Console.WriteLine($"Port lokalny:       {udp.LocalEndPoint.Port}");
    Console.WriteLine($"Widziany (port A):  {report.MappedMain?.ToString() ?? "-"}");
    Console.WriteLine($"Widziany (port B):  {report.MappedProbe?.ToString() ?? "-"}");
    Console.WriteLine($"STUN:               {report.StunEndpoint?.ToString() ?? "-"}");
    Console.WriteLine($"Odp. z innego portu:{(report.OtherPortReachable is null ? " -" : report.OtherPortReachable.Value ? " dotarła" : " nie dotarła")}");
    return 0;
}

static async Task<int> LanListAsync(CliOptions o, CancellationToken ct)
{
    await using var lan = new LanService(o.Name, o.Encrypt);
    lan.Start();
    Console.WriteLine("Szukam urządzeń w sieci lokalnej (5 s)...");
    await Task.Delay(5000, ct);
    var devices = lan.Devices;
    if (devices.Count == 0) Console.WriteLine("Nie znaleziono żadnych urządzeń.");
    foreach (var d in devices) Console.WriteLine($"  {d.Name,-25} {d.Address}:{d.TcpPort}");
    return 0;
}

static async Task<int> LanSendAsync(CliOptions o, CancellationToken ct)
{
    string target = o.Positional[1];
    var files = o.Positional.Skip(2).ToList();
    await using var lan = new LanService(o.Name, o.Encrypt) { AcceptIncoming = false };
    lan.Start();

    // Cel: nazwa urządzenia z listy albo adres IP (wtedy port domyślny)
    LanDevice? device = IPAddress.TryParse(target, out var ip) ? new LanDevice("", target, ip, Protocol.LanTcpPort) : null;
    for (int i = 0; device == null && i < 25; i++)
    {
        device = lan.Devices.FirstOrDefault(d => d.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (device == null) await Task.Delay(200, ct);
    }
    if (device == null)
    {
        Error($"Nie widzę urządzenia „{target}” w sieci lokalnej. Polecenie „lan” pokaże listę.");
        return 1;
    }

    var conn = await lan.ConnectAsync(device, ct: ct);
    await using var session = NewSession(conn, o);
    PrintConnected(conn);
    session.Start();
    foreach (var file in files)
    {
        var bar = new ConsoleProgress(Path.GetFileName(file));
        session.TransferUpdated += bar.Update;
        var result = await session.SendFileAsync(file, ct);
        session.TransferUpdated -= bar.Update;
        bar.Finish(result);
    }
    return 0;
}

static async Task<int> LanReceiveAsync(CliOptions o, CancellationToken ct)
{
    await using var lan = new LanService(o.Name, o.Encrypt);
    var incoming = new TaskCompletionSource<PeerConnection>();
    lan.IncomingConnection += c => incoming.TrySetResult(c);
    lan.Start();
    Console.WriteLine($"Widać mnie w sieci lokalnej jako „{o.Name}”. Czekam na połączenie... (Ctrl+C kończy)");
    var conn = await incoming.Task.WaitAsync(ct);
    lan.AcceptIncoming = false;
    await using var session = NewSession(conn, o);
    PrintConnected(conn);
    await RunReceiverAsync(session, o, ct);
    return 0;
}

// bench – pomiary do rozdziału 4. Uruchamiasz na obu komputerach z tym samym kodem i tymi samymi opcjami.
// Strona inicjatora wysyła losowy plik o zadanym rozmiarze kilka razy; obie strony dopisują wyniki do pliku CSV.
static async Task<int> BenchAsync(CliOptions o, CancellationToken ct)
{
    string tempDir = Path.Combine(Path.GetTempPath(), "bytesender-bench");
    Directory.CreateDirectory(tempDir);
    o.AutoAccept = true;
    o.Folder = tempDir;

    var sw = Stopwatch.StartNew();
    await using var session = await ConnectAsync(o, o.Positional[1], ct);
    var conn = session.Connection;

    // RTT: średnia z 5 pingów
    var rtts = new List<double>();
    session.PingMeasured += rtt => { lock (rtts) rtts.Add(rtt.TotalMilliseconds); };
    session.Start();
    for (int i = 0; i < 5; i++)
    {
        await session.SendPingAsync();
        await Task.Delay(200, ct);
    }
    double rttMs;
    lock (rtts) rttMs = rtts.Count > 0 ? rtts.Average() : double.NaN;

    var results = new List<TransferInfo>();
    if (conn.IsInitiator)
    {
        string file = Path.Combine(tempDir, $"bench-{o.SizeMb}MB.bin");
        if (!File.Exists(file) || new FileInfo(file).Length != o.SizeMb * 1024L * 1024)
        {
            Console.WriteLine($"Tworzę plik testowy {o.SizeMb} MB...");
            await using var fs = File.Create(file);
            var block = new byte[1 << 20];
            for (int i = 0; i < o.SizeMb; i++)
            {
                RandomNumberGenerator.Fill(block); // losowe dane – nie da się ich "oszukać" kompresją
                await fs.WriteAsync(block, ct);
            }
        }
        for (int run = 1; run <= o.Runs; run++)
        {
            var r = await session.SendFileAsync(file, ct);
            Console.WriteLine($"  przebieg {run}: {Describe(r)}");
            results.Add(r);
        }
        await Task.Delay(500, ct); // druga strona zapisuje wyniki
    }
    else
    {
        var closed = new TaskCompletionSource();
        session.Closed += _ => closed.TrySetResult();
        session.TransferUpdated += t =>
        {
            if (!t.IsFinished) return;
            lock (results) results.Add(t);
            Console.WriteLine($"  odebrano: {Describe(t)}");
            if (t.FilePath != null) try { File.Delete(t.FilePath); } catch { }
        };
        await closed.Task.WaitAsync(ct);
    }

    long retrans = conn.Channel is UdpPeerChannel udp ? udp.Retransmissions : 0;
    var ok = results.Where(r => r.State == TransferState.Completed).ToList();
    Console.WriteLine();
    Console.WriteLine($"Transport: {conn.TransportName}, szyfrowanie: {(conn.SecurityCode != null ? "tak" : "nie")}, NAT: {conn.Nat?.Type ?? "-"}");
    Console.WriteLine($"Czas nawiązania połączenia: {conn.ConnectTime.TotalMilliseconds:0} ms, RTT: {rttMs:0.0} ms");
    if (ok.Count > 0)
        Console.WriteLine($"Prędkość: średnio {ok.Average(r => r.BytesPerSecond) / 1048576:0.00} MB/s (min {ok.Min(r => r.BytesPerSecond) / 1048576:0.00}, maks {ok.Max(r => r.BytesPerSecond) / 1048576:0.00}), retransmisje UDP: {retrans}");

    // CSV – kropka dziesiętna i przecinek jako separator, żeby Excel/LibreOffice łatwo to wczytał
    bool header = !File.Exists(o.Csv);
    await using (var csv = new StreamWriter(o.Csv, append: true))
    {
        if (header)
            await csv.WriteLineAsync("data,rola,transport,szyfrowanie,nat,strata_sym_proc,czas_polaczenia_ms,rtt_ms,rozmiar_MB,przebieg,stan,czas_s,MB_na_s,retransmisje");
        int n = 0;
        foreach (var r in results)
            await csv.WriteLineAsync(string.Join(",",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), conn.IsInitiator ? "nadawca" : "odbiorca", conn.TransportName,
                conn.SecurityCode != null ? "tak" : "nie", $"\"{conn.Nat?.Type}\"", Inv(o.LossPercent),
                Inv(conn.ConnectTime.TotalMilliseconds), Inv(rttMs), Inv(r.Size / 1048576.0), ++n, r.State,
                Inv(r.Elapsed.TotalSeconds), Inv(r.BytesPerSecond / 1048576), retrans));
        if (results.Count == 0)
            await csv.WriteLineAsync(string.Join(",", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), conn.IsInitiator ? "nadawca" : "odbiorca",
                conn.TransportName, conn.SecurityCode != null ? "tak" : "nie", $"\"{conn.Nat?.Type}\"", Inv(o.LossPercent),
                Inv(conn.ConnectTime.TotalMilliseconds), Inv(rttMs), 0, 0, "tylko_polaczenie", 0, 0, retrans));
    }
    Console.WriteLine($"Wyniki dopisano do {Path.GetFullPath(o.Csv)}");
    return 0;

    static string Inv(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    static string Describe(TransferInfo r) => r.State == TransferState.Completed
        ? $"{r.Elapsed.TotalSeconds:0.00} s, {r.BytesPerSecond / 1048576:0.00} MB/s"
        : $"{r.State} {r.Error}";
}

// ======================= pomocnicze =======================

static async Task<PeerSession> ConnectAsync(CliOptions o, string code, CancellationToken ct)
{
    Console.WriteLine($"Łączę przez serwer {o.ToConnectOptions().ServerHost} z kodem {code} (transport: {o.Transport}, szyfrowanie: {(o.Encrypt ? "tak" : "nie")})...");
    var status = new Progress<string>(s => Console.WriteLine($"  {s}"));
    var conn = await Connector.ConnectAsync(code, o.ToConnectOptions(), status, ct);
    PrintConnected(conn);
    return NewSession(conn, o);
}

static PeerSession NewSession(PeerConnection conn, CliOptions o) => new(conn, o.Folder);

static void PrintConnected(PeerConnection c)
{
    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"Połączono z „{c.PeerName}” przez {c.TransportName} ({c.RemoteEndPoint}), {c.Route}, w {c.ConnectTime.TotalMilliseconds:0} ms.");
    Console.ResetColor();
    if (c.SecurityCode != null)
        Console.WriteLine($"Szyfrowanie E2E włączone. Kod bezpieczeństwa: {c.SecurityCode} – porównaj z ekranem drugiej osoby.");
    else
        Console.WriteLine("Uwaga: połączenie NIESZYFROWANE.");
    if (c.Nat != null) Console.WriteLine($"NAT: {c.Nat.Type}");
}

static void Error(string message)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine(message);
    Console.ResetColor();
}

static int PrintUsage()
{
    Console.WriteLine("""
        ByteSender CLI

        Przez serwer spotkań (internet):
          code                               nowy losowy kod połączenia
          send <kod> <plik> [plik...]        wyślij pliki osobie, która wpisze ten sam kod
          receive <kod> [--yes]              odbieraj pliki (--yes = bez pytania)
          nat                                sprawdź typ NAT
          bench <kod> [--size 100] [--runs 3] [--csv wyniki.csv] [--loss 5]
                                             pomiar czasu połączenia i prędkości (uruchom po obu stronach)

        W sieci lokalnej (bez serwera):
          lan                                pokaż urządzenia w pobliżu
          lan-send <nazwa|ip> <plik>         wyślij do urządzenia w pobliżu
          lan-receive [--yes]                czekaj na połączenie z sieci lokalnej

        Opcje:
          --server <adres>    serwer spotkań (domyślnie z ustawień aplikacji)
          --transport auto|tcp|udp
          --no-encrypt        bez szyfrowania E2E (do pomiaru narzutu szyfrowania)
          --name <nazwa>      nazwa tego urządzenia
          --folder <ścieżka>  gdzie zapisywać odebrane pliki
          --verbose           pokaż szczegóły (adresy, NAT, punching)
        """);
    return 1;
}

// Prosty parser argumentów: pozycyjne + opcje "--nazwa wartość"
sealed class CliOptions
{
    public List<string> Positional { get; } = [];
    public string? Server;
    public TransportMode Transport;
    public bool Encrypt;
    public string Name;
    public string Folder;
    public bool AutoAccept;
    public bool Verbose;
    public int SizeMb = 100;
    public int Runs = 3;
    public string Csv = "wyniki.csv";
    public double LossPercent;
    private readonly AppSettings _settings;

    public CliOptions(string[] args, AppSettings settings)
    {
        _settings = settings;
        Transport = settings.Transport;
        Encrypt = settings.Encryption;
        Name = settings.DeviceName;
        Folder = settings.DownloadFolder;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Brak wartości dla {a}");
            switch (a)
            {
                case "--server": Server = Next(); break;
                case "--transport": Transport = Enum.Parse<TransportMode>(Next(), ignoreCase: true); break;
                case "--no-encrypt": Encrypt = false; break;
                case "--encrypt": Encrypt = true; break;
                case "--name": Name = Next(); break;
                case "--folder": Folder = Next(); break;
                case "--yes" or "-y": AutoAccept = true; break;
                case "--verbose" or "-v": Verbose = true; break;
                case "--size": SizeMb = int.Parse(Next()); break;
                case "--runs": Runs = int.Parse(Next()); break;
                case "--csv": Csv = Next(); break;
                case "--loss": LossPercent = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                default: Positional.Add(a); break;
            }
        }
    }

    public ConnectOptions ToConnectOptions()
    {
        var o = _settings.ToConnectOptions();
        if (Server != null) o.ServerHost = Server;
        o.Mode = Transport;
        o.Encrypt = Encrypt;
        o.DeviceName = Name;
        o.SimulatedLoss = LossPercent / 100.0;
        return o;
    }
}

// Pasek postępu w jednej linii konsoli ("\r" wraca na początek linii)
sealed class ConsoleProgress(string name)
{
    private int _lastPercent = -1;

    public void Update(TransferInfo t)
    {
        if (t.State != TransferState.InProgress) return;
        int percent = (int)(t.Progress * 100);
        if (percent == _lastPercent) return;
        _lastPercent = percent;
        int filled = percent / 5;
        Console.Write($"\r  {name}: [{new string('#', filled)}{new string('.', 20 - filled)}] {percent,3}%  {NetUtil.FormatBytes(t.Transferred)} / {NetUtil.FormatBytes(t.Size)}  {NetUtil.FormatBytes((long)t.BytesPerSecond)}/s   ");
    }

    public void Finish(TransferInfo t)
    {
        Console.WriteLine();
        string text = t.State switch
        {
            TransferState.Completed => $"  ✓ {name}: gotowe, SHA-256 zgodny ({t.Elapsed.TotalSeconds:0.0} s, {NetUtil.FormatBytes((long)t.BytesPerSecond)}/s){(t.Direction == TransferDirection.Receive ? $" → {t.FilePath}" : "")}",
            TransferState.Rejected => $"  ✗ {name}: odrzucony przez odbiorcę",
            TransferState.Cancelled => $"  ✗ {name}: anulowany {t.Error}",
            _ => $"  ✗ {name}: błąd – {t.Error}",
        };
        Console.ForegroundColor = t.State == TransferState.Completed ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine(text);
        Console.ResetColor();
    }
}
