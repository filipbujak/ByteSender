using System.Text.Json;
using System.Text.Json.Serialization;

namespace ByteSender.Core;

public enum ThemeMode { System, Light, Dark }

// Ustawienia aplikacji – zapisywane jako JSON w %APPDATA%\ByteSender\settings.json
// (Linux: ~/.config/ByteSender, macOS: ~/Library/Application Support/ByteSender)
public sealed class AppSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public string ServerHost { get; set; } = Protocol.DefaultServer;
    public int ServerUdpPort { get; set; } = Protocol.DefaultUdpPort;
    public int ServerTcpPort { get; set; } = Protocol.DefaultTcpPort;
    public int ServerProbePort { get; set; } = Protocol.DefaultProbePort;
    public string StunServer { get; set; } = "stun.l.google.com:19302";
    public string DownloadFolder { get; set; } = DefaultDownloadFolder;
    public TransportMode Transport { get; set; } = TransportMode.Auto;
    public bool Encryption { get; set; } = true;
    public bool AskBeforeReceiving { get; set; } = true;
    public bool VisibleNearby { get; set; } = true;
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    // Skrót na pulpicie tworzymy sam tylko raz – jeśli użytkownik go usunie, nie wraca
    public bool DesktopShortcutCreated { get; set; }

    public static string DefaultDownloadFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ByteSender");

    public static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ByteSender", "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions) ?? new();
                settings.MigrateServerDefaults();
                return settings;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warn($"Nie mogę wczytać ustawień ({ex.Message}) – używam domyślnych");
        }
        return new();
    }

    // Starsze wersje zapisywały serwer 127.0.0.1:47001/47002/47003 (albo puste pola).
    // Takie wartości traktujemy jako "nieustawione" i podmieniamy na aktualny serwer domyślny,
    // ale własny adres wpisany przez użytkownika zostaje nietknięty.
    private void MigrateServerDefaults()
    {
        bool emptyHost = string.IsNullOrWhiteSpace(ServerHost);
        bool legacyDefaults = ServerHost?.Trim() == Protocol.LegacyDefaultServer
                              && ServerUdpPort == Protocol.LegacyDefaultUdpPort
                              && ServerTcpPort == Protocol.LegacyDefaultTcpPort
                              && ServerProbePort == Protocol.LegacyDefaultProbePort;
        if (emptyHost || legacyDefaults)
        {
            ServerHost = Protocol.DefaultServer;
            ServerUdpPort = Protocol.DefaultUdpPort;
            ServerTcpPort = Protocol.DefaultTcpPort;
            ServerProbePort = Protocol.DefaultProbePort;
            return;
        }
        if (ServerUdpPort is <= 0 or > 65535) ServerUdpPort = Protocol.DefaultUdpPort;
        if (ServerTcpPort is <= 0 or > 65535) ServerTcpPort = Protocol.DefaultTcpPort;
        if (ServerProbePort is <= 0 or > 65535) ServerProbePort = Protocol.DefaultProbePort;
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
    }

    public ConnectOptions ToConnectOptions() => new()
    {
        ServerHost = ServerHost,
        ServerUdpPort = ServerUdpPort,
        ServerTcpPort = ServerTcpPort,
        ServerProbePort = ServerProbePort,
        DeviceName = DeviceName,
        Mode = Transport,
        Encrypt = Encryption,
        StunServer = string.IsNullOrWhiteSpace(StunServer) ? null : StunServer,
    };
}
