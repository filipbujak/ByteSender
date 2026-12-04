using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ByteSender.Core;

// Pomocnicze funkcje sieciowe wspólne dla klienta i serwera.
public static class NetUtil
{
    // Nazwa hosta (np. domena DuckDNS) -> adres IPv4
    public static async Task<IPAddress> ResolveIPv4Async(string host, CancellationToken ct = default)
    {
        if (IPAddress.TryParse(host, out var ip))
            return ip;

        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
               ?? throw new InvalidOperationException($"Brak adresu IPv4 dla {host}");
    }

    // Jedna postać adresu: IPv4 zamiast "IPv4 zmapowanego na IPv6" (::ffff:1.2.3.4)
    public static IPEndPoint Normalize(IPEndPoint ep) =>
        ep.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(ep.Address.MapToIPv4(), ep.Port) : ep;

    public static IPEndPoint? ParseOrNull(string? text) =>
        text != null && IPEndPoint.TryParse(text, out var ep) ? Normalize(ep) : null;

    // Czy adres jest z sieci prywatnej (10.x, 172.16–31.x, 192.168.x, 100.64–127.x CGNAT, 127.x)?
    public static bool IsPrivate(IPAddress ip)
    {
        var b = ip.MapToIPv4().GetAddressBytes();
        return b[0] == 10
               || b[0] == 127
               || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
               || (b[0] == 192 && b[1] == 168)
               || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }

    // Wszystkie adresy IPv4 tego komputera w aktywnych kartach sieciowych (bez pętli zwrotnej)
    public static List<IPAddress> LocalIPv4Addresses()
    {
        var result = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr.Address))
                        result.Add(addr.Address);
            }
        }
        catch (NetworkInformationException) { }
        return result;
    }

    // Adresy rozgłoszeniowe (broadcast) każdej sieci lokalnej – dla trybu "W pobliżu"
    public static List<IPAddress> BroadcastAddresses()
    {
        var result = new List<IPAddress> { IPAddress.Broadcast };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork || addr.IPv4Mask == null)
                        continue;
                    // broadcast = adres OR (NOT maska), np. 192.168.1.15 / 255.255.255.0 -> 192.168.1.255
                    var ip = addr.Address.GetAddressBytes();
                    var mask = addr.IPv4Mask.GetAddressBytes();
                    var bc = new byte[4];
                    for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                    var bcAddr = new IPAddress(bc);
                    if (!result.Contains(bcAddr)) result.Add(bcAddr);
                }
            }
        }
        catch (NetworkInformationException) { }
        return result;
    }

    // Windows: pakiet ICMP "port unreachable" powoduje wyjątek przy następnym odbiorze UDP.
    // Przy dziurkowaniu NAT to normalne zjawisko, więc wyłączamy to zachowanie.
    public static void DisableUdpConnectionReset(Socket socket)
    {
        if (!OperatingSystem.IsWindows())
            return;
        const int SIO_UDP_CONNRESET = -1744830452;
        try { socket.IOControl(SIO_UDP_CONNRESET, [0], null); } catch (SocketException) { }
    }

    // Gniazdo TCP z ReuseAddress – pozwala kilku gniazdom używać tego samego portu lokalnego
    // (potrzebne do TCP hole punchingu: połączenie z serwerem, nasłuch i próby łączenia z tego samego portu).
    public static Socket NewReusableTcpSocket()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        s.NoDelay = true;
        return s;
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes} B",
    };
}
