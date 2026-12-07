using System.Collections.ObjectModel;
using Avalonia.Threading;
using ByteSender.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ByteSender.Desktop.ViewModels;

public enum ConnectionState { Disconnected, Connecting, Connected }

// Cała logika okna. Okno (MainWindow.axaml) tylko wyświetla te właściwości i wywołuje te polecenia.
// Zdarzenia z sieci przychodzą z innych wątków – zawsze przenosimy je do wątku okna (Dispatcher.UIThread).
public partial class MainViewModel : ObservableObject
{
    private AppSettings _settings;
    private PeerSession? _session;
    private LanService? _lan;
    private CancellationTokenSource? _connectCts;
    private readonly Dictionary<uint, TransferItemViewModel> _transferById = [];

    public IUiServices? Ui { get; set; }

    // ---------- nawigacja ----------
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsTransferPage), nameof(IsSettingsPage), nameof(IsLogPage))]
    private int _page; // 0 = przesyłanie, 1 = ustawienia, 2 = dziennik
    public bool IsTransferPage { get => Page == 0; set { if (value) Page = 0; } }
    public bool IsSettingsPage { get => Page == 1; set { if (value) Page = 1; } }
    public bool IsLogPage { get => Page == 2; set { if (value) Page = 2; } }

    // ---------- stan połączenia ----------
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisconnected), nameof(IsConnecting), nameof(IsConnected), nameof(StatusDotColor), nameof(SidebarStatus))]
    private ConnectionState _state = ConnectionState.Disconnected;
    public bool IsDisconnected => State == ConnectionState.Disconnected;
    public bool IsConnecting => State == ConnectionState.Connecting;
    public bool IsConnected => State == ConnectionState.Connected;

    [ObservableProperty] private string _code = "";
    [ObservableProperty] private string _connectingText = "";
    [ObservableProperty] private string? _lastError;
    [ObservableProperty] private string? _lastInfo;

    [ObservableProperty] private string _peerName = "";
    [ObservableProperty] private string _connectionDetails = "";
    [ObservableProperty] private string _natText = "";
    [ObservableProperty] private string _pingText = "";
    [ObservableProperty] private bool _isEncrypted;
    [ObservableProperty] private string _securityCode = "";

    public Avalonia.Media.IBrush StatusDotColor => Avalonia.Media.SolidColorBrush.Parse(State switch
    {
        ConnectionState.Connected => "#22C55E",
        ConnectionState.Connecting => "#F59E0B",
        _ => "#94A3B8",
    });
    public string SidebarStatus => State switch
    {
        ConnectionState.Connected => $"Połączono z {PeerName}",
        ConnectionState.Connecting => "Łączenie…",
        _ => "Niepołączony",
    };

    public ObservableCollection<TransferItemViewModel> Transfers { get; } = [];
    public ObservableCollection<PendingOfferViewModel> PendingOffers { get; } = [];
    public ObservableCollection<LanDeviceViewModel> NearbyDevices { get; } = [];
    public ObservableCollection<LogEntryViewModel> LogEntries { get; } = [];
    [ObservableProperty] private bool _hasTransfers;

    // Prośba o połączenie "W pobliżu" czekająca na decyzję użytkownika
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasIncomingRequest))]
    private string? _incomingRequestText;
    public bool HasIncomingRequest => IncomingRequestText != null;
    private TaskCompletionSource<bool>? _incomingDecision;
    [ObservableProperty] private bool _hasNearbyDevices;
    public bool NearbyEnabled => _settings.VisibleNearby;

    // ---------- ustawienia (edytowana kopia) ----------
    [ObservableProperty] private string _sDeviceName = "";
    [ObservableProperty] private string _sServerHost = "";
    [ObservableProperty] private int _sServerUdpPort;
    [ObservableProperty] private int _sServerTcpPort;
    [ObservableProperty] private int _sServerProbePort;
    [ObservableProperty] private string _sStunServer = "";
    [ObservableProperty] private string _sDownloadFolder = "";
    [ObservableProperty] private Choice<TransportMode>? _sTransport;
    [ObservableProperty] private bool _sEncryption;
    [ObservableProperty] private bool _sAskBeforeReceiving;
    [ObservableProperty] private bool _sVisibleNearby;
    [ObservableProperty] private Choice<ThemeMode>? _sTheme;
    [ObservableProperty] private string? _settingsSavedText;

    public List<Choice<TransportMode>> TransportChoices { get; } =
    [
        new(TransportMode.Auto, "Automatycznie – TCP i UDP równolegle, szybszy wygrywa"),
        new(TransportMode.Tcp, "Tylko TCP"),
        new(TransportMode.Udp, "Tylko UDP (niezawodny UDP ByteSendera)"),
    ];
    public List<Choice<ThemeMode>> ThemeChoices { get; } =
    [
        new(ThemeMode.System, "Jak w systemie"),
        new(ThemeMode.Light, "Jasny"),
        new(ThemeMode.Dark, "Ciemny"),
    ];

    public MainViewModel(AppSettings settings)
    {
        _settings = settings;
        LoadSettingsIntoForm();
        Log.Written += (level, message) => Dispatcher.UIThread.Post(() =>
        {
            LogEntries.Add(new LogEntryViewModel(level, message));
            if (LogEntries.Count > 500) LogEntries.RemoveAt(0);
        });
    }

    public void Start()
    {
        App.ApplyTheme(_settings.Theme);
        // Pierwsze uruchomienie wydanej wersji (jeden plik .exe) – skrót na pulpicie
        if (!_settings.DesktopShortcutCreated && DesktopShortcut.IsSupported && DesktopShortcut.IsPublishedApp)
        {
            if (DesktopShortcut.TryCreate(out _))
            {
                _settings.DesktopShortcutCreated = true;
                try { _settings.Save(); } catch (Exception ex) { Log.Warn($"Nie zapisałem ustawień: {ex.Message}"); }
            }
        }
        Code = PairingCode.Generate();
        RestartNearby();
    }

    // ================= łączenie przez kod =================

    [RelayCommand]
    private void NewCode() => Code = PairingCode.Generate();

    [RelayCommand]
    private async Task CopyCode()
    {
        if (Ui != null && !string.IsNullOrWhiteSpace(Code))
        {
            await Ui.CopyTextAsync(Code);
            LastInfo = "Kod skopiowany – wyślij go drugiej osobie.";
        }
    }

    [RelayCommand]
    private async Task Connect()
    {
        if (!PairingCode.IsValid(Code))
        {
            LastError = "Wpisz kod (co najmniej 4 znaki) albo kliknij „Nowy kod”.";
            return;
        }
        LastError = null;
        LastInfo = null;
        State = ConnectionState.Connecting;
        ConnectingText = "Łączenie z serwerem spotkań…";
        _connectCts = new CancellationTokenSource();
        try
        {
            var status = new Progress<string>(s => ConnectingText = s); // Progress wraca do wątku okna sam
            // Całe łączenie poza wątkiem okna – sieć nigdy nie może zablokować interfejsu
            string code = Code;
            var options = _settings.ToConnectOptions();
            var token = _connectCts.Token;
            var conn = await Task.Run(() => Connector.ConnectAsync(code, options, status, token), token);
            StartSession(conn);
        }
        catch (OperationCanceledException)
        {
            State = ConnectionState.Disconnected;
        }
        catch (Exception ex)
        {
            State = ConnectionState.Disconnected;
            LastError = ex.Message;
        }
    }

    [RelayCommand]
    private void CancelConnect() => _connectCts?.Cancel();

    [RelayCommand]
    private async Task ConnectNearby(LanDeviceViewModel device)
    {
        if (_lan == null || State != ConnectionState.Disconnected) return;
        LastError = null;
        State = ConnectionState.Connecting;
        ConnectingText = $"Łączenie z „{device.Name}” w sieci lokalnej…";
        var lan = _lan;
        lan.AcceptIncoming = false;
        _connectCts = new CancellationTokenSource();
        try
        {
            var status = new Progress<string>(s => ConnectingText = s);
            var token = _connectCts.Token;
            StartSession(await Task.Run(() => lan.ConnectAsync(device.Device, status, token), token));
        }
        catch (OperationCanceledException)
        {
            State = ConnectionState.Disconnected;
            lan.AcceptIncoming = true;
        }
        catch (Exception ex)
        {
            State = ConnectionState.Disconnected;
            LastError = ex.Message;
            lan.AcceptIncoming = true;
        }
    }

    // ================= potwierdzanie połączeń "W pobliżu" =================

    // Wywoływane przez LanService (z innego wątku), gdy ktoś z sieci lokalnej chce się połączyć
    private async Task<bool> ConfirmIncomingAsync(string peerName, System.Net.IPAddress address, CancellationToken ct)
    {
        var decision = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // Zajęci (łączymy się / połączeni) albo już pytamy o kogoś innego – odmawiamy od razu
            if (State != ConnectionState.Disconnected || _incomingDecision != null) return null;
            _incomingDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            IncomingRequestText = $"„{peerName}” ({address}) chce się z Tobą połączyć";
            Page = 0;
            Ui?.BringToFront();
            return _incomingDecision;
        });
        if (decision == null) return false;
        try
        {
            using var reg = ct.Register(() => decision.TrySetResult(false));
            return await decision.Task;
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_incomingDecision == decision)
                {
                    _incomingDecision = null;
                    IncomingRequestText = null;
                }
            });
        }
    }

    public bool CanCreateShortcut => DesktopShortcut.IsSupported;

    [RelayCommand]
    private void CreateShortcut()
    {
        SettingsSavedText = DesktopShortcut.TryCreate(out var error)
            ? "Skrót „ByteSender” jest na pulpicie ✓"
            : $"Nie udało się utworzyć skrótu: {error}";
    }

    [RelayCommand]
    private void AcceptIncoming() => _incomingDecision?.TrySetResult(true);

    [RelayCommand]
    private void RejectIncoming() => _incomingDecision?.TrySetResult(false);

    private void StartSession(PeerConnection conn)
    {
        var session = new PeerSession(conn, _settings.DownloadFolder) { OfferHandler = AskAboutOfferAsync };
        session.TransferUpdated += info => Dispatcher.UIThread.Post(() => OnTransferUpdated(info));
        session.PingMeasured += rtt => Dispatcher.UIThread.Post(() => PingText = $"ping {rtt.TotalMilliseconds:0} ms");
        session.Closed += reason => Dispatcher.UIThread.Post(() => OnSessionClosed(session, reason));
        _session = session;
        if (_lan != null) _lan.AcceptIncoming = false;

        PeerName = conn.PeerName;
        ConnectionDetails = $"{conn.TransportName} · {conn.RemoteEndPoint} · {conn.Route} · połączono w {conn.ConnectTime.TotalSeconds:0.0} s";
        NatText = conn.Nat != null ? $"NAT: {conn.Nat.Type}. {conn.Nat.Description}" : "";
        IsEncrypted = conn.SecurityCode != null;
        SecurityCode = conn.SecurityCode ?? "";
        PingText = "";
        State = ConnectionState.Connected;
        Page = 0;
        session.Start();
    }

    private void OnSessionClosed(PeerSession session, string reason)
    {
        if (_session != session) return;
        _session = null;
        foreach (var offer in PendingOffers) offer.Decision.TrySetResult(false);
        PendingOffers.Clear();
        State = ConnectionState.Disconnected;
        LastInfo = reason == "Rozłączono" ? null : reason;
        if (_lan != null) _lan.AcceptIncoming = true;
        _ = session.DisposeAsync().AsTask();
    }

    [RelayCommand]
    private async Task Disconnect()
    {
        var session = _session;
        if (session == null) return;
        await session.DisposeAsync(); // wywoła Closed -> OnSessionClosed
    }

    // ================= pliki =================

    [RelayCommand]
    private async Task PickAndSend()
    {
        if (Ui == null) return;
        SendFiles(await Ui.PickFilesAsync());
    }

    // Wywoływane też przy upuszczeniu plików na okno
    public void SendFiles(IEnumerable<string> paths)
    {
        var session = _session;
        if (session == null) return;
        foreach (var path in paths.Where(File.Exists))
        {
            _ = Task.Run(async () =>
            {
                try { await session.SendFileAsync(path); }
                catch (Exception ex) { Log.Error($"Nie udało się wysłać {Path.GetFileName(path)}: {ex.Message}"); }
            });
        }
    }

    private void OnTransferUpdated(TransferInfo info)
    {
        if (!_transferById.TryGetValue(info.Id, out var item))
        {
            item = new TransferItemViewModel(info);
            _transferById[info.Id] = item;
            Transfers.Insert(0, item);
            HasTransfers = true;
        }
        else
        {
            item.Update(info);
        }
    }

    private async Task<bool> AskAboutOfferAsync(FileOfferInfo offer)
    {
        if (!_settings.AskBeforeReceiving)
            return true;
        var pending = new PendingOfferViewModel(offer, PeerName);
        await Dispatcher.UIThread.InvokeAsync(() => PendingOffers.Add(pending));
        bool accepted = await pending.Decision.Task;
        await Dispatcher.UIThread.InvokeAsync(() => PendingOffers.Remove(pending));
        return accepted;
    }

    [RelayCommand]
    private void AcceptOffer(PendingOfferViewModel offer) => offer.Decision.TrySetResult(true);

    [RelayCommand]
    private void RejectOffer(PendingOfferViewModel offer) => offer.Decision.TrySetResult(false);

    [RelayCommand]
    private void CancelTransfer(TransferItemViewModel item) => _session?.Cancel(item.Id);

    [RelayCommand]
    private async Task OpenTransferFolder(TransferItemViewModel item)
    {
        if (Ui == null) return;
        string? dir = item.FilePath != null ? Path.GetDirectoryName(item.FilePath) : _settings.DownloadFolder;
        if (dir != null && Directory.Exists(dir)) await Ui.OpenFolderAsync(dir);
    }

    [RelayCommand]
    private async Task OpenDownloads()
    {
        Directory.CreateDirectory(_settings.DownloadFolder);
        if (Ui != null) await Ui.OpenFolderAsync(_settings.DownloadFolder);
    }

    [RelayCommand]
    private void ClearFinished()
    {
        foreach (var t in Transfers.Where(t => !t.IsActive).ToList())
        {
            Transfers.Remove(t);
            _transferById.Remove(t.Id);
        }
        HasTransfers = Transfers.Count > 0;
    }

    // ================= W pobliżu =================

    private void RestartNearby()
    {
        var old = _lan;
        _lan = null;
        if (old != null) _ = old.DisposeAsync().AsTask();
        NearbyDevices.Clear();
        HasNearbyDevices = false;
        OnPropertyChanged(nameof(NearbyEnabled));
        if (!_settings.VisibleNearby) return;

        try
        {
            var lan = new LanService(_settings.DeviceName, _settings.Encryption) { AcceptIncoming = State == ConnectionState.Disconnected };
            lan.ConfirmIncoming = ConfirmIncomingAsync;
            lan.DevicesChanged += () => Dispatcher.UIThread.Post(() => RefreshDevices(lan));
            lan.IncomingConnection += conn => Dispatcher.UIThread.Post(() =>
            {
                if (State != ConnectionState.Disconnected) { _ = conn.DisposeAsync().AsTask(); return; }
                StartSession(conn);
            });
            lan.Start();
            _lan = lan;
        }
        catch (Exception ex)
        {
            Log.Warn($"Tryb „W pobliżu” niedostępny: {ex.Message}");
        }
    }

    private void RefreshDevices(LanService lan)
    {
        if (lan != _lan) return;
        NearbyDevices.Clear();
        foreach (var d in lan.Devices) NearbyDevices.Add(new LanDeviceViewModel(d));
        HasNearbyDevices = NearbyDevices.Count > 0;
    }

    // ================= ustawienia =================

    private void LoadSettingsIntoForm()
    {
        SDeviceName = _settings.DeviceName;
        SServerHost = _settings.ServerHost;
        SServerUdpPort = _settings.ServerUdpPort;
        SServerTcpPort = _settings.ServerTcpPort;
        SServerProbePort = _settings.ServerProbePort;
        SStunServer = _settings.StunServer;
        SDownloadFolder = _settings.DownloadFolder;
        STransport = TransportChoices.First(c => c.Value == _settings.Transport);
        SEncryption = _settings.Encryption;
        SAskBeforeReceiving = _settings.AskBeforeReceiving;
        SVisibleNearby = _settings.VisibleNearby;
        STheme = ThemeChoices.First(c => c.Value == _settings.Theme);
    }

    [RelayCommand]
    private void SaveSettings()
    {
        bool nearbyChanged = _settings.VisibleNearby != SVisibleNearby || _settings.DeviceName != SDeviceName
                             || _settings.Encryption != SEncryption;
        _settings = new AppSettings
        {
            DeviceName = string.IsNullOrWhiteSpace(SDeviceName) ? Environment.MachineName : SDeviceName.Trim(),
            ServerHost = SServerHost.Trim(),
            ServerUdpPort = SServerUdpPort,
            ServerTcpPort = SServerTcpPort,
            ServerProbePort = SServerProbePort,
            StunServer = SStunServer.Trim(),
            DownloadFolder = string.IsNullOrWhiteSpace(SDownloadFolder) ? AppSettings.DefaultDownloadFolder : SDownloadFolder.Trim(),
            Transport = STransport?.Value ?? TransportMode.Auto,
            Encryption = SEncryption,
            AskBeforeReceiving = SAskBeforeReceiving,
            VisibleNearby = SVisibleNearby,
            Theme = STheme?.Value ?? ThemeMode.System,
            DesktopShortcutCreated = _settings.DesktopShortcutCreated,
        };
        try
        {
            _settings.Save();
            SettingsSavedText = "Zapisano ✓";
        }
        catch (Exception ex)
        {
            SettingsSavedText = $"Nie udało się zapisać: {ex.Message}";
        }
        LoadSettingsIntoForm();
        App.ApplyTheme(_settings.Theme);
        if (_session != null) _session.DownloadFolder = _settings.DownloadFolder;
        if (nearbyChanged) RestartNearby();
    }

    [RelayCommand]
    private void ResetSettings()
    {
        var defaults = new AppSettings();
        SDeviceName = defaults.DeviceName;
        SServerHost = defaults.ServerHost;
        SServerUdpPort = defaults.ServerUdpPort;
        SServerTcpPort = defaults.ServerTcpPort;
        SServerProbePort = defaults.ServerProbePort;
        SStunServer = defaults.StunServer;
        SDownloadFolder = defaults.DownloadFolder;
        STransport = TransportChoices[0];
        SEncryption = defaults.Encryption;
        SAskBeforeReceiving = defaults.AskBeforeReceiving;
        SVisibleNearby = defaults.VisibleNearby;
        STheme = ThemeChoices[0];
        SettingsSavedText = "Przywrócono domyślne – kliknij „Zapisz”, aby zatwierdzić.";
    }

    [RelayCommand]
    private async Task BrowseFolder()
    {
        if (Ui == null) return;
        var folder = await Ui.PickFolderAsync();
        if (folder != null) SDownloadFolder = folder;
    }

    // ================= dziennik =================

    [RelayCommand]
    private void ClearLog() => LogEntries.Clear();

    [RelayCommand]
    private async Task CopyLog()
    {
        if (Ui != null)
            await Ui.CopyTextAsync(string.Join(Environment.NewLine, LogEntries.Select(e => $"{e.Time} {e.Message}")));
    }

    public async Task ShutdownAsync()
    {
        _connectCts?.Cancel();
        if (_session != null) await _session.DisposeAsync();
        if (_lan != null) await _lan.DisposeAsync();
    }
}
