namespace ByteSender.Core;

// Prosty dziennik zdarzeń. Core nie wie, czy działa w konsoli, czy w oknie –
// po prostu wywołuje zdarzenie Written, a CLI/GUI decyduje, gdzie to pokazać.
public static class Log
{
    public enum Level { Info, Success, Warning, Error }

    public static event Action<Level, string>? Written;

    public static void Info(string message) => Write(Level.Info, message);
    public static void Ok(string message) => Write(Level.Success, message);
    public static void Warn(string message) => Write(Level.Warning, message);
    public static void Error(string message) => Write(Level.Error, message);

    private static void Write(Level level, string message)
    {
        try { Written?.Invoke(level, message); }
        catch { /* błąd w obsłudze logu nie może zatrzymać sieci */ }
    }
}
