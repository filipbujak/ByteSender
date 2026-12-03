using System.Security.Cryptography;

namespace ByteSender.Core;

// Strona WYSYŁAJĄCA. Przebieg (ten sam co w rozdziale 2 pracy):
//   1. FileOffer  ->   (nazwa, rozmiar, SHA-256)
//   2.            <-   FileAccept albo FileReject
//   3. FileChunk  ->   kawałki po 64 KB, numerowane w polu Sequence
//   4. FileDone   ->   "to już wszystko"
//   5.            <-   FileResult (1 = skrót się zgadza, 0 = plik uszkodzony)
public static class FileSender
{
    // 64 KB: na tyle duże, żeby nagłówek (13 B) był pomijalnym narzutem,
    // na tyle małe, żeby pasek postępu ładnie się przesuwał i nie trzymać dużo w pamięci.
    public const int ChunkSize = 64 * 1024;

    // Zwraca true, gdy odbiorca potwierdził, że plik doszedł cały i poprawny.
    // IProgress<long> pozwala później podpiąć pasek postępu (CLI albo Avalonia) bez zmiany tej klasy.
    public static async Task<bool> SendAsync(TcpFrameConnection conn, string path,
        IProgress<long>? progress = null, CancellationToken ct = default)
    {
        var info = new FileInfo(path);

        // Liczymy SHA-256 całego pliku PRZED wysłaniem, żeby podać go w ofercie.
        // Kosztuje to jedno dodatkowe przeczytanie pliku, ale protokół jest dzięki temu prosty.
        string hash;
        await using (var fs = File.OpenRead(path))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));

        // 1. Oferta
        var offer = new FileOfferInfo(info.Name, info.Length, hash);
        await conn.SendAsync(new Frame { Type = FrameType.FileOffer, Payload = offer.ToBytes() }, ct);

        // 2. Czekamy na odpowiedź. Wszystko inne niż FileAccept (także zerwane połączenie = null) to "nie".
        Frame? answer = await conn.ReceiveAsync(ct);
        if (answer?.Type != FrameType.FileAccept)
            return false;

        // 3. Kawałki
        byte[] buffer = new byte[ChunkSize];
        uint seq = 0;
        long sent = 0;
        await using (var fs = File.OpenRead(path))
        {
            int read;
            // ReadAsync zwraca 0 dopiero na końcu pliku; ostatni kawałek zwykle jest krótszy niż 64 KB
            while ((read = await fs.ReadAsync(buffer, ct)) > 0)
            {
                await conn.SendAsync(new Frame
                {
                    Type = FrameType.FileChunk,
                    Sequence = seq++,          // numer kawałka: odbiorca sprawdzi, czy żaden nie zginął
                    Payload = buffer[..read],  // tylko faktycznie przeczytane bajty
                }, ct);

                sent += read;
                progress?.Report(sent);
            }
        }

        // 4. Koniec danych
        await conn.SendAsync(new Frame { Type = FrameType.FileDone, Sequence = seq }, ct);

        // 5. Wynik weryfikacji po stronie odbiorcy
        Frame? result = await conn.ReceiveAsync(ct);
        return result?.Type == FrameType.FileResult
            && result.Payload.Length == 1
            && result.Payload[0] == 1;
    }
}
