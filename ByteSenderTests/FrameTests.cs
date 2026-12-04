using ByteSender.Core;

namespace ByteSenderTests
{
    public class FrameTests
    {
        // Pomocnicza metoda – tworzy poprawną ramkę, żeby nie powtarzać tego w każdym teście
        private static Frame PrzykladowaRamka() => new Frame
        {
            Type = FrameType.FileChunk,
            Flags = 3,
            Sequence = 1234,
            Payload = new byte[] { 10, 20, 30, 40 },
        };

        //  Poprawne dane 

        [Fact]
        public void ToBytes_ThenTryParse_GivesSameFrame()
        {
            // Arrange
            var oryginal = PrzykladowaRamka();

            // Act
            byte[] bajty = oryginal.ToBytes();
            bool ok = Frame.TryParse(bajty, out var odczytana);

            // Assert
            Assert.True(ok);
            Assert.Equal(oryginal.Type, odczytana!.Type);
            Assert.Equal(oryginal.Flags, odczytana.Flags);
            Assert.Equal(oryginal.Sequence, odczytana.Sequence);
            Assert.Equal(oryginal.Payload, odczytana.Payload);
        }

        [Fact]
        public void ToBytes_EmptyPayload_GivesOnlyHeader()
        {
            var ramka = new Frame { Type = FrameType.Ping };   // Payload domyślnie pusty

            byte[] bajty = ramka.ToBytes();

            Assert.Equal(Protocol.HeaderSize, bajty.Length);
        }

        [Fact]
        public void TryParse_EmptyPayload_Works()
        {
            byte[] bajty = new Frame { Type = FrameType.Ping }.ToBytes();

            bool ok = Frame.TryParse(bajty, out var odczytana);

            Assert.True(ok);
            Assert.Empty(odczytana!.Payload);
        }

        [Theory]
        [InlineData(FrameType.Hello)]
        [InlineData(FrameType.Ack)]
        [InlineData(FrameType.KeyExchange)]
        [InlineData(FrameType.FileOffer)]
        [InlineData(FrameType.FileResult)]
        public void ToBytes_ThenTryParse_KeepsEveryType(FrameType typ)
        {
            byte[] bajty = new Frame { Type = typ }.ToBytes();

            Frame.TryParse(bajty, out var odczytana);

            Assert.Equal(typ, odczytana!.Type);
        }

        [Fact]
        public void ToBytes_WritesSignatureBS()
        {
            byte[] bajty = PrzykladowaRamka().ToBytes();

            Assert.Equal((byte)'B', bajty[0]);
            Assert.Equal((byte)'S', bajty[1]);
        }

        //  Błędne dane z sieci TryParse zwraca false 

        [Fact]
        public void TryParse_TooShortData_ReturnsFalse()
        {
            byte[] dane = new byte[5];

            bool ok = Frame.TryParse(dane, out var ramka);

            Assert.False(ok);
            Assert.Null(ramka);
        }

        [Fact]
        public void TryParse_WrongSignature_ReturnsFalse()
        {
            byte[] bajty = PrzykladowaRamka().ToBytes();
            bajty[0] = 0x00;   // psujemy pierwszy bajt sygnatury

            bool ok = Frame.TryParse(bajty, out var ramka);

            Assert.False(ok);
            Assert.Null(ramka);
        }

        [Fact]
        public void TryParse_WrongVersion_ReturnsFalse()
        {
            byte[] bajty = PrzykladowaRamka().ToBytes();
            bajty[2] = 99;     // wersja, której nie znamy

            bool ok = Frame.TryParse(bajty, out _);

            Assert.False(ok);
        }

        [Fact]
        public void TryParse_TruncatedFrame_ReturnsFalse()
        {
            byte[] bajty = PrzykladowaRamka().ToBytes();
            byte[] uciete = bajty[..^1];   // wszystko oprócz ostatniego bajtu

            bool ok = Frame.TryParse(uciete, out _);

            Assert.False(ok);
        }

        [Fact]
        public void TryParse_ExtraBytesAtEnd_ReturnsFalse()
        {
            byte[] bajty = PrzykladowaRamka().ToBytes();
            byte[] zaDlugie = new byte[bajty.Length + 1];
            bajty.CopyTo(zaDlugie, 0);     // ostatni bajt zostaje zerem  "śmieć" na końcu

            bool ok = Frame.TryParse(zaDlugie, out _);

            Assert.False(ok);
        }

        //  Błąd programisty ToBytes rzuca wyjątek 

        [Fact]
        public void ToBytes_PayloadTooLarge_Throws()
        {
            var ramka = new Frame
            {
                Type = FrameType.FileChunk,
                Payload = new byte[Protocol.MaxPayloadSize + 1],
            };

            Assert.Throws<InvalidOperationException>(() => ramka.ToBytes());
        }
    }
}