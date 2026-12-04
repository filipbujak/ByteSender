using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using ByteSender.Core;
using ByteSender.Desktop.ViewModels;
using ByteSender.Desktop.Views;

namespace ByteSender.Desktop;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel(AppSettings.Load());
            desktop.MainWindow = new MainWindow { DataContext = vm };
            desktop.ShutdownRequested += async (_, _) => await vm.ShutdownAsync();
            vm.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }

    // Motyw jasny / ciemny / systemowy z ustawień
    public static void ApplyTheme(ThemeMode mode)
    {
        if (Current == null) return;
        Current.RequestedThemeVariant = mode switch
        {
            ThemeMode.Light => ThemeVariant.Light,
            ThemeMode.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }
}
