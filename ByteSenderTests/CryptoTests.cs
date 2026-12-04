using ByteSender.Core;

namespace ByteSenderTests
{
    public class CryptoTests
    {
        // Pomocnicza metoda: dwie strony wymieniają klucze tak jak w prawdziwym połączeniu
        private static (SessionKeys A, SessionKeys B) Pair(string secretA = "KOD", string secretB = "KOD")
        {
            using var a = new KeyExchange();
            using var b = new KeyExchange();
            return (a.Derive(b.PublicKey, secretA), b.Derive(a.PublicKey, secretB));
        }

        [Fact]
        public void BothSides_GetSameSecurityCode_AndMatchingKeys()
        {
            var (a, b) = Pair();

            Assert.Equal(a.SecurityCode, b.SecurityCode);
            Assert.Equal(a.SendKey, b.ReceiveKey);   // to, co A szyfruje, B odszyfruje
            Assert.Equal(a.ReceiveKey, b.SendKey);
            Assert.NotEqual(a.SendKey, a.ReceiveKey); // osobny klucz na każdy kierunek
        }

        [Fact]
        public void DifferentPairingCode_GivesDifferentKeys()
        {
            var (a, b) = Pair("KOD1", "KOD2");

            Assert.NotEqual(a.SendKey, b.ReceiveKey);
        }

        [Fact]
        public void EncryptThenDecrypt_GivesOriginalPayload()
        {
            var (a, b) = Pair();
            using var sender = new FrameCipher(a);
            using var receiver = new FrameCipher(b);
            byte[] original = [1, 2, 3, 4, 5];
            var frame = new Frame { Type = FrameType.FileChunk, Sequence = 7, Payload = original };

            sender.Seal(frame);
            Assert.True(frame.IsEncrypted);
            Assert.NotEqual(original, frame.Payload[..5]);           // dane nieczytelne
            Assert.Equal(original.Length + 16, frame.Payload.Length); // + tag 16 B

            // ramka przechodzi przez "sieć"
            Assert.True(Frame.TryParse(frame.ToBytes(), out var received));
            Assert.True(receiver.TryOpen(received!));
            Assert.Equal(original, received!.Payload);
        }

        [Fact]
        public void TamperedPayload_IsRejected()
        {
            var (a, b) = Pair();
            using var sender = new FrameCipher(a);
            using var receiver = new FrameCipher(b);
            var frame = new Frame { Type = FrameType.FileChunk, Sequence = 1, Payload = [10, 20, 30] };
            sender.Seal(frame);

            frame.Payload[0] ^= 0xFF; // atakujący zmienia jeden bajt

            Assert.False(receiver.TryOpen(frame));
        }

        [Fact]
        public void TamperedHeader_IsRejected()
        {
            var (a, b) = Pair();
            using var sender = new FrameCipher(a);
            using var receiver = new FrameCipher(b);
            var frame = new Frame { Type = FrameType.FileChunk, Sequence = 1, Payload = [10, 20, 30] };
            sender.Seal(frame);

            frame.Sequence = 2; // podmiana numeru ramki (np. powtórzenie starej ramki)

            Assert.False(receiver.TryOpen(frame));
        }

        [Fact]
        public void PairingCode_NormalizeIgnoresCaseAndDashes()
        {
            Assert.Equal(PairingCode.RoomId("ab12-cd34"), PairingCode.RoomId("AB12 CD34"));
            Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", PairingCode.Generate());
        }

        [Theory]
        [InlineData("raport.pdf", "raport.pdf")]
        [InlineData("..\\..\\Windows\\zly.exe", "zly.exe")]
        [InlineData("../../etc/passwd", "passwd")]
        [InlineData("..", "plik.bin")]
        [InlineData("a<b>c?.txt", "a_b_c_.txt")]
        public void SafeFileName_RemovesDirectoriesAndBadCharacters(string input, string expected)
        {
            Assert.Equal(expected, PeerSession.SafeFileName(input));
        }
    }
}
