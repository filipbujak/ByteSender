using System.Net;
using System.Net.Sockets;
using ByteSender.Core;
 
// ByteSender CLI – najprostszy sposób, żeby sprawdzić, że transfer działa.
// Użycie:
//   odbiorca:  dotnet run --project ByteSender.Cli -- receive [port] [folder]
//   nadawca:   dotnet run --project ByteSender.Cli -- send <ip_odbiorcy> <plik> [port]
// Na razie to połączenie bezpośrednie w sieci lokalnej (bez serwera spotkań i bez NAT).
 
if (args.Length == 0)
{
    PrintUsage();
    return 1;
}

// args[0] to polecenie, reszta to jego parametry
switch (args[0].ToLowerInvariant())
{
    case "receive": return await ReceiveCommand(args);
    case "send": return await SendCommand(args);
    default:
        PrintUsage();
        return 1;
}

// ---------------- ODBIERANIE ----------------
static async Task<int> ReceiveCommand(string[] args)
{
    int port = args.Length > 1 ? int.Parse(args[1]) : Protocol.DefaultTcpPort;
    string folder = args.Length > 2
        ? args[2]
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ByteSender");

    // TcpListener "nasłuchuje" na porcie. IPAddress.Any = przyjmujemy połączenia z każdej karty sieciowej
    var listener = new TcpListener(IPAddress.Any, port);
    listener.Start();
    Console.WriteLine($"Czekam na nadawcę na porcie {port}... (pliki trafią do: {folder})");

    TcpClient client = await listener.AcceptTcpClientAsync(); // tu program stoi, aż ktoś się połączy
    listener.Stop(); // na razie obsługujemy jednego nadawcę, więc przestajemy nasłuchiwać
    Console.WriteLine($"Połączono z {client.Client.RemoteEndPoint}");

    await using var conn = new TcpFrameConnection(client);

    ConsoleProgress? progress = null;
    string? saved = await FileReceiver.ReceiveAsync(conn, folder,
        accept: offer =>
        {
            // Ta funkcja zostanie wywołana, gdy przyjdzie FileOffer – pytamy użytkownika
            Console.Write($"Przyjąć plik \"{offer.Name}\" ({ConsoleProgress.Format(offer.Size)})? [t/n] ");
            bool yes = Console.ReadLine()?.Trim().ToLowerInvariant() == "t";
            if (yes) progress = new ConsoleProgress(offer.Size);
            return yes;
        },
        // Progress tworzymy dopiero po akceptacji, bo wtedy znamy rozmiar; dlatego przekazujemy "pośrednika"
        progress: new LambdaProgress(bytes => progress?.Report(bytes)));

    Console.WriteLine();
    if (saved is null)
    {
        Console.WriteLine("Plik nie został zapisany (odrzucony albo uszkodzony).");
        return 1;
    }
    Console.WriteLine($"Zapisano i zweryfikowano SHA-256: {saved}");
    return 0;
}

// ---------------- WYSYŁANIE ----------------
static async Task<int> SendCommand(string[] args)
{
    if (args.Length < 3)
    {
        PrintUsage();
        return 1;
    }
    string host = args[1];
    string file = args[2];
    int port = args.Length > 3 ? int.Parse(args[3]) : Protocol.DefaultTcpPort;

    if (!File.Exists(file))
    {
        Console.WriteLine($"Nie ma takiego pliku: {file}");
        return 1;
    }

    Console.WriteLine($"Łączę z {host}:{port}...");
    await using var conn = await TcpFrameConnection.ConnectAsync(host, port);
    Console.WriteLine("Połączono. Czekam, aż odbiorca zaakceptuje plik...");

    bool ok = await FileSender.SendAsync(conn, file, new ConsoleProgress(new FileInfo(file).Length));

    Console.WriteLine();
    Console.WriteLine(ok ? "Gotowe – odbiorca potwierdził poprawny skrót SHA-256." : "Transfer nieudany albo odrzucony.");
    return ok ? 0 : 1;
}

static void PrintUsage()
{
    Console.WriteLine("ByteSender CLI");
    Console.WriteLine("  receive [port] [folder]        – czekaj na plik");
    Console.WriteLine("  send <ip> <plik> [port]        – wyślij plik do odbiorcy");
}

// Pasek postępu w konsoli. "\r" cofa kursor na początek linii, więc nadpisujemy tę samą linię.
// Implementujemy IProgress sami (zamiast klasy Progress<T>), bo Progress<T> wypisuje z innego wątku
// i linie potrafią się wtedy pomieszać.
sealed class ConsoleProgress(long total) : IProgress<long>
{
    private int _lastPercent = -1;

    public void Report(long done)
    {
        int percent = total == 0 ? 100 : (int)(done * 100 / total);
        if (percent == _lastPercent) return; // nie odświeżamy ekranu przy każdym kawałku – tylko co 1%
        _lastPercent = percent;
        Console.Write($"\r{percent,3}%  {Format(done)} / {Format(total)}   ");
    }

    public static string Format(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes} B",
    };
}

// Mała pomocnicza klasa: zamienia zwykłą funkcję (lambdę) w IProgress
sealed class LambdaProgress(Action<long> action) : IProgress<long>
{
    public void Report(long value) => action(value);
}
