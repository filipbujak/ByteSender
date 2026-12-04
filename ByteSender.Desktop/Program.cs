using Avalonia;

namespace ByteSender.Desktop;

internal static class Program
{
    // Punkt startowy aplikacji okienkowej. [STAThread] jest wymagany na Windowsie (schowek, przeciąganie plików).
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
