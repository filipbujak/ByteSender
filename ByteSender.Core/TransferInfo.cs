using System.Diagnostics;

namespace ByteSender.Core;

public enum TransferDirection { Send, Receive }

public enum TransferState
{
    WaitingForAccept, // oferta wysłana / czeka na decyzję użytkownika
    InProgress,
    Verifying,        // dane wysłane, czekamy na wynik SHA-256
    Completed,
    Rejected,
    Cancelled,
    Failed,
}

// Stan jednego przesyłania pliku – CLI i GUI tylko to wyświetlają.
public sealed class TransferInfo
{
    private readonly Stopwatch _stopwatch = new();

    public required uint Id { get; init; }
    public required TransferDirection Direction { get; init; }
    public required string FileName { get; init; }
    public required long Size { get; init; }
    public string? FilePath { get; set; }      // nadawca: plik źródłowy, odbiorca: zapisany plik
    public TransferState State { get; set; } = TransferState.WaitingForAccept;
    public long Transferred { get; set; }
    public string? Error { get; set; }

    public bool IsFinished => State is TransferState.Completed or TransferState.Rejected
        or TransferState.Cancelled or TransferState.Failed;

    public TimeSpan Elapsed => _stopwatch.Elapsed;
    public double Progress => Size == 0 ? (IsFinished ? 1 : 0) : (double)Transferred / Size;
    public double BytesPerSecond => _stopwatch.Elapsed.TotalSeconds > 0.05 ? Transferred / _stopwatch.Elapsed.TotalSeconds : 0;

    internal void StartClock() => _stopwatch.Restart();
    internal void StopClock() => _stopwatch.Stop();
}
