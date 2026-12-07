# ByteSender

Aplikacja do bezpośredniego (peer-to-peer) przesyłania plików przez internet i w sieci lokalnej.
Pliki idą prosto między komputerami, zaszyfrowane end-to-end (ECDH P-256 + AES-256-GCM) i sprawdzane SHA-256.
Serwer spotkań tylko pomaga się znaleźć – nie widzi i nie przekazuje plików.

## Projekty

| Folder | Co zawiera |
|---|---|
| `ByteSender.Core` | protokół ramek „BS”, kanał TCP i niezawodny UDP, szyfrowanie, STUN i wykrywanie NAT, hole punching TCP/UDP, sesja i przesyłanie plików, tryb „W pobliżu”, ustawienia |
| `ByteSender.Server` | serwer spotkań (rendezvous) |
| `ByteSender.Desktop` | aplikacja okienkowa (Avalonia, MVVM) |
| `ByteSender.Cli` | to samo w konsoli + pomiary `bench` do rozdziału 4 |
| `ByteSenderTests` | testy xUnit (40 testów) |

## Uruchomienie

```
dotnet build
dotnet test
dotnet run --project ByteSender.Server
dotnet run --project ByteSender.Desktop
```

W aplikacji: **Ustawienia → Serwer spotkań** (adres IP albo domena) → **Zapisz**. Na obu komputerach ten sam kod → **Połącz**.
Porównajcie kod bezpieczeństwa na obu ekranach i przeciągnijcie pliki na okno.
W tej samej sieci nie potrzeba serwera: kliknij urządzenie na liście **W pobliżu**.

### CLI

```
dotnet run --project ByteSender.Cli -- code
dotnet run --project ByteSender.Cli -- send KOD plik.zip [plik2...]
dotnet run --project ByteSender.Cli -- receive KOD [--yes]
dotnet run --project ByteSender.Cli -- nat
dotnet run --project ByteSender.Cli -- lan
dotnet run --project ByteSender.Cli -- lan-send NazwaKomputera plik.zip
dotnet run --project ByteSender.Cli -- lan-receive
```
Opcje: `--server adres`, `--transport auto|tcp|udp`, `--no-encrypt`, `--name`, `--folder`, `--verbose`.

### Pomiary (rozdział 4)

Na obu komputerach z tym samym kodem i tymi samymi opcjami:
```
dotnet run -c Release --project ByteSender.Cli -- bench KOD --transport udp --size 100 --runs 5 --csv wyniki.csv
```
Wyniki (czas połączenia, RTT, MB/s, retransmisje) są dopisywane do `wyniki.csv`.
`--no-encrypt` mierzy narzut szyfrowania, `--loss 5` symuluje 5% strat (tylko UDP; dla obu transportów użyj Clumsy albo `tc netem`).

## Serwer spotkań

```
dotnet publish ByteSender.Server -c Release -r linux-x64 --self-contained -o publish-server
./ByteSender.Server [--udp 20162] [--tcp 20162] [--probe 30162]
```
Na routerze przekieruj: **UDP 20162**, **UDP 30162**, **TCP 20162**.

Domyślnie aplikacja łączy się z serwerem `witold162.mikrus.xyz` (UDP 20162, TCP 20162, test NAT UDP 30162). Adres i porty można zmienić w ustawieniach.

## Jak to działa (skrót)

1. Test NAT (dwa porty serwera + STUN) i rejestracja TCP – równolegle.
2. Rejestracja UDP z pokojem = SHA-256 kodu; serwer odsyła adresy drugiej osoby (PeerInfo).
3. Hole punching UDP i TCP jednocześnie do wszystkich adresów (publiczny, STUN, lokalne).
4. Inicjator wybiera pierwsze działające połączenie (ramka `Select`).
5. ECDH → klucze AES-GCM + 6-cyfrowy kod bezpieczeństwa.
6. Plik: `FileOffer` → `FileAccept` → `FileChunk`×N → `FileDone` (SHA-256) → `FileResult`.

Format ramki (13 B nagłówka): `"BS" | wersja | typ | flagi | sekwencja (4 B) | długość (4 B) | ładunek`.

## Zmiany względem poprzedniej wersji

- `FileSender` / `FileReceiver` → logika przeniesiona do `PeerSession` (te same kroki, ale obie strony mogą wysyłać naraz i działa po TCP i UDP).
- `FrameType.register` → `Register`; dodane typy `Select`, `ProbeRequest/Reply`, `LanAnnounce`.
- `FileOfferInfo` ma `TransferId`; SHA-256 przychodzi w `FileDone` (liczony w trakcie wysyłania).
- Projekt `ByteSender` → `ByteSender.Desktop` (Avalonia).
- `FrameTests..cs` → `FrameTests.cs`.
