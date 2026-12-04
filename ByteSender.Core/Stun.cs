using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;

namespace ByteSender.Core;

// Minimalny klient STUN (RFC 8489, dawniej RFC 5389) – tylko zapytanie "Binding".
// Pytamy publiczny serwer STUN: "z jakiego adresu i portu widzisz mój pakiet?".
// Po co, skoro nasz serwer spotkań też to mówi? Gdy komputer jest w tej samej sieci co nasz serwer
// (np. serwer stoi w domu), nasz serwer widzi tylko adres lokalny 192.168.x.x.
// Serwer STUN jest w internecie, więc zawsze widzi prawdziwy adres publiczny.
//
// Zapytanie (20 B): typ 0x0001 | długość 0 | magic cookie 0x2112A442 | 12 B identyfikatora transakcji
// Odpowiedź: typ 0x0101 + atrybuty; XOR-MAPPED-ADDRESS (0x0020) to nasz adres "zamaskowany" XOR-em z cookie.
public static class Stun
{
    public const uint MagicCookie = 0x2112A442;
    private const ushort BindingRequest = 0x0001;
    private const ushort BindingResponse = 0x0101;
    private const ushort AttrMappedAddress = 0x0001;
    private const ushort AttrXorMappedAddress = 0x0020;

    public static byte[] CreateRequest(out byte[] transactionId)
    {
        var request = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(request, BindingRequest);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4), MagicCookie);
        transactionId = RandomNumberGenerator.GetBytes(12);
        transactionId.CopyTo(request, 8);
        return request;
    }

    // Czy pakiet wygląda na odpowiedź STUN? (żeby odróżnić go od naszych ramek "BS")
    public static bool IsResponse(ReadOnlySpan<byte> packet) =>
        packet.Length >= 20
        && BinaryPrimitives.ReadUInt16BigEndian(packet) == BindingResponse
        && BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) == MagicCookie;

    // Wyciąga nasz publiczny adres z odpowiedzi. null = to nie ta odpowiedź albo zły format.
    public static IPEndPoint? ParseResponse(ReadOnlySpan<byte> packet, byte[] transactionId)
    {
        if (!IsResponse(packet) || !packet.Slice(8, 12).SequenceEqual(transactionId))
            return null;

        int length = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        int end = Math.Min(packet.Length, 20 + length);
        int pos = 20;
        IPEndPoint? mapped = null;

        while (pos + 4 <= end)
        {
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet[pos..]);
            ushort attrLength = BinaryPrimitives.ReadUInt16BigEndian(packet[(pos + 2)..]);
            if (pos + 4 + attrLength > end) break;
            var value = packet.Slice(pos + 4, attrLength);

            // value: [0][rodzina: 1 = IPv4][port 2 B][adres 4 B]
            if (attrLength >= 8 && value[1] == 0x01)
            {
                if (type == AttrXorMappedAddress)
                {
                    int port = BinaryPrimitives.ReadUInt16BigEndian(value[2..]) ^ (int)(MagicCookie >> 16);
                    Span<byte> cookie = stackalloc byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(cookie, MagicCookie);
                    var address = new byte[4];
                    for (int i = 0; i < 4; i++)
                        address[i] = (byte)(value[4 + i] ^ cookie[i]);
                    return new IPEndPoint(new IPAddress(address), port);
                }

                if (type == AttrMappedAddress) // starsze serwery (RFC 3489) podają adres bez XOR
                    mapped = new IPEndPoint(new IPAddress(value.Slice(4, 4)), BinaryPrimitives.ReadUInt16BigEndian(value[2..]));
            }

            pos += 4 + ((attrLength + 3) & ~3); // atrybuty są wyrównane do 4 bajtów
        }

        return mapped;
    }

    // "stun.l.google.com:19302" -> adres IPv4 + port
    public static async Task<IPEndPoint?> ResolveAsync(string server, CancellationToken ct)
    {
        try
        {
            string host = server;
            int port = 3478;
            int colon = server.LastIndexOf(':');
            if (colon > 0 && int.TryParse(server[(colon + 1)..], out int p))
            {
                host = server[..colon];
                port = p;
            }
            var ip = await NetUtil.ResolveIPv4Async(host, ct).WaitAsync(TimeSpan.FromSeconds(2), ct);
            return new IPEndPoint(ip, port);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
