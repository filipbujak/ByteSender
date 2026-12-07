using System.Reflection;
using ByteSender.Core;

namespace ByteSender.Desktop;

// Skrót "ByteSender" na pulpicie (Windows). Plik .lnk tworzy systemowy obiekt COM WScript.Shell,
// więc nie potrzeba instalatora ani dodatkowych bibliotek.
public static class DesktopShortcut
{
    public static bool IsSupported => OperatingSystem.IsWindows();

    // Wydana wersja to jeden plik .exe – wtedy biblioteka nie ma własnej ścieżki na dysku.
    // W Visual Studio (Debug) skrótu nie tworzymy automatycznie.
    public static bool IsPublishedApp => string.IsNullOrEmpty(typeof(DesktopShortcut).Assembly.Location);

    public static string ShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ByteSender.lnk");

    public static bool TryCreate(out string? error)
    {
        error = null;
        try
        {
            if (!IsSupported) throw new PlatformNotSupportedException("tylko Windows");
            string exe = Environment.ProcessPath ?? throw new InvalidOperationException("nie znam ścieżki programu");
            var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("brak WScript.Shell");
            object shell = Activator.CreateInstance(shellType)!;
            object link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [ShortcutPath])!;
            var linkType = link.GetType();
            linkType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, [exe]);
            linkType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, [Path.GetDirectoryName(exe)!]);
            linkType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, link, [exe + ",0"]);
            linkType.InvokeMember("Description", BindingFlags.SetProperty, null, link, ["ByteSender – przesyłanie plików"]);
            linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
            Log.Ok($"Utworzono skrót na pulpicie: {ShortcutPath}");
            return true;
        }
        catch (Exception ex)
        {
            error = (ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message;
            Log.Warn($"Nie udało się utworzyć skrótu na pulpicie: {error}");
            return false;
        }
    }
}
