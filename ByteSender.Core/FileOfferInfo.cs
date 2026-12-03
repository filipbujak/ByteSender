using System.Text.Json;

namespace ByteSender.Core;

// Opis pliku, który nadawca proponuje wysłać (ładunek ramki FileOffer).
// "record" to krótka klasa na same dane: kompilator sam tworzy konstruktor i właściwości.
// Zapisujemy go jako JSON, bo to czytelne, łatwe do debugowania i łatwe do rozbudowy
// (np. później dopiszemy kilka plików naraz albo datę modyfikacji).
public sealed record FileOfferInfo(string Name, long Size, string Sha256)
{
    // Obiekt -> bajty JSON (UTF-8), gotowe do włożenia w Payload ramki
    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this);

    // Bajty -> obiekt. Dane przychodzą z sieci, więc nie ufamy im:
    // przy zepsutym JSON-ie zwracamy null zamiast wywalać program wyjątkiem.
    public static FileOfferInfo? FromBytes(byte[] data)
    {
        try { return JsonSerializer.Deserialize<FileOfferInfo>(data); }
        catch (JsonException) { return null; }
    }
}