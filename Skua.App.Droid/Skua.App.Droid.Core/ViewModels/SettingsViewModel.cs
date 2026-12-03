using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skua.App.Droid.Core.Engine;
using Skua.App.Droid.Core.Hosting;
using Skua.App.Droid.Core.Scripts;
using Skua.App.Droid.Core.Settings;

namespace Skua.App.Droid.Core.ViewModels;

/// <summary>App settings, permission state, engine restart and build information, and the Tools hub.</summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly EngineHost _host;
    private bool _loading;

    public SettingsViewModel(AppServices services)
    {
        _services = services;
        _host = services.Host;
        Load(_host.Settings.Current);
        RefreshScriptTrust();
        Tools = new ToolsViewModel();
        GamePages = GameToolPages.AddTo(Tools, services);
        _notificationTools = NotificationTools.AddTo(Tools, services);
        SkillPages = SkillToolPages.AddTo(Tools, services);
        DiagnosticPages = DiagnosticsToolPages.AddTo(Tools, services);
        PacketPages = PacketToolPages.AddTo(Tools, services, GamePages.Store);
        CalendarPages = CalendarToolPages.AddTo(Tools, services);
        Tools.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ToolsViewModel.CurrentTitle) || e.PropertyName == nameof(ToolsViewModel.CurrentPage))
                OnPropertyChanged(nameof(Title));
        };
    }

    /// <summary>The game tool pages of the hub (Fast Travel, Loader, Grabber).</summary>
    public GameToolPages GamePages { get; }

    /// <summary>The skill tool pages of the hub (Advanced Skills, CoreBots options).</summary>
    public SkillToolPages SkillPages { get; }

    /// <summary>The packet tool pages of the hub (Packet Spammer, Packet Interceptor).</summary>
    public PacketToolPages PacketPages { get; }

    /// <summary>The Calendar page of the hub.</summary>
    public CalendarToolPages CalendarPages { get; }

    /// <summary>The Diagnostics page of the hub.</summary>
    public DiagnosticsToolPages DiagnosticPages { get; }

    /// <summary>"Settings", "Tools", or the open tool's title.</summary>
    public string Title => !ShowTools ? "Settings" : Tools.CurrentPage is null ? "Tools" : Tools.CurrentTitle;

    private readonly NotificationTools? _notificationTools;

    /// <summary>The Tools hub (opened from this page).</summary>
    public ToolsViewModel Tools { get; }

    /// <summary>The Tools hub is shown instead of the settings.</summary>
    [ObservableProperty]
    private bool _showTools;

    /// <summary>The Settings tab is shown.</summary>
    [ObservableProperty]
    private bool _isActive;

    partial void OnShowToolsChanged(bool value)
    {
        UpdateToolsVisible();
        OnPropertyChanged(nameof(Title));
    }

    partial void OnIsActiveChanged(bool value)
    {
        UpdateToolsVisible();
        if (value)
            RefreshScriptTrust(); // a sync or a trust choice may have changed it since
    }

    private bool _uiVisible = true;

    /// <summary>The app's UI shows (Android: activity started) or not; hidden, the tool pages read nothing.</summary>
    public void SetUiVisible(bool visible)
    {
        _uiVisible = visible;
        UpdateToolsVisible();
    }

    private void UpdateToolsVisible()
    {
        if (_notificationTools is not null)
            _notificationTools.Visible = IsActive && ShowTools;
        DiagnosticPages.Visible = IsActive && ShowTools && _uiVisible;
        PacketPages.Visible = IsActive && ShowTools && _uiVisible;
        CalendarPages.Visible = IsActive && ShowTools && _uiVisible;
    }

    [RelayCommand]
    private void OpenTools() => ShowTools = true;

    [RelayCommand]
    private void CloseTools() => ShowTools = false;

    /// <summary>Back on this tab: closes an open tool page, then the Tools hub; false when the settings are shown.</summary>
    public bool CloseSubPage()
    {
        if (!ShowTools)
            return false;
        if (GamePages.CancelQuestion() || PacketPages.CancelQuestion())
            return true;
        if (SkillPages.GoBack())
            return true;
        if (!Tools.CloseSubPage())
            ShowTools = false;
        return true;
    }

    public void Dispose()
    {
        _notificationTools?.Dispose();
        DiagnosticPages.Dispose();
        PacketPages.Dispose();
        CalendarPages.Dispose();
    }

    [ObservableProperty]
    private bool _autoReconnect;

    [ObservableProperty]
    private bool _autoRestartOnMemory;

    [ObservableProperty]
    private decimal? _memoryThresholdMb;

    [ObservableProperty]
    private bool _wifiLock;

    [ObservableProperty]
    private string _clientVersion = string.Empty;

    [ObservableProperty]
    private bool _hasRememberedPassword;

    [ObservableProperty]
    private bool _notificationsAllowed;

    [ObservableProperty]
    private bool _batteryExempt;

    [ObservableProperty]
    private string _memoryText = string.Empty;

    [ObservableProperty]
    private string? _message;

    public decimal MinThreshold => AppSettings.MinMemoryThresholdMb;

    public decimal MaxThreshold => AppSettings.MaxMemoryThresholdMb;

    public bool CanRestart => _host.Platform.CanRestartProcess;

    public string VersionText => $"VibeSkua Android {_host.Platform.AppVersion}";

    public string DeviceText => _host.Platform.DeviceDescription;

    public string ScriptsPath => _services.Paths.ScriptsDir;

    public string ScriptSupportText => _host.Engine.ScriptSupport.Available ? "Scripts: available" : "Scripts: " + _host.Engine.ScriptSupport.Reason;

    public bool CanRememberPasswords => _host.Vault.IsAvailable;

    private void Load(AppSettings s)
    {
        _loading = true;
        AutoReconnect = s.AutoReconnect;
        AutoRestartOnMemory = s.AutoRestartOnMemory;
        MemoryThresholdMb = s.MemoryThresholdMb;
        WifiLock = s.WifiLockWhileScriptRuns;
        ThermalPause = s.ThermalPause;
        ThermalLevelIndex = Math.Clamp(s.ThermalPauseLevel, 2, 5) - 2;
        ThermalPauseScript = s.ThermalPauseScript;
        ClientVersion = s.ClientVersion ?? string.Empty;
        HasRememberedPassword = _host.RememberedAccount is not null; // metadata only, nothing decrypted
        _loading = false;
    }

    partial void OnAutoReconnectChanged(bool value) => Save(s => s with { AutoReconnect = value });

    partial void OnAutoRestartOnMemoryChanged(bool value) => Save(s => s with { AutoRestartOnMemory = value });

    partial void OnMemoryThresholdMbChanged(decimal? value)
    {
        if (value is decimal mb)
            Save(s => s with { MemoryThresholdMb = (int)mb });
    }

    partial void OnWifiLockChanged(bool value) => Save(s => s with { WifiLockWhileScriptRuns = value });

    partial void OnClientVersionChanged(string value) => Save(s => s with { ClientVersion = value });

    private void Save(Func<AppSettings, AppSettings> change)
    {
        if (_loading)
            return;
        try
        {
            _host.Settings.Update(change);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Message = $"Could not save settings: {e.Message}";
        }
    }

    // ------------------------------------------------------------------ script check

    /// <summary>The script check exists in this host (Settings shows its switch).</summary>
    public bool HasScriptTrust => _services.ScriptTrust is not null;

    /// <summary>Check scripts before they run (default on). Stored sealed with the trust key, not in settings.json, so a script cannot switch it off by writing a file.</summary>
    [ObservableProperty]
    private bool _scriptCheckEnabled = true;

    /// <summary>What the check knows: the official list and how many versions are always trusted.</summary>
    [ObservableProperty]
    private string _scriptTrustText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ForgetTrustedScriptsCommand))]
    private int _trustedScriptCount;

    private bool _loadingTrust;

    /// <summary>Reads the check's state on a worker thread (the first read may decrypt the trust key).</summary>
    public void RefreshScriptTrust()
    {
        if (_services.ScriptTrust is not { } trust)
            return;
        _ = Task.Run(() =>
        {
            ScriptTrustStore store = trust.Store;
            bool enabled = store.CheckEnabled;
            OfficialListInfo official = store.Official;
            int trusted = store.Trusted.Count;
            string text = (official.Available
                    ? $"Checked against {official.Scripts} community scripts (list from {official.SyncedAt!.Value.ToLocalTime():yyyy-MM-dd HH:mm})."
                    : "No checked list of community scripts yet: sync community scripts (Scripts page) once, or every script asks first.")
                + $" {trusted} version(s) always trusted."
                + (store.Problem is string problem ? " " + problem : string.Empty);
            _services.Dispatcher.Post(() =>
            {
                _loadingTrust = true;
                ScriptCheckEnabled = enabled;
                _loadingTrust = false;
                TrustedScriptCount = trusted;
                ScriptTrustText = text;
            });
        });
    }

    partial void OnScriptCheckEnabledChanged(bool value)
    {
        if (_loadingTrust || _services.ScriptTrust is not { } trust)
            return;
        _ = Task.Run(() =>
        {
            string message;
            try
            {
                trust.Store.SetCheckEnabled(value);
                message = value
                    ? "Scripts are checked before they run."
                    : "Scripts now run without the check, including in the queue and the army. Turn it back on any time.";
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                message = $"Could not change the script check: {e.Message}";
            }
            _services.Dispatcher.Post(() => Message = message);
            RefreshScriptTrust();
        });
    }

    private bool CanForgetTrustedScripts() => TrustedScriptCount > 0;

    [RelayCommand(CanExecute = nameof(CanForgetTrustedScripts))]
    private void ForgetTrustedScripts()
    {
        if (_services.ScriptTrust is not { } trust)
            return;
        _ = Task.Run(() =>
        {
            string message;
            try
            {
                trust.Store.ForgetTrusted();
                message = "Trusted script versions forgotten: scripts that are not community versions ask again.";
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                message = $"Could not forget them: {e.Message}";
            }
            _services.Dispatcher.Post(() => Message = message);
            RefreshScriptTrust();
        });
    }

    // ------------------------------------------------------------------ cool-down

    /// <summary>The cool-down exists here (Android).</summary>
    public bool HasThermal => _services.Thermal is not null;

    /// <summary>The levels offered for the cool-down (index 0 = MODERATE).</summary>
    public IReadOnlyList<string> ThermalLevels { get; } = ["MODERATE", "SEVERE (throttling starts)", "CRITICAL", "EMERGENCY"];

    [ObservableProperty]
    private bool _thermalPause;

    [ObservableProperty]
    private int _thermalLevelIndex = 1;

    [ObservableProperty]
    private bool _thermalPauseScript;

    /// <summary>The heat and battery now.</summary>
    [ObservableProperty]
    private string _thermalText = string.Empty;

    partial void OnThermalPauseChanged(bool value) => Save(s => s with { ThermalPause = value });

    partial void OnThermalLevelIndexChanged(int value)
    {
        if (value >= 0)
            Save(s => s with { ThermalPauseLevel = value + 2 });
    }

    partial void OnThermalPauseScriptChanged(bool value) => Save(s => s with { ThermalPauseScript = value });

    [RelayCommand]
    private void ForgetPassword()
    {
        _host.ForgetPassword();
        HasRememberedPassword = false;
        Message = "The saved password was deleted.";
    }

    [RelayCommand]
    private void RequestNotifications() => _host.Platform.RequestNotificationPermission();

    [RelayCommand]
    private void RequestBatteryExemption() => _host.Platform.RequestIgnoreBatteryOptimizations();

    [RelayCommand]
    private void RestartEngine()
    {
        if (!_host.Platform.CanRestartProcess)
        {
            Message = "Restart is only available on Android.";
            return;
        }
        if (!_host.RequestRestart("restart requested in settings"))
            Message = "Stop the script first.";
    }

    public void RefreshPlatformState()
    {
        if (_services.Thermal is { } thermal)
        {
            Diagnostics.ThermalSample? last = thermal.Last;
            ThermalText = last is null ? string.Empty : "Now: " + last.Describe() + (thermal.Holding ? " (the queue is held)" : string.Empty);
        }
        NotificationsAllowed = _host.Platform.NotificationsAllowed;
        BatteryExempt = _host.Platform.IgnoringBatteryOptimizations;
    }

    internal void Apply(EngineSnapshot s)
    {
        GamePages.Apply(s);
        SkillPages.Apply(s);
        PacketPages.Apply(s);
        MemoryText = $"{Formatting.Memory(s.Memory)}, peak {(s.Memory.PeakRssBytes < 0 ? "n/a" : $"{s.Memory.PeakRssBytes / 1048576.0:0} MB")}";
    }
}
