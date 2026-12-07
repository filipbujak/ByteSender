namespace ByteSender.Core;

// Stałe protokołu ByteSender – jedno miejsce, w którym są wszystkie "magiczne liczby".
public static class Protocol
{
    public const byte Version = 1;

    // Porty serwera spotkań (domyślnie: serwer na Mikrusie)
    public const int DefaultUdpPort = 20162;   // UDP: rejestracja, wymiana adresów, test NAT (1)
    public const int DefaultTcpPort = 20162;   // TCP: rejestracja (serwer poznaje nasz publiczny port TCP)
    public const int DefaultProbePort = 30162; // UDP: drugi port do wykrywania typu NAT (2)

    // Stare wartości domyślne (do wersji 0.9) – ustawienia z nimi są przestawiane na nowe przy wczytaniu
    public const string LegacyDefaultServer = "127.0.0.1";
    public const int LegacyDefaultUdpPort = 47001;
    public const int LegacyDefaultTcpPort = 47002;
    public const int LegacyDefaultProbePort = 47003;

    // Tryb "W pobliżu" (sieć lokalna, bez serwera)
    public const int LanDiscoveryPort = 47004; // UDP broadcast: "jestem tu"
    public const int LanTcpPort = 47005;       // TCP: tu przyjmujemy połączenia od urządzeń z LAN

    public const string DefaultServer = "witold162.mikrus.xyz"; // adres serwera spotkań (zmieniany w ustawieniach)

    public const ushort Signature = 0x4253;  // "BS" – znak rozpoznawczy ByteSendera
    public const int HeaderSize = 13;        // długość nagłówka w bajtach

    public const int MaxPayloadSize = 1 << 20; // 1 MiB – górna granica ładunku jednej ramki

    // Bity pola Flags
    public const byte FlagEncrypted = 0x01;  // ładunek zaszyfrowany AES-GCM

    // UDP: cała ramka musi zmieścić się w jednym pakiecie bez fragmentacji IP.
    // 1200 B to bezpieczna wartość dla praktycznie każdej sieci (MTU 1280 w IPv6, tunele VPN itp.).
    public const int MaxUdpFrameSize = 1200;

    // AES-GCM dokleja do szyfrogramu 16-bajtowy znacznik uwierzytelniający (tag)
    public const int CipherOverhead = 16;
}
