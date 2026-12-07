using System.Diagnostics;
using System.Net;
using System.Threading.Channels;

namespace ByteSender.Core;

// Wynik wykrywania NAT (rozdział 1.2.1 i 4.2 pracy)
public sealed record NatReport(
    string Type,                 // krótka nazwa typu
    string Description,          // wyjaśnienie dla użytkownika
    IPEndPoint? MappedMain,      // nasz adres widziany przez serwer na porcie głównym
    IPEndPoint? MappedProbe,     // ... i na drugim porcie
    IPEndPoint? StunEndpoint,    // nasz adres widziany przez publiczny serwer STUN
    bool? OtherPortReachable);   // czy przyszła odpowiedź wysłana z INNEGO portu serwera

// Wykrywanie typu NAT – ta sama idea co w klasycznym STUN (RFC 3489 / RFC 5780):
//  1. Pytamy serwer na porcie A i na porcie B (z tego samego gniazda): "jaki widzisz mój adres?"
//     Różne porty publiczne = NAT tworzy osobne mapowanie dla każdego celu = NAT SYMETRYCZNY
//     (hole punching UDP zwykle wtedy zawodzi, bo port, który poznał serwer, nie jest tym, którego użyjemy do peera).
//  2. Prosimy serwer, żeby odpowiedział z INNEGO portu niż ten, na który pytaliśmy.
//     Dotarło = NAT przepuszcza pakiety z portów, do których nic nie wysyłaliśmy (Full / Address-Restricted Cone).
//     Nie dotarło = Port-Restricted Cone (przepuszcza tylko z dokładnie tego adresu i portu).
// Rozróżnienie Full Cone od Address-Restricted wymagałoby serwera z dwoma adresami IP – opisujemy to jako ograniczenie.
public static class NatDetector
{
    public static async Task<NatReport> DetectAsync(UdpPeerChannel udp,
        ChannelReader<(Frame Frame, IPEndPoint From)> probeReplies,
        IPEndPoint serverMain, IPEndPoint serverProbe, IPEndPoint? stunServer,
        TimeSpan timeout, CancellationToken ct)
    {
        IPEndPoint? mappedMain = null, mappedProbe = null, stun = null;
        bool otherPort = false;

        var probeSame = Json.ToFrame(FrameType.ProbeRequest, new ProbeRequestMessage(false));
        var probeOther = Json.ToFrame(FrameType.ProbeRequest, new ProbeRequestMessage(true));
        byte[] stunRequest = Stun.CreateRequest(out var transactionId);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        var sw = Stopwatch.StartNew();
        var resend = TimeSpan.Zero;

        try
        {
            while (true)
            {
                // Wysyłka UDP połyka anulowanie, a WaitToReadAsync z anulowanym tokenem kończy się od razu –
                // bez tego sprawdzenia pętla kręciłaby się bez końca, gdy serwer nie odpowiada.
                linked.Token.ThrowIfCancellationRequested();
                bool done = mappedMain != null && mappedProbe != null && otherPort && (stunServer == null || stun != null);
                if (done) break;

                // UDP może zgubić zapytanie – ponawiamy co 300 ms
                if (sw.Elapsed >= resend)
                {
                    resend = sw.Elapsed + TimeSpan.FromMilliseconds(300);
                    if (mappedMain == null) await udp.SendUnreliableAsync(probeSame, serverMain, linked.Token);
                    if (mappedProbe == null) await udp.SendUnreliableAsync(probeSame, serverProbe, linked.Token);
                    if (!otherPort) await udp.SendUnreliableAsync(probeOther, serverMain, linked.Token);
                    if (stunServer != null && stun == null) await udp.SendRawAsync(stunRequest, stunServer, linked.Token);
                }

                using var wait = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                wait.CancelAfter(TimeSpan.FromMilliseconds(50));
                try
                {
                    var readProbe = probeReplies.WaitToReadAsync(wait.Token).AsTask();
                    var readStun = udp.StunInbox.Reader.WaitToReadAsync(wait.Token).AsTask();
                    await Task.WhenAny(readProbe, readStun);
                }
                catch (OperationCanceledException) when (!linked.IsCancellationRequested) { }

                while (probeReplies.TryRead(out var item))
                {
                    var reply = Json.FromBytes<ProbeReplyMessage>(item.Frame.Payload);
                    var observed = NetUtil.ParseOrNull(reply?.Observed);
                    if (reply == null || observed == null) continue;
                    if (reply.FromOtherPort) otherPort = true;
                    else if (item.From.Equals(serverMain)) mappedMain = observed;
                    else if (item.From.Equals(serverProbe)) mappedProbe = observed;
                }
                while (udp.StunInbox.Reader.TryRead(out var packet))
                    stun ??= Stun.ParseResponse(packet.Packet, transactionId);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* koniec czasu – oceniamy to, co mamy */ }

        return Classify(mappedMain, mappedProbe, stun, mappedMain != null ? otherPort : null);
    }

    private static NatReport Classify(IPEndPoint? main, IPEndPoint? probe, IPEndPoint? stun, bool? otherPort)
    {
        if (main == null && probe == null)
            return new NatReport("Nieznany", "Serwer spotkań nie odpowiada po UDP – zostaje TCP albo sieć lokalna.",
                main, probe, stun, otherPort);

        var ep = main ?? probe!;
        if (NetUtil.LocalIPv4Addresses().Contains(ep.Address) && !NetUtil.IsPrivate(ep.Address))
            return new NatReport("Brak NAT", "Komputer ma publiczny adres IP – nic nie blokuje połączeń.", main, probe, stun, otherPort);

        if (NetUtil.IsPrivate(ep.Address))
            return new NatReport("Serwer w sieci lokalnej",
                "Serwer spotkań jest w tej samej sieci, więc widzi tylko adres lokalny. Adres publiczny bierzemy ze STUN.",
                main, probe, stun, otherPort);

        if (main != null && probe != null && !main.Equals(probe))
            return new NatReport("Symetryczny",
                $"NAT nadaje inny port publiczny dla każdego celu ({main.Port} ≠ {probe.Port}). Hole punching UDP może się nie udać – spróbujemy też TCP.",
                main, probe, stun, otherPort);

        if (otherPort == true)
            return new NatReport("Stożkowy (Full/Restricted Cone)",
                "Ten sam port publiczny dla wszystkich celów i luźne filtrowanie – idealnie dla hole punchingu.",
                main, probe, stun, otherPort);

        return new NatReport("Stożkowy z ograniczeniem portu (Port-Restricted Cone)",
            "Ten sam port publiczny dla wszystkich celów, ale NAT wpuszcza tylko pakiety z adresów, do których coś wysłaliśmy – hole punching powinien działać.",
            main, probe, stun, otherPort);
    }
}
