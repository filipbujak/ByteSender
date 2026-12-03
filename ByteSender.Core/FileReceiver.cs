using System.Security.Cryptography;

namespace ByteSender.Core;

// Strona ODBIERAJĄCA. Lustrzane odbicie FileSender.
// Zasada: wszystko, co przychodzi z sieci, sprawdzamy (nazwę, rozmiar, kolejność, skrót).
public static class FileReceiver
{
    // accept: funkcja, która decyduje, czy przyjąć plik (CLI zapyta użytkownika "t/n", GUI pokaże okienko).
    // Zwraca ścieżkę zapisanego pliku albo null, gdy plik odrzucono / był uszkodzony / nadawca anulował.
    public static async Task<string?> ReceiveAsync(TcpFrameConnection conn, string targetDir,
        Func<FileOfferInfo, bool> accept, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        // 1. Pierwsza ramka musi być ofertą
        Frame? first = await conn.ReceiveAsync(ct);
        if (first?.Type != FrameType.FileOffer)
            return null;

        FileOfferInfo? offer = FileOfferInfo.FromBytes(first.Payload);
        if (offer is null || offer.Size < 0 || string.IsNullOrEmpty(offer.Sha256))
            return null;

        // 2. Pytamy użytkownika
        if (!accept(offer))
        {
            await conn.SendAsync(new Frame { Type = FrameType.FileReject }, ct);
            return null;
        }

        // BEZPIECZEŃSTWO: nadawca mógłby przysłać nazwę "..\..\Windows\cos.exe".
        // Path.GetFileName zostawia samą nazwę pliku, bez katalogów, więc zapis zawsze ląduje w targetDir.
        string safeName = Path.GetFileName(offer.Name);
        if (string.IsNullOrWhiteSpace(safeName))
            safeName = "plik.bin";

        Directory.CreateDirectory(targetDir);
        string finalPath = UniquePath(Path.Combine(targetDir, safeName));
        // Piszemy najpierw do ".part"; dopiero po pozytywnej weryfikacji zmieniamy nazwę.
        // Dzięki temu w folderze nigdy nie zostaje "prawdziwie wyglądający", a uszkodzony plik.
        string tempPath = finalPath + ".part";

        await conn.SendAsync(new Frame { Type = FrameType.FileAccept }, ct);

        // IncrementalHash liczy SHA-256 "w locie", kawałek po kawałku, bez czytania pliku drugi raz
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long received = 0;
        uint expectedSeq = 0;

        try
        {
            await using (var fs = File.Create(tempPath))
            {
                while (true)
                {
                    // null = druga strona rozłączyła się w środku transferu
                    Frame f = await conn.ReceiveAsync(ct)
                        ?? throw new IOException("Połączenie zerwane w trakcie transferu");

                    if (f.Type == FrameType.FileChunk)
                    {
                        // Po TCP kolejność jest gwarantowana, ale sprawdzamy i tak:
                        // ten sam kod przyda się później przy UDP, gdzie pakiety mogą się gubić.
                        if (f.Sequence != expectedSeq)
                            throw new InvalidDataException($"Oczekiwano kawałka {expectedSeq}, przyszedł {f.Sequence}");
                        expectedSeq++;

                        received += f.Payload.Length;
                        // Nie pozwalamy nadawcy zapchać dysku większą ilością danych, niż zapowiedział
                        if (received > offer.Size)
                            throw new InvalidDataException("Nadawca przysłał więcej danych niż w ofercie");

                        await fs.WriteAsync(f.Payload, ct);
                        hasher.AppendData(f.Payload);
                        progress?.Report(received);
                    }
                    else if (f.Type == FrameType.FileDone)
                    {
                        break;
                    }
                    else if (f.Type == FrameType.FileCancel)
                    {
                        throw new OperationCanceledException("Nadawca anulował transfer");
                    }
                    else
                    {
                        throw new InvalidDataException($"Nieoczekiwana ramka {f.Type} w trakcie transferu");
                    }
                }
            } // tu plik .part zostaje zamknięty, więc można go potem przenieść albo usunąć

            // 3. Weryfikacja: rozmiar i skrót muszą się zgadzać z ofertą
            string hash = Convert.ToHexString(hasher.GetHashAndReset());
            bool ok = received == offer.Size
                && string.Equals(hash, offer.Sha256, StringComparison.OrdinalIgnoreCase);

            await conn.SendAsync(new Frame { Type = FrameType.FileResult, Payload = [ok ? (byte)1 : (byte)0] }, ct);

            if (!ok)
            {
                File.Delete(tempPath);
                return null;
            }

            File.Move(tempPath, finalPath);
            return finalPath;
        }
        catch
        {
            // Cokolwiek poszło nie tak: sprzątamy niedokończony plik i przekazujemy błąd wyżej
            if (File.Exists(tempPath))
                File.Delete(tempPath);
            throw;
        }
    }

    // Jeśli "raport.pdf" już istnieje, zapisujemy jako "raport (1).pdf", "raport (2).pdf"...
    // zamiast nadpisywać plik użytkownika.
    private static string UniquePath(string path)
    {
        if (!File.Exists(path))
            return path;

        string dir = Path.GetDirectoryName(path)!;
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate))
                return candidate;
        }
    }
}
