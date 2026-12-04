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
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warn($"Nie mogę wczytać ustawień ({ex.Message}) – używam domyślnych");
        }
        return new();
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
