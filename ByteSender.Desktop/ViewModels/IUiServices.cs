namespace ByteSender.Desktop.ViewModels;

// Rzeczy, które wymagają okna (okna wyboru plików, schowek). ViewModel nie zna okna,
// więc okno samo się "zgłasza" przez ten interfejs – dzięki temu ViewModel da się testować bez interfejsu.
public interface IUiServices
{
    Task<IReadOnlyList<string>> PickFilesAsync();
    Task<string?> PickFolderAsync();
    Task CopyTextAsync(string text);
    Task OpenFolderAsync(string path);
    void BringToFront();
}
