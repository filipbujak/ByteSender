namespace ByteSender.Core;

// Typ ramki – bajt nr 3 nagłówka. Grupy są rozdzielone "dziesiątkami" szesnastkowymi,
// żeby od razu było widać, do której części protokołu należy ramka.
public enum FrameType : byte
{
    None = 0x00,

    // 0x0_ – sterowanie połączeniem
    Hello = 0x01,   // przedstawienie się (id klienta, nazwa, czy chcemy szyfrowania); przy UDP także "dziurkowanie" NAT
    Ack = 0x02,     // potwierdzenie odbioru ramki (niezawodny UDP)
    Ping = 0x03,    // pomiar opóźnienia i podtrzymanie mapowania w NAT
    Pong = 0x04,    // odpowiedź na Ping
    Bye = 0x05,     // grzeczne rozłączenie
    Error = 0x06,   // komunikat błędu (np. od serwera: "kod zajęty")
    Select = 0x07,  // "tego połączenia używamy" – inicjator wybiera TCP albo UDP

    // 0x1_ – serwer spotkań
    Register = 0x11,     // klient -> serwer: "jestem, mój kod (pokój) to ..."
    PeerInfo = 0x12,     // serwer -> klient: adresy drugiej osoby
    ProbeRequest = 0x13, // klient -> serwer: "jaki widzisz mój adres?" (wykrywanie NAT)
    ProbeReply = 0x14,   // serwer -> klient: zaobserwowany adres

    // 0x2_ – kryptografia
    KeyExchange = 0x21,  // publiczny klucz ECDH

    // 0x3_ – pliki
    FileOffer = 0x31,  // propozycja pliku (nazwa, rozmiar)
    FileAccept = 0x32, // odbiorca się zgadza
    FileReject = 0x33, // odbiorca odmawia
    FileChunk = 0x34,  // kawałek danych
    FileCancel = 0x35, // anulowanie (przez dowolną stronę)
    FileDone = 0x36,   // koniec danych + SHA-256 całego pliku
    FileResult = 0x37, // wynik weryfikacji u odbiorcy

    // 0x4_ – tryb "W pobliżu"
    LanAnnounce = 0x41, // rozgłoszenie w sieci lokalnej: "jestem tu, nazywam się ..."
    LanAccept = 0x42,   // odbiorca potwierdził przychodzące połączenie "W pobliżu"
}
