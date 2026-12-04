using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace ByteSender.Core;

// Szyfrowanie end-to-end: wymiana kluczy ECDH (krzywa P-256) + AES-256-GCM.
//
// 1. Każda strona losuje jednorazową parę kluczy ECDH i wysyła klucz publiczny (ramka KeyExchange).
// 2. Z własnego klucza prywatnego i cudzego publicznego obie strony liczą TEN SAM wspólny sekret,
//    choć sekret nigdy nie przeszedł przez sieć (serwer spotkań go nie zna).
// 3. Z sekretu funkcją HKDF-SHA256 wyprowadzamy dwa klucze AES (osobny na każdy kierunek)
//    i krótki "kod bezpieczeństwa" do porównania na obu ekranach.
//
// Kod bezpieczeństwa chroni przed atakiem man-in-the-middle: gdyby ktoś (np. przejęty serwer)
// podstawił swoje klucze, każda strona miałaby inny wspólny sekret i inny kod na ekranie.
public sealed class KeyExchange : IDisposable
{
    private readonly ECDiffieHellman _ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    // Klucz publiczny w standardowym formacie SubjectPublicKeyInfo (~91 B)
    public byte[] PublicKey { get; }

    public KeyExchange()
    {
        PublicKey = _ecdh.PublicKey.ExportSubjectPublicKeyInfo();
    }

    // pairingSecret – coś, co znają obie strony (kod połączenia); dodatkowo wiąże klucze z kodem
    public SessionKeys Derive(byte[] peerPublicKey, string pairingSecret)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerPublicKey, out _);
        byte[] shared = _ecdh.DeriveRawSecretAgreement(peer.PublicKey);

        // Obie strony muszą ułożyć klucze w tej samej kolejności, więc sortujemy je bajtowo.
        bool iAmFirst = PublicKey.AsSpan().SequenceCompareTo(peerPublicKey) < 0;
        byte[] first = iAmFirst ? PublicKey : peerPublicKey;
        byte[] second = iAmFirst ? peerPublicKey : PublicKey;

        // "Transkrypt" = oba klucze publiczne + sekret parowania. Sól HKDF = SHA-256(transkryptu),
        // więc każda zmiana któregokolwiek klucza daje zupełnie inne klucze sesji.
        byte[] salt = SHA256.HashData([.. first, .. second, .. Encoding.UTF8.GetBytes(pairingSecret)]);

        byte[] keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 64, salt, "ByteSender v1 keys"u8.ToArray());
        byte[] sas = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 4, salt, "ByteSender v1 SAS"u8.ToArray());
        CryptographicOperations.ZeroMemory(shared);

        // Pierwsze 32 B: klucz kierunku "pierwszy -> drugi", następne 32 B: "drugi -> pierwszy"
        byte[] k1 = keys[..32], k2 = keys[32..];
        uint code = BinaryPrimitives.ReadUInt32BigEndian(sas) % 1_000_000;

        return new SessionKeys(
            SendKey: iAmFirst ? k1 : k2,
            ReceiveKey: iAmFirst ? k2 : k1,
            SecurityCode: $"{code / 1000:000} {code % 1000:000}");
    }

    public void Dispose() => _ecdh.Dispose();
}

public sealed record SessionKeys(byte[] SendKey, byte[] ReceiveKey, string SecurityCode);

// Szyfrowanie pojedynczych ramek AES-256-GCM.
// - Nonce (12 B) budujemy z numeru sekwencji ramki – każdy numer występuje raz w danym kierunku,
//   a każdy kierunek ma własny klucz, więc para (klucz, nonce) nigdy się nie powtarza. Nonce nie trzeba wysyłać.
// - Nagłówek (typ, flagi, numer sekwencji) jest "danymi dodatkowymi" (AAD): nie jest szyfrowany,
//   ale jest chroniony – podmiana typu albo numeru ramki zostanie wykryta.
// - Do ładunku doklejany jest 16-bajtowy tag. Zmiana choćby jednego bitu = odrzucenie ramki.
public sealed class FrameCipher : IDisposable
{
    private readonly AesGcm _send;
    private readonly AesGcm _receive;

    public FrameCipher(SessionKeys keys)
    {
        _send = new AesGcm(keys.SendKey, Protocol.CipherOverhead);
        _receive = new AesGcm(keys.ReceiveKey, Protocol.CipherOverhead);
    }

    // Szyfruje ładunek ramki "w miejscu" (ramka musi mieć już nadany numer sekwencji)
    public void Seal(Frame frame)
    {
        frame.Flags |= Protocol.FlagEncrypted;
        Span<byte> nonce = stackalloc byte[12];
        Span<byte> aad = stackalloc byte[6];
        BuildNonceAndAad(frame, nonce, aad);

        var output = new byte[frame.Payload.Length + Protocol.CipherOverhead];
        _send.Encrypt(nonce, frame.Payload, output.AsSpan(0, frame.Payload.Length),
            output.AsSpan(frame.Payload.Length), aad);
        frame.Payload = output;
    }

    // Odszyfrowuje ładunek. false = ramka podrobiona, uszkodzona albo nie z tej sesji.
    public bool TryOpen(Frame frame)
    {
        if (!frame.IsEncrypted || frame.Payload.Length < Protocol.CipherOverhead)
            return false;

        Span<byte> nonce = stackalloc byte[12];
        Span<byte> aad = stackalloc byte[6];
        BuildNonceAndAad(frame, nonce, aad);

        int plainLength = frame.Payload.Length - Protocol.CipherOverhead;
        var plain = new byte[plainLength];
        try
        {
            _receive.Decrypt(nonce, frame.Payload.AsSpan(0, plainLength),
                frame.Payload.AsSpan(plainLength), plain, aad);
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }

        frame.Payload = plain;
        frame.Flags &= unchecked((byte)~Protocol.FlagEncrypted);
        return true;
    }

    private static void BuildNonceAndAad(Frame frame, Span<byte> nonce, Span<byte> aad)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(nonce[8..], frame.Sequence);
        aad[0] = (byte)frame.Type;
        aad[1] = frame.Flags;
        BinaryPrimitives.WriteUInt32BigEndian(aad[2..], frame.Sequence);
    }

    public void Dispose()
    {
        _send.Dispose();
        _receive.Dispose();
    }
}
