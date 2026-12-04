using System.Buffers.Binary;

namespace ByteSender.Core;

// Ramka – podstawowa jednostka protokołu ByteSender, taka sama dla TCP i UDP.
//
// Nagłówek (13 bajtów, big-endian):
//   0–1  sygnatura "BS" (0x4253)
//   2    wersja protokołu
//   3    typ ramki (FrameType)
//   4    flagi (bit 0 = ładunek zaszyfrowany)
//   5–8  numer sekwencji (kolejny numer ramki w danym kierunku)
//   9–12 długość ładunku
// Potem ładunek (Payload).
public class Frame
{
    public FrameType Type { get; set; }
    public byte Flags { get; set; }
    public uint Sequence { get; set; }
    public byte[] Payload { get; set; } = [];

    public bool IsEncrypted => (Flags & Protocol.FlagEncrypted) != 0;

    public byte[] ToBytes() // zamiana obiektu na bajty do wysłania
    {
        if (Payload.Length > Protocol.MaxPayloadSize)
            throw new InvalidOperationException($"Ładunek ma {Payload.Length} B, a maksimum to {Protocol.MaxPayloadSize} B");

        byte[] buffer = new byte[Protocol.HeaderSize + Payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(0), Protocol.Signature); // pozycje 0–1
        buffer[2] = Protocol.Version;
        buffer[3] = (byte)Type;
        buffer[4] = Flags;
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(5), Sequence);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(9), (uint)Payload.Length);
        Payload.CopyTo(buffer, Protocol.HeaderSize);

        return buffer;
    }

    // Bajty -> ramka. Dane z sieci mogą być dowolne, więc sprawdzamy wszystko po kolei
    // i przy pierwszym problemie zwracamy false (bez wyjątków – to normalna sytuacja w sieci).
    public static bool TryParse(byte[] data, out Frame? frame) => TryParse(data.AsSpan(), out frame);

    public static bool TryParse(ReadOnlySpan<byte> data, out Frame? frame)
    {
        frame = null;   // ustawiamy na start, żeby każde "return false" było poprawne

        if (data.Length < Protocol.HeaderSize)
            return false;

        ushort signature = BinaryPrimitives.ReadUInt16BigEndian(data);
        if (signature != Protocol.Signature) // podpis "BS"
            return false;

        if (data[2] != Protocol.Version) // wersja
            return false;

        if (!Enum.IsDefined((FrameType)data[3])) // nieznany typ ramki -> odrzucamy
            return false;

        uint payloadLength = BinaryPrimitives.ReadUInt32BigEndian(data[9..]); // długość ładunku

        // Długość z nagłówka musi dokładnie zgadzać się z liczbą bajtów, które przyszły
        if (payloadLength > Protocol.MaxPayloadSize
            || data.Length != Protocol.HeaderSize + payloadLength)
            return false;

        frame = new Frame
        {
            Type = (FrameType)data[3],
            Flags = data[4],
            Sequence = BinaryPrimitives.ReadUInt32BigEndian(data[5..]),
            Payload = data[Protocol.HeaderSize..].ToArray(),
        };
        return true;
    }

    public override string ToString() => $"{Type} #{Sequence} ({Payload.Length} B{(IsEncrypted ? ", szyfr." : "")})";
}
