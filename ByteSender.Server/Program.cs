using ByteSender.Core;
using ByteSender.Server;

// ByteSender – serwer spotkań
// Użycie: ByteSender.Server [--udp 47001] [--tcp 47002] [--probe 47003]
// Na routerze trzeba przekierować: UDP 47001, UDP 47003, TCP 47002 na komputer z serwerem.

int udpPort = Protocol.DefaultUdpPort, tcpPort = Protocol.DefaultTcpPort, probePort = Protocol.DefaultProbePort;
for (int i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--udp": udpPort = int.Parse(args[i + 1]); break;
        case "--tcp": tcpPort = int.Parse(args[i + 1]); break;
        case "--probe": probePort = int.Parse(args[i + 1]); break;
    }
}

Log.Written += (level, message) =>
{
    Console.ForegroundColor = level switch
    {
        Log.Level.Success => ConsoleColor.Green,
        Log.Level.Warning => ConsoleColor.Yellow,
        Log.Level.Error => ConsoleColor.Red,
        _ => ConsoleColor.Gray,
    };
    Console.WriteLine($"{DateTime.Now:HH:mm:ss} {message}");
    Console.ResetColor();
};

await using var server = new RendezvousServer(udpPort, tcpPort, probePort);
server.Start();
Log.Ok("=== ByteSender – serwer spotkań ===");
Log.Info($"UDP rejestracja: {server.UdpPort}, UDP test NAT: {server.ProbePort}, TCP rejestracja: {server.TcpPort}");
Log.Info("Serwer tylko wymienia adresy – plików NIE przekazuje. Ctrl+C kończy.");

var exit = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; exit.TrySetResult(); };
await exit.Task;
