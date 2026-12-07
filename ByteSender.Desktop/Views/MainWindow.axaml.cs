using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using ByteSender.Desktop.ViewModels;

namespace ByteSender.Desktop.Views;

public partial class MainWindow : Window, IUiServices
{
    public MainWindow()
    {
        InitializeComponent();
        // Przeciąganie plików na strefę "Przeciągnij pliki tutaj"
        DropZone.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        DropZone.AddHandler(DragDrop.DropEvent, OnDrop);

        // Własny pasek tytułu: przeciąganie okna i przyciski
        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        TitleBar.DoubleTapped += (_, _) => ToggleMaximize();
        MinimizeButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaximizeButton.Click += (_, _) => ToggleMaximize();
        CloseButton.Click += (_, _) => Close();
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Lewy przycisk na pustym miejscu paska = przesuwanie okna (system robi resztę)
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1)
            BeginMoveDrag(e);
    }

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
        {
            bool max = WindowState == WindowState.Maximized;
            // ikona "przywróć" (dwa kwadraty) albo "maksymalizuj" (jeden kwadrat)
            MaximizeIcon.Data = Avalonia.Media.Geometry.Parse(max
                ? "M2.5,0.5 L9.5,0.5 L9.5,7.5 M0.5,2.5 L7.5,2.5 L7.5,9.5 L0.5,9.5 Z"
                : "M0.5,0.5 L9.5,0.5 L9.5,9.5 L0.5,9.5 Z");
            ToolTip.SetTip(MaximizeButton, max ? "Przywróć" : "Maksymalizuj");
            // Zmaksymalizowane okno na Windowsie wystaje kilka pikseli poza ekran – kompensujemy marginesem
            Padding = max && OperatingSystem.IsWindows() ? new Avalonia.Thickness(7) : new Avalonia.Thickness(0);
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is MainViewModel vm) vm.Ui = this;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles()?
            .Select(f => f.TryGetLocalPath())
            .OfType<string>()
            .Where(File.Exists)
            .ToList();
        if (files is { Count: > 0 } && DataContext is MainViewModel vm)
            vm.SendFiles(files);
    }

    // ---------- IUiServices ----------

    public async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Wybierz pliki do wysłania",
            AllowMultiple = true,
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    public async Task<string?> PickFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Folder na odebrane pliki",
            AllowMultiple = false,
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task CopyTextAsync(string text)
    {
        if (Clipboard != null) await Clipboard.SetTextAsync(text);
    }

    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public async Task OpenFolderAsync(string path)
    {
        await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));
    }
}
