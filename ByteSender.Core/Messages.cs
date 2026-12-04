using System.Text.Json;
using System.Text.Json.Serialization;

namespace ByteSender.Core;

// Ładunki ramek sterujących. Zapisujemy je jako JSON (UTF-8):
//  - łatwo je podejrzeć w Wiresharku i w logach,
//  - dodanie nowego pola nie psuje starszych wersji (nieznane pola są ignorowane).
// Dane plików (FileChunk) idą binarnie – tam liczy się każdy bajt.

// Hello – przedstawienie się drugiej stronie (TCP: zaraz po połączeniu, UDP: przy dziurkowaniu NAT)
public sealed record HelloMessage(string ClientId, string Name, bool WantsEncryption, bool SeenYou = false);

// Register – klient zgłasza się do serwera spotkań (po UDP i po TCP; serwer łączy oba zgłoszenia po ClientId)
public sealed record RegisterMessage(
    string Room,              // skrót kodu połączenia (serwer nie zna samego kodu)
    string ClientId,          // losowy identyfikator tej próby połączenia
    string Name,
    string Transport,         // "udp" albo "tcp" – którą drogą przyszło to zgłoszenie
    string[] LocalUdp,        // adresy UDP w sieci lokalnej (gdyby obie strony były w tym samym LAN)
    string[] LocalTcp,        // adresy TCP w sieci lokalnej
    string? StunUdp,          // publiczny adres UDP odczytany ze STUN
    bool Ready);              // true = klient zebrał już wszystkie swoje adresy, można go parować

// PeerInfo – serwer przekazuje adresy drugiej osoby
public sealed record PeerInfoMessage(
    string PeerClientId,
    string PeerName,
    string[] PeerUdpEndpoints, // kandydaci UDP: publiczny (widziany przez serwer), ze STUN, lokalne
    string[] PeerTcpEndpoints, // kandydaci TCP
    bool IsInitiator,          // kto wybiera połączenie (TCP/UDP) – serwer ustala to na sztywno
    string? YourUdpEndpoint,   // jak serwer widzi nas (UDP)
    string? YourTcpEndpoint);  // jak serwer widzi nas (TCP)

// ProbeRequest / ProbeReply – wykrywanie typu NAT (podobnie jak w STUN)
public sealed record ProbeRequestMessage(bool ReplyFromOtherPort);
public sealed record ProbeReplyMessage(string Observed, bool FromOtherPort);

// Error – komunikat błędu do pokazania użytkownikowi
public sealed record ErrorMessage(string Message);

// LanAnnounce – rozgłoszenie w trybie "W pobliżu"
public sealed record LanAnnounceMessage(string ClientId, string Name, int TcpPort);

// FileOffer – propozycja przesłania pliku. SHA-256 przychodzi dopiero w FileDone,
// bo liczymy go w trakcie wysyłania (nie trzeba czytać pliku dwa razy).
public sealed record FileOfferInfo(uint TransferId, string Name, long Size);

public sealed record FileDoneMessage(uint TransferId, string Sha256);

public static class Json
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static byte[] ToBytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    // Dane z sieci – przy błędzie zwracamy null zamiast rzucać wyjątek
    public static T? FromBytes<T>(byte[] data) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(data, Options); }
        catch (JsonException) { return null; }
    }

    public static Frame ToFrame<T>(FrameType type, T value) => new() { Type = type, Payload = ToBytes(value) };
}
