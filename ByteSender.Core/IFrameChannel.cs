using System.Net;

namespace ByteSender.Core;

// Wspólny interfejs dla połączenia TCP i niezawodnego UDP.
// Wyższe warstwy (sesja, przesyłanie plików) nie muszą wiedzieć, którym transportem idą dane –
// dzięki temu ten sam kod przesyłania plików działa po TCP i po UDP, a porównanie w rozdziale 4 jest uczciwe.
//
// Gwarancje kanału: ramki docierają w całości, bez duplikatów i w kolejności wysłania.
// Kanał sam nadaje numery sekwencji i (po EnableEncryption) szyfruje ramki.
public interface IFrameChannel : IAsyncDisposable
{
    string TransportName { get; }      // "TCP" albo "UDP"
    IPEndPoint RemoteEndPoint { get; }
    int MaxPayloadSize { get; }        // największy ładunek jednej ramki (bez narzutu szyfrowania)
    bool IsEncrypted { get; }

    Task SendAsync(Frame frame, CancellationToken ct = default);

    // Zwraca null, gdy druga strona zamknęła połączenie
    Task<Frame?> ReceiveAsync(CancellationToken ct = default);

    void EnableEncryption(SessionKeys keys);
}
