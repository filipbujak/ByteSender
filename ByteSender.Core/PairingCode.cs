using System.Security.Cryptography;
using System.Text;

namespace ByteSender.Core;

// Kod połączenia, np. "K7QM-3XPA". Obie osoby wpisują ten sam kod – po nim serwer je łączy w parę.
public static class PairingCode
{
    // 32 znaki bez łatwych do pomylenia (0/O, 1/I) – 8 znaków = 40 bitów losowości
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static string Generate()
    {
        var chars = new char[8];
        for (int i = 0; i < chars.Length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return $"{new string(chars, 0, 4)}-{new string(chars, 4, 4)}";
    }

    // "k7qm 3xpa" -> "K7QM3XPA" (wielkość liter, spacje i myślniki nie mają znaczenia)
    public static string Normalize(string code) =>
        new(code.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    public static bool IsValid(string code) => Normalize(code).Length >= 4;

    // Identyfikator "pokoju" na serwerze = skrót kodu. Serwer nie poznaje samego kodu,
    // a kod dodatkowo wchodzi do wyprowadzania kluczy szyfrujących (KeyExchange.Derive).
    public static string RoomId(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("ByteSender room v1:" + Normalize(code))))[..32];
}
