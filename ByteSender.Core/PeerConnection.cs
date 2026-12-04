using System.Net;

namespace ByteSender.Core;

// Wynik nawiązywania połączenia: gotowy kanał + informacje do pokazania w interfejsie i w pomiarach.
public sealed class PeerConnection : IAsyncDisposable
{
    public required IFrameChannel Channel { get; init; }
    public required string PeerName { get; init; }
    public required bool IsInitiator { get; init; }
    public string? SecurityCode { get; init; }       // null = bez szyfrowania
    public required string Route { get; init; }       // np. "internet (hole punching)", "sieć lokalna"
    public NatReport? Nat { get; init; }
    public TimeSpan ConnectTime { get; init; }         // od kliknięcia "Połącz" do gotowego kanału
    public string PairingSecret { get; init; } = "";

    public string TransportName => Channel.TransportName;
    public IPEndPoint RemoteEndPoint => Channel.RemoteEndPoint;

    public ValueTask DisposeAsync() => Channel.DisposeAsync();
}

// Wspólne kroki po zestawieniu kanału – identyczne dla trybu z serwerem i trybu "W pobliżu".
public static class SessionSetup
{
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);

    // TCP: zaraz po połączeniu obie strony wysyłają Hello i czekają na Hello drugiej strony
    public static async Task<HelloMessage> ExchangeHelloAsync(TcpFrameConnection conn, HelloMessage mine, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HelloTimeout);

        await conn.SendAsync(Json.ToFrame(FrameType.Hello, mine), timeout.Token);
        var frame = await conn.ReceiveAsync(timeout.Token);
        if (frame?.Type != FrameType.Hello)
            throw new InvalidDataException("Druga strona nie przedstawiła się (brak Hello)");
        return Json.FromBytes<HelloMessage>(frame.Payload)
               ?? throw new InvalidDataException("Niepoprawne Hello");
    }

    // Wymiana kluczy ECDH na wybranym kanale. Zwraca kod bezpieczeństwa albo null, gdy szyfrowanie wyłączone.
    // Szyfrujemy, jeśli KTÓRAKOLWIEK strona tego chce – obie liczą to tak samo z ramek Hello.
    public static async Task<string?> SecureAsync(IFrameChannel channel, bool encrypt, string pairingSecret, CancellationToken ct)
    {
        if (!encrypt)
            return null;

        using var kx = new KeyExchange();
        await channel.SendAsync(new Frame { Type = FrameType.KeyExchange, Payload = kx.PublicKey }, ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var frame = await channel.ReceiveAsync(timeout.Token);
        if (frame?.Type != FrameType.KeyExchange)
            throw new InvalidDataException("Druga strona nie wysłała klucza (KeyExchange)");

        var keys = kx.Derive(frame.Payload, pairingSecret);
        channel.EnableEncryption(keys);
        Log.Ok($"Szyfrowanie E2E włączone (ECDH P-256 + AES-256-GCM). Kod bezpieczeństwa: {keys.SecurityCode}");
        return keys.SecurityCode;
    }
}
