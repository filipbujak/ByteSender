using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace ByteSender.Core;

// Połączenie TCP, które wysyła i odbiera całe ramki (Frame).
// TCP to strumień bajtów, więc granice ramek wyznaczamy z nagłówka:
// najpierw czytamy 13 bajtów nagłówka, z niego bierzemy długość ładunku i doczytujemy resztę.
//
// TCP sam dba o kolejność i retransmisje, więc numer sekwencji służy tu tylko:
//  - jako nonce dla AES-GCM,
//  - do wykrycia błędu (ramka "znikąd" albo powtórzona = ktoś miesza w połączeniu).
public sealed class TcpFrameConnection : IFrameChannel
{
    // 64 KB: nagłówek (13 B) to pomijalny narzut, a pasek postępu nadal przesuwa się płynnie
    public const int ChunkPayloadSize = 64 * 1024;

    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1); // żeby dwie ramki nie wymieszały się przy wysyłaniu
    private uint _sendSequence;
    private uint _receiveSequence;
    private FrameCipher? _cipher;

    public string TransportName => "TCP";
    public IPEndPoint RemoteEndPoint { get; }
    public int MaxPayloadSize => ChunkPayloadSize + 64;
    public bool IsEncrypted => _cipher != null;

    public TcpFrameConnection(Socket socket)
    {
        _socket = socket;
        _socket.NoDelay = true;
        _stream = new NetworkStream(socket, ownsSocket: true);
        RemoteEndPoint = NetUtil.Normalize((IPEndPoint)socket.RemoteEndPoint!);
    }

    public TcpFrameConnection(TcpClient client) : this(client.Client) { }

    public static async Task<TcpFrameConnection> ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        var ip = await NetUtil.ResolveIPv4Async(host, ct);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(ip, port), ct);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        return new TcpFrameConnection(socket);
    }

    public void EnableEncryption(SessionKeys keys) => _cipher = new FrameCipher(keys);

    public async Task SendAsync(Frame frame, CancellationToken ct = default)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            frame.Sequence = ++_sendSequence;  // numer nadajemy pod blokadą – kolejność numerów = kolejność w strumieniu
            _cipher?.Seal(frame);
            await _stream.WriteAsync(frame.ToBytes(), ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // Zwraca null, gdy druga strona zamknęła połączenie
    public async Task<Frame?> ReceiveAsync(CancellationToken ct = default)
    {
        byte[] header = new byte[Protocol.HeaderSize];
        try
        {
            await _stream.ReadExactlyAsync(header, ct);
        }
        catch (EndOfStreamException)
        {
            return null;
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            return null; // połączenie zerwane (np. reset) – dla wyższej warstwy to też koniec
        }

        // Długość sprawdzamy PRZED alokacją, żeby nikt nie zapchał nam pamięci fałszywym nagłówkiem
        uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(9));
        if (length > Protocol.MaxPayloadSize)
            throw new InvalidDataException($"Ramka za duża: {length} B");

        byte[] data = new byte[Protocol.HeaderSize + length];
        header.CopyTo(data, 0);
        await _stream.ReadExactlyAsync(data.AsMemory(Protocol.HeaderSize), ct);

        if (!Frame.TryParse(data, out var frame))
            throw new InvalidDataException("Niepoprawna ramka");

        if (frame!.Sequence != ++_receiveSequence)
            throw new InvalidDataException($"Zły numer ramki: oczekiwano {_receiveSequence}, przyszedł {frame.Sequence}");

        if (_cipher != null)
        {
            // Po włączeniu szyfrowania każda ramka MUSI być zaszyfrowana i poprawnie uwierzytelniona
            if (!_cipher.TryOpen(frame))
                throw new InvalidDataException("Ramka nie przeszła weryfikacji AES-GCM (podrobiona albo uszkodzona)");
        }
        else if (frame.IsEncrypted)
        {
            throw new InvalidDataException("Zaszyfrowana ramka przed wymianą kluczy");
        }

        return frame;
    }

    public ValueTask DisposeAsync()
    {
        try { _socket.Shutdown(SocketShutdown.Both); } catch { }
        _stream.Dispose();
        _cipher?.Dispose();
        return ValueTask.CompletedTask;
    }
}
