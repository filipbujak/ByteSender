using System.Buffers.Binary;

namespace ByteSender.Core
{
    public class Frame
    {
        public FrameType Type { get; set; }
        public byte Flags { get; set; }
        public uint Sequence { get; set; }
        public byte[] Payload { get; set; } = [];
        public byte[] ToBytes() //robienie bajtow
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
            Payload.CopyTo(buffer, Protocol.HeaderSize );
            
            return buffer;


        }
        public static bool TryParse(byte[] data, out Frame? frame)
        {
            frame = null;   // ustawiamy na start, żeby każde "return false" było poprawne

            if (data.Length < Protocol.HeaderSize)
                return false;

            ushort signature = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(0));
            if (signature != Protocol.Signature) //podpis
            {
                return false;
            }
            if (data[2]!=Protocol.Version) // wersja
            {
                return false;
            }

            if(Enum.IsDefined((FrameType)data[3])     // → true albo false != true)
            {
                return false;
            }

            uint PayloadLength = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(9)); //payload i sprawdzanie dlugosci ramki

            if (data.Length != Protocol.HeaderSize+PayloadLength || PayloadLength>Protocol.MaxPayloadSize)
            {
                return false;
            }
            frame = new Frame
            {
                Type = (FrameType)data[3],
                Flags = data[4],
                Sequence = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(5)),
                Payload = data[Protocol.HeaderSize..],
            };
            return true;
        }

    }
}


