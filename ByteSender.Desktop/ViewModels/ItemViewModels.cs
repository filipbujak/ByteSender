using Avalonia.Media;
using ByteSender.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ByteSender.Desktop.ViewModels;

// Jeden wiersz na liście przesyłań – kopia danych z TransferInfo w postaci gotowej do wyświetlenia
public partial class TransferItemViewModel : ObservableObject
{
    public uint Id { get; }
    public bool IsSend { get; }
    public string FileName { get; }
    public string SizeText { get; }

    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private bool _canOpen;
    [ObservableProperty] private bool _isError;
    [ObservableProperty] private bool _isDone;
    public string? FilePath { get; private set; }

    public TransferItemViewModel(TransferInfo info)
    {
        Id = info.Id;
        IsSend = info.Direction == TransferDirection.Send;
        FileName = info.FileName;
        SizeText = NetUtil.FormatBytes(info.Size);
        Update(info);
    }

    public void Update(TransferInfo t)
    {
        FilePath = t.FilePath;
        Percent = t.Progress * 100;
        IsActive = !t.IsFinished;
        IsIndeterminate = t.State is TransferState.WaitingForAccept or TransferState.Verifying;
        IsDone = t.State == TransferState.Completed;
        IsError = t.State is TransferState.Failed or TransferState.Cancelled or TransferState.Rejected;
        CanOpen = IsDone && t.FilePath != null;
        StatusText = t.State switch
        {
            TransferState.WaitingForAccept => IsSend ? "Czeka na akceptację odbiorcy…" : "Czeka na Twoją decyzję…",
            TransferState.InProgress =>
                $"{NetUtil.FormatBytes(t.Transferred)} z {SizeText} · {NetUtil.FormatBytes((long)t.BytesPerSecond)}/s{Remaining(t)}",
            TransferState.Verifying => "Sprawdzanie SHA-256…",
            TransferState.Completed => $"Gotowe · SHA-256 zgodny · {t.Elapsed.TotalSeconds:0.0} s, {NetUtil.FormatBytes((long)t.BytesPerSecond)}/s",
            TransferState.Rejected => "Odrzucony",
            TransferState.Cancelled => "Anulowany" + (t.Error != null ? $" – {t.Error}" : ""),
            _ => "Błąd: " + t.Error,
        };
    }

    private static string Remaining(TransferInfo t)
    {
        if (t.BytesPerSecond < 1) return "";
        var left = TimeSpan.FromSeconds((t.Size - t.Transferred) / t.BytesPerSecond);
        return left.TotalSeconds < 1 ? "" : left.TotalMinutes >= 1 ? $" · zostało {left:m\\:ss}" : $" · zostało {left.Seconds} s";
    }
}

// Urządzenie na liście "W pobliżu"
public sealed class LanDeviceViewModel(LanDevice device)
{
    public LanDevice Device { get; } = device;
    public string Name => Device.Name;
    public string Address => $"{Device.Address}";
}

// Pytanie "przyjąć plik?" pokazywane jako pasek nad listą
public sealed class PendingOfferViewModel(FileOfferInfo offer, string peerName)
{
    public TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Title => $"„{peerName}” chce wysłać plik";
    public string FileText => $"{offer.Name} ({NetUtil.FormatBytes(offer.Size)})";
}

// Wpis w dzienniku
public sealed class LogEntryViewModel(Log.Level level, string message)
{
    public string Time { get; } = DateTime.Now.ToString("HH:mm:ss");
    public string Message { get; } = message;
    public IBrush Color { get; } = level switch
    {
        Log.Level.Success => new SolidColorBrush(Avalonia.Media.Color.Parse("#16A34A")),
        Log.Level.Warning => new SolidColorBrush(Avalonia.Media.Color.Parse("#D97706")),
        Log.Level.Error => new SolidColorBrush(Avalonia.Media.Color.Parse("#DC2626")),
        _ => new SolidColorBrush(Avalonia.Media.Color.Parse("#64748B")),
    };
}

// Pozycja listy rozwijanej (wartość + polski opis)
public sealed record Choice<T>(T Value, string Text)
{
    public override string ToString() => Text;
}
