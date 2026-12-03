using System.Buffers.Binary;
using System.Net.Sockets;

namespace ByteSender.Core;

// Połączenie TCP, które wysyła i odbiera całe ramki (Frame).
// TCP to strumień bajtów, więc granice ramek wyznaczamy z nagłówka:
// najpierw czytamy 13 bajtów nagłówka, z niego bierzemy długość ładunku i doczytujemy resztę.
public sealed class TcpFrameConnection : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1); // żeby dwie ramki nie wymieszały się przy wysyłaniu

    public TcpFrameConnection(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
    }

    public static async Task<TcpFrameConnection> ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        var client = new TcpClient();
        await client.ConnectAsync(host, port, ct);
        return new TcpFrameConnection(client);
    }

    public async Task SendAsync(Frame frame, CancellationToken ct = default)
    {
        byte[] bytes = frame.ToBytes();
        await _sendLock.WaitAsync(ct);
        try { await _stream.WriteAsync(bytes, ct); }
        finally { _sendLock.Release(); }
    }

    // Zwraca null, gdy druga strona zamknęła połączenie
    public async Task<Frame?> ReceiveAsync(CancellationToken ct = default)
    {
        byte[] header = new byte[Protocol.HeaderSize];
        try { await _stream.ReadExactlyAsync(header, ct); }
        catch (EndOfStreamException) { return null; }

        // Długość sprawdzamy PRZED alokacją, żeby nikt nie zapchał nam pamięci fałszywym nagłówkiem
        uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(9));
        if (length > Protocol.MaxPayloadSize)
            throw new InvalidDataException($"Ramka za duża: {length} B");

        byte[] data = new byte[Protocol.HeaderSize + length];
        header.CopyTo(data, 0);
        await _stream.ReadExactlyAsync(data.AsMemory(Protocol.HeaderSize), ct);

        if (!Frame.TryParse(data, out var frame))
            throw new InvalidDataException("Niepoprawna ramka");
        return frame;
    }

    public ValueTask DisposeAsync()
    {
        _stream.Dispose();
        _client.Dispose();
        _sendLock.Dispose();
        return ValueTask.CompletedTask;
    }
}