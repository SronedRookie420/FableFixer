using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Ellipse = System.Windows.Shapes.Ellipse;
using Path = System.IO.Path;

namespace FableFixer;

public partial class MainWindow : Window
{
    private sealed record FpsPresetOption(string Label, int FpsValue, bool IsCustom = false)
    {
        public override string ToString() => Label;
    }

    private enum XuidPromptAction { Cancel, UseXuid, SkipDlc }
    private enum PreLaunchAction { Cancel, LaunchNow, EnableBorderlessAndLaunch, OpenGraphicsTab }
    private enum ExpressSetupMode { OfficialGfwlOnline, XllnLanOrOffline }

    private sealed class ExpressWizardResult
    {
        public bool Confirmed { get; set; }
        public ExpressSetupMode Mode { get; set; } = ExpressSetupMode.OfficialGfwlOnline;
        public bool IncludeAll64Dlc { get; set; } = true;
        public bool ApplyFirewall { get; set; } = true;
        public bool ApplyLaaPatch { get; set; }
        public string Gamertag { get; set; } = string.Empty;
        public string OfficialHexXuid { get; set; } = string.Empty;
        public bool ConfirmedOwnership { get; set; }
        public string LanProfileName { get; set; } = string.Empty;
        public string LanHexXuid { get; set; } = string.Empty;
        public LanNetworkMode LanMode { get; set; } = LanNetworkMode.LocalLanWifi;
        public LanNetworkAdapterInfo? SelectedAdapter { get; set; }
        public string LanBroadcast { get; set; } = string.Empty;
        public int LanBasePort { get; set; } = LanAndLegacyGfwlService.DefaultXllnBasePort;
        public bool LanEnableXhvVoice { get; set; }
    }

    private readonly LogService _log;
    private readonly SettingsService _settingsService;
    private readonly MirrorDownloadService _downloader;
    private readonly GameDetectionAndSystemService _gameSystemService;
    private readonly SaveBackupService _saveBackupService;
    private readonly GfwlService _gfwlService;
    private readonly XuidService _xuidService;
    private readonly DlcService _dlcService;
    private readonly GraphicsAndFpsService _graphicsService;
    private readonly ReShadeModService _reShadeService;
    private readonly CoopVoiceService _voiceService;
    private readonly LanAndLegacyGfwlService _lanService;
    private readonly SaveEditorService _saveEditorService;
    private readonly SystemTrayService _trayService;

    private UserSettings _settings = new();
    private GameInstallInfo _gameInfo = new();
    private SystemPrereqStatus _systemStatus = new();
    private GfwlStatus _gfwlStatus = new();
    private SaveFolderStatus _saveStatus = new();
    private DlcStatus _dlcStatus = new();
    private MonitorAndGpuInfo _monitorInfo = new();
    private VideoOptionsConfig _videoOptions = new();
    private EngineVisualFixesConfig _engineVisuals = new();
    private DxvkStatus _dxvkStatus = new();
    private ReShadeStatus _reShadeStatus = new();
    private NativeVoiceDiagnosticStatus _voiceDiagStatus = new();
    private LanLegacyStatus _lanStatus = new();
    private ScriptInjectorStatus _scriptStatus = new();
    private List<LanNetworkAdapterInfo> _lanAdapters = new();
    private List<HeroSaveSlotInfo> _editorSlots = new();
    private List<DiscoveredVoicePeer> _discoveredVoicePeers = new();
    private List<string> _discoveredRadminNeighborIps = new();
    private readonly HashSet<string> _autoSyncedProfileXuids = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _activeCts;
    private bool _isInitializing = true;
    private bool _isUpdatingGraphicsUi;
    private bool _isUpdatingEngineVisualsUi;
    private bool _isUpdatingReShadeUi;
    private bool _isUpdatingVoiceUi;
    private bool _isUpdatingLanUi;
    private bool _isUpdatingEditorUi;
    private bool _isBusy;
    private bool _shownTrayBalloon;

    public MainWindow()
    {
        _log = new LogService();
        _settingsService = new SettingsService(_log);
        _downloader = new MirrorDownloadService(_log);
        _gameSystemService = new GameDetectionAndSystemService(_log);
        _saveBackupService = new SaveBackupService(_log);
        _gfwlService = new GfwlService(_log, _downloader);
        _xuidService = new XuidService(_log);
        _dlcService = new DlcService(_log, _downloader, _xuidService);
        _graphicsService = new GraphicsAndFpsService(_log, _downloader);
        _reShadeService = new ReShadeModService(_log, _downloader);
        _voiceService = new CoopVoiceService(_log);
        _lanService = new LanAndLegacyGfwlService(_log, _downloader);
        _saveEditorService = new SaveEditorService(_log, _downloader, _saveBackupService, _dlcService);
        _trayService = new SystemTrayService(this);

        InitializeComponent();
        AppUiHelper.ApplyWindowIcon(this);

        _log.EntryAdded += OnLogEntryAdded;
        _log.Cleared += OnLogCleared;
        _voiceService.MicLevelUpdated += OnVoiceMicLevelUpdated;
        _voiceService.SessionStateChanged += OnVoiceSessionStateChanged;
        _voiceService.DiscoveredPeersUpdated += OnVoiceDiscoveredPeersUpdated;

        WireSystemTrayEvents();
        Loaded += MainWindow_Loaded;
    }

    private void WireSystemTrayEvents()
    {
        _trayService.QueryTrayMenuState = () =>
        {
            CoopVoiceSessionState vs = _voiceService.GetCurrentState();
            string modeLabel = _lanStatus.IsXllnInstalled ? "XLLN LAN" : "Official GFWL";
            return (_voiceService.IsActive && !_voiceService.IsMicTestMode,
                    _voiceService.IsMuted,
                    _voiceService.TransmissionMode == VoiceTransmissionMode.PushToTalk,
                    modeLabel,
                    vs.ConnectedPeerCount);
        };
        _trayService.OpenRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
        _trayService.LaunchGameRequested += () => Dispatcher.BeginInvoke(() => _ = LaunchGameDirectFromTrayAsync());
        _trayService.ReapplyBorderlessRequested += () => Dispatcher.BeginInvoke(async () =>
        {
            var (w, h) = ParseResolutionInputs();
            OperationResult res = await _graphicsService.ApplyBorderlessToRunningGameAsync(w, h);
            if (!res.Success) _trayService.ShowBalloon(AppMetadata.AppName, res.Message);
        });
        _trayService.ToggleAutoVoiceRequested += () => Dispatcher.BeginInvoke(() => BtnVoiceToggleAuto_Click(this, new RoutedEventArgs()));
        _trayService.ToggleMuteRequested += () => Dispatcher.BeginInvoke(() => { if (_voiceService.IsActive) BtnVoiceMute_Click(this, new RoutedEventArgs()); });
        _trayService.ToggleVoiceModeRequested += () => Dispatcher.BeginInvoke(() =>
        {
            bool nextOpen = _voiceService.TransmissionMode == VoiceTransmissionMode.PushToTalk;
            _isUpdatingVoiceUi = true; RadVoiceOpenMic.IsChecked = nextOpen; RadVoicePtt.IsChecked = !nextOpen; _isUpdatingVoiceUi = false;
            _voiceService.TransmissionMode = nextOpen ? VoiceTransmissionMode.OpenMicNoiseGate : VoiceTransmissionMode.PushToTalk;
            SaveCurrentSettings(); UpdateTrayTooltip();
            _log.Info($"Switched Voice mode via Tray -> {(nextOpen ? "Open Mic" : $"Push-to-Talk ({GetSelectedVoicePttKey()})")}.");
        });
        _trayService.QuitRequested += () => Dispatcher.BeginInvoke(() => Close());
    }

    private void Window_StateChanged(object? sender, EventArgs e) { if (!_isInitializing && WindowState == WindowState.Minimized && ChkMinimizeToTray.IsChecked == true) SendToTray(); }
    private void BtnMinimizeToTray_Click(object sender, RoutedEventArgs e) => SendToTray();

    private void SendToTray()
    {
        try { _trayService.Initialize(); } catch { }
        ShowInTaskbar = false; Hide();
        if (!_shownTrayBalloon)
        {
            _shownTrayBalloon = true;
            _trayService.ShowBalloon($"{AppMetadata.AppName} v{AppMetadata.Version}", _voiceService.IsActive
                ? "Voice Controls & Smart Borderless are running quietly in the background. Right-click this icon anytime!"
                : "Running in the System Tray. Right-click this icon to Launch Fable III, Re-Apply Borderless, or Start Voice!");
        }
    }

    private void RestoreFromTray()
    {
        Show(); ShowInTaskbar = true;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate(); Focus(); _trayService.BringOwnerWindowToForeground();
    }

    private void UpdateTrayTooltip()
    {
        string mode = _lanStatus.IsXllnInstalled ? "XLLN LAN" : "Official GFWL";
        string tag = _voiceService.IsBuiltInGameVoiceMode ? "Game Voice" : "Voice";
        string voice = _voiceService.IsActive
            ? (_voiceService.IsMuted ? $"{tag}: MUTED" : _voiceService.IsBuiltInGameVoiceMode
                ? $"{tag}: {(_voiceService.TransmissionMode == VoiceTransmissionMode.PushToTalk ? $"PTT ({_voiceService.PttKey})" : "Open Mic")}"
                : $"{tag}: {(_voiceService.GetCurrentState().ConnectedPeerCount > 0 ? $"{_voiceService.GetCurrentState().ConnectedPeerCount} Connected" : "Auto-Ready")}")
            : "Voice: Off";
        _trayService.UpdateTooltip($"{AppMetadata.AppName} v{AppMetadata.Version} • {mode} • {voice}");
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            TxtHeaderVersion.Text = $"v{AppMetadata.Version}  •  by {AppMetadata.Author}";
            UpdateAdminBadge();
            _log.Info($"{AppMetadata.AppName} v{AppMetadata.Version} by {AppMetadata.Author} starting...");

            _settings = _settingsService.Load();
            if (_settings.LanBasePort == 1000) _settings.LanBasePort = LanAndLegacyGfwlService.DefaultXllnBasePort;

            ApplySettingsToUi();
            UpdateEditionGuidance();
            UpdateEmbeddedResourcesIndicator();
            ApplyLogDrawerVisualState(_settings.IsLogDrawerExpanded);

            CmbLuaCatalogItem.ItemsSource = SaveEditorService.GetLuaItemCatalog();
            if (CmbLuaCatalogItem.Items.Count > 0) CmbLuaCatalogItem.SelectedIndex = 0;

            var monTask = RunWithTimeoutAsync(_graphicsService.DetectMonitorAndGpuAsync(), TimeSpan.FromSeconds(4), new MonitorAndGpuInfo());
            var netTask = RunWithTimeoutAsync(_lanService.DetectNetworkAdaptersAsync(), TimeSpan.FromSeconds(4), new List<LanNetworkAdapterInfo>());
            var voiceTask = RunWithTimeoutAsync(_voiceService.InspectNativeVoiceStatusAsync(), TimeSpan.FromSeconds(4), new NativeVoiceDiagnosticStatus { Summary = "Audio check timed out — click Refresh Audio on Tab 2." });
            await Task.WhenAll(monTask, netTask, voiceTask);

            _monitorInfo = await monTask;
            _lanAdapters = await netTask;
            _voiceDiagStatus = await voiceTask;

            PopulateGraphicsMonitorAndFpsControls();
            AutoSelectRadminModeIfOnline();
            PopulateLanNetworkAdaptersUi();
            PopulateVoiceDevicesUi();

            _isInitializing = false;
            UpdateLanControlsEnabledState();
            UpdateVoiceEngineVisuals();

            _log.Info($"Display detected: {_monitorInfo.GpuName} — {_monitorInfo.CurrentWidth}x{_monitorInfo.CurrentHeight} @ {_monitorInfo.CurrentRefreshHz}Hz (Max {_monitorInfo.MaxRefreshHz}Hz).");
            if (_lanAdapters.Any(a => a.IsRadminVpn))
                _log.Info($"Radmin VPN adapter detected online: {_lanAdapters.First(a => a.IsRadminVpn).IpAddress} (auto-selected Radmin mode & scanning peers).");
            if (!LogService.IsRunningAsAdministrator())
                _log.Warn("App is not running elevated. Some GFWL/Registry/Firewall/Vulkan Layer/ETW Voice steps require Administrator privileges.");

            await RefreshAllStatusesAsync(autoDetectIfUnset: true, reloadVideoOptions: true);
            await RefreshDiscoveredLanPeersAsync(autoBindToConfig: _gameInfo.HasXllnDll);
            if (_settings.VoiceAutoStartWithApp && !_voiceService.IsActive) await StartActiveVoiceEngineFromUiAsync(showErrorPopup: false);

            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                try { _trayService.Initialize(); UpdateTrayTooltip(); }
                catch (Exception trayEx) { _log.Warn($"System Tray init note: {trayEx.Message}"); }
            });
            _log.Success($"{AppMetadata.AppName} v{AppMetadata.Version} dashboard ready.");
        }
        catch (Exception ex) { _isInitializing = false; _log.Error("Error during startup initialization", ex); }
    }

    private void AutoSelectRadminModeIfOnline()
    {
        if (!_lanAdapters.Any(a => a.IsRadminVpn) || GetSelectedLanNetworkMode() != LanNetworkMode.LocalLanWifi) return;
        bool prev = _isUpdatingLanUi; _isUpdatingLanUi = true;
        RadLanRadmin.IsChecked = true; _settings.LanNetworkMode = LanNetworkMode.RadminVpn;
        string b = TxtLanBroadcastAddress.Text.Trim();
        if (b.Equals("26.255.255.255", StringComparison.OrdinalIgnoreCase) || b.Equals("26.255.255.255:0", StringComparison.OrdinalIgnoreCase)) TxtLanBroadcastAddress.Text = string.Empty;
        _isUpdatingLanUi = prev;
    }

    private static async Task<T> RunWithTimeoutAsync<T>(Task<T> task, TimeSpan timeout, T fallback)
    {
        try { return await Task.WhenAny(task, Task.Delay(timeout)) == task ? await task : fallback; }
        catch { return fallback; }
    }

    private void UpdateAdminBadge()
    {
        bool isAdmin = LogService.IsRunningAsAdministrator();
        BadgeAdmin.Background = GetBrush(isAdmin ? "StatusGoodBgBrush" : "StatusWarnBgBrush");
        BadgeAdmin.BorderBrush = GetBrush(isAdmin ? "StatusGoodBrush" : "StatusWarnBrush");
        TxtAdminBadge.Foreground = GetBrush(isAdmin ? "StatusGoodBrush" : "StatusWarnBrush");
        TxtAdminBadge.Text = isAdmin ? "ADMIN ELEVATED" : "NOT ELEVATED";
    }

    private void ApplySettingsToUi()
    {
        RadEditionSteam.IsChecked = _settings.Edition == GameEdition.Steam;
        RadEditionRetail.IsChecked = _settings.Edition == GameEdition.RetailDisc;
        RadEditionOther.IsChecked = _settings.Edition == GameEdition.OtherCustom;
        ChkExpressSkipDlc.IsChecked = _settings.SkipDlc; ChkSkipDlcTab.IsChecked = _settings.SkipDlc;
        ChkExpressApplyLaa.IsChecked = _settings.EnableLaaPatch; ChkExpressFirewall.IsChecked = _settings.ApplyFirewallRules;
        RadDisplayBorderless.IsChecked = _settings.PreferredDisplayMode == DisplayModeChoice.BorderlessFullscreen;
        RadDisplayFullscreen.IsChecked = _settings.PreferredDisplayMode == DisplayModeChoice.ExclusiveFullscreen;
        RadDisplayWindowed.IsChecked = _settings.PreferredDisplayMode == DisplayModeChoice.Windowed;
        RadSyncVrr.IsChecked = _settings.PreferredSyncMode == SyncModeChoice.GsyncFreeSyncVrr;
        RadSyncOff.IsChecked = _settings.PreferredSyncMode == SyncModeChoice.VSyncOffLowLatency;
        RadSyncOn.IsChecked = _settings.PreferredSyncMode == SyncModeChoice.VSyncOnTearFree;
        ChkEnableDxvkHudFps.IsChecked = _settings.EnableDxvkHudFps ?? _settings.EnableDxvkHud;
        ChkEnableDxvkHudFrametimes.IsChecked = _settings.EnableDxvkHudFrametimes;
        ChkEnableDxvkHudApi.IsChecked = _settings.EnableDxvkHudApi;
        ChkDxvkAniso16x.IsChecked = _settings.DxvkForceAnisotropy16x;
        ChkDxvkSharpTerrainLod.IsChecked = _settings.DxvkSharpTerrainLodBias;
        ChkDxvkAntiFlickerGpl.IsChecked = _settings.DxvkAntiFlickerPipeline;
        ChkDxvkStrictFloat.IsChecked = _settings.DxvkStrictFloatEmulation;
        ChkLockVideoOptionsRo.IsChecked = _settings.LockVideoOptionsReadOnly;
        ChkAutoBorderlessOnLaunch.IsChecked = _settings.AutoBorderlessOnLaunch;
        ChkAskGraphicsBeforeLaunch.IsChecked = !_settings.SkipPreLaunchGraphicsPrompt;

        _isUpdatingReShadeUi = true; SelectReShadePresetCombo(_settings.PreferredReShadePreset); _isUpdatingReShadeUi = false;

        _isUpdatingVoiceUi = true; _isUpdatingLanUi = true;
        bool useGameVoice = _settings.LanEnableVoiceChat;
        RadVoiceEngineGame.IsChecked = useGameVoice; RadVoiceEngineApp.IsChecked = !useGameVoice; ChkLanEnableVoice.IsChecked = useGameVoice;
        ChkMinimizeToTray.IsChecked = _settings.MinimizeToTray; ChkVoiceAutoStart.IsChecked = _settings.VoiceAutoStartWithApp;
        TxtVoiceRemoteIp.Text = _settings.VoiceRemoteHostIp;
        TxtVoicePort.Text = (_settings.VoicePort is >= 1024 and <= 65000 ? _settings.VoicePort : 27960).ToString();
        RadVoicePtt.IsChecked = _settings.VoiceTransmissionMode == VoiceTransmissionMode.PushToTalk;
        RadVoiceOpenMic.IsChecked = _settings.VoiceTransmissionMode == VoiceTransmissionMode.OpenMicNoiseGate;
        SelectVoicePttKeyCombo(_settings.VoicePttKey);
        SldVoiceNoiseGate.Value = Math.Clamp(_settings.VoiceNoiseGatePercent, 0, 60); TxtVoiceGateVal.Text = $"{(int)SldVoiceNoiseGate.Value}%";
        SldVoiceOutputVolume.Value = Math.Clamp(_settings.VoiceOutputVolumePercent, 20, 200); TxtVoiceVolVal.Text = $"{(int)SldVoiceOutputVolume.Value}%";
        _voiceService.ApplyPreferences(_settings.VoiceTransmissionMode, _settings.VoicePttKey, (int)SldVoiceNoiseGate.Value, (int)SldVoiceOutputVolume.Value);

        TxtGamertag.Text = _settings.Gamertag; TxtHexXuid.Text = _settings.HexXuid;
        ChkConfirmOwnershipLegacy.IsChecked = _settings.ConfirmedOwnershipForLegacyGfwl;
        string localProf = string.IsNullOrWhiteSpace(_settings.LanLocalProfileName) ? LanAndLegacyGfwlService.GetDefaultLocalProfileName() : _settings.LanLocalProfileName;
        TxtLanProfileName.Text = localProf;
        TxtLanHexXuid.Text = XuidService.TryNormalizeHexXuid(_settings.LanLocalHexXuid, out string normLocal, out _, out _) ? normLocal : LanAndLegacyGfwlService.GenerateLocalHexXuid(localProf);
        RadLanWifi.IsChecked = _settings.LanNetworkMode == LanNetworkMode.LocalLanWifi;
        RadLanRadmin.IsChecked = _settings.LanNetworkMode == LanNetworkMode.RadminVpn;
        RadLanDirectIp.IsChecked = _settings.LanNetworkMode == LanNetworkMode.DirectIpHost;
        RadLanXllnHub.IsChecked = _settings.LanNetworkMode == LanNetworkMode.XllnOnlineHub;
        RadLanSoloOffline.IsChecked = _settings.LanNetworkMode == LanNetworkMode.SoloOfflineOnly;
        TxtLanBroadcastAddress.Text = _settings.LanBroadcastAddress;
        TxtLanBasePort.Text = (_settings.LanBasePort >= 1000 ? _settings.LanBasePort : LanAndLegacyGfwlService.DefaultXllnBasePort).ToString();
        _isUpdatingLanUi = false; _isUpdatingVoiceUi = false;

        TxtManualGfwlPath.Text = File.Exists(_settings.ManualGfwlPath) ? _settings.ManualGfwlPath : string.Empty;
        TxtManualInqCab.Text = File.Exists(_settings.ManualInquisitorCabPath) ? _settings.ManualInquisitorCabPath : string.Empty;
        TxtManualUndCab.Text = File.Exists(_settings.ManualUnderstoneCabPath) ? _settings.ManualUnderstoneCabPath : string.Empty;
        TxtManualTkCab.Text = File.Exists(_settings.ManualTraitorsKeepCabPath) ? _settings.ManualTraitorsKeepCabPath : string.Empty;
        TxtManualTkLics.Text = File.Exists(_settings.ManualTkLicensesPath) ? _settings.ManualTkLicensesPath : string.Empty;
        TxtManualXmb.Text = File.Exists(_settings.ManualXmbPath) ? _settings.ManualXmbPath : string.Empty;
        TxtManualCoinGolf.Text = File.Exists(_settings.ManualCoinGolfPath) ? _settings.ManualCoinGolfPath : string.Empty;
        TxtManualTkFixes.Text = File.Exists(_settings.ManualTkFixesPath) ? _settings.ManualTkFixesPath : string.Empty;
        UpdateXuidValidationUi(); UpdateLanXuidValidationUi();
    }

    private void SaveCurrentSettings()
    {
        if (_isInitializing) return;
        _settings.GameDirectory = _gameInfo.IsDetected ? _gameInfo.GameDirectory : TxtGameFolder.Text.Trim();
        _settings.Edition = GetSelectedEdition();
        _settings.ActiveProfile = _gameInfo.HasXllnDll ? ActiveLauncherProfile.XllnLanLocal : ActiveLauncherProfile.OfficialGfwl;
        _settings.Gamertag = TxtGamertag.Text.Trim(); _settings.HexXuid = TxtHexXuid.Text.Trim().ToUpperInvariant();
        _settings.SkipDlc = ChkExpressSkipDlc.IsChecked == true; _settings.EnableLaaPatch = ChkExpressApplyLaa.IsChecked == true; _settings.ApplyFirewallRules = ChkExpressFirewall.IsChecked == true;
        _settings.PreferredDisplayMode = GetSelectedDisplayMode(); _settings.PreferredSyncMode = GetSelectedSyncMode(); _settings.PreferredFpsCap = ParseFpsCapInput();
        bool hudFps = ChkEnableDxvkHudFps.IsChecked == true, hudFt = ChkEnableDxvkHudFrametimes.IsChecked == true, hudApi = ChkEnableDxvkHudApi.IsChecked == true;
        _settings.EnableDxvkHudFps = hudFps; _settings.EnableDxvkHudFrametimes = hudFt; _settings.EnableDxvkHudApi = hudApi; _settings.EnableDxvkHud = hudFps || hudFt || hudApi;
        _settings.DxvkForceAnisotropy16x = ChkDxvkAniso16x.IsChecked == true; _settings.DxvkSharpTerrainLodBias = ChkDxvkSharpTerrainLod.IsChecked == true;
        _settings.DxvkAntiFlickerPipeline = ChkDxvkAntiFlickerGpl.IsChecked == true; _settings.DxvkStrictFloatEmulation = ChkDxvkStrictFloat.IsChecked == true;
        _settings.EngineRemoveFresnelOutline = ChkEngineRemoveFresnel.IsChecked == true; _settings.EngineDisableTemporalAA = ChkEngineDisableTemporalAA.IsChecked == true;
        _settings.EngineDisableDepthOfField = ChkEngineDisableDof.IsChecked == true; _settings.EngineDisableSaturationMask = ChkEngineDisableSatMask.IsChecked == true;
        _settings.EngineDisableMotionBlurPass = ChkEngineDisableMotionBlur.IsChecked == true; _settings.EngineDisableRadialBlur = ChkEngineDisableRadialBlur.IsChecked == true;
        _settings.EngineDisableBloomPass = ChkEngineDisableBloom.IsChecked == true; _settings.EngineDisableSsaa = ChkEngineDisableSsaa.IsChecked == true;
        _settings.EngineBoostDistantHillsAndLod = ChkEngineBoostDistantHills.IsChecked == true;
        _settings.PreferredReShadePreset = GetSelectedReShadePreset();
        _settings.LockVideoOptionsReadOnly = ChkLockVideoOptionsRo.IsChecked == true; _settings.AutoBorderlessOnLaunch = ChkAutoBorderlessOnLaunch.IsChecked == true;
        _settings.SkipPreLaunchGraphicsPrompt = ChkAskGraphicsBeforeLaunch.IsChecked != true;
        _settings.MinimizeToTray = ChkMinimizeToTray.IsChecked == true; _settings.VoiceAutoStartWithApp = ChkVoiceAutoStart.IsChecked == true;
        _settings.VoicePreferredInputDevice = (CmbVoiceInputDevice.SelectedItem as AudioDeviceInfo)?.Name ?? string.Empty;
        _settings.VoicePreferredOutputDevice = (CmbVoiceOutputDevice.SelectedItem as AudioDeviceInfo)?.Name ?? string.Empty;
        _settings.VoiceRemoteHostIp = TxtVoiceRemoteIp.Text.Trim(); _settings.VoicePort = ParseVoicePort();
        _settings.VoiceTransmissionMode = RadVoiceOpenMic.IsChecked == true ? VoiceTransmissionMode.OpenMicNoiseGate : VoiceTransmissionMode.PushToTalk;
        _settings.VoicePttKey = GetSelectedVoicePttKey(); _settings.VoiceNoiseGatePercent = (int)SldVoiceNoiseGate.Value; _settings.VoiceOutputVolumePercent = (int)SldVoiceOutputVolume.Value;
        _settings.IsLogDrawerExpanded = PanelLogDrawerContent.Visibility == Visibility.Visible;
        _settings.ConfirmedOwnershipForLegacyGfwl = ChkConfirmOwnershipLegacy.IsChecked == true;
        _settings.LanLocalProfileName = TxtLanProfileName.Text.Trim(); _settings.LanLocalHexXuid = TxtLanHexXuid.Text.Trim().ToUpperInvariant();
        _settings.LanNetworkMode = GetSelectedLanNetworkMode(); _settings.LanBroadcastAddress = TxtLanBroadcastAddress.Text.Trim(); _settings.LanBasePort = ParseLanBasePort();
        _settings.LanEnableVoiceChat = GetSelectedVoiceEngine() == VoiceEngineKind.BuiltInGameVoice;
        _settings.ManualGfwlPath = TxtManualGfwlPath.Text.Trim(); _settings.ManualInquisitorCabPath = TxtManualInqCab.Text.Trim();
        _settings.ManualUnderstoneCabPath = TxtManualUndCab.Text.Trim(); _settings.ManualTraitorsKeepCabPath = TxtManualTkCab.Text.Trim();
        _settings.ManualTkLicensesPath = TxtManualTkLics.Text.Trim(); _settings.ManualXmbPath = TxtManualXmb.Text.Trim();
        _settings.ManualCoinGolfPath = TxtManualCoinGolf.Text.Trim(); _settings.ManualTkFixesPath = TxtManualTkFixes.Text.Trim();
        _settingsService.Save(_settings);
    }

    private string GetEffectiveActiveHexXuid()
    {
        if (_gameInfo.HasXllnDll)
        {
            if (_saveStatus.XllnLanProfile is { NormalizedHexXuid.Length: 16 } det) return det.NormalizedHexXuid;
            if (XuidService.TryNormalizeHexXuid(TxtLanHexXuid.Text, out string lx, out _, out _)) return lx;
        }
        return TxtHexXuid.Text;
    }

    private List<string> GetAllConfiguredProfileHexXuids(string? primaryOverride = null)
    {
        List<string?> c = new();
        if (!string.IsNullOrWhiteSpace(primaryOverride)) c.Add(primaryOverride);
        c.Add(TxtHexXuid.Text); if (_saveStatus.OfficialGfwlProfile is { NormalizedHexXuid.Length: 16 } g) c.Add(g.NormalizedHexXuid);
        c.Add(TxtLanHexXuid.Text); if (_saveStatus.XllnLanProfile is { NormalizedHexXuid.Length: 16 } x) c.Add(x.NormalizedHexXuid);
        return XuidService.NormalizeUniqueHexXuids(c);
    }

    private List<string> GetRequiredProfileHexXuidsForScan()
    {
        List<string?> req = [GetEffectiveActiveHexXuid()];
        if (XuidService.TryNormalizeHexXuid(TxtHexXuid.Text, out string off, out _, out _)) req.Add(off);
        if (_gameInfo.HasXllnDll || _saveStatus.XllnLanProfile != null || LanAndLegacyGfwlService.HasInstalledOrDisabledXlln(_gameInfo) || ChkConfirmOwnershipLegacy.IsChecked == true)
        {
            if (_saveStatus.XllnLanProfile is { NormalizedHexXuid.Length: 16 } xp) req.Add(xp.NormalizedHexXuid);
            else if (XuidService.TryNormalizeHexXuid(TxtLanHexXuid.Text, out string lx, out _, out _)) req.Add(lx);
        }
        return XuidService.NormalizeUniqueHexXuids(req);
    }

    private async Task RefreshAllStatusesAsync(bool autoDetectIfUnset = false, bool reloadVideoOptions = false)
    {
        try
        {
            string? pref = autoDetectIfUnset ? (string.IsNullOrWhiteSpace(_settings.GameDirectory) ? null : _settings.GameDirectory) : (_gameInfo.IsDetected ? _gameInfo.GameDirectory : _settings.GameDirectory);
            _gameInfo = await _gameSystemService.DetectInstallationAsync(pref);
            if (autoDetectIfUnset && _gameInfo.IsDetected && string.IsNullOrWhiteSpace(_settings.GameDirectory)) { _settings.GameDirectory = _gameInfo.GameDirectory; ApplyEditionSelection(_gameInfo.DetectedEditionHint); _settingsService.Save(_settings); }
            if ((_gameInfo.HasXllnDll || LanAndLegacyGfwlService.HasInstalledOrDisabledXlln(_gameInfo)) && !LanAndLegacyGfwlService.IsXllnDlcJunctionReady()) await Task.Run(() => _lanService.EnsureXllnDlcJunction());

            var sysTask = _gameSystemService.InspectSystemStatusAsync(_gameInfo);
            var gfwlTask = _gfwlService.InspectStatusAsync();
            var saveTask = _saveBackupService.InspectSavesAsync(_settings, _gameInfo.HasXllnDll);
            var dxvkTask = _graphicsService.InspectDxvkStatusAsync(_gameInfo);
            var engTask = _graphicsService.InspectEngineVisualFixesAsync(_gameInfo);
            var rsTask = _reShadeService.InspectStatusAsync(_gameInfo);
            var voiceTask = _voiceService.InspectNativeVoiceStatusAsync();
            var lanTask = _lanService.InspectStatusAsync(_gameInfo);
            var scriptTask = _saveEditorService.InspectScriptInjectorAsync(_gameInfo);
            await Task.WhenAll(sysTask, gfwlTask, saveTask, dxvkTask, engTask, rsTask, voiceTask, lanTask, scriptTask);

            _systemStatus = await sysTask; _gfwlStatus = await gfwlTask; _saveStatus = await saveTask;
            _dxvkStatus = await dxvkTask; _engineVisuals = await engTask; _reShadeStatus = await rsTask;
            _voiceDiagStatus = await voiceTask; _lanStatus = await lanTask; _scriptStatus = await scriptTask;
            _dlcStatus = await _dlcService.InspectDlcStatusAsync(GetRequiredProfileHexXuidsForScan());

            if (_dlcStatus.AllCorePacksPresent && !_dlcStatus.MatchesConfiguredXuid && _saveStatus.XllnLanProfile is { NormalizedHexXuid.Length: 16 } detX && _autoSyncedProfileXuids.Add(detX.NormalizedHexXuid))
            {
                _isUpdatingLanUi = true; TxtLanHexXuid.Text = detX.NormalizedHexXuid; _isUpdatingLanUi = false;
                UpdateLanXuidValidationUi(); SaveCurrentSettings();
                if ((await _xuidService.SyncProfileLicensesAsync(GetAllConfiguredProfileHexXuids(detX.NormalizedHexXuid))).Success)
                {
                    _log.Success($"Auto-synced newly detected XLLN profile XUID ({detX.NormalizedHexXuid}) to ALL DLC .LIC files!");
                    _dlcStatus = await _dlcService.InspectDlcStatusAsync(GetRequiredProfileHexXuidsForScan());
                }
            }
            if (reloadVideoOptions) { _videoOptions = await _graphicsService.LoadVideoOptionsAsync(_monitorInfo); BindVideoOptionsToUi(); }
            BindEngineVisualFixesToUi(); RenderAllStatusUi(); UpdateDiscoveredPeersUi(); UpdateVoiceEngineVisuals(); UpdateTrayTooltip();
            await RefreshSaveEditorSlotsAsync();
        }
        catch (Exception ex) { _log.Error("Status refresh failed", ex); }
    }

    private void OnVoiceDiscoveredPeersUpdated(IReadOnlyList<DiscoveredVoicePeer> peers)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            _discoveredVoicePeers = peers.ToList(); UpdateDiscoveredPeersUi();
            if (_gameInfo.HasXllnDll && GetSelectedLanNetworkMode() == LanNetworkMode.RadminVpn && _discoveredVoicePeers.Count > 0)
                await TryAutoBindDiscoveredPeersAsync(allowDuringGame: false, forceUpdate: false);
        });
    }

    private async Task RefreshDiscoveredLanPeersAsync(bool autoBindToConfig)
    {
        List<string> ownIps = _lanAdapters.Select(a => a.IpAddress).ToList();
        _discoveredRadminNeighborIps = await Task.Run(() => _lanService.DetectRadminNeighborIps(ownIps));
        _discoveredVoicePeers = _voiceService.GetDiscoveredPeers().ToList();
        UpdateDiscoveredPeersUi();
        if (_voiceService.IsActive && !_voiceService.IsMicTestMode && !_voiceService.IsBuiltInGameVoiceMode)
            _voiceService.SeedDiscoveryTargets(GetCombinedDiscoveredPeerIps(radminOnly: false));
        if (autoBindToConfig && GetSelectedLanNetworkMode() == LanNetworkMode.RadminVpn)
            await TryAutoBindDiscoveredPeersAsync(allowDuringGame: false, forceUpdate: false);
    }

    private List<string> GetCombinedDiscoveredPeerIps(bool radminOnly)
    {
        HashSet<string> ownIps = _lanAdapters.Select(a => a.IpAddress).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> result = new();
        foreach (DiscoveredVoicePeer vp in _discoveredVoicePeers)
            if (!ownIps.Contains(vp.IpAddress) && (!radminOnly || vp.IpAddress.StartsWith("26.", StringComparison.Ordinal)) && !result.Contains(vp.IpAddress, StringComparer.OrdinalIgnoreCase))
                result.Add(vp.IpAddress);
        foreach (string rip in _discoveredRadminNeighborIps)
            if (!ownIps.Contains(rip) && !result.Contains(rip, StringComparer.OrdinalIgnoreCase))
                result.Add(rip);
        return result;
    }

    private void UpdateDiscoveredPeersUi()
    {
        if (TxtLanDiscoveredPeers == null) return;
        bool hasRadmin = _lanAdapters.Any(a => a.IsRadminVpn);
        List<string> parts = new(); HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var vp in _discoveredVoicePeers) if (seen.Add(vp.IpAddress)) parts.Add($"{vp.DisplayName} ({vp.IpAddress})");
        foreach (var rip in _discoveredRadminNeighborIps) if (seen.Add(rip)) parts.Add($"Radmin Peer ({rip})");

        if (parts.Count > 0) { TxtLanDiscoveredPeers.Text = $"Discovered Friends ({parts.Count}): {string.Join(" • ", parts)}"; TxtLanDiscoveredPeers.Foreground = GetBrush("StatusGoodBrush"); }
        else if (hasRadmin) { TxtLanDiscoveredPeers.Text = "Radmin VPN Online — Waiting for friends (auto-binds friendIP:0 once detected)."; TxtLanDiscoveredPeers.Foreground = GetBrush("StatusInfoBrush"); }
        else { TxtLanDiscoveredPeers.Text = "Discovered Friends: None yet (open Radmin VPN or LAN Auto Co-op Voice)."; TxtLanDiscoveredPeers.Foreground = GetBrush("TextSecondaryBrush"); }
    }

    private async Task<OperationResult> TryAutoBindDiscoveredPeersAsync(bool allowDuringGame, bool forceUpdate)
    {
        LanNetworkMode mode = Dispatcher.Invoke(GetSelectedLanNetworkMode);
        string existing = Dispatcher.Invoke(() => TxtLanBroadcastAddress.Text.Trim());
        List<string> peerIps = GetCombinedDiscoveredPeerIps(mode == LanNetworkMode.RadminVpn);
        List<string> ownIps = _lanAdapters.Select(a => a.IpAddress).ToList();
        bool hasXllnConfig = _lanStatus.HasXllnConfig;
        string configuredBroadcast = _lanStatus.ConfiguredBroadcast ?? string.Empty;
        GameInstallInfo gameSnap = _gameInfo;

        if (!allowDuringGame && GameDetectionAndSystemService.IsGameProcessRunning()) return OperationResult.Ok("Game is running — peers queued for next launch.");
        if (!forceUpdate && mode is LanNetworkMode.SoloOfflineOnly or LanNetworkMode.XllnOnlineHub or LanNetworkMode.DirectIpHost) return OperationResult.Ok("Skipped auto-bind for current mode.");
        if (peerIps.Count == 0) return OperationResult.Ok("No online friend IPs discovered yet.");

        string merged = LanAndLegacyGfwlService.MergeXllnPeerAddresses(existing, peerIps, 0, ownIps);
        if (string.IsNullOrWhiteSpace(merged)) return OperationResult.Ok("No bindable peer IPs found.");

        if (!merged.Equals(existing, StringComparison.OrdinalIgnoreCase))
        {
            _isUpdatingLanUi = true; TxtLanBroadcastAddress.Text = merged; _isUpdatingLanUi = false; SaveCurrentSettings();
        }
        if (hasXllnConfig && (!merged.Equals(configuredBroadcast, StringComparison.OrdinalIgnoreCase) || forceUpdate))
        {
            OperationResult upd = await Task.Run(() => _lanService.UpdateBroadcastAddressOnly(gameSnap, merged));
            if (!upd.Success) return upd;
            _lanStatus = await _lanService.InspectStatusAsync(gameSnap); RenderAllStatusUi();
            return OperationResult.Ok($"Auto-bound friend peer target(s): {merged}");
        }
        return OperationResult.Ok($"Peer target(s) ready: {merged}");
    }

    private async void BtnAutoBindRadminPeers_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyOperationAsync("Auto-Bind Discovered Friends (Radmin / LAN)", async (_, _) =>
        {
            _lanAdapters = await _lanService.DetectNetworkAdaptersAsync();
            await RefreshDiscoveredLanPeersAsync(autoBindToConfig: false);
            await Task.Run(() => _lanService.EnsureXllnDlcJunction());
            var bindRes = await TryAutoBindDiscoveredPeersAsync(allowDuringGame: false, forceUpdate: true);
            await RefreshAllStatusesAsync(); ShowOperationFeedback("Auto-Bind Friends", bindRes);
        });
    }

    private void ApplyEditionSelection(GameEdition edition)
    {
        _settings.Edition = edition;
        bool prev = _isInitializing; _isInitializing = true;
        RadEditionSteam.IsChecked = edition == GameEdition.Steam; RadEditionRetail.IsChecked = edition == GameEdition.RetailDisc; RadEditionOther.IsChecked = edition == GameEdition.OtherCustom;
        _isInitializing = prev; UpdateEditionGuidance();
    }

    private void RenderAllStatusUi()
    {
        TxtGameFolder.Text = _gameInfo.IsDetected ? _gameInfo.GameDirectory : string.Empty;
        TxtDetectionSource.Text = _gameInfo.IsDetected ? $"Detected via: {_gameInfo.DetectionSource}" : _gameInfo.DetectionSource;
        if (_gameInfo.IsDetected)
        {
            TxtExeSummary.Text = $"{(_gameInfo.HasFable3Exe ? "Fable3.exe ✓" : "Fable3.exe ✗")}  •  {(_gameInfo.HasFableLauncherExe ? "FableLauncher.exe ✓" : "FableLauncher.exe (n/a)")}  •  {(_gameInfo.HasVideoOptionsApplet ? "VideoApplet ✓" : "VideoApplet n/a")}{(_gameInfo.HasXllnDll ? $"  |  XLLN ({_gameInfo.XllnVersion})" : string.Empty)}";
            TxtExeSummary.Foreground = GetBrush("TextSecondaryBrush");
        }
        else { TxtExeSummary.Text = "Fable III folder not selected yet."; TxtExeSummary.Foreground = GetBrush("StatusWarnBrush"); }

        BannerXllnActive.Visibility = _gameInfo.HasXllnDll ? Visibility.Visible : Visibility.Collapsed;
        BannerFakeXlive.Visibility = _gameInfo.HasFakeXliveDll && !_gameInfo.HasXllnDll ? Visibility.Visible : Visibility.Collapsed;
        BtnRestoreXlive.Visibility = !_gameInfo.HasFakeXliveDll && !_gameInfo.HasXllnDll && _gameInfo.HasQuarantinedXliveDll ? Visibility.Visible : Visibility.Collapsed;

        SetLineStatus(TxtDx9Status, _systemStatus.HasDirectX9Runtime, "DirectX 9 Runtime: Installed ✓", "DirectX 9 Runtime: Missing", true);
        SetLineStatus(TxtVcRedistStatus, _systemStatus.HasVcRedistX86, "VC++ 2010 x86: Installed ✓", "VC++ 2010 x86: Missing", true);
        SetLineStatus(TxtFirewallStatus, _systemStatus.FirewallRulesConfigured, "Co-op Firewall (UDP 88 / 3074): Configured ✓", "Co-op Firewall: Not Set", true);
        if (!_gameInfo.HasFable3Exe) { TxtLaaStatus.Text = "Status: Select Fable III folder to inspect Fable3.exe"; TxtLaaStatus.Foreground = GetBrush("TextMutedBrush"); }
        else if (_systemStatus.IsLaaPatched) { TxtLaaStatus.Text = _systemStatus.HasLaaBackup ? "Status: 4GB LAA Patch ACTIVE ✓ (Backup Fable3.exe.laa.bak ready)" : "Status: 4GB LAA Patch ACTIVE ✓"; TxtLaaStatus.Foreground = GetBrush("StatusGoodBrush"); }
        else { TxtLaaStatus.Text = "Status: Standard 2GB Executable (Unpatched — Optional)"; TxtLaaStatus.Foreground = GetBrush("TextSecondaryBrush"); }

        TxtGfwlStatusSummary.Text = _gfwlStatus.Summary;
        TxtGfwlStatusSummary.Foreground = _gfwlStatus.IsWorkingVersion ? GetBrush("StatusGoodBrush") : (_gfwlStatus.InstalledEntries.Count > 0 || _gfwlStatus.HasXliveSystemDll) ? GetBrush("StatusWarnBrush") : GetBrush("StatusErrorBrush");
        TxtGfwlEntriesList.Text = _gfwlStatus.InstalledEntries.Count > 0 ? "Packages: " + string.Join("  •  ", _gfwlStatus.InstalledEntries.Select(x => $"{x.DisplayName} (v{(string.IsNullOrWhiteSpace(x.DisplayVersion) ? "?" : x.DisplayVersion)})")) : "Packages: None found in Windows Uninstall registry.";
        SetLineStatus(TxtCompatLauncherStatus, _gameInfo.IsDetected && _systemStatus.CompatFlagsLauncherOk, _gameInfo.HasFableLauncherExe ? "FableLauncher.exe: Win7 + Run as Admin SET ✓" : "FableLauncher.exe: Not present (skipped)", "FableLauncher.exe: Compatibility flags NOT set");
        SetLineStatus(TxtCompatFable3Status, _gameInfo.IsDetected && _systemStatus.CompatFlagsFable3Ok, "Fable3.exe: Win7 + Run as Admin SET ✓", "Fable3.exe: Compatibility flags NOT set");
        TxtNativeVoiceStatus.Text = _voiceDiagStatus.Summary;
        TxtNativeVoiceStatus.Foreground = _voiceDiagStatus.AllNativeChecksPassing && _voiceDiagStatus.DetectedVirtualMixers.Count == 0 ? GetBrush("StatusGoodBrush") : _voiceDiagStatus.AllNativeChecksPassing ? GetBrush("StatusInfoBrush") : GetBrush("StatusWarnBrush");

        RenderProfileSwitcherAndSavesUi();

        bool coinGolfSafe = DlcService.IsCoinGolfStorySafePatched(_dlcStatus.ContentDirectory);
        TxtDlcTargetPath.Text = $"Target: {_dlcStatus.TargetDirectory}";
        SetLineStatus(TxtScanInquisitor, _dlcStatus.HasInquisitorPack, "• 1. Inquisitor's Pack: Installed ✓", "• 1. Inquisitor's Pack: Missing");
        SetLineStatus(TxtScanUnderstone, _dlcStatus.HasUnderstonePack, "• 2. Understone Quest Pack + All Gifts: Installed ✓", "• 2. Understone Quest Pack: Missing");
        SetLineStatus(TxtScanTraitorsKeep, _dlcStatus.HasTraitorsKeepPack, "• 3. Traitor's Keep Expansion: Installed ✓", "• 3. Traitor's Keep Expansion: Missing");
        SetLineStatus(TxtScanUniversalLic, _dlcStatus.HasUniversalLic, "• 4a. FFFFFFFFFFFFFFFF.LIC: Present ✓", "• 4a. FFFFFFFFFFFFFFFF.LIC: Missing");
        if (_dlcStatus.HasUserXuidLic && _dlcStatus.MatchesConfiguredXuid) SetLineStatus(TxtScanUserLic, true, $"• 4b. Profile License(s): {string.Join(" + ", _dlcStatus.DetectedUserLicFiles)}{(_dlcStatus.TotalLicenseFoldersScanned > 1 ? $" ({_dlcStatus.TotalUserLicFilesMatched}/{_dlcStatus.TotalLicenseFoldersScanned} DLC folders)" : string.Empty)} ✓", string.Empty);
        else if (_dlcStatus.HasUserXuidLic) SetLineStatus(TxtScanUserLic, false, string.Empty, $"• 4b. Profile License(s): Found {string.Join(", ", _dlcStatus.DetectedUserLicFiles)} (Click 'Install / Repair All 64 DLCs' to sync)", true);
        else SetLineStatus(TxtScanUserLic, false, string.Empty, "• 4b. Personal <HEX_XUID>.LIC: Missing");
        if (_dlcStatus.AllBnkDatPatched && _dlcStatus.IsDlc2PaidPatched) SetLineStatus(TxtScanDlc2Dat, true, $"• 5. XML *.bnk.dat Masks: {_dlcStatus.PatchedBnkDatFiles}/{_dlcStatus.TotalBnkDatFiles} Patched (= 0) ✓", string.Empty);
        else if (_dlcStatus.TotalBnkDatFiles > 0) SetLineStatus(TxtScanDlc2Dat, false, string.Empty, $"• 5. XML *.bnk.dat Masks: {_dlcStatus.PatchedBnkDatFiles}/{_dlcStatus.TotalBnkDatFiles} Patched", true);
        else SetLineStatus(TxtScanDlc2Dat, false, string.Empty, "• 5. XML *.bnk.dat Masks (→ 0): Missing");
        if (_dlcStatus.HasUpdatedXmb && _dlcStatus.DuplicateXmbPackageCount == 0) SetLineStatus(TxtScanXmb, true, $"• 6. package_collection_info.xmb: 17 Core{(_dlcStatus.IsCoinGolfRegisteredInXmb ? " + Coin Golf" : string.Empty)}{(_dlcStatus.IsTkFixesRegisteredInXmb ? " + TK Fixes" : string.Empty)}{(_dlcStatus.IsScriptInjectorRegisteredInXmb ? " + ScriptInjector" : string.Empty)} Clean ✓", string.Empty);
        else if (_dlcStatus.DuplicateXmbPackageCount > 0) SetLineStatus(TxtScanXmb, false, string.Empty, $"• 6. package_collection_info.xmb: {_dlcStatus.DuplicateXmbPackageCount} Duplicate(s)", true);
        else SetLineStatus(TxtScanXmb, false, string.Empty, "• 6. package_collection_info.xmb: Missing or Outdated");
        if (_dlcStatus.HasCoinGolfWeapons && _dlcStatus.IsCoinGolfRegisteredInXmb && coinGolfSafe) SetLineStatus(TxtScanCoinGolf, true, _dlcStatus.IsCoinGolfFinalized ? "• 7. Coin Golf Weapons: Finalized (Phase 2 Clean) ✓" : "• 7. Coin Golf Weapons: New-Game Safe (`return true`) & Exact-Once ✓", string.Empty);
        else if (_dlcStatus.HasCoinGolfWeapons) SetLineStatus(TxtScanCoinGolf, false, string.Empty, "• 7. Coin Golf Weapons: Needs QU000 Fix — click 'Install / Repair All 64 DLCs'", true);
        else SetLineStatus(TxtScanCoinGolf, false, string.Empty, "• 7. Coin Golf Weapons: Missing", true);
        if (_dlcStatus.HasTraitorsKeepFixes && _dlcStatus.IsTkFixesRegisteredInXmb) SetLineStatus(TxtScanTkFixes, true, "• 8. Traitor's Keep Crash Fixes: Installed & Registered ✓", string.Empty);
        else if (_dlcStatus.HasTraitorsKeepFixes) SetLineStatus(TxtScanTkFixes, false, string.Empty, "• 8. Traitor's Keep Crash Fixes: Present (needs XMB registration)", true);
        else SetLineStatus(TxtScanTkFixes, false, string.Empty, "• 8. Traitor's Keep Crash Fixes: Missing", true);
        if (_dlcStatus.HasScriptInjector && _dlcStatus.IsScriptInjectorRegisteredInXmb) SetLineStatus(TxtScanScriptInjector, true, "• 9. ScriptInjector (Tab 8 Editor): Installed & Registered ✓", string.Empty);
        else { TxtScanScriptInjector.Text = "• 9. ScriptInjector (Optional — Tab 8 Editor): Not installed"; TxtScanScriptInjector.Foreground = GetBrush("TextSecondaryBrush"); }

        TxtDxvkStatus.Text = $"DXVK Status: {_dxvkStatus.Summary}"; TxtDxvkStatus.Foreground = _dxvkStatus.IsInstalled ? GetBrush("StatusGoodBrush") : GetBrush("TextSecondaryBrush");
        TxtEngineVisualStatus.Text = _engineVisuals.Summary; TxtEngineVisualStatus.Foreground = _engineVisuals.ActiveFixCount > 0 ? GetBrush("StatusGoodBrush") : GetBrush("TextSecondaryBrush");
        TxtReShadeStatus.Text = _reShadeStatus.Summary; TxtReShadeStatus.Foreground = _reShadeStatus.IsInstalled ? GetBrush("StatusGoodBrush") : GetBrush("TextSecondaryBrush");
        BtnApplyReShadePresetOnly.IsEnabled = _reShadeStatus.IsInstalled && !_isBusy; BtnUninstallReShade.IsEnabled = _reShadeStatus.IsInstalled && !_isBusy;
        TxtLanLegacyStatus.Text = _lanStatus.Summary + (_lanStatus.HasLanFirewallRules ? " | LAN Firewall: OK ✓" : " | LAN Firewall: Not Set");
        bool xllnSafe = _lanStatus.HasXllnConfig && LanAndLegacyGfwlService.IsXllnConfigSafeV1621(_lanStatus.XllnConfigPath, out _);
        TxtLanLegacyStatus.Foreground = _lanStatus.IsXllnInstalled ? (xllnSafe && LanAndLegacyGfwlService.IsXllnDlcJunctionReady() ? GetBrush("StatusInfoBrush") : GetBrush("StatusWarnBrush")) : GetBrush("TextSecondaryBrush");
        TxtScriptInjectorStatus.Text = _scriptStatus.Summary;
        TxtScriptInjectorStatus.Foreground = _scriptStatus.HasActiveScript01 ? GetBrush("StatusGoodBrush") : _scriptStatus.IsFullyArmed ? GetBrush("StatusInfoBrush") : GetBrush("StatusWarnBrush");
        if (!string.IsNullOrWhiteSpace(_scriptStatus.ActiveScript01Preview) && string.IsNullOrWhiteSpace(TxtCustomLuaScript.Text)) TxtCustomLuaScript.Text = _scriptStatus.ActiveScript01Preview;

        UpdateLanControlsEnabledState(); UpdateTopDashboardBadges();
    }

    private void RenderProfileSwitcherAndSavesUi()
    {
        bool xllnActive = _gameInfo.HasXllnDll;
        var gfwlProf = _saveStatus.OfficialGfwlProfile; var xllnProf = _saveStatus.XllnLanProfile;
        string gfwlName = !string.IsNullOrWhiteSpace(TxtGamertag.Text) ? TxtGamertag.Text.Trim() : "Microsoft Account";
        string gfwlXuid = XuidService.TryNormalizeHexXuid(TxtHexXuid.Text, out string gx, out _, out _) ? gx : "Not configured (Set on Tab 4)";
        TxtProfileCardGfwlInfo.Text = $"Status: {(!xllnActive ? "★ ACTIVE LAUNCHER PROFILE" : "Inactive (Click below to switch)")}\nAccount: {gfwlName}  |  XUID: {gfwlXuid}\n{(gfwlProf != null ? $"Save: {gfwlProf.FolderName} [{gfwlProf.EncryptionTag}] ({gfwlProf.HeroSlotCount} Hero slot(s), {ShellHelper.FormatBytes(gfwlProf.TotalBytes)})" : "Save: None detected yet")}";
        CardProfileGfwl.BorderBrush = !xllnActive ? GetBrush("StatusGoodBrush") : GetBrush("BorderSubtleBrush"); CardProfileGfwl.Background = !xllnActive ? GetBrush("StatusGoodBgBrush") : GetBrush("BgSurfaceAltBrush");
        BtnActivateGfwlProfile.Content = !xllnActive ? "✓ Official GFWL Active (Verify & Sync)" : "Switch to Official GFWL Profile";

        string xllnName = !string.IsNullOrWhiteSpace(TxtLanProfileName.Text) ? TxtLanProfileName.Text.Trim() : "XLLN Local Profile";
        string xllnXuid = xllnProf != null && !string.IsNullOrWhiteSpace(xllnProf.NormalizedHexXuid) ? xllnProf.NormalizedHexXuid : (XuidService.TryNormalizeHexXuid(TxtLanHexXuid.Text, out string lx, out _, out _) ? lx : "Auto-generated on Tab 7");
        TxtProfileCardXllnInfo.Text = $"Status: {(xllnActive ? "★ ACTIVE LAUNCHER PROFILE" : (LanAndLegacyGfwlService.HasInstalledOrDisabledXlln(_gameInfo) ? "Ready (Click below to switch)" : "Not installed yet — Setup on Tab 7"))}\nLocal Name: {xllnName}  |  XUID: {xllnXuid}\n{(xllnProf != null ? $"Save: {xllnProf.FolderName} [{xllnProf.EncryptionTag}] ({xllnProf.HeroSlotCount} Hero slot(s), {ShellHelper.FormatBytes(xllnProf.TotalBytes)})" : "Save: None detected yet")}";
        CardProfileXlln.BorderBrush = xllnActive ? GetBrush("StatusInfoBrush") : GetBrush("BorderSubtleBrush"); CardProfileXlln.Background = xllnActive ? GetBrush("StatusInfoBgBrush") : GetBrush("BgSurfaceAltBrush");
        BtnActivateXllnProfile.Content = xllnActive ? "✓ XLLN / LAN Active (Verify & Sync)" : "Switch to XLLN / LAN Profile";
        UpdateQuickProfileButtons();

        TxtSavesFolderPath.Text = _saveStatus.SavesFolderPath;
        if (!_saveStatus.FolderExists || _saveStatus.DetectedProfiles.Count == 0) { TxtSavesSummary.Text = "No Fable III save profile folders found yet (clean install)."; TxtSavesSummary.Foreground = GetBrush("TextSecondaryBrush"); }
        else { TxtSavesSummary.Text = $"Detected {_saveStatus.DetectedProfiles.Count} save profile(s), {_saveStatus.TotalSaveFiles} files ({ShellHelper.FormatBytes(_saveStatus.TotalBytes)}). Stored backups: {_saveStatus.ExistingBackups.Count}."; TxtSavesSummary.Foreground = _saveStatus.HasBackup ? GetBrush("StatusGoodBrush") : GetBrush("StatusWarnBrush"); }

        string? selProf = (LstDetectedProfiles.SelectedItem as DetectedSaveProfile)?.FolderName; LstDetectedProfiles.ItemsSource = _saveStatus.DetectedProfiles;
        if (_saveStatus.DetectedProfiles.Count > 0) LstDetectedProfiles.SelectedItem = _saveStatus.DetectedProfiles.FirstOrDefault(p => p.FolderName == selProf) ?? _saveStatus.DetectedProfiles[0];
        _isUpdatingEditorUi = true;
        try { string? prevEd = (CmbEditorProfile.SelectedItem as DetectedSaveProfile)?.FolderName; CmbEditorProfile.ItemsSource = _saveStatus.DetectedProfiles; if (_saveStatus.DetectedProfiles.Count > 0) CmbEditorProfile.SelectedItem = _saveStatus.DetectedProfiles.FirstOrDefault(p => p.FolderName == prevEd) ?? _saveStatus.DetectedProfiles.FirstOrDefault(p => p.IsActiveForCurrentMode) ?? _saveStatus.DetectedProfiles[0]; }
        finally { _isUpdatingEditorUi = false; }
        string? selBk = (LstSaveBackups.SelectedItem as SaveBackupEntry)?.FullPath; LstSaveBackups.ItemsSource = _saveStatus.ExistingBackups;
        if (_saveStatus.ExistingBackups.Count > 0) LstSaveBackups.SelectedItem = _saveStatus.ExistingBackups.FirstOrDefault(b => b.FullPath == selBk) ?? _saveStatus.ExistingBackups[0];
    }

    private void UpdateQuickProfileButtons()
    {
        bool xlln = _gameInfo.HasXllnDll;
        string gLbl = !string.IsNullOrWhiteSpace(TxtGamertag.Text) ? $"GFWL: {TrimLabel(TxtGamertag.Text.Trim(), 20)}" : "Official GFWL";
        string xLbl = !string.IsNullOrWhiteSpace(TxtLanProfileName.Text) ? $"XLLN: {TrimLabel(TxtLanProfileName.Text.Trim(), 20)}" : "XLLN / LAN";
        BtnQuickProfileGfwl.Style = (Style)FindResource(xlln ? "SecondaryButton" : "SuccessButton"); BtnQuickProfileGfwl.Content = xlln ? gLbl : $"★ {gLbl}";
        BtnQuickProfileXlln.Style = (Style)FindResource(xlln ? "SuccessButton" : "SecondaryButton"); BtnQuickProfileXlln.Content = xlln ? $"★ {xLbl}" : xLbl;
    }

    private static string TrimLabel(string text, int maxChars) => text.Length <= maxChars ? text : text[..(maxChars - 1)] + "…";

    private void BtnStatusBadge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int idx))
        {
            if (idx == 1 && _lanStatus.IsXllnInstalled && ReferenceEquals(btn.Content, BadgeGfwl)) idx = 6;
            else if (idx == 3 && _gameInfo.HasXllnDll && ReferenceEquals(btn.Content, BadgeXuid)) idx = 6;
            if (idx >= 0 && idx < MainTabControl.Items.Count) MainTabControl.SelectedIndex = idx;
        }
    }

    private void UpdateTopDashboardBadges()
    {
        if (_gameInfo.IsDetected && _gameInfo.HasXllnDll) SetBadge(BadgeGame, DotGame, TxtBadgeGame, HealthStatus.Good, "Detected (LAN/XLLN)");
        else if (_gameInfo.IsDetected && !_gameInfo.HasFakeXliveDll) SetBadge(BadgeGame, DotGame, TxtBadgeGame, HealthStatus.Good, $"Detected ({GetShortEditionName()})");
        else if (_gameInfo.IsDetected && _gameInfo.HasFakeXliveDll) SetBadge(BadgeGame, DotGame, TxtBadgeGame, HealthStatus.Warning, "Fake xlive.dll!");
        else SetBadge(BadgeGame, DotGame, TxtBadgeGame, HealthStatus.Error, "Not Found");

        if (_lanStatus.IsXllnInstalled) SetBadge(BadgeGfwl, DotGfwl, TxtBadgeGfwl, HealthStatus.Skipped, $"XLLN LAN {_lanStatus.XllnVersion}");
        else if (_gfwlStatus.IsWorkingVersion) SetBadge(BadgeGfwl, DotGfwl, TxtBadgeGfwl, HealthStatus.Good, "GFWL v3.5 OK");
        else if (_gfwlStatus.InstalledEntries.Count > 0 || _gfwlStatus.HasXliveSystemDll) SetBadge(BadgeGfwl, DotGfwl, TxtBadgeGfwl, HealthStatus.Warning, "Needs Reinstall");
        else SetBadge(BadgeGfwl, DotGfwl, TxtBadgeGfwl, HealthStatus.Error, "Not Installed");

        if (_gameInfo.IsDetected && _systemStatus.CompatFlagsAllOk) SetBadge(BadgeCompat, DotCompat, TxtBadgeCompat, HealthStatus.Good, "Win7 + Admin OK");
        else if (_gameInfo.IsDetected) SetBadge(BadgeCompat, DotCompat, TxtBadgeCompat, HealthStatus.Warning, "Not Configured");
        else SetBadge(BadgeCompat, DotCompat, TxtBadgeCompat, HealthStatus.Unknown, "Waiting Game");

        if (_saveStatus.HasBackup) SetBadge(BadgeSaves, DotSaves, TxtBadgeSaves, HealthStatus.Good, $"{_saveStatus.ExistingBackups.Count} Backup(s)");
        else if (_saveStatus.TotalSaveFiles == 0) SetBadge(BadgeSaves, DotSaves, TxtBadgeSaves, HealthStatus.Good, "Fresh / No Saves");
        else SetBadge(BadgeSaves, DotSaves, TxtBadgeSaves, HealthStatus.Warning, "Not Backed Up");

        if (XuidService.TryNormalizeHexXuid(GetEffectiveActiveHexXuid(), out string cleanX, out _, out _)) SetBadge(BadgeXuid, DotXuid, TxtBadgeXuid, HealthStatus.Good, _gameInfo.HasXllnDll ? $"XLLN: {cleanX}" : cleanX);
        else if (ChkExpressSkipDlc.IsChecked == true) SetBadge(BadgeXuid, DotXuid, TxtBadgeXuid, HealthStatus.Skipped, "Skipped (Vanilla)");
        else SetBadge(BadgeXuid, DotXuid, TxtBadgeXuid, HealthStatus.Warning, "Required for DLC");

        bool cgSafe = DlcService.IsCoinGolfStorySafePatched(_dlcStatus.ContentDirectory);
        bool xllnLinked = !_gameInfo.HasXllnDll || LanAndLegacyGfwlService.IsXllnDlcJunctionReady();
        if (ChkExpressSkipDlc.IsChecked == true) SetBadge(BadgeDlc, DotDlc, TxtBadgeDlc, HealthStatus.Skipped, "Skipped (Vanilla)");
        else if (_dlcStatus.AllUnifiedDlcAndExtrasReady && cgSafe && xllnLinked) SetBadge(BadgeDlc, DotDlc, TxtBadgeDlc, HealthStatus.Good, "All 64 Items Ready ✓");
        else if (_dlcStatus.AllUnifiedDlcAndExtrasReady && !xllnLinked) SetBadge(BadgeDlc, DotDlc, TxtBadgeDlc, HealthStatus.Warning, "Link XLLN DLC!");
        else if (_dlcStatus.AllUnifiedDlcAndExtrasReady) SetBadge(BadgeDlc, DotDlc, TxtBadgeDlc, HealthStatus.Warning, "Repair QU000 Fix!");
        else if (_dlcStatus.AllPatchedAndReady) SetBadge(BadgeDlc, DotDlc, TxtBadgeDlc, HealthStatus.Warning, "Needs Repair/XMB");
        else if (_dlcStatus.HasInquisitorPack || _dlcStatus.HasUnderstonePack || _dlcStatus.HasTraitorsKeepPack) SetBadge(BadgeDlc, DotDlc, TxtBadgeDlc, HealthStatus.Warning, "Incomplete / Repair");
        else SetBadge(BadgeDlc, DotDlc, TxtBadgeDlc, HealthStatus.Error, "Not Installed");
    }

    private void SetBadge(Border border, Ellipse dot, TextBlock label, HealthStatus status, string text)
    {
        label.Text = text;
        (string bg, string fg) = status switch
        {
            HealthStatus.Good => ("StatusGoodBgBrush", "StatusGoodBrush"),
            HealthStatus.Warning => ("StatusWarnBgBrush", "StatusWarnBrush"),
            HealthStatus.Error => ("StatusErrorBgBrush", "StatusErrorBrush"),
            HealthStatus.Skipped => ("StatusInfoBgBrush", "StatusInfoBrush"),
            _ => ("StatusMutedBgBrush", "StatusMutedBrush")
        };
        border.Background = GetBrush(bg); border.BorderBrush = GetBrush(fg); dot.Fill = GetBrush(fg);
        label.Foreground = status == HealthStatus.Unknown ? GetBrush("TextSecondaryBrush") : GetBrush(fg);
    }

    private void SetLineStatus(TextBlock tb, bool isOk, string okText, string failText, bool warnOnly = false) { tb.Text = isOk ? okText : failText; tb.Foreground = GetBrush(isOk ? "StatusGoodBrush" : (warnOnly ? "StatusWarnBrush" : "StatusErrorBrush")); }
    private void UpdateEmbeddedResourcesIndicator() { bool xmb = DlcService.HasEmbeddedXmb(), lics = DlcService.HasEmbeddedTkLicenses(); TxtEmbeddedResourcesInfo.Text = xmb && lics ? "Embedded: package_collection_info.xmb ✓ & TK Licenses ✓" : xmb ? "Embedded: package_collection_info.xmb ✓" : "Using mirror/manual files for XMB & Licenses"; }

    private async Task<OperationResult> EnsureOfficialGfwlModeLockedAsync(string? primaryOfficialXuid = null)
    {
        if (!_gameInfo.IsDetected) return OperationResult.Fail("Fable III installation folder is not selected.");
        if (_gameInfo.HasXllnDll) { var sw = await _lanService.SwitchToRealGfwlOnlineAsync(_gameInfo); if (!sw.Success) return sw; _gameInfo = await _gameSystemService.DetectInstallationAsync(_gameInfo.GameDirectory); }
        else if (_gameInfo.HasFakeXliveDll) { var q = await _gameSystemService.QuarantineFakeXliveAsync(_gameInfo); if (!q.Success) return q; _gameInfo = await _gameSystemService.DetectInstallationAsync(_gameInfo.GameDirectory); }
        await _gameSystemService.EnsureGfwlOnlineServicesRunningAsync();
        _systemStatus = await _gameSystemService.InspectSystemStatusAsync(_gameInfo);
        if (!_systemStatus.CompatFlagsAllOk) await _gameSystemService.ApplyCompatibilityFlagsAsync(_gameInfo);
        if (!_systemStatus.FirewallRulesConfigured) await _gameSystemService.ApplyFirewallRulesAsync(_gameInfo);
        var xuids = GetAllConfiguredProfileHexXuids(primaryOfficialXuid ?? TxtHexXuid.Text);
        if (xuids.Count > 0) await _xuidService.SyncProfileLicensesAsync(xuids);
        _settings.ActiveProfile = ActiveLauncherProfile.OfficialGfwl; SaveCurrentSettings();
        return OperationResult.Ok("Official GFWL Online profile locked, LIVE auth services started, and Dual-Profile .LICs synced.");
    }

    private async Task<OperationResult> EnsureXllnModeLockedAsync()
    {
        if (!_gameInfo.IsDetected) return OperationResult.Fail("Fable III installation folder is not selected.");
        var sw = await _lanService.QuickEnableInstalledXllnAsync(_gameInfo);
        if (!sw.Success) return sw;
        _gameInfo = await _gameSystemService.DetectInstallationAsync(_gameInfo.GameDirectory);
        if (!LanAndLegacyGfwlService.IsXllnConfigSafeV1621(LanAndLegacyGfwlService.ResolveActiveXllnConfigPath(_gameInfo), out string reason)) { _log.Info($"Repairing xlln-config-1.ini ({reason})..."); await EnsureXllnConfigV1621HealthyAsync(); }
        else _log.Info("Verified existing xlln-config-1.ini already has safe v1.6.2.1 defaults — kept untouched.");
        await Task.Run(() => _lanService.EnsureXllnDlcJunction());
        _systemStatus = await _gameSystemService.InspectSystemStatusAsync(_gameInfo);
        if (!_systemStatus.CompatFlagsAllOk) await _gameSystemService.ApplyCompatibilityFlagsAsync(_gameInfo);
        _lanStatus = await _lanService.InspectStatusAsync(_gameInfo);
        if (!_lanStatus.HasLanFirewallRules) await _lanService.ApplyLanFirewallRulesAsync(_gameInfo, ParseLanBasePort());
        var xuids = GetAllConfiguredProfileHexXuids(_saveStatus.XllnLanProfile?.NormalizedHexXuid ?? TxtLanHexXuid.Text);
        if (xuids.Count > 0) await _xuidService.SyncProfileLicensesAsync(xuids);
        await RefreshDiscoveredLanPeersAsync(autoBindToConfig: true);
        _settings.ActiveProfile = ActiveLauncherProfile.XllnLanLocal; SaveCurrentSettings();
        return OperationResult.Ok("XLLN / LAN v1.6.2.1 profile locked safely, DLC junction linked, and Dual-Profile .LICs synced.");
    }

    private VoiceEngineKind GetSelectedVoiceEngine() => RadVoiceEngineGame?.IsChecked == true ? VoiceEngineKind.BuiltInGameVoice : VoiceEngineKind.FableFixerAutoVoice;

    private void UpdateVoiceEngineVisuals()
    {
        if (TxtVoiceEngineHeader == null) return;
        bool isGame = GetSelectedVoiceEngine() == VoiceEngineKind.BuiltInGameVoice;
        TxtVoiceEngineHeader.Text = isGame ? "Layer B — Built-In Game Voice Controls (XLLN / GFWL — Live Mic Mute & PTT)" : "Layer B — FableFixer Auto Co-op Voice (Runs Quietly in System Tray)";
        if (!_voiceService.IsActive)
        {
            TxtVoiceSessionStatus.Text = isGame ? "Standby — Click 'Start Game Voice Mute/PTT' to enable real Mute, PTT & Noise Gate on XLLN / GFWL voice!" : "Standby — Click 'Start Auto Co-op Voice' (auto-connects on LAN, Radmin & GFWL Online; silences XLLN open mic)!";
            TxtVoiceSessionStatus.Foreground = GetBrush("TextSecondaryBrush");
        }
        else if (!isGame && _gameInfo.HasXllnDll && GameDetectionAndSystemService.IsGameProcessRunning() && LanAndLegacyGfwlService.IsXllnBuiltInMicConfigured(_lanStatus.XllnConfigPath, out string openMic))
        {
            TxtVoiceSessionStatus.Text = $"⚠ XLLN built-in mic ('{openMic}') is still open in the running game! Close & relaunch Fable III once (silenced for next boot) OR pick 'Built-In Game Voice' above so Mute & PTT gate it immediately!";
            TxtVoiceSessionStatus.Foreground = GetBrush("StatusWarnBrush");
        }
        UpdateVoiceSessionButtons();
    }

    private async void VoiceEngine_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _isUpdatingVoiceUi) return;
        bool useGame = GetSelectedVoiceEngine() == VoiceEngineKind.BuiltInGameVoice;
        _isUpdatingLanUi = true; ChkLanEnableVoice.IsChecked = useGame; _isUpdatingLanUi = false;
        SaveCurrentSettings(); SyncXllnMicToSelectedEngineIfSafe(); UpdateVoiceEngineVisuals();
        if (_voiceService.IsActive && !_voiceService.IsMicTestMode) await StartActiveVoiceEngineFromUiAsync(showErrorPopup: true);
    }

    private void LanVoiceSyncCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _isUpdatingLanUi) return;
        bool useGame = ChkLanEnableVoice.IsChecked == true;
        _isUpdatingVoiceUi = true; RadVoiceEngineGame.IsChecked = useGame; RadVoiceEngineApp.IsChecked = !useGame; _isUpdatingVoiceUi = false;
        SaveCurrentSettings(); SyncXllnMicToSelectedEngineIfSafe(); UpdateVoiceEngineVisuals();
    }

    private void SyncXllnMicToSelectedEngineIfSafe()
    {
        if (!_lanStatus.HasXllnConfig || GameDetectionAndSystemService.IsGameProcessRunning()) return;
        _lanService.SetXllnBuiltInVoiceEnabled(_gameInfo, GetSelectedVoiceEngine() == VoiceEngineKind.BuiltInGameVoice, (CmbVoiceInputDevice.SelectedItem as AudioDeviceInfo)?.Name, (CmbVoiceOutputDevice.SelectedItem as AudioDeviceInfo)?.Name);
        _lanStatus = _lanService.InspectStatus(_gameInfo); RenderAllStatusUi();
    }

    private void PopulateVoiceDevicesUi()
    {
        _isUpdatingVoiceUi = true;
        try
        {
            CmbVoiceInputDevice.ItemsSource = _voiceDiagStatus.InputDevices; CmbVoiceOutputDevice.ItemsSource = _voiceDiagStatus.OutputDevices;
            var mIn = _voiceDiagStatus.InputDevices.FirstOrDefault(d => d.Name.Equals(_settings.VoicePreferredInputDevice, StringComparison.OrdinalIgnoreCase)) ?? _voiceDiagStatus.InputDevices.FirstOrDefault();
            if (mIn != null) CmbVoiceInputDevice.SelectedItem = mIn;
            var mOut = _voiceDiagStatus.OutputDevices.FirstOrDefault(d => d.Name.Equals(_settings.VoicePreferredOutputDevice, StringComparison.OrdinalIgnoreCase)) ?? _voiceDiagStatus.OutputDevices.FirstOrDefault();
            if (mOut != null) CmbVoiceOutputDevice.SelectedItem = mOut;
        }
        finally { _isUpdatingVoiceUi = false; }
    }

    private async void BtnRefreshVoiceDevices_Click(object sender, RoutedEventArgs e) { _voiceDiagStatus = await _voiceService.InspectNativeVoiceStatusAsync(); PopulateVoiceDevicesUi(); RenderAllStatusUi(); }
    private async void BtnRepairNativeVoice_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Repair Native GFWL Voice Permissions & Firewall", async (_, _) => { var r = await _voiceService.RepairNativeVoicePermissionsAsync(_gameInfo); await RefreshAllStatusesAsync(); ShowOperationFeedback("Native GFWL Voice Repair", r); });
    private void BtnOpenRecordingDevices_Click(object sender, RoutedEventArgs e) => _voiceService.OpenWindowsRecordingDevices();
    private void BtnOpenMicPrivacy_Click(object sender, RoutedEventArgs e) => _voiceService.OpenWindowsMicPrivacySettings();
    private void BtnOpenXboxPrivacy_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Set these 4 items on account.xbox.com/settings:\n1. Voice/text/invites -> EVERYBODY\n2. Communicate outside Xbox Live -> ALLOW\n3. Join multiplayer games -> ALLOW\n4. Play outside Xbox Live -> ALLOW\n\nOpen now?", $"{AppMetadata.AppName} — Xbox Privacy", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            ShellHelper.OpenUrl(AppMetadata.XboxPrivacySettingsUrl, _log);
    }

    private async void BtnVoiceToggleAuto_Click(object sender, RoutedEventArgs e)
    {
        if (_voiceService.IsActive && !_voiceService.IsMicTestMode) { _voiceService.StopSession(); UpdateVoiceSessionButtons(); UpdateVoiceEngineVisuals(); UpdateTrayTooltip(); return; }
        await StartActiveVoiceEngineFromUiAsync(showErrorPopup: true);
    }

    private async Task StartActiveVoiceEngineFromUiAsync(bool showErrorPopup)
    {
        SaveCurrentSettings();
        var inDev = CmbVoiceInputDevice.SelectedItem as AudioDeviceInfo;
        var outDev = CmbVoiceOutputDevice.SelectedItem as AudioDeviceInfo;
        OperationResult res;

        if (GetSelectedVoiceEngine() == VoiceEngineKind.BuiltInGameVoice)
        {
            if (_lanStatus.HasXllnConfig && !GameDetectionAndSystemService.IsGameProcessRunning())
            {
                _lanService.SetXllnBuiltInVoiceEnabled(_gameInfo, true, inDev?.Name, outDev?.Name);
                _lanStatus = _lanService.InspectStatus(_gameInfo);
            }
            LanAndLegacyGfwlService.IsXllnBuiltInMicConfigured(_lanStatus.XllnConfigPath, out string xllnMic);
            res = await _voiceService.StartBuiltInGameVoiceControlAsync(inDev?.Name, xllnMic);
        }
        else
        {
            if (_lanStatus.HasXllnConfig && !GameDetectionAndSystemService.IsGameProcessRunning())
            {
                _lanService.SetXllnBuiltInVoiceEnabled(_gameInfo, false);
                _lanStatus = _lanService.InspectStatus(_gameInfo);
            }
            string name = _gameInfo.HasXllnDll ? (!string.IsNullOrWhiteSpace(TxtLanProfileName.Text) ? TxtLanProfileName.Text.Trim() : Environment.MachineName) : (!string.IsNullOrWhiteSpace(TxtGamertag.Text) ? TxtGamertag.Text.Trim() : Environment.MachineName);
            res = await _voiceService.StartAutoCoopVoiceAsync(ParseVoicePort(), inDev?.DeviceIndex ?? -1, outDev?.DeviceIndex ?? -1, name, inDev?.Name, outDev?.Name, GetCombinedDiscoveredPeerIps(false));
        }

        UpdateVoiceSessionButtons(); UpdateVoiceEngineVisuals(); UpdateTrayTooltip();
        if (!res.Success && showErrorPopup) ShowOperationFeedback("Co-op Voice", res);
    }

    private async void BtnVoiceMicTest_Click(object sender, RoutedEventArgs e)
    {
        if (_voiceService.IsActive && _voiceService.IsMicTestMode) { _voiceService.StopSession(); UpdateVoiceSessionButtons(); UpdateVoiceEngineVisuals(); UpdateTrayTooltip(); return; }
        SaveCurrentSettings();
        var inDev = CmbVoiceInputDevice.SelectedItem as AudioDeviceInfo; var outDev = CmbVoiceOutputDevice.SelectedItem as AudioDeviceInfo;
        var res = await _voiceService.StartMicTestAsync(inDev?.DeviceIndex ?? -1, outDev?.DeviceIndex ?? -1, inDev?.Name, outDev?.Name);
        UpdateVoiceSessionButtons(); if (!res.Success) ShowOperationFeedback("Mic Self-Test", res);
    }

    private void BtnVoiceMute_Click(object sender, RoutedEventArgs e) { _voiceService.IsMuted = !_voiceService.IsMuted; UpdateVoiceSessionButtons(); UpdateTrayTooltip(); }
    private void BtnVoiceAddDirectPeer_Click(object sender, RoutedEventArgs e) { SaveCurrentSettings(); ShowOperationFeedback("Direct Voice Peer", _voiceService.AddManualPeer(TxtVoiceRemoteIp.Text, ParseVoicePort())); }

    private void UpdateVoiceSessionButtons()
    {
        bool active = _voiceService.IsActive, main = active && !_voiceService.IsMicTestMode, test = active && _voiceService.IsMicTestMode, muted = active && _voiceService.IsMuted;
        bool isGame = GetSelectedVoiceEngine() == VoiceEngineKind.BuiltInGameVoice;
        BtnVoiceToggleAuto.Content = main ? (isGame ? "Stop Game Voice Controls" : "Stop Auto Voice") : (isGame ? "Start Game Voice Mute/PTT" : "Start Auto Co-op Voice");
        BtnVoiceToggleAuto.Style = (Style)FindResource(main ? "DangerButton" : "SuccessButton");
        BtnVoiceMicTest.Content = test ? "Stop Test" : "Test Mic";
        BtnVoiceMute.IsEnabled = active; BtnVoiceMute.Content = muted ? "Unmute" : "Mute";
        BtnVoiceMute.Style = (Style)FindResource(muted ? "DangerButton" : "SecondaryButton");
        CmbVoiceInputDevice.IsEnabled = !active; CmbVoiceOutputDevice.IsEnabled = !active;
        SldVoiceOutputVolume.IsEnabled = !isGame; TxtVoiceVolVal.Opacity = isGame ? 0.5 : 1.0;
    }

    private void VoiceSetting_Changed(object sender, SelectionChangedEventArgs e) { if (_isInitializing || _isUpdatingVoiceUi) return; _voiceService.PttKey = GetSelectedVoicePttKey(); SaveCurrentSettings(); }
    private void VoiceTextSetting_Changed(object sender, TextChangedEventArgs e) { if (!_isInitializing && !_isUpdatingVoiceUi) SaveCurrentSettings(); }
    private void VoiceCheckOption_Changed(object sender, RoutedEventArgs e) { if (!_isInitializing && !_isUpdatingVoiceUi) SaveCurrentSettings(); }
    private void VoiceMode_Changed(object sender, RoutedEventArgs e) { if (_isInitializing || _isUpdatingVoiceUi) return; _voiceService.TransmissionMode = RadVoiceOpenMic.IsChecked == true ? VoiceTransmissionMode.OpenMicNoiseGate : VoiceTransmissionMode.PushToTalk; SaveCurrentSettings(); UpdateTrayTooltip(); }
    private void SldVoiceNoiseGate_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (TxtVoiceGateVal == null) return; int v = (int)e.NewValue; TxtVoiceGateVal.Text = $"{v}%"; if (_voiceService != null) _voiceService.NoiseGatePercent = v; if (!_isInitializing && !_isUpdatingVoiceUi) SaveCurrentSettings(); }
    private void SldVoiceOutputVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (TxtVoiceVolVal == null) return; int v = (int)e.NewValue; TxtVoiceVolVal.Text = $"{v}%"; if (_voiceService != null) _voiceService.OutputVolumePercent = v; if (!_isInitializing && !_isUpdatingVoiceUi) SaveCurrentSettings(); }

    private void OnVoiceMicLevelUpdated(int levelPercent, bool isTransmitting)
    {
        Dispatcher.BeginInvoke(() =>
        {
            PbVoiceMicLevel.Value = _voiceService.IsMuted ? 0 : levelPercent;
            PbVoiceMicLevel.Foreground = GetBrush(isTransmitting ? "StatusGoodBrush" : "AccentGoldBrush");
            if (_voiceService.IsMuted) { TxtVoiceTxBadge.Text = "MUTED"; TxtVoiceTxBadge.Foreground = GetBrush("StatusErrorBrush"); }
            else if (isTransmitting) { TxtVoiceTxBadge.Text = "TALKING"; TxtVoiceTxBadge.Foreground = GetBrush("StatusGoodBrush"); }
            else if (_voiceService.IsActive && _voiceService.TransmissionMode == VoiceTransmissionMode.PushToTalk) { TxtVoiceTxBadge.Text = $"HOLD {_voiceService.PttKey.ToString().ToUpperInvariant()}"; TxtVoiceTxBadge.Foreground = GetBrush("AccentGoldBrush"); }
            else if (_voiceService.IsActive) { TxtVoiceTxBadge.Text = "LISTENING"; TxtVoiceTxBadge.Foreground = GetBrush("TextMutedBrush"); }
            else { TxtVoiceTxBadge.Text = "IDLE"; TxtVoiceTxBadge.Foreground = GetBrush("TextMutedBrush"); }
        });
    }

    private void OnVoiceSessionStateChanged(CoopVoiceSessionState state)
    {
        Dispatcher.BeginInvoke(() =>
        {
            bool warnLeak = _voiceService.IsActive && !_voiceService.IsBuiltInGameVoiceMode && !_voiceService.IsMicTestMode && _gameInfo.HasXllnDll && GameDetectionAndSystemService.IsGameProcessRunning() && LanAndLegacyGfwlService.IsXllnBuiltInMicConfigured(_lanStatus.XllnConfigPath, out _);
            if (warnLeak) UpdateVoiceEngineVisuals();
            else
            {
                TxtVoiceSessionStatus.Text = state.StatusText;
                TxtVoiceSessionStatus.Foreground = GetBrush(state.IsMuted ? "StatusErrorBrush" : (state.ConnectedPeerCount > 0 || state.IsMicTestMode || (_voiceService.IsActive && _voiceService.IsBuiltInGameVoiceMode)) ? "StatusGoodBrush" : state.IsActive ? "StatusInfoBrush" : "TextSecondaryBrush");
            }
            UpdateVoiceSessionButtons(); UpdateTrayTooltip();
        });
    }

    private int ParseVoicePort() => int.TryParse(TxtVoicePort.Text.Trim(), out int p) ? Math.Clamp(p, 1024, 65000) : 27960;
    private VoicePttKey GetSelectedVoicePttKey() => CmbVoicePttKey.SelectedItem is ComboBoxItem i && Enum.TryParse<VoicePttKey>(i.Tag?.ToString(), out var k) ? k : VoicePttKey.V;
    private void SelectVoicePttKeyCombo(VoicePttKey key) { foreach (ComboBoxItem i in CmbVoicePttKey.Items.OfType<ComboBoxItem>()) if (string.Equals(i.Tag?.ToString(), key.ToString(), StringComparison.OrdinalIgnoreCase)) { CmbVoicePttKey.SelectedItem = i; return; } if (CmbVoicePttKey.Items.Count > 0) CmbVoicePttKey.SelectedIndex = 0; }

    private void BindEngineVisualFixesToUi()
    {
        _isUpdatingEngineVisualsUi = true;
        try
        {
            bool live = _engineVisuals.FileExists;
            ChkEngineRemoveFresnel.IsChecked = live ? _engineVisuals.RemoveFresnelOutline : _settings.EngineRemoveFresnelOutline;
            ChkEngineBoostDistantHills.IsChecked = live ? _engineVisuals.BoostDistantHillsAndLod : _settings.EngineBoostDistantHillsAndLod;
            ChkEngineDisableTemporalAA.IsChecked = live ? _engineVisuals.DisableTemporalAA : _settings.EngineDisableTemporalAA;
            ChkEngineDisableDof.IsChecked = live ? _engineVisuals.DisableDepthOfField : _settings.EngineDisableDepthOfField;
            ChkEngineDisableSatMask.IsChecked = live ? _engineVisuals.DisableSaturationMask : _settings.EngineDisableSaturationMask;
            ChkEngineDisableMotionBlur.IsChecked = live ? _engineVisuals.DisableMotionBlurPass : _settings.EngineDisableMotionBlurPass;
            ChkEngineDisableRadialBlur.IsChecked = live ? _engineVisuals.DisableRadialBlur : _settings.EngineDisableRadialBlur;
            ChkEngineDisableBloom.IsChecked = live ? _engineVisuals.DisableBloomPass : _settings.EngineDisableBloomPass;
            ChkEngineDisableSsaa.IsChecked = live ? _engineVisuals.DisableSsaa : _settings.EngineDisableSsaa;
        }
        finally { _isUpdatingEngineVisualsUi = false; }
    }

    private void EngineVisualCheck_Changed(object sender, RoutedEventArgs e) { if (!_isInitializing && !_isUpdatingEngineVisualsUi) SaveCurrentSettings(); }
    private void BtnPresetEngineCrisp_Click(object sender, RoutedEventArgs e) { _isUpdatingEngineVisualsUi = true; ChkEngineRemoveFresnel.IsChecked = ChkEngineBoostDistantHills.IsChecked = ChkEngineDisableTemporalAA.IsChecked = ChkEngineDisableDof.IsChecked = ChkEngineDisableSatMask.IsChecked = ChkEngineDisableMotionBlur.IsChecked = true; ChkEngineDisableRadialBlur.IsChecked = ChkEngineDisableBloom.IsChecked = ChkEngineDisableSsaa.IsChecked = false; _isUpdatingEngineVisualsUi = false; SaveCurrentSettings(); }
    private async void BtnApplyEngineVisualFixes_Click(object sender, RoutedEventArgs e) { if (!_gameInfo.IsDetected) return; SaveCurrentSettings(); var d = new EngineVisualFixesConfig { RemoveFresnelOutline = ChkEngineRemoveFresnel.IsChecked == true, BoostDistantHillsAndLod = ChkEngineBoostDistantHills.IsChecked == true, DisableTemporalAA = ChkEngineDisableTemporalAA.IsChecked == true, DisableDepthOfField = ChkEngineDisableDof.IsChecked == true, DisableSaturationMask = ChkEngineDisableSatMask.IsChecked == true, DisableMotionBlurPass = ChkEngineDisableMotionBlur.IsChecked == true, DisableRadialBlur = ChkEngineDisableRadialBlur.IsChecked == true, DisableBloomPass = ChkEngineDisableBloom.IsChecked == true, DisableSsaa = ChkEngineDisableSsaa.IsChecked == true }; await RunBusyOperationAsync("Apply Native Engine Visual Fixes", async (_, _) => { var r = await _graphicsService.ApplyEngineVisualFixesAsync(_gameInfo, d); await RefreshAllStatusesAsync(); ShowOperationFeedback("Native Engine Visual Fixes", r); }); }
    private async void BtnRestoreVanillaEngineVisuals_Click(object sender, RoutedEventArgs e) { if (!_gameInfo.IsDetected || MessageBox.Show(this, "Restore vanilla VideoOptionsConfig.xml?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Restore Vanilla Visuals", async (_, _) => { var r = await _graphicsService.RestoreVanillaVideoOptionsConfigAsync(_gameInfo); await RefreshAllStatusesAsync(); ShowOperationFeedback("Restore Vanilla", r); }); }
    private void BtnOpenReShadeHome_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenUrl(AppMetadata.ReShadeHomeUrl, _log);
    private void CmbReShadePreset_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_isInitializing && !_isUpdatingReShadeUi) SaveCurrentSettings(); }
    private ReShadePresetChoice GetSelectedReShadePreset() => CmbReShadePreset.SelectedItem is ComboBoxItem i && Enum.TryParse<ReShadePresetChoice>(i.Tag?.ToString(), out var p) ? p : ReShadePresetChoice.AlbionRemastered;
    private void SelectReShadePresetCombo(ReShadePresetChoice preset) { foreach (ComboBoxItem i in CmbReShadePreset.Items.OfType<ComboBoxItem>()) if (string.Equals(i.Tag?.ToString(), preset.ToString(), StringComparison.OrdinalIgnoreCase)) { CmbReShadePreset.SelectedItem = i; return; } if (CmbReShadePreset.Items.Count > 0) CmbReShadePreset.SelectedIndex = 0; }
    private async void BtnInstallReShade_Click(object sender, RoutedEventArgs e) { if (!_gameInfo.IsDetected) return; SaveCurrentSettings(); await RunBusyOperationAsync("Install / Update ReShade", async (p, ct) => { var r = await _reShadeService.InstallOrUpdateReShadeAsync(_gameInfo, GetSelectedReShadePreset(), NullIfEmpty(_settings.ManualReShadeSetupPath), NullIfEmpty(_settings.ManualReShadeShadersPath), NullIfEmpty(_settings.ManualReShadePresetPath), false, p, ct); await RefreshAllStatusesAsync(); ShowOperationFeedback("ReShade", r); }); }
    private async void BtnApplyReShadePresetOnly_Click(object sender, RoutedEventArgs e) { SaveCurrentSettings(); await RunBusyOperationAsync("Switch ReShade Preset", async (_, _) => { var r = await _reShadeService.ApplyPresetOnlyAsync(_gameInfo, GetSelectedReShadePreset(), NullIfEmpty(_settings.ManualReShadePresetPath)); await RefreshAllStatusesAsync(); ShowOperationFeedback("ReShade Preset", r); }); }
    private async void BtnUninstallReShade_Click(object sender, RoutedEventArgs e) { if (MessageBox.Show(this, "Uninstall ReShade cleanly?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Uninstall ReShade", async (_, _) => { var r = await _reShadeService.UninstallReShadeAsync(_gameInfo); await RefreshAllStatusesAsync(); ShowOperationFeedback("Uninstall ReShade", r); }); }
    private async void BtnImportCustomReShadePreset_Click(object sender, RoutedEventArgs e) { OpenFileDialog d = new() { Filter = "INI (*.ini)|*.ini|All (*.*)|*.*" }; if (d.ShowDialog(this) != true) return; _settings.ManualReShadePresetPath = d.FileName; _isUpdatingReShadeUi = true; SelectReShadePresetCombo(ReShadePresetChoice.CustomImported); _isUpdatingReShadeUi = false; SaveCurrentSettings(); if (_reShadeStatus.IsInstalled) await RunBusyOperationAsync("Apply Custom Preset", async (_, _) => { var r = await _reShadeService.ApplyPresetOnlyAsync(_gameInfo, ReShadePresetChoice.CustomImported, d.FileName); await RefreshAllStatusesAsync(); ShowOperationFeedback("Custom Preset", r); }); }
    private void BtnImportManualReShadeSetup_Click(object sender, RoutedEventArgs e) { OpenFileDialog d = new() { Filter = "ReShade (*.exe;*.zip;*.dll)|*.exe;*.zip;*.dll|All (*.*)|*.*" }; if (d.ShowDialog(this) == true) { _settings.ManualReShadeSetupPath = d.FileName; SaveCurrentSettings(); } }
    private void BtnImportManualReShadeShaders_Click(object sender, RoutedEventArgs e) { OpenFileDialog d = new() { Filter = "ZIP (*.zip)|*.zip|All (*.*)|*.*" }; if (d.ShowDialog(this) == true) { _settings.ManualReShadeShadersPath = d.FileName; SaveCurrentSettings(); } }
    private DxvkFidelityOptions GetCurrentDxvkFidelityOptions() => new() { ForceAnisotropy16x = ChkDxvkAniso16x.IsChecked == true, SharpTerrainLodBias = ChkDxvkSharpTerrainLod.IsChecked == true, AntiFlickerPipeline = ChkDxvkAntiFlickerGpl.IsChecked == true, StrictFloatEmulation = ChkDxvkStrictFloat.IsChecked == true };
    private void BtnToggleLogDrawer_Click(object sender, RoutedEventArgs e) { ApplyLogDrawerVisualState(PanelLogDrawerContent.Visibility != Visibility.Visible); SaveCurrentSettings(); }
    private void ApplyLogDrawerVisualState(bool exp) { PanelLogDrawerContent.Visibility = exp ? Visibility.Visible : Visibility.Collapsed; BtnToggleLogDrawer.Content = exp ? "▼ Hide Activity Log" : "▲ Show Activity Log"; if (exp) TxtLogConsole.ScrollToEnd(); }

    private async void BtnExpressFixAll_Click(object sender, RoutedEventArgs e)
    {
        if (!_gameInfo.IsDetected) { MessageBox.Show(this, "Select your Fable III folder on Tab 1 first.", AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Warning); MainTabControl.SelectedIndex = 0; return; }
        if (GameDetectionAndSystemService.IsGameProcessRunning()) { MessageBox.Show(this, "Please close Fable III / FableLauncher first.", AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        var wiz = ShowExpressFixWizardDialog(); if (wiz == null || !wiz.Confirmed) return;
        _isInitializing = true; ChkExpressSkipDlc.IsChecked = ChkSkipDlcTab.IsChecked = !wiz.IncludeAll64Dlc; ChkExpressApplyLaa.IsChecked = wiz.ApplyLaaPatch; ChkExpressFirewall.IsChecked = wiz.ApplyFirewall;
        if (wiz.Mode == ExpressSetupMode.OfficialGfwlOnline) { TxtGamertag.Text = wiz.Gamertag; if (!string.IsNullOrWhiteSpace(wiz.OfficialHexXuid)) TxtHexXuid.Text = wiz.OfficialHexXuid; }
        else { _isUpdatingLanUi = _isUpdatingVoiceUi = true; ChkConfirmOwnershipLegacy.IsChecked = wiz.ConfirmedOwnership; TxtLanProfileName.Text = wiz.LanProfileName; TxtLanHexXuid.Text = wiz.LanHexXuid; RadLanWifi.IsChecked = wiz.LanMode == LanNetworkMode.LocalLanWifi; RadLanRadmin.IsChecked = wiz.LanMode == LanNetworkMode.RadminVpn; RadLanDirectIp.IsChecked = wiz.LanMode == LanNetworkMode.DirectIpHost; RadLanXllnHub.IsChecked = wiz.LanMode == LanNetworkMode.XllnOnlineHub; RadLanSoloOffline.IsChecked = wiz.LanMode == LanNetworkMode.SoloOfflineOnly; if (wiz.SelectedAdapter != null) CmbLanAdapters.SelectedItem = wiz.SelectedAdapter; TxtLanBroadcastAddress.Text = wiz.LanBroadcast; TxtLanBasePort.Text = wiz.LanBasePort.ToString(); ChkLanEnableVoice.IsChecked = wiz.LanEnableXhvVoice; RadVoiceEngineGame.IsChecked = wiz.LanEnableXhvVoice; RadVoiceEngineApp.IsChecked = !wiz.LanEnableXhvVoice; ChkLanIncludeUnifiedDlc.IsChecked = wiz.IncludeAll64Dlc; _isUpdatingVoiceUi = _isUpdatingLanUi = false; }
        _isInitializing = false; UpdateXuidValidationUi(); UpdateLanXuidValidationUi(); UpdateLanControlsEnabledState(); UpdateVoiceEngineVisuals(); SaveCurrentSettings();
        if (wiz.Mode == ExpressSetupMode.OfficialGfwlOnline) await ExecuteOfficialGfwlExpressPipelineAsync(wiz); else await ExecuteXllnLanExpressPipelineAsync(wiz);
    }

    private async Task ExecuteOfficialGfwlExpressPipelineAsync(ExpressWizardResult wiz)
    {
        await RunBusyOperationAsync("Express Fix — Official GFWL Online", async (p, ct) =>
        {
            List<string> done = new(), failed = new();
            ReportUiProgress("Express (GFWL) 1/7: Backing up saves...", 5);
            if (_saveStatus.TotalSaveFiles > 0) { var (bk, z) = await _saveBackupService.CreateBackupAsync("ExpressPreFix"); if (bk.Success) { if (!string.IsNullOrEmpty(z)) { _settings.LastBackupZipPath = z; _settings.LastBackupUtc = DateTime.UtcNow; SaveCurrentSettings(); } done.Add("Save Backup Created"); } else failed.Add(bk.Message); }
            ReportUiProgress("Express (GFWL) 2/7: Verifying xlive.dll & LIVE services...", 14);
            if (_gameInfo.HasXllnDll) { var sw = await _lanService.SwitchToRealGfwlOnlineAsync(_gameInfo); if (sw.Success) { done.Add("Disabled XLLN"); _gameInfo = await _gameSystemService.DetectInstallationAsync(_gameInfo.GameDirectory); } else failed.Add(sw.Message); }
            else if (_gameInfo.HasFakeXliveDll) { var q = await _gameSystemService.QuarantineFakeXliveAsync(_gameInfo); if (q.Success) done.Add("Quarantined Fake xlive.dll"); else failed.Add(q.Message); }
            var svc = await _gameSystemService.EnsureGfwlOnlineServicesRunningAsync(); if (svc.Success) done.Add(svc.Message); else failed.Add(svc.Message);
            ReportUiProgress("Express (GFWL) 3/7: Checking GFWL v3.5.95.0...", 24);
            string? man = File.Exists(TxtManualGfwlPath.Text) ? TxtManualGfwlPath.Text : null;
            if (_gfwlStatus.IsWorkingVersion && _gfwlStatus.IsMarketplaceInstalled && man == null) done.Add("GFWL v3.5.95.0 Verified");
            else { var g = await _gfwlService.CleanAndReinstallGfwlAsync(man, p, false, ct); if (g.Success) done.Add("GFWL v3.5.95.0 Installed"); else failed.Add(g.Message); }
            ReportUiProgress("Express (GFWL) 4/7: Win7 + Admin flags...", 42);
            var c = await _gameSystemService.ApplyCompatibilityFlagsAsync(_gameInfo); if (c.Success) done.Add("Win7 + Admin Flags"); else failed.Add(c.Message);
            if (wiz.ApplyFirewall) { var fw = await _gameSystemService.ApplyFirewallRulesAsync(_gameInfo); if (fw.Success) done.Add("Co-op Firewall"); else failed.Add(fw.Message); }
            if (wiz.ApplyLaaPatch) { var laa = await _gameSystemService.ApplyLaaPatchAsync(_gameInfo); if (laa.Success) done.Add("4GB LAA Patch"); else failed.Add(laa.Message); }
            if (wiz.IncludeAll64Dlc) { var d = await _dlcService.InstallAndPatchAllDlcAsync(BuildDlcInstallRequest(wiz.OfficialHexXuid), p, ct, _gameInfo.GameDirectory); if (d.Success) { done.Add("All 64 Unified DLCs"); await _xuidService.SyncProfileLicensesAsync(GetAllConfiguredProfileHexXuids(wiz.OfficialHexXuid)); await Task.Run(() => _lanService.EnsureXllnDlcJunction()); done.Add("Dual-Profile .LICs Synced"); } else failed.Add(d.Message); }
            await RefreshAllStatusesAsync();
            MessageBox.Show(this, "Completed:\n" + string.Join("\n", done.Select(s => $"  ✓ {s}")) + (failed.Count > 0 ? "\n\nWarnings:\n" + string.Join("\n", failed.Select(f => $"  ✗ {f}")) : string.Empty), $"{AppMetadata.AppName} — Express Fix Complete", MessageBoxButton.OK, failed.Count == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        });
    }

    private async Task ExecuteXllnLanExpressPipelineAsync(ExpressWizardResult wiz)
    {
        await RunBusyOperationAsync("Express Fix — LAN / Radmin VPN (XLLN v1.6.2.1)", async (p, ct) =>
        {
            List<string> done = new(), failed = new();
            if (_saveStatus.TotalSaveFiles > 0) { var (bk, _) = await _saveBackupService.CreateBackupAsync("ExpressLanPreFix"); if (bk.Success) done.Add("Save Backup Created"); else failed.Add(bk.Message); }
            var req = BuildLanSetupRequest(wiz.LanProfileName, wiz.LanHexXuid);
            req.ConfirmedOwnershipAndRisk = true; req.NetworkMode = wiz.LanMode; req.BroadcastAddress = wiz.LanBroadcast; req.BasePort = wiz.LanBasePort; req.EnableVoiceChat = wiz.LanEnableXhvVoice;
            if (wiz.SelectedAdapter != null) { req.SelectedAdapterName = wiz.SelectedAdapter.AdapterName; req.SelectedAdapterGuid = wiz.SelectedAdapter.AdapterGuid; }
            var xr = await _lanService.InstallAndConfigureXllnAsync(_gameInfo, req, p, ct); if (xr.Success) done.Add($"XLLN v1.6.2.1 Ready ({wiz.LanProfileName})"); else failed.Add(xr.Message);
            var cr = await _gameSystemService.ApplyCompatibilityFlagsAsync(_gameInfo); if (cr.Success) done.Add("Win7 + Admin Flags"); else failed.Add(cr.Message);
            if (wiz.ApplyLaaPatch) { var l = await _gameSystemService.ApplyLaaPatchAsync(_gameInfo); if (l.Success) done.Add("4GB LAA Patch"); else failed.Add(l.Message); }
            if (wiz.IncludeAll64Dlc) { var dr = await _dlcService.InstallAndPatchAllDlcAsync(BuildDlcInstallRequest(wiz.LanHexXuid), p, ct, _gameInfo.GameDirectory); if (dr.Success) { done.Add("All 64 Unified DLCs"); await _xuidService.SyncProfileLicensesAsync(GetAllConfiguredProfileHexXuids(wiz.LanHexXuid)); var jr = await Task.Run(() => _lanService.EnsureXllnDlcJunction()); if (jr.Success) done.Add(jr.Message); } else failed.Add(dr.Message); }
            await RefreshAllStatusesAsync(); await RefreshDiscoveredLanPeersAsync(autoBindToConfig: true);
            MessageBox.Show(this, "Completed:\n" + string.Join("\n", done.Select(s => $"  ✓ {s}")) + (failed.Count > 0 ? "\n\nWarnings:\n" + string.Join("\n", failed.Select(f => $"  ✗ {f}")) : string.Empty), $"{AppMetadata.AppName} — Express Fix Complete", MessageBoxButton.OK, failed.Count == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        });
    }

    private ExpressWizardResult? ShowExpressFixWizardDialog()
    {
        ExpressWizardResult result = new();
        bool startXlln = _gameInfo.HasXllnDll || _lanAdapters.Any(a => a.IsRadminVpn);
        Window dlg = new() { Title = $"{AppMetadata.AppName} v{AppMetadata.Version} — Express Fix Wizard", Width = 680, MaxHeight = 760, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this, ResizeMode = ResizeMode.NoResize, Background = GetBrush("BgBaseBrush"), Foreground = GetBrush("TextPrimaryBrush") };
        AppUiHelper.ApplyWindowIcon(dlg);
        ScrollViewer scroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        StackPanel root = new() { Margin = new Thickness(20) }; scroller.Content = root;
        root.Children.Add(new TextBlock { Text = "1-Click Express Fix Wizard — Choose Your Multiplayer Mode", FontSize = 16, FontWeight = FontWeights.Bold, Foreground = GetBrush("AccentGoldBrush"), Margin = new Thickness(0, 0, 0, 10) });

        Grid modeGrid = new() { Margin = new Thickness(0, 0, 0, 10) };
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition()); modeGrid.ColumnDefinitions.Add(new ColumnDefinition());
        RadioButton radOfficial = new() { Content = "Option A — Official GFWL Online", FontWeight = FontWeights.Bold, IsChecked = !startXlln };
        Border cardA = new() { Style = (Style)FindResource("SubCardBorderStyle"), BorderThickness = new Thickness(1.5), Margin = new Thickness(0, 0, 6, 0), Child = radOfficial };
        RadioButton radXlln = new() { Content = "Option B — LAN / Radmin / Offline", FontWeight = FontWeights.Bold, IsChecked = startXlln };
        Border cardB = new() { Style = (Style)FindResource("SubCardBorderStyle"), BorderThickness = new Thickness(1.5), Margin = new Thickness(6, 0, 0, 0), Child = radXlln };
        Grid.SetColumn(cardA, 0); Grid.SetColumn(cardB, 1); modeGrid.Children.Add(cardA); modeGrid.Children.Add(cardB); root.Children.Add(modeGrid);

        // Panel A: Official GFWL
        StackPanel gfwlS = new();
        Grid gtGrid = new() { Margin = new Thickness(0, 0, 0, 8) };
        gtGrid.ColumnDefinitions.Add(new ColumnDefinition()); gtGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); gtGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        TextBox txtGt = new() { Text = TxtGamertag.Text.Trim(), Margin = new Thickness(0, 0, 6, 0) };
        Button btnLook = new() { Content = "Auto-Lookup XUID", Style = (Style)FindResource("SuccessButton"), Margin = new Thickness(0, 0, 6, 0) };
        Button btnScan = new() { Content = "Scan Local PC", Style = (Style)FindResource("SecondaryButton") };
        Grid.SetColumn(txtGt, 0); Grid.SetColumn(btnLook, 1); Grid.SetColumn(btnScan, 2); gtGrid.Children.Add(txtGt); gtGrid.Children.Add(btnLook); gtGrid.Children.Add(btnScan);
        gfwlS.Children.Add(gtGrid);
        string initGfwlX = TxtHexXuid.Text.Trim(); if (string.IsNullOrWhiteSpace(initGfwlX)) { var loc = _xuidService.DetectLocalHexXuids(); if (loc.Count == 1) initGfwlX = loc[0]; }
        TextBox txtGX = new() { Text = initGfwlX, FontFamily = new FontFamily("Consolas"), FontWeight = FontWeights.Bold, MaxLength = 24, Margin = new Thickness(0, 0, 0, 4) };
        TextBlock txtGSt = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        CheckBox chkFw = new() { Content = "Configure Co-op Firewall (UDP 88 / 3074)", IsChecked = ChkExpressFirewall.IsChecked == true };
        gfwlS.Children.Add(txtGX); gfwlS.Children.Add(txtGSt); gfwlS.Children.Add(chkFw);
        Border panelA = new() { Style = (Style)FindResource("CardBorderStyle"), Margin = new Thickness(0, 0, 0, 10), Child = gfwlS }; root.Children.Add(panelA);

        // Panel B: XLLN v1.6.2.1
        StackPanel xllnS = new();
        CheckBox chkOwn = new() { Content = "I confirm I own a valid copy of Fable III (PC) and want XLiveLessNess v1.6.2.1.", IsChecked = ChkConfirmOwnershipLegacy.IsChecked == true, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        string defName = string.IsNullOrWhiteSpace(TxtLanProfileName.Text) ? LanAndLegacyGfwlService.GetDefaultLocalProfileName() : TxtLanProfileName.Text.Trim();
        TextBox txtLN = new() { Text = defName, MaxLength = 15, Margin = new Thickness(0, 0, 0, 6) };
        string initLX = _saveStatus.XllnLanProfile?.NormalizedHexXuid ?? (XuidService.TryNormalizeHexXuid(TxtLanHexXuid.Text, out string nl, out _, out _) ? nl : LanAndLegacyGfwlService.GenerateLocalHexXuid(defName));
        TextBox txtLX = new() { Text = initLX, FontFamily = new FontFamily("Consolas"), FontWeight = FontWeights.Bold, MaxLength = 24, Margin = new Thickness(0, 0, 0, 6) };
        LanNetworkMode curM = _lanAdapters.Any(a => a.IsRadminVpn) ? LanNetworkMode.RadminVpn : GetSelectedLanNetworkMode();
        ComboBox cmbAd = new() { ItemsSource = _lanAdapters, Margin = new Thickness(0, 0, 0, 6) }; if (CmbLanAdapters.SelectedItem != null) cmbAd.SelectedItem = CmbLanAdapters.SelectedItem; else if (_lanAdapters.Count > 0) cmbAd.SelectedIndex = 0;
        TextBox txtBc = new() { Text = curM == LanNetworkMode.RadminVpn ? LanAndLegacyGfwlService.MergeXllnPeerAddresses(string.Empty, GetCombinedDiscoveredPeerIps(true), 0, _lanAdapters.Select(a => a.IpAddress)) : TxtLanBroadcastAddress.Text.Trim(), Margin = new Thickness(0, 0, 0, 6) };
        TextBox txtPt = new() { Text = ParseLanBasePort().ToString(), Margin = new Thickness(0, 0, 0, 6) };
        CheckBox chkLV = new() { Content = "Use Built-In XLLN Voice (unchecked = FableFixer Auto Voice, Recommended)", IsChecked = GetSelectedVoiceEngine() == VoiceEngineKind.BuiltInGameVoice, Margin = new Thickness(0, 0, 0, 4) };
        TextBlock txtLSt = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        xllnS.Children.Add(chkOwn); xllnS.Children.Add(txtLN); xllnS.Children.Add(txtLX); xllnS.Children.Add(cmbAd); xllnS.Children.Add(txtBc); xllnS.Children.Add(txtPt); xllnS.Children.Add(chkLV); xllnS.Children.Add(txtLSt);
        Border panelB = new() { Style = (Style)FindResource("CardBorderStyle"), Margin = new Thickness(0, 0, 0, 10), Child = xllnS }; root.Children.Add(panelB);

        CheckBox chkDlc = new() { Content = "Install / Repair All 64 Unified DLCs (Auto-linked into XLLN!)", IsChecked = ChkExpressSkipDlc.IsChecked != true, Margin = new Thickness(0, 0, 0, 4) };
        CheckBox chkLaa = new() { Content = "Apply Optional 4GB LAA Patch", IsChecked = ChkExpressApplyLaa.IsChecked == true, Margin = new Thickness(0, 0, 0, 10) };
        root.Children.Add(chkDlc); root.Children.Add(chkLaa);

        StackPanel btns = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button btnGo = new() { Content = "Start Guided Express Fix", Style = (Style)FindResource("PrimaryGoldButton"), Margin = new Thickness(0, 0, 8, 0) };
        Button btnNo = new() { Content = "Cancel", Style = (Style)FindResource("SecondaryButton") };
        btns.Children.Add(btnGo); btns.Children.Add(btnNo); root.Children.Add(btns);

        void RefreshWiz()
        {
            bool g = radOfficial.IsChecked == true, wantD = chkDlc.IsChecked == true;
            panelA.Visibility = g ? Visibility.Visible : Visibility.Collapsed; panelB.Visibility = g ? Visibility.Collapsed : Visibility.Visible;
            if (g) { bool ok = XuidService.TryNormalizeHexXuid(txtGX.Text, out _, out string n, out _); txtGSt.Text = wantD ? n : "Vanilla mode (XUID optional)."; btnGo.IsEnabled = !wantD || ok; }
            else { bool ok = XuidService.TryNormalizeHexXuid(txtLX.Text, out _, out string n, out _); txtLSt.Text = chkOwn.IsChecked == true ? (wantD ? n : "Ready!") : "Check ownership box above."; btnGo.IsEnabled = chkOwn.IsChecked == true && !string.IsNullOrWhiteSpace(txtLN.Text) && (!wantD || ok); }
        }
        radOfficial.Checked += (_, _) => RefreshWiz(); radXlln.Checked += (_, _) => RefreshWiz(); txtGX.TextChanged += (_, _) => RefreshWiz(); chkOwn.Checked += (_, _) => RefreshWiz(); chkOwn.Unchecked += (_, _) => RefreshWiz(); txtLN.TextChanged += (_, _) => RefreshWiz(); txtLX.TextChanged += (_, _) => RefreshWiz(); chkDlc.Checked += (_, _) => RefreshWiz(); chkDlc.Unchecked += (_, _) => RefreshWiz();
        btnLook.Click += async (_, _) => { if (string.IsNullOrWhiteSpace(txtGt.Text)) return; btnLook.IsEnabled = false; var r = await _xuidService.LookupByGamertagAsync(txtGt.Text.Trim()); if (r.Success) txtGX.Text = r.HexXuid; else txtGSt.Text = r.ErrorMessage; btnLook.IsEnabled = true; RefreshWiz(); };
        btnScan.Click += (_, _) => { var f = _xuidService.DetectLocalHexXuids(); if (f.Count > 0) txtGX.Text = f[0]; RefreshWiz(); };
        btnGo.Click += (_, _) => { result.Confirmed = true; result.Mode = radOfficial.IsChecked == true ? ExpressSetupMode.OfficialGfwlOnline : ExpressSetupMode.XllnLanOrOffline; result.IncludeAll64Dlc = chkDlc.IsChecked == true; result.ApplyFirewall = chkFw.IsChecked == true; result.ApplyLaaPatch = chkLaa.IsChecked == true; result.Gamertag = txtGt.Text.Trim(); if (XuidService.TryNormalizeHexXuid(txtGX.Text, out string o, out _, out _)) result.OfficialHexXuid = o; result.ConfirmedOwnership = chkOwn.IsChecked == true; result.LanProfileName = LanAndLegacyGfwlService.SanitizeLocalProfileName(txtLN.Text); result.LanHexXuid = XuidService.TryNormalizeHexXuid(txtLX.Text, out string lx, out _, out _) ? lx : LanAndLegacyGfwlService.GenerateLocalHexXuid(result.LanProfileName); result.LanMode = curM; result.SelectedAdapter = cmbAd.SelectedItem as LanNetworkAdapterInfo; result.LanBroadcast = txtBc.Text.Trim(); result.LanBasePort = int.TryParse(txtPt.Text.Trim(), out int p) && p is >= 1000 and <= 65000 ? p : LanAndLegacyGfwlService.DefaultXllnBasePort; result.LanEnableXhvVoice = chkLV.IsChecked == true; dlg.DialogResult = true; };
        btnNo.Click += (_, _) => dlg.DialogResult = false;
        RefreshWiz(); dlg.Content = scroller; return dlg.ShowDialog() == true ? result : null;
    }

    private async Task RefreshSaveEditorSlotsAsync() { var sel = CmbEditorProfile.SelectedItem as DetectedSaveProfile; _editorSlots = await _saveEditorService.InspectHeroSlotsAsync(sel); string? prev = (LstHeroSlots.SelectedItem as HeroSaveSlotInfo)?.SlotPrefix; LstHeroSlots.ItemsSource = _editorSlots; if (_editorSlots.Count > 0) LstHeroSlots.SelectedItem = _editorSlots.FirstOrDefault(s => s.SlotPrefix == prev) ?? _editorSlots[0]; }
    private async void CmbEditorProfile_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_isUpdatingEditorUi) await RefreshSaveEditorSlotsAsync(); }
    private async void BtnRefreshEditorSlots_Click(object sender, RoutedEventArgs e) => await RefreshSaveEditorSlotsAsync();
    private async void BtnRepairSlotFailquest_Click(object sender, RoutedEventArgs e) { if (CmbEditorProfile.SelectedItem is not DetectedSaveProfile p || LstHeroSlots.SelectedItem is not HeroSaveSlotInfo s) return; if (MessageBox.Show(this, $"Repair Hero {s.HeroNumber}?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Repair Corrupt Save", async (_, _) => { var r = await _saveEditorService.RepairSlotUsingFailquestAsync(p, s); await RefreshAllStatusesAsync(); ShowOperationFeedback("Repair Save", r); }); }
    private async void BtnCloneHeroSlot_Click(object sender, RoutedEventArgs e) { if (CmbEditorProfile.SelectedItem is not DetectedSaveProfile p || LstHeroSlots.SelectedItem is not HeroSaveSlotInfo s) return; int n = Enumerable.Range(1, 12).FirstOrDefault(i => !_editorSlots.Any(x => x.HeroNumber == i && !x.IsAutosave)); if (n == 0) return; await RunBusyOperationAsync($"Clone Hero {s.HeroNumber} -> {n}", async (_, _) => { var r = await _saveEditorService.CloneHeroSlotAsync(p, s, n, false); await RefreshAllStatusesAsync(); ShowOperationFeedback("Clone Slot", r); }); }
    private async void BtnLaunchTimeslipEditor_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Launch Timeslip", async (p, ct) => ShowOperationFeedback("Timeslip", await _saveEditorService.DownloadAndLaunchTimeslipSaveEditorAsync(NullIfEmpty(_settings.ManualTimeslipEditorPath), p, ct)));
    private async void BtnBrowseManualTimeslip_Click(object sender, RoutedEventArgs e) { OpenFileDialog d = new() { Filter = "Archive/Exe (*.7z;*.zip;*.exe)|*.7z;*.zip;*.exe|All (*.*)|*.*" }; if (d.ShowDialog(this) != true) return; _settings.ManualTimeslipEditorPath = d.FileName; SaveCurrentSettings(); await RunBusyOperationAsync("Launch Timeslip", async (p, ct) => ShowOperationFeedback("Timeslip", await _saveEditorService.DownloadAndLaunchTimeslipSaveEditorAsync(d.FileName, p, ct))); }
    private void BtnOpenTimeslipNexus_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenUrl(AppMetadata.TimeslipSaveEditorNexusUrl, _log);
    private void BtnOpenScriptInjectorNexus_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenUrl(AppMetadata.ScriptInjectorNexusUrl, _log);
    private void BtnOpenRandomGamersInfo_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenUrl(AppMetadata.RandomGamersFable3Url, _log);
    private async void BtnAutoSetupScriptInjector_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Auto-Setup ScriptInjector", async (p, ct) => { var r = await _saveEditorService.AutoSetupScriptInjectorAsync(_gameInfo, NullIfEmpty(_settings.ManualScriptInjectorPath), p, ct); await RefreshAllStatusesAsync(); ShowOperationFeedback("ScriptInjector", r); });
    private async void BtnImportScriptInjector_Click(object sender, RoutedEventArgs e) { OpenFileDialog d = new() { Filter = "Archive/BNK (*.zip;*.7z;*.rar;*.bnk)|*.zip;*.7z;*.rar;*.bnk|All (*.*)|*.*" }; if (d.ShowDialog(this) != true) return; _settings.ManualScriptInjectorPath = d.FileName; SaveCurrentSettings(); await RunBusyOperationAsync("Install ScriptInjector", async (p, ct) => { var r = await _saveEditorService.AutoSetupScriptInjectorAsync(_gameInfo, d.FileName, p, ct); await RefreshAllStatusesAsync(); ShowOperationFeedback("ScriptInjector", r); }); }
    private async Task<bool> EnsureScriptInjectorArmedBeforeEditAsync(IProgress<DownloadProgressInfo> p, CancellationToken ct) { _scriptStatus = await _saveEditorService.InspectScriptInjectorAsync(_gameInfo); if (_scriptStatus.HasScriptInjectorBnkInDlc && _scriptStatus.IsScriptInjectorRegisteredInXmb && _scriptStatus.HasManifestEntries) return true; var s = await _saveEditorService.AutoSetupScriptInjectorAsync(_gameInfo, NullIfEmpty(_settings.ManualScriptInjectorPath), p, ct); if (!s.Success) { ShowOperationFeedback("ScriptInjector Required", s); return false; } return true; }
    private async void BtnArmDuplicateCleaner_Click(object sender, RoutedEventArgs e) { if (!_gameInfo.IsDetected) return; await RunBusyOperationAsync("Arm Duplicate Cleaner", async (p, ct) => { if (!await EnsureScriptInjectorArmedBeforeEditAsync(p, ct)) return; var r = await _saveEditorService.ArmDuplicateWeaponCleanerScriptAsync(_gameInfo, ChkCleanDupCoinGolf.IsChecked == true, ChkCleanDupAllWeapons.IsChecked == true); await RefreshAllStatusesAsync(); TxtCustomLuaScript.Text = _scriptStatus.ActiveScript01Preview; ShowOperationFeedback("Duplicate Cleaner", r); }); }
    private async void BtnArmHeroStatsScript_Click(object sender, RoutedEventArgs e) { if (!_gameInfo.IsDetected) return; int.TryParse(TxtEditGoldDelta.Text.Trim(), out int gd); int.TryParse(TxtEditGuildSeals.Text.Trim(), out int sd); int? m = CmbEditMorality.SelectedItem is ComboBoxItem mi && int.TryParse(mi.Tag?.ToString(), out int mv) ? mv : null; bool g = ChkEditUnlockAllGifts.IsChecked == true; if (gd == 0 && sd == 0 && !m.HasValue && !g) return; await RunBusyOperationAsync("Arm Hero Edit", async (p, ct) => { if (!await EnsureScriptInjectorArmedBeforeEditAsync(p, ct)) return; var r = await _saveEditorService.ArmHeroStatsAndGiftsScriptAsync(_gameInfo, gd != 0 ? gd : null, sd != 0 ? sd : null, m, g); await RefreshAllStatusesAsync(); TxtCustomLuaScript.Text = _scriptStatus.ActiveScript01Preview; ShowOperationFeedback("Hero Edit", r); }); }
    private async void BtnAddSingleLuaItem_Click(object sender, RoutedEventArgs e) { if (CmbLuaCatalogItem.SelectedItem is not FableLuaCatalogItem item) return; await RunBusyOperationAsync($"Queue +1 {item.DisplayName}", async (p, ct) => { if (!await EnsureScriptInjectorArmedBeforeEditAsync(p, ct)) return; var r = await _saveEditorService.ArmHeroStatsAndGiftsScriptAsync(_gameInfo, null, null, null, false, singleItemToAdd: item); await RefreshAllStatusesAsync(); TxtCustomLuaScript.Text = _scriptStatus.ActiveScript01Preview; ShowOperationFeedback("Queued Item", r); }); }
    private async void BtnRemoveSingleLuaItem_Click(object sender, RoutedEventArgs e) { if (CmbLuaCatalogItem.SelectedItem is not FableLuaCatalogItem item) return; await RunBusyOperationAsync($"Queue -1 {item.DisplayName}", async (p, ct) => { if (!await EnsureScriptInjectorArmedBeforeEditAsync(p, ct)) return; var r = await _saveEditorService.ArmHeroStatsAndGiftsScriptAsync(_gameInfo, null, null, null, false, singleItemToRemoveOne: item); await RefreshAllStatusesAsync(); TxtCustomLuaScript.Text = _scriptStatus.ActiveScript01Preview; ShowOperationFeedback("Queued Removal", r); }); }
    private async void BtnSaveCustomLuaScript_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Save Custom Lua", async (p, ct) => { if (!await EnsureScriptInjectorArmedBeforeEditAsync(p, ct)) return; var r = await _saveEditorService.WriteCustomLuaScriptAsync(_gameInfo, TxtCustomLuaScript.Text); await RefreshAllStatusesAsync(); ShowOperationFeedback("Custom Lua", r); });
    private async void BtnDisarmScripts_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Disarm Scripts", async (_, _) => { var r = await _saveEditorService.DisarmActiveScriptsAsync(_gameInfo); await RefreshAllStatusesAsync(); TxtCustomLuaScript.Text = _scriptStatus.ActiveScript01Preview; ShowOperationFeedback("Disarm Scripts", r); });

    private async void BtnActivateGfwlProfile_Click(object sender, RoutedEventArgs e) { if (!_gameInfo.IsDetected) return; await RunBusyOperationAsync("Switch to Official GFWL", async (_, _) => { var r = await EnsureOfficialGfwlModeLockedAsync(TxtHexXuid.Text); if (!r.Success) { ShowOperationFeedback("Profile Switch Error", r); return; } await RefreshAllStatusesAsync(); }); }
    private async void BtnActivateXllnProfile_Click(object sender, RoutedEventArgs e) { if (!_gameInfo.IsDetected) return; if (!LanAndLegacyGfwlService.HasInstalledOrDisabledXlln(_gameInfo)) { if (MessageBox.Show(this, "XLLN not installed yet. Open Tab 7?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes) MainTabControl.SelectedIndex = 6; return; } await RunBusyOperationAsync("Switch to XLLN / LAN", async (_, _) => { var r = await EnsureXllnModeLockedAsync(); if (!r.Success) { ShowOperationFeedback("Profile Switch Error", r); return; } await RefreshAllStatusesAsync(); }); }
    private async void BtnSyncDetectedXllnXuid_Click(object sender, RoutedEventArgs e) { var xp = _saveStatus.XllnLanProfile; if (xp == null || string.IsNullOrWhiteSpace(xp.NormalizedHexXuid)) return; _isUpdatingLanUi = true; TxtLanHexXuid.Text = xp.NormalizedHexXuid; _isUpdatingLanUi = false; UpdateLanXuidValidationUi(); SaveCurrentSettings(); await RunBusyOperationAsync("Sync XLLN XUID", async (_, _) => { var r = await _xuidService.SyncProfileLicensesAsync(GetAllConfiguredProfileHexXuids(xp.NormalizedHexXuid)); await Task.Run(() => _lanService.EnsureXllnDlcJunction()); await RefreshAllStatusesAsync(); ShowOperationFeedback("Synced Licenses", r); }); }
    private async void BtnCopyGfwlToXlln_Click(object sender, RoutedEventArgs e) { var gp = _saveStatus.OfficialGfwlProfile; if (gp == null) return; var ex = _saveStatus.XllnLanProfile; string tf = ex?.FolderName ?? (XuidService.TryNormalizeHexXuid(TxtLanHexXuid.Text, out string lx, out _, out _) ? XuidService.ToFableSaveFolderName(lx) : string.Empty); string hx = ex?.NormalizedHexXuid ?? (XuidService.TryNormalizeHexXuid(TxtLanHexXuid.Text, out string lx2, out _, out _) ? lx2 : string.Empty); if (string.IsNullOrEmpty(tf) || MessageBox.Show(this, $"Copy Official GFWL -> XLLN ({tf})? (DPAPI encryption warning applies.)", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Copy GFWL -> XLLN", async (_, _) => { var r = await _saveBackupService.CopyProfileSavesAsync(gp, tf, SaveProfileKind.XllnLanLocal, ex?.ProfileName ?? TxtLanProfileName.Text, hx); await RefreshAllStatusesAsync(); ShowOperationFeedback("Copy Save", r); }); }
    private async void BtnCopyXllnToGfwl_Click(object sender, RoutedEventArgs e) { var xp = _saveStatus.XllnLanProfile; if (xp == null) return; var eg = _saveStatus.OfficialGfwlProfile; string tf = eg?.FolderName ?? (XuidService.TryNormalizeHexXuid(TxtHexXuid.Text, out string gx, out _, out _) ? XuidService.ToFableSaveFolderName(gx) : string.Empty); string hx = eg?.NormalizedHexXuid ?? (XuidService.TryNormalizeHexXuid(TxtHexXuid.Text, out string gx2, out _, out _) ? gx2 : string.Empty); if (string.IsNullOrEmpty(tf) || MessageBox.Show(this, $"Copy XLLN -> Official GFWL ({tf})? (Unencrypted zlib warning applies.)", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Copy XLLN -> GFWL", async (_, _) => { var r = await _saveBackupService.CopyProfileSavesAsync(xp, tf, SaveProfileKind.OfficialGfwl, eg?.ProfileName ?? "Microsoft Account", hx); await RefreshAllStatusesAsync(); ShowOperationFeedback("Copy Save", r); }); }
    private async void BtnBackupSelectedProfile_Click(object sender, RoutedEventArgs e) { if (LstDetectedProfiles.SelectedItem is not DetectedSaveProfile p) return; await RunBusyOperationAsync($"Backup {p.ProfileName}", async (_, _) => { var (r, z) = await _saveBackupService.CreateProfileBackupAsync(p, "Manual"); if (r.Success && !string.IsNullOrEmpty(z)) { _settings.LastBackupZipPath = z; _settings.LastBackupUtc = DateTime.UtcNow; SaveCurrentSettings(); } await RefreshAllStatusesAsync(); ShowOperationFeedback("Profile Backup", r); }); }
    private async void BtnAssignProfileGfwl_Click(object sender, RoutedEventArgs e) { if (LstDetectedProfiles.SelectedItem is not DetectedSaveProfile p) return; _settings.OfficialSaveFolderOverride = p.FolderName; if (_settings.XllnSaveFolderOverride.Equals(p.FolderName, StringComparison.OrdinalIgnoreCase)) _settings.XllnSaveFolderOverride = string.Empty; if (!string.IsNullOrEmpty(p.NormalizedHexXuid)) TxtHexXuid.Text = p.NormalizedHexXuid; SaveCurrentSettings(); await RefreshAllStatusesAsync(); }
    private async void BtnAssignProfileXlln_Click(object sender, RoutedEventArgs e) { if (LstDetectedProfiles.SelectedItem is not DetectedSaveProfile p) return; _settings.XllnSaveFolderOverride = p.FolderName; if (_settings.OfficialSaveFolderOverride.Equals(p.FolderName, StringComparison.OrdinalIgnoreCase)) _settings.OfficialSaveFolderOverride = string.Empty; if (!string.IsNullOrEmpty(p.NormalizedHexXuid)) { _isUpdatingLanUi = true; TxtLanHexXuid.Text = p.NormalizedHexXuid; _isUpdatingLanUi = false; UpdateLanXuidValidationUi(); } SaveCurrentSettings(); await RefreshAllStatusesAsync(); }
    private async void BtnRenameProfileLabel_Click(object sender, RoutedEventArgs e) { if (LstDetectedProfiles.SelectedItem is not DetectedSaveProfile p) return; string? lbl = ShowRenameProfileLabelDialog(p); if (lbl == null) return; if (string.IsNullOrWhiteSpace(lbl)) _settings.CustomSaveFolderLabels.Remove(p.FolderName); else _settings.CustomSaveFolderLabels[p.FolderName] = lbl.Trim(); SaveCurrentSettings(); await RefreshAllStatusesAsync(); }
    private string? ShowRenameProfileLabelDialog(DetectedSaveProfile profile) { string? res = null; Window d = new() { Title = $"{AppMetadata.AppName} — Rename", Width = 420, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this, ResizeMode = ResizeMode.NoResize, Background = GetBrush("BgBaseBrush"), Foreground = GetBrush("TextPrimaryBrush") }; AppUiHelper.ApplyWindowIcon(d); StackPanel sp = new() { Margin = new Thickness(18) }; TextBox tx = new() { Text = profile.ProfileName, MaxLength = 32, Margin = new Thickness(0, 8, 0, 12) }; sp.Children.Add(new TextBlock { Text = $"Custom Label for '{profile.FolderName}'", FontWeight = FontWeights.Bold, Foreground = GetBrush("AccentGoldBrush") }); sp.Children.Add(tx); StackPanel br = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }; Button ok = new() { Content = "Save", Style = (Style)FindResource("SuccessButton"), Margin = new Thickness(0, 0, 8, 0) }; ok.Click += (_, _) => { res = tx.Text; d.DialogResult = true; }; Button c = new() { Content = "Cancel", Style = (Style)FindResource("SecondaryButton") }; c.Click += (_, _) => d.DialogResult = false; br.Children.Add(ok); br.Children.Add(c); sp.Children.Add(br); d.Content = sp; d.ShowDialog(); return res; }
    private void BtnOpenSelectedProfileFolder_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenFolder((LstDetectedProfiles.SelectedItem as DetectedSaveProfile)?.FullPath ?? AppMetadata.GetSavesDirectory(), true, _log);
    private async void BtnBackupSaves_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Backup ALL Profiles", async (_, _) => { var (r, z) = await _saveBackupService.CreateBackupAsync("Manual"); if (r.Success && !string.IsNullOrEmpty(z)) { _settings.LastBackupZipPath = z; _settings.LastBackupUtc = DateTime.UtcNow; SaveCurrentSettings(); } await RefreshAllStatusesAsync(); ShowOperationFeedback("Full Save Backup", r); });
    private void BtnOpenSavesFolder_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenFolder(AppMetadata.GetSavesDirectory(), true, _log);
    private void BtnOpenBackupsFolder_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenFolder(AppMetadata.GetSavesBackupDirectory(), true, _log);
    private async void BtnRestoreSelectedBackup_Click(object sender, RoutedEventArgs e) { if (LstSaveBackups.SelectedItem is SaveBackupEntry en) await ConfirmAndRestoreBackupAsync(en.FullPath, null, en.ProfileTagLabel); }
    private async void BtnRestoreToSelectedProfile_Click(object sender, RoutedEventArgs e) { if (LstSaveBackups.SelectedItem is SaveBackupEntry en && en.IsSingleProfileBackup && LstDetectedProfiles.SelectedItem is DetectedSaveProfile p) await ConfirmAndRestoreBackupAsync(en.FullPath, p.FolderName, p.ProfileName); }
    private async void BtnRestoreCustomZip_Click(object sender, RoutedEventArgs e) { OpenFileDialog d = new() { Filter = "ZIP (*.zip)|*.zip|All (*.*)|*.*" }; if (d.ShowDialog(this) == true) await ConfirmAndRestoreBackupAsync(d.FileName, null, "Custom Archive"); }
    private async void BtnDeleteSelectedBackup_Click(object sender, RoutedEventArgs e) { if (LstSaveBackups.SelectedItem is not SaveBackupEntry en || MessageBox.Show(this, $"Delete '{en.FileName}'?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Delete Backup", async (_, _) => { await _saveBackupService.DeleteBackupAsync(en.FullPath); await RefreshAllStatusesAsync(); }); }
    private async Task ConfirmAndRestoreBackupAsync(string z, string? ov, string desc) { if (MessageBox.Show(this, $"Restore '{Path.GetFileName(z)}' to {desc}?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Restore Saves", async (_, _) => { var r = await _saveBackupService.RestoreBackupAsync(z, ov); await RefreshAllStatusesAsync(); ShowOperationFeedback("Restore Saves", r); }); }

    private (XuidPromptAction Action, string NormalizedHexXuid) ShowInlineHexXuidPromptDialog(bool allowSkipDlc)
    {
        var loc = _xuidService.DetectLocalHexXuids(); XuidPromptAction act = XuidPromptAction.Cancel; string fx = string.Empty;
        Window d = new() { Title = $"{AppMetadata.AppName} — Enter Hex XUID", Width = 540, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this, ResizeMode = ResizeMode.NoResize, Background = GetBrush("BgBaseBrush"), Foreground = GetBrush("TextPrimaryBrush") };
        AppUiHelper.ApplyWindowIcon(d); StackPanel sp = new() { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock { Text = "Enter Your 16-char Hex XUID (or 16-digit Decimal XUID)", FontSize = 14.5, FontWeight = FontWeights.Bold, Foreground = GetBrush("AccentGoldBrush"), Margin = new Thickness(0, 0, 0, 8) });
        TextBox tx = new() { Text = loc.Count == 1 ? loc[0] : string.Empty, FontFamily = new FontFamily("Consolas"), FontWeight = FontWeights.Bold, MaxLength = 24, Margin = new Thickness(0, 0, 0, 6) };
        TextBlock st = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        StackPanel br = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button ok = new() { Content = "Save & Continue", Style = (Style)FindResource("SuccessButton"), Margin = new Thickness(0, 0, 8, 0) };
        void Val() { bool k = XuidService.TryNormalizeHexXuid(tx.Text, out _, out string n, out _); st.Text = n; ok.IsEnabled = k; }
        tx.TextChanged += (_, _) => Val(); Val();
        ok.Click += (_, _) => { if (XuidService.TryNormalizeHexXuid(tx.Text, out string norm, out _, out _)) { fx = norm; act = XuidPromptAction.UseXuid; d.DialogResult = true; } };
        br.Children.Add(ok);
        if (allowSkipDlc) { Button sk = new() { Content = "Skip DLC", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 0) }; sk.Click += (_, _) => { act = XuidPromptAction.SkipDlc; d.DialogResult = true; }; br.Children.Add(sk); }
        Button ca = new() { Content = "Cancel", Style = (Style)FindResource("SecondaryButton") }; ca.Click += (_, _) => d.DialogResult = false; br.Children.Add(ca);
        sp.Children.Add(tx); sp.Children.Add(st); sp.Children.Add(br); d.Content = sp; d.ShowDialog(); return (act, fx);
    }

    private async void BtnAutoDetectGame_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Auto-Detect Fable III", async (_, _) => { _gameInfo = await _gameSystemService.DetectInstallationAsync(null); if (_gameInfo.IsDetected) { ApplyEditionSelection(_gameInfo.DetectedEditionHint); SaveCurrentSettings(); } await RefreshAllStatusesAsync(); });
    private async void BtnBrowseGameFolder_Click(object sender, RoutedEventArgs e) { OpenFolderDialog d = new() { Title = "Select Fable III Folder" }; if (d.ShowDialog(this) != true) return; var info = _gameSystemService.InspectDirectory(d.FolderName, "Manual Selection"); if (!info.IsDetected) return; _gameInfo = info; TxtGameFolder.Text = info.GameDirectory; ApplyEditionSelection(info.DetectedEditionHint); SaveCurrentSettings(); await RefreshAllStatusesAsync(); }
    private void RadEdition_Checked(object sender, RoutedEventArgs e) { if (!_isInitializing) { UpdateEditionGuidance(); SaveCurrentSettings(); UpdateTopDashboardBadges(); } }
    private void UpdateEditionGuidance() { GameEdition ed = GetSelectedEdition(); PanelLegacyJump.Visibility = ed == GameEdition.OtherCustom ? Visibility.Visible : Visibility.Collapsed; TxtEditionGuidance.Text = ed switch { GameEdition.Steam => "STEAM EDITION: Official GFWL needs an unused 5×5 key or linked account. Use Tab 7 (or Express Option B) for LAN / Radmin VPN.", GameEdition.RetailDisc => "RETAIL DISC: Needs an unused box key or linked account. Use Tab 7 if activation servers block your owned copy.", _ => "CUSTOM / LEGACY & LAN: Quarantine any fake xlive.dll for Official GFWL, or open Tab 7 for XLLN v1.6.2.1." }; }
    private void BtnJumpToLanTab_Click(object sender, RoutedEventArgs e) => MainTabControl.SelectedIndex = 6;
    private GameEdition GetSelectedEdition() => RadEditionRetail.IsChecked == true ? GameEdition.RetailDisc : RadEditionOther.IsChecked == true ? GameEdition.OtherCustom : GameEdition.Steam;
    private string GetShortEditionName() => GetSelectedEdition() switch { GameEdition.Steam => "Steam", GameEdition.RetailDisc => "Retail", _ => "Custom" };
    private async void BtnQuarantineXlive_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Quarantine Fake xlive.dll", async (_, _) => { var r = await _gameSystemService.QuarantineFakeXliveAsync(_gameInfo); await RefreshAllStatusesAsync(); ShowOperationFeedback("Quarantine", r); });
    private async void BtnRestoreXlive_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Restore xlive.dll", async (_, _) => { var r = await _gameSystemService.RestoreFakeXliveAsync(_gameInfo); await RefreshAllStatusesAsync(); ShowOperationFeedback("Restore", r); });
    private async void BtnApplyFirewall_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Co-op Firewall", async (_, _) => { var r = await _gameSystemService.ApplyFirewallRulesAsync(_gameInfo); await RefreshAllStatusesAsync(); ShowOperationFeedback("Firewall", r); });
    private async void BtnApplyLaa_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Apply 4GB LAA", async (_, _) => { var r = await _gameSystemService.ApplyLaaPatchAsync(_gameInfo); await RefreshAllStatusesAsync(); ShowOperationFeedback("4GB LAA", r); });
    private async void BtnRevertLaa_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Revert 4GB LAA", async (_, _) => { var r = await _gameSystemService.RevertLaaPatchAsync(_gameInfo); await RefreshAllStatusesAsync(); ShowOperationFeedback("Revert LAA", r); });
    private async void BtnCleanReinstallGfwl_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Install GFWL v3.5.95.0", async (p, ct) => { var r = await _gfwlService.CleanAndReinstallGfwlAsync(null, p, false, ct); await RefreshAllStatusesAsync(); ShowOperationFeedback("GFWL Setup", r); });
    private async void BtnUninstallGfwlOnly_Click(object sender, RoutedEventArgs e) { if (MessageBox.Show(this, "Uninstall existing GFWL packages?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Uninstall GFWL", async (_, ct) => { var r = await _gfwlService.UninstallExistingGfwlAsync(ct); await RefreshAllStatusesAsync(); ShowOperationFeedback("GFWL Uninstall", r); }); }
    private void BtnOpenPcGamingWiki_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenUrl(AppMetadata.PcGamingWikiGfwlUrl, _log);
    private void BtnBrowseManualGfwl_Click(object sender, RoutedEventArgs e) { OpenFileDialog d = new() { Filter = "GFWL (*.zip;*.msi;*.exe)|*.zip;*.msi;*.exe|All (*.*)|*.*" }; if (d.ShowDialog(this) == true) { TxtManualGfwlPath.Text = d.FileName; SaveCurrentSettings(); } }
    private void BorderGfwlDropZone_DragOver(object sender, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.Copy; e.Handled = true; } }
    private void BorderGfwlDropZone_Drop(object sender, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files) { string? m = files.FirstOrDefault(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)); if (!string.IsNullOrEmpty(m)) { TxtManualGfwlPath.Text = m; SaveCurrentSettings(); } } }
    private async void BtnInstallManualGfwl_Click(object sender, RoutedEventArgs e) { if (!File.Exists(TxtManualGfwlPath.Text)) return; await RunBusyOperationAsync("Install Local GFWL", async (p, ct) => { var r = await _gfwlService.CleanAndReinstallGfwlAsync(TxtManualGfwlPath.Text, p, false, ct); await RefreshAllStatusesAsync(); ShowOperationFeedback("Manual GFWL", r); }); }
    private async void BtnApplyCompatFlags_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Compat Flags", async (_, _) => { var r = await _gameSystemService.ApplyCompatibilityFlagsAsync(_gameInfo); await RefreshAllStatusesAsync(); ShowOperationFeedback("Compat Flags", r); });
    private void TxtGamertag_TextChanged(object sender, TextChangedEventArgs e) { if (!_isInitializing) UpdateQuickProfileButtons(); }
    private async void BtnLookupXuid_Click(object sender, RoutedEventArgs e) { if (string.IsNullOrWhiteSpace(TxtGamertag.Text)) return; await RunBusyOperationAsync("Auto-Lookup XUID", async (_, ct) => { var r = await _xuidService.LookupByGamertagAsync(TxtGamertag.Text.Trim(), ct); if (r.Success) { TxtHexXuid.Text = r.HexXuid; SaveCurrentSettings(); await RefreshAllStatusesAsync(); MessageBox.Show(this, $"Saved Hex XUID: {r.HexXuid}", AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Information); } else MessageBox.Show(this, r.ErrorMessage, AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Warning); }); }
    private async void BtnScanLocalXuid_Click(object sender, RoutedEventArgs e) { var list = await Task.Run(() => _xuidService.DetectLocalHexXuids()); if (list.Count == 0) return; TxtHexXuid.Text = list[0]; SaveCurrentSettings(); await RefreshAllStatusesAsync(); MessageBox.Show(this, $"Found Hex XUID: {list[0]}", AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Information); }
    private void BtnOpenCxkes_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenUrl(AppMetadata.XuidLookupWebUrl1, _log);
    private void BtnOpenMcProfile_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenUrl(AppMetadata.XuidLookupWebUrl2, _log);
    private void TxtHexXuid_TextChanged(object sender, TextChangedEventArgs e) { if (!_isInitializing) { UpdateXuidValidationUi(); UpdateTopDashboardBadges(); } }
    private void UpdateXuidValidationUi() { string raw = TxtHexXuid.Text; if (string.IsNullOrWhiteSpace(raw)) { TxtXuidValidation.Text = "Enter or look up your 16-character Xbox Live Hex XUID."; TxtXuidValidation.Foreground = GetBrush("TextSecondaryBrush"); return; } bool ok = XuidService.TryNormalizeHexXuid(raw, out _, out string n, out bool conv); TxtXuidValidation.Text = n; TxtXuidValidation.Foreground = GetBrush(ok ? (conv ? "StatusInfoBrush" : "StatusGoodBrush") : "StatusErrorBrush"); }
    private async void BtnVerifySaveXuid_Click(object sender, RoutedEventArgs e) { if (!XuidService.TryNormalizeHexXuid(TxtHexXuid.Text, out string norm, out string n, out _)) { MessageBox.Show(this, n, AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Warning); return; } TxtHexXuid.Text = norm; SaveCurrentSettings(); await RefreshAllStatusesAsync(); MessageBox.Show(this, $"Saved Hex XUID: {norm}", AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Information); }
    private async void BtnReapplyXuidLic_Click(object sender, RoutedEventArgs e) { if (!XuidService.TryNormalizeHexXuid(TxtHexXuid.Text, out string norm, out string n, out _)) { MessageBox.Show(this, n, AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Warning); return; } TxtHexXuid.Text = norm; SaveCurrentSettings(); await RunBusyOperationAsync("Sync ALL .LIC Files", async (_, _) => { var r = await _xuidService.SyncProfileLicensesAsync(GetAllConfiguredProfileHexXuids(norm)); await Task.Run(() => _lanService.EnsureXllnDlcJunction()); await RefreshAllStatusesAsync(); ShowOperationFeedback("Sync Licenses", r); }); }
    private void ChkSkipDlc_Changed(object sender, RoutedEventArgs e) { if (_isInitializing) return; bool skip = sender == ChkExpressSkipDlc ? ChkExpressSkipDlc.IsChecked == true : ChkSkipDlcTab.IsChecked == true; _isInitializing = true; ChkExpressSkipDlc.IsChecked = ChkSkipDlcTab.IsChecked = skip; _isInitializing = false; SaveCurrentSettings(); UpdateTopDashboardBadges(); }
    private void ChkExpressOption_Changed(object sender, RoutedEventArgs e) { if (!_isInitializing) SaveCurrentSettings(); }

    private async void BtnInstallAllDlc_Click(object sender, RoutedEventArgs e)
    {
        string cleanXuid;
        if (XuidService.TryNormalizeHexXuid(GetEffectiveActiveHexXuid(), out string norm, out _, out _)) cleanXuid = norm;
        else { var (act, entered) = ShowInlineHexXuidPromptDialog(false); if (act != XuidPromptAction.UseXuid || string.IsNullOrEmpty(entered)) return; cleanXuid = entered; TxtHexXuid.Text = cleanXuid; }
        SaveCurrentSettings();
        await RunBusyOperationAsync("Install / Repair All 64 Unified DLCs", async (p, ct) =>
        {
            if (_saveStatus.TotalSaveFiles > 0 && !_saveStatus.HasBackup) await _saveBackupService.CreateBackupAsync("PreDlcInstall");
            var r = await _dlcService.InstallAndPatchAllDlcAsync(BuildDlcInstallRequest(cleanXuid), p, ct, _gameInfo.GameDirectory);
            if (r.Success) { await _xuidService.SyncProfileLicensesAsync(GetAllConfiguredProfileHexXuids(cleanXuid)); await Task.Run(() => _lanService.EnsureXllnDlcJunction()); }
            await RefreshAllStatusesAsync(); ShowOperationFeedback("Unified 64-Item DLC", r);
        });
    }

    private async void BtnPatchDlcOnly_Click(object sender, RoutedEventArgs e) { if (!XuidService.TryNormalizeHexXuid(GetEffectiveActiveHexXuid(), out string x, out _, out _)) return; await RunBusyOperationAsync("Re-Apply Licenses & Patches", async (p, ct) => { var r = await _dlcService.ApplyLicensesAndPatchesOnlyAsync(x, NullIfEmpty(TxtManualTkLics.Text), NullIfEmpty(TxtManualXmb.Text), ChkForceRedownloadDlc.IsChecked == true, p, ct, _gameInfo.GameDirectory, GetAllConfiguredProfileHexXuids(x)); if (r.Success) await Task.Run(() => _lanService.EnsureXllnDlcJunction()); await RefreshAllStatusesAsync(); ShowOperationFeedback("DLC Patches", r); }); }
    private async void BtnAutoCleanDuplicateDlc_Click(object sender, RoutedEventArgs e) => await RunBusyOperationAsync("Clean Duplicate DLCs", async (_, ct) => { var r = await _dlcService.AutoCleanDuplicateDlcFilesAsync(GetAllConfiguredProfileHexXuids(), false, NullIfEmpty(TxtManualCoinGolf.Text), _gameInfo.GameDirectory, ct); if (r.Success) await Task.Run(() => _lanService.EnsureXllnDlcJunction()); await RefreshAllStatusesAsync(); ShowOperationFeedback("Duplicate Cleanup", r); });
    private async void BtnFinalizeCoinGolfPhase2_Click(object sender, RoutedEventArgs e) { if (MessageBox.Show(this, "Optional Phase 2 swap. Proceed?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Coin Golf Phase 2", async (_, ct) => { var r = await _dlcService.FinalizeCoinGolfWeaponsPhase2Async(NullIfEmpty(TxtManualCoinGolf.Text), ct); await RefreshAllStatusesAsync(); ShowOperationFeedback("Phase 2 Swap", r); }); }
    private async void BtnRemoveDlc_Click(object sender, RoutedEventArgs e) { if (MessageBox.Show(this, "Remove installed Xlive DLC folder?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Remove DLC", async (_, _) => { var r = await _dlcService.RemoveInstalledDlcAsync(); await RefreshAllStatusesAsync(); ShowOperationFeedback("Remove DLC", r); }); }

    private DlcInstallRequest BuildDlcInstallRequest(string cleanX) => new() { UserHexXuid = cleanX, AdditionalHexXuids = GetAllConfiguredProfileHexXuids(cleanX), ManualInquisitorCab = NullIfEmpty(TxtManualInqCab.Text), ManualUnderstoneCab = NullIfEmpty(TxtManualUndCab.Text), ManualTraitorsKeepCab = NullIfEmpty(TxtManualTkCab.Text), ManualTkLicensesPath = NullIfEmpty(TxtManualTkLics.Text), ManualXmbPath = NullIfEmpty(TxtManualXmb.Text), ManualCoinGolfPath = NullIfEmpty(TxtManualCoinGolf.Text), ManualTkFixesPath = NullIfEmpty(TxtManualTkFixes.Text), ForceRedownload = ChkForceRedownloadDlc.IsChecked == true };
    private void BtnBrowseInqCab_Click(object sender, RoutedEventArgs e) => BrowseSingleFile(TxtManualInqCab, "Inquisitor (.cab)", "CAB (*.cab)|*.cab|All (*.*)|*.*");
    private void BtnBrowseUndCab_Click(object sender, RoutedEventArgs e) => BrowseSingleFile(TxtManualUndCab, "Understone (.cab)", "CAB (*.cab)|*.cab|All (*.*)|*.*");
    private void BtnBrowseTkCab_Click(object sender, RoutedEventArgs e) => BrowseSingleFile(TxtManualTkCab, "Traitor's Keep (.cab)", "CAB (*.cab)|*.cab|All (*.*)|*.*");
    private void BtnBrowseTkLics_Click(object sender, RoutedEventArgs e) => BrowseSingleFile(TxtManualTkLics, "TK Licenses", "Archive/LIC (*.zip;*.7z;*.rar;*.lic)|*.zip;*.7z;*.rar;*.lic|All (*.*)|*.*");
    private void BtnBrowseXmb_Click(object sender, RoutedEventArgs e) => BrowseSingleFile(TxtManualXmb, "XMB", "XMB/XML (*.xmb;*.xml)|*.xmb;*.xml|All (*.*)|*.*");
    private void BtnBrowseCoinGolf_Click(object sender, RoutedEventArgs e) => BrowseSingleFile(TxtManualCoinGolf, "Coin Golf", "Archive/BNK (*.zip;*.7z;*.rar;*.bnk;*.dat)|*.zip;*.7z;*.rar;*.bnk;*.dat|All (*.*)|*.*");
    private void BtnBrowseTkFixes_Click(object sender, RoutedEventArgs e) => BrowseSingleFile(TxtManualTkFixes, "TK Fixes", "Archives (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar|All (*.*)|*.*");
    private void BrowseSingleFile(TextBox tb, string title, string filter) { OpenFileDialog d = new() { Title = title, Filter = filter }; if (d.ShowDialog(this) == true) { tb.Text = d.FileName; SaveCurrentSettings(); } }
    private void BtnClearManualDlc_Click(object sender, RoutedEventArgs e) { TxtManualInqCab.Text = TxtManualUndCab.Text = TxtManualTkCab.Text = TxtManualTkLics.Text = TxtManualXmb.Text = TxtManualCoinGolf.Text = TxtManualTkFixes.Text = string.Empty; SaveCurrentSettings(); }
    private void BorderDlcDropZone_DragOver(object sender, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.Copy; e.Handled = true; } }
    private void BorderDlcDropZone_Drop(object sender, DragEventArgs e) { if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return; foreach (string f in files) { string n = Path.GetFileName(f).ToLowerInvariant(), ext = Path.GetExtension(f).ToLowerInvariant(); if (ext == ".cab") { if (n.Contains("0ecf0010") || n.Contains("inquisitor")) TxtManualInqCab.Text = f; else if (n.Contains("0ecf0000") || n.Contains("understone")) TxtManualUndCab.Text = f; else if (n.Contains("0ecf000e") || n.Contains("traitor") || n.Contains("dlc2")) TxtManualTkCab.Text = f; } else if (n.Contains("coin") || n.Contains("unlockdlc")) TxtManualCoinGolf.Text = f; else if (n.Contains("fix")) TxtManualTkFixes.Text = f; else if (ext is ".zip" or ".7z" or ".rar" or ".lic") TxtManualTkLics.Text = f; else if (ext is ".xmb" or ".xml") TxtManualXmb.Text = f; } SaveCurrentSettings(); }

    private void PopulateGraphicsMonitorAndFpsControls()
    {
        _isUpdatingGraphicsUi = true;
        try
        {
            TxtDetectedGpuInfo.Text = $"GPU: {_monitorInfo.GpuName} ({_monitorInfo.GpuVendor})   •   Monitor: {_monitorInfo.CurrentWidth} × {_monitorInfo.CurrentHeight} @ {_monitorInfo.CurrentRefreshHz} Hz   •   VRR Optimal: {_monitorInfo.RecommendedVrrFpsCap} FPS";
            BtnOpenGpuPanel.Content = _monitorInfo.GpuVendor switch { "NVIDIA" => "NVIDIA Panel", "AMD" => "AMD Adrenalin", _ => "Graphics Settings" };
            CmbResolution.ItemsSource = _monitorInfo.SupportedResolutions;
            int vrr = _monitorInfo.RecommendedVrrFpsCap;
            List<FpsPresetOption> presets = [new("60 FPS (Engine Safe)", 60), new("90 FPS", 90), new("120 FPS", 120), new("144 FPS", 144), new("165 FPS", 165), new("180 FPS", 180), new($"Monitor VRR Optimal ({vrr} FPS — {_monitorInfo.MaxRefreshHz}Hz - 3)", vrr), new("240 FPS", 240), new("Unlimited (0 — Uncapped)", 0), new("Custom FPS...", -1, true)];
            CmbFpsCapPreset.ItemsSource = presets;
            var match = presets.FirstOrDefault(p => !p.IsCustom && p.FpsValue == _settings.PreferredFpsCap);
            if (match != null) { CmbFpsCapPreset.SelectedItem = match; TxtCustomFpsCap.Text = match.FpsValue.ToString(); }
            else { CmbFpsCapPreset.SelectedItem = presets[^1]; TxtCustomFpsCap.Text = Math.Clamp(_settings.PreferredFpsCap, 0, 500).ToString(); }
        }
        finally { _isUpdatingGraphicsUi = false; }
    }

    private void BindVideoOptionsToUi() { _isUpdatingGraphicsUi = true; try { TxtResWidth.Text = _videoOptions.Width.ToString(); TxtResHeight.Text = _videoOptions.Height.ToString(); var m = _monitorInfo.SupportedResolutions.FirstOrDefault(r => r.Width == _videoOptions.Width && r.Height == _videoOptions.Height) ?? _monitorInfo.SupportedResolutions.FirstOrDefault(); if (m != null) CmbResolution.SelectedItem = m; ChkLockVideoOptionsRo.IsChecked = _videoOptions.IsReadOnly || _settings.LockVideoOptionsReadOnly; IcVideoSettings.ItemsSource = _videoOptions.DynamicSettings; } finally { _isUpdatingGraphicsUi = false; } }
    private void CmbResolution_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_isUpdatingGraphicsUi && CmbResolution.SelectedItem is DisplayResolutionOption s) { TxtResWidth.Text = s.Width.ToString(); TxtResHeight.Text = s.Height.ToString(); } }
    private void CmbFpsCapPreset_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_isUpdatingGraphicsUi && CmbFpsCapPreset.SelectedItem is FpsPresetOption o && !o.IsCustom) { TxtCustomFpsCap.Text = o.FpsValue.ToString(); SaveCurrentSettings(); } }
    private void GraphicsChoice_Changed(object sender, RoutedEventArgs e) { if (!_isInitializing && !_isUpdatingGraphicsUi) SaveCurrentSettings(); }
    private DisplayModeChoice GetSelectedDisplayMode() => RadDisplayFullscreen.IsChecked == true ? DisplayModeChoice.ExclusiveFullscreen : RadDisplayWindowed.IsChecked == true ? DisplayModeChoice.Windowed : DisplayModeChoice.BorderlessFullscreen;
    private SyncModeChoice GetSelectedSyncMode() => RadSyncOff.IsChecked == true ? SyncModeChoice.VSyncOffLowLatency : RadSyncOn.IsChecked == true ? SyncModeChoice.VSyncOnTearFree : SyncModeChoice.GsyncFreeSyncVrr;
    private int ParseFpsCapInput() => int.TryParse(TxtCustomFpsCap.Text.Trim(), out int v) ? Math.Clamp(v, 0, 500) : _monitorInfo.RecommendedVrrFpsCap;
    private (int Width, int Height) ParseResolutionInputs() => (int.TryParse(TxtResWidth.Text.Trim(), out int w) ? Math.Clamp(w, 800, 15360) : _monitorInfo.CurrentWidth, int.TryParse(TxtResHeight.Text.Trim(), out int h) ? Math.Clamp(h, 600, 8640) : _monitorInfo.CurrentHeight);
    private VideoOptionsConfig SyncUiToVideoOptionsModel() { var (w, h) = ParseResolutionInputs(); _videoOptions.Width = w; _videoOptions.Height = h; _videoOptions.Fullscreen = GetSelectedDisplayMode() == DisplayModeChoice.ExclusiveFullscreen; _videoOptions.VSync = GetSelectedSyncMode() == SyncModeChoice.VSyncOnTearFree; return _videoOptions; }

    private async void BtnApplyAllGraphicsAndDxvk_Click(object sender, RoutedEventArgs e) { if (!_gameInfo.IsDetected) return; var cfg = SyncUiToVideoOptionsModel(); var sm = GetSelectedSyncMode(); int cap = ParseFpsCapInput(); bool hf = ChkEnableDxvkHudFps.IsChecked == true, ht = ChkEnableDxvkHudFrametimes.IsChecked == true, ha = ChkEnableDxvkHudApi.IsChecked == true, ro = ChkLockVideoOptionsRo.IsChecked == true; var fid = GetCurrentDxvkFidelityOptions(); SaveCurrentSettings(); await RunBusyOperationAsync("Apply Graphics & DXVK", async (p, ct) => { var xr = await _graphicsService.SaveVideoOptionsAsync(cfg, ro); if (!xr.Success) { ShowOperationFeedback("VideoOptions.xml", xr); return; } string? md = File.Exists(_settings.ManualDxvkPath) ? _settings.ManualDxvkPath : null; var dr = await _graphicsService.InstallOrUpdateDxvkAsync(_gameInfo, sm, cap, hf, ht, ha, md, p, ct, fid); if (dr.Success) { await _reShadeService.SyncWithRendererModeIfInstalledAsync(_gameInfo); if (_lanStatus.IsXllnInstalled && !LanAndLegacyGfwlService.IsXllnConfigSafeV1621(_lanStatus.XllnConfigPath, out _)) await EnsureXllnConfigV1621HealthyAsync(); } await RefreshAllStatusesAsync(reloadVideoOptions: true); ShowOperationFeedback("Graphics & DXVK", dr); }); }
    private async void BtnSaveVideoOptionsOnly_Click(object sender, RoutedEventArgs e) { var cfg = SyncUiToVideoOptionsModel(); SaveCurrentSettings(); await RunBusyOperationAsync("Save VideoOptions.xml", async (_, _) => { var r = await _graphicsService.SaveVideoOptionsAsync(cfg, ChkLockVideoOptionsRo.IsChecked == true); if (_dxvkStatus.IsInstalled) await _graphicsService.UpdateDxvkConfigOnlyAsync(_gameInfo, GetSelectedSyncMode(), ParseFpsCapInput(), ChkEnableDxvkHudFps.IsChecked == true, ChkEnableDxvkHudFrametimes.IsChecked == true, ChkEnableDxvkHudApi.IsChecked == true, GetCurrentDxvkFidelityOptions()); await RefreshAllStatusesAsync(reloadVideoOptions: true); ShowOperationFeedback("VideoOptions.xml", r); }); }
    private async void BtnMakeBorderlessNow_Click(object sender, RoutedEventArgs e) { var (w, h) = ParseResolutionInputs(); ShowOperationFeedback("Borderless", await _graphicsService.ApplyBorderlessToRunningGameAsync(w, h)); }
    private async void BtnBrowseManualDxvk_Click(object sender, RoutedEventArgs e) { OpenFileDialog d = new() { Filter = "DXVK (*.tar.gz;*.tgz;*.zip;*.dll)|*.tar.gz;*.tgz;*.zip;*.dll|All (*.*)|*.*" }; if (d.ShowDialog(this) != true) return; _settings.ManualDxvkPath = d.FileName; SaveCurrentSettings(); await RunBusyOperationAsync("Install Local DXVK", async (p, ct) => { var r = await _graphicsService.InstallOrUpdateDxvkAsync(_gameInfo, GetSelectedSyncMode(), ParseFpsCapInput(), ChkEnableDxvkHudFps.IsChecked == true, ChkEnableDxvkHudFrametimes.IsChecked == true, ChkEnableDxvkHudApi.IsChecked == true, d.FileName, p, ct, GetCurrentDxvkFidelityOptions()); if (r.Success) await _reShadeService.SyncWithRendererModeIfInstalledAsync(_gameInfo); await RefreshAllStatusesAsync(); ShowOperationFeedback("Manual DXVK", r); }); }
    private async void BtnRemoveDxvk_Click(object sender, RoutedEventArgs e) { if (MessageBox.Show(this, "Remove DXVK?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Remove DXVK", async (_, _) => { var r = await _graphicsService.RemoveDxvkAsync(_gameInfo); if (r.Success) await _reShadeService.SyncWithRendererModeIfInstalledAsync(_gameInfo); await RefreshAllStatusesAsync(); ShowOperationFeedback("Remove DXVK", r); }); }
    private void BtnPresetMaxUltra_Click(object sender, RoutedEventArgs e) => _graphicsService.ApplyPresetToConfig(_videoOptions, GraphicsPreset.MaximumUltra);
    private void BtnPresetHighCrisp_Click(object sender, RoutedEventArgs e) => _graphicsService.ApplyPresetToConfig(_videoOptions, GraphicsPreset.HighCrispNoBlur);
    private void BtnPresetMinSafe_Click(object sender, RoutedEventArgs e) => _graphicsService.ApplyPresetToConfig(_videoOptions, GraphicsPreset.MinimumSafe);
    private async void BtnReloadVideoOptions_Click(object sender, RoutedEventArgs e) { _videoOptions = await _graphicsService.LoadVideoOptionsAsync(_monitorInfo); BindVideoOptionsToUi(); }
    private void BtnOpenVideoOptionsFolder_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenFolder(AppMetadata.GetVideoOptionsDirectory(), true, _log);
    private void BtnOpenGpuPanel_Click(object sender, RoutedEventArgs e) { var r = _graphicsService.OpenGpuControlPanel(_monitorInfo.GpuVendor); if (!r.Success) MessageBox.Show(this, r.Message, AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Warning); }
    private async void BtnExportNvidiaNip_Click(object sender, RoutedEventArgs e) { SaveFileDialog d = new() { Filter = "NIP (*.nip)|*.nip", FileName = "Fable3_FableFixer.nip" }; if (d.ShowDialog(this) == true) ShowOperationFeedback("Export .nip", await _graphicsService.ExportNvidiaProfileAsync(d.FileName, GetSelectedSyncMode(), ParseFpsCapInput())); }

    private void PopulateLanNetworkAdaptersUi() { _isUpdatingLanUi = true; try { CmbLanAdapters.ItemsSource = _lanAdapters; if (_lanAdapters.Count > 0) { var m = GetSelectedLanNetworkMode(); var pref = m == LanNetworkMode.RadminVpn ? _lanAdapters.FirstOrDefault(a => a.IsRadminVpn) ?? _lanAdapters[0] : _lanAdapters.FirstOrDefault(a => !a.IsVirtualVpn) ?? _lanAdapters[0]; CmbLanAdapters.SelectedItem = pref; if (string.IsNullOrWhiteSpace(TxtLanBroadcastAddress.Text) && m == LanNetworkMode.XllnOnlineHub) TxtLanBroadcastAddress.Text = LanAndLegacyGfwlService.DefaultXllnHubAddress; } } finally { _isUpdatingLanUi = false; } }
    private void ChkConfirmOwnershipLegacy_Changed(object sender, RoutedEventArgs e) { if (!_isInitializing && !_isUpdatingLanUi) { SaveCurrentSettings(); UpdateLanControlsEnabledState(); } }
    private void UpdateLanControlsEnabledState() { bool ok = ChkConfirmOwnershipLegacy.IsChecked == true && !_isBusy; BtnRunFullLanLegacySetup.IsEnabled = BtnApplyXllnConfigOnly.IsEnabled = BtnBrowseManualXlln.IsEnabled = BtnLinkLanXuidToDlc.IsEnabled = ok; BtnAutoBindRadminPeers.IsEnabled = !_isBusy; BtnSwitchToRealGfwl.IsEnabled = _lanStatus.IsXllnInstalled && !_isBusy; }
    private void LanInput_Changed(object sender, RoutedEventArgs e) { if (!_isInitializing && !_isUpdatingLanUi) { SaveCurrentSettings(); UpdateQuickProfileButtons(); } }
    private void LanNetworkMode_Checked(object sender, RoutedEventArgs e) { if (_isInitializing || _isUpdatingLanUi) return; var m = GetSelectedLanNetworkMode(); _isUpdatingLanUi = true; try { if (m == LanNetworkMode.LocalLanWifi) { var l = _lanAdapters.FirstOrDefault(a => !a.IsVirtualVpn) ?? _lanAdapters.FirstOrDefault(); if (l != null) CmbLanAdapters.SelectedItem = l; TxtLanBroadcastAddress.Text = string.Empty; } else if (m == LanNetworkMode.RadminVpn) { var r = _lanAdapters.FirstOrDefault(a => a.IsRadminVpn); if (r != null) CmbLanAdapters.SelectedItem = r; TxtLanBroadcastAddress.Text = LanAndLegacyGfwlService.MergeXllnPeerAddresses(string.Empty, GetCombinedDiscoveredPeerIps(true), 0, _lanAdapters.Select(a => a.IpAddress)); } else if (m == LanNetworkMode.XllnOnlineHub) TxtLanBroadcastAddress.Text = LanAndLegacyGfwlService.DefaultXllnHubAddress; else if (m == LanNetworkMode.SoloOfflineOnly) TxtLanBroadcastAddress.Text = string.Empty; } finally { _isUpdatingLanUi = false; } SaveCurrentSettings(); }
    private void CmbLanAdapters_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_isInitializing && !_isUpdatingLanUi) SaveCurrentSettings(); }
    private async void BtnRefreshLanAdapters_Click(object sender, RoutedEventArgs e) { _lanAdapters = await _lanService.DetectNetworkAdaptersAsync(); AutoSelectRadminModeIfOnline(); PopulateLanNetworkAdaptersUi(); await RefreshDiscoveredLanPeersAsync(_gameInfo.HasXllnDll); }
    private void TxtLanHexXuid_TextChanged(object sender, TextChangedEventArgs e) { if (!_isInitializing && !_isUpdatingLanUi) { UpdateLanXuidValidationUi(); SaveCurrentSettings(); UpdateTopDashboardBadges(); } }
    private void UpdateLanXuidValidationUi() { string raw = TxtLanHexXuid.Text; if (string.IsNullOrWhiteSpace(raw)) { TxtLanXuidValidation.Text = "Click 'New XUID'."; TxtLanXuidValidation.Foreground = GetBrush("TextSecondaryBrush"); return; } bool ok = XuidService.TryNormalizeHexXuid(raw, out _, out string n, out bool conv); TxtLanXuidValidation.Text = ok ? $"{n} (Synced side-by-side)" : n; TxtLanXuidValidation.Foreground = GetBrush(ok ? (conv ? "StatusInfoBrush" : "StatusGoodBrush") : "StatusErrorBrush"); }
    private void BtnGenerateLanXuid_Click(object sender, RoutedEventArgs e) { string p = LanAndLegacyGfwlService.SanitizeLocalProfileName(TxtLanProfileName.Text); TxtLanProfileName.Text = p; TxtLanHexXuid.Text = LanAndLegacyGfwlService.GenerateLocalHexXuid(p, true); SaveCurrentSettings(); }
    private async void BtnLinkLanXuidToDlc_Click(object sender, RoutedEventArgs e) { if (!XuidService.TryNormalizeHexXuid(TxtLanHexXuid.Text, out string norm, out string n, out _)) { MessageBox.Show(this, n, AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Warning); return; } TxtLanHexXuid.Text = norm; SaveCurrentSettings(); await RunBusyOperationAsync("Sync Local XUID & DLC", async (_, _) => { var r = await _xuidService.SyncProfileLicensesAsync(GetAllConfiguredProfileHexXuids(norm)); await Task.Run(() => _lanService.EnsureXllnDlcJunction()); await RefreshAllStatusesAsync(); ShowOperationFeedback("Synced", r); }); }
    private async Task EnsureXllnConfigV1621HealthyAsync() { string p = LanAndLegacyGfwlService.SanitizeLocalProfileName(TxtLanProfileName.Text); string x = _saveStatus.XllnLanProfile?.NormalizedHexXuid ?? (XuidService.TryNormalizeHexXuid(TxtLanHexXuid.Text, out string nx, out _, out _) ? nx : LanAndLegacyGfwlService.GenerateLocalHexXuid(p)); var req = BuildLanSetupRequest(p, x); req.ConfirmedOwnershipAndRisk = true; await _lanService.SaveXllnConfigOnlyAsync(_gameInfo, req); }
    private async void BtnRunFullLanLegacySetup_Click(object sender, RoutedEventArgs e) { if (ChkConfirmOwnershipLegacy.IsChecked != true || !_gameInfo.IsDetected || GameDetectionAndSystemService.IsGameProcessRunning()) return; string p = LanAndLegacyGfwlService.SanitizeLocalProfileName(TxtLanProfileName.Text); TxtLanProfileName.Text = p; string x = _saveStatus.XllnLanProfile?.NormalizedHexXuid ?? (XuidService.TryNormalizeHexXuid(TxtLanHexXuid.Text, out string nx, out _, out _) ? nx : LanAndLegacyGfwlService.GenerateLocalHexXuid(p)); _isUpdatingLanUi = true; TxtLanHexXuid.Text = x; _isUpdatingLanUi = false; UpdateLanXuidValidationUi(); SaveCurrentSettings(); bool dlc = ChkLanIncludeUnifiedDlc.IsChecked == true; var req = BuildLanSetupRequest(p, x); await RunBusyOperationAsync("Complete LAN & Legacy Setup", async (prog, ct) => { var xr = await _lanService.InstallAndConfigureXllnAsync(_gameInfo, req, prog, ct); await _gameSystemService.ApplyCompatibilityFlagsAsync(_gameInfo); if (dlc) { var dr = await _dlcService.InstallAndPatchAllDlcAsync(BuildDlcInstallRequest(x), prog, ct, _gameInfo.GameDirectory); if (dr.Success) { await _xuidService.SyncProfileLicensesAsync(GetAllConfiguredProfileHexXuids(x)); await Task.Run(() => _lanService.EnsureXllnDlcJunction()); } } await RefreshAllStatusesAsync(); await RefreshDiscoveredLanPeersAsync(true); ShowOperationFeedback("LAN & Legacy Setup", xr); }); }
    private async void BtnApplyXllnConfigOnly_Click(object sender, RoutedEventArgs e) { if (ChkConfirmOwnershipLegacy.IsChecked != true) return; string p = LanAndLegacyGfwlService.SanitizeLocalProfileName(TxtLanProfileName.Text); TxtLanProfileName.Text = p; string x = XuidService.TryNormalizeHexXuid(TxtLanHexXuid.Text, out string n, out _, out _) ? n : LanAndLegacyGfwlService.GenerateLocalHexXuid(p); TxtLanHexXuid.Text = x; SaveCurrentSettings(); await RunBusyOperationAsync("Update XLLN Config", async (prog, ct) => { var r = await _lanService.InstallAndConfigureXllnAsync(_gameInfo, BuildLanSetupRequest(p, x), prog, ct); if (r.Success) await _xuidService.SyncProfileLicensesAsync(GetAllConfiguredProfileHexXuids(x)); await RefreshAllStatusesAsync(); await RefreshDiscoveredLanPeersAsync(true); ShowOperationFeedback("XLLN Config", r); }); }
    private async void BtnBrowseManualXlln_Click(object sender, RoutedEventArgs e) { OpenFileDialog d = new() { Filter = "XLLN (*.zip;*.dll)|*.zip;*.dll|All (*.*)|*.*" }; if (d.ShowDialog(this) != true) return; _settings.ManualXllnPath = d.FileName; SaveCurrentSettings(); string p = LanAndLegacyGfwlService.SanitizeLocalProfileName(TxtLanProfileName.Text); string x = XuidService.TryNormalizeHexXuid(TxtLanHexXuid.Text, out string n, out _, out _) ? n : LanAndLegacyGfwlService.GenerateLocalHexXuid(p); await RunBusyOperationAsync("Install Manual XLLN", async (prog, ct) => { var r = await _lanService.InstallAndConfigureXllnAsync(_gameInfo, BuildLanSetupRequest(p, x), prog, ct); await RefreshAllStatusesAsync(); ShowOperationFeedback("Manual XLLN", r); }); }
    private async void BtnSwitchToRealGfwl_Click(object sender, RoutedEventArgs e) { if (MessageBox.Show(this, "Switch back to Official GFWL Online?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return; await RunBusyOperationAsync("Switch to Official GFWL", async (_, _) => { var r = await EnsureOfficialGfwlModeLockedAsync(TxtHexXuid.Text); await RefreshAllStatusesAsync(); ShowOperationFeedback("Official GFWL", r); }); }
    private void BtnOpenXllnConfigFolder_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenFolder(Path.GetDirectoryName(LanAndLegacyGfwlService.ResolveActiveXllnConfigPath(_gameInfo)) ?? AppMetadata.GetXllnConfigDirectory(), true, _log);
    private void BtnOpenXllnProjectPage_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenUrl(AppMetadata.XllnProjectUrl, _log);
    private LanNetworkMode GetSelectedLanNetworkMode() => RadLanRadmin.IsChecked == true ? LanNetworkMode.RadminVpn : RadLanDirectIp.IsChecked == true ? LanNetworkMode.DirectIpHost : RadLanXllnHub.IsChecked == true ? LanNetworkMode.XllnOnlineHub : RadLanSoloOffline.IsChecked == true ? LanNetworkMode.SoloOfflineOnly : LanNetworkMode.LocalLanWifi;
    private int ParseLanBasePort() => int.TryParse(TxtLanBasePort.Text.Trim(), out int p) && p is >= 1000 and <= 65000 ? p : LanAndLegacyGfwlService.DefaultXllnBasePort;
    private LanLegacySetupRequest BuildLanSetupRequest(string p, string x) { var ad = CmbLanAdapters.SelectedItem as LanNetworkAdapterInfo; return new LanLegacySetupRequest { ConfirmedOwnershipAndRisk = ChkConfirmOwnershipLegacy.IsChecked == true, LocalProfileName = p, LocalHexXuid = x, NetworkMode = GetSelectedLanNetworkMode(), BroadcastAddress = TxtLanBroadcastAddress.Text.Trim(), BasePort = ParseLanBasePort(), EnableVoiceChat = GetSelectedVoiceEngine() == VoiceEngineKind.BuiltInGameVoice, SelectedAdapterName = ad?.AdapterName ?? string.Empty, SelectedAdapterGuid = ad?.AdapterGuid ?? string.Empty, VoiceInputDeviceName = (CmbVoiceInputDevice.SelectedItem as AudioDeviceInfo)?.Name ?? string.Empty, VoiceOutputDeviceName = (CmbVoiceOutputDevice.SelectedItem as AudioDeviceInfo)?.Name ?? string.Empty, ManualXllnPath = File.Exists(_settings.ManualXllnPath) ? _settings.ManualXllnPath : null }; }

    private async Task LaunchGameDirectFromTrayAsync() { if (_gameInfo.IsDetected) await PrepareAndLaunchGameAsync(); }

    private async void BtnQuickLaunchGame_Click(object sender, RoutedEventArgs e)
    {
        if (!_gameInfo.IsDetected) { MainTabControl.SelectedIndex = 0; return; }
        if (ChkAskGraphicsBeforeLaunch.IsChecked == true)
        {
            var act = ShowPreLaunchGraphicsDialog();
            if (act == PreLaunchAction.Cancel) return;
            if (act == PreLaunchAction.OpenGraphicsTab) { MainTabControl.SelectedIndex = 5; return; }
            if (act == PreLaunchAction.EnableBorderlessAndLaunch) { _isUpdatingGraphicsUi = true; RadDisplayBorderless.IsChecked = ChkAutoBorderlessOnLaunch.IsChecked = true; _isUpdatingGraphicsUi = false; var cfg = SyncUiToVideoOptionsModel(); cfg.Fullscreen = cfg.VSync = false; await _graphicsService.SaveVideoOptionsAsync(cfg, ChkLockVideoOptionsRo.IsChecked == true); SaveCurrentSettings(); }
        }
        await PrepareAndLaunchGameAsync();
    }

    private async Task PrepareAndLaunchGameAsync()
    {
        _graphicsService.ClearAbnormalShutdownMarker();
        if (_gameInfo.HasXllnDll)
        {
            await Task.Run(() => _lanService.EnsureXllnDlcJunction());
            if (!LanAndLegacyGfwlService.IsXllnConfigSafeV1621(LanAndLegacyGfwlService.ResolveActiveXllnConfigPath(_gameInfo), out string reason)) { _log.Info($"Auto-repairing xlln-config-1.ini ({reason})..."); await EnsureXllnConfigV1621HealthyAsync(); _lanStatus = await _lanService.InspectStatusAsync(_gameInfo); }
            else _log.Info("Pre-launch check: xlln-config-1.ini v1.6.2.1 verified safe — leaving working config untouched.");

            bool useBuiltIn = GetSelectedVoiceEngine() == VoiceEngineKind.BuiltInGameVoice;
            _lanService.SetXllnBuiltInVoiceEnabled(_gameInfo, useBuiltIn, (CmbVoiceInputDevice.SelectedItem as AudioDeviceInfo)?.Name, (CmbVoiceOutputDevice.SelectedItem as AudioDeviceInfo)?.Name);
            if (GetSelectedLanNetworkMode() == LanNetworkMode.RadminVpn) await RefreshDiscoveredLanPeersAsync(autoBindToConfig: true);
        }
        else await _gameSystemService.EnsureGfwlOnlineServicesRunningAsync();

        var res = _gameSystemService.LaunchGame(_gameInfo, GetSelectedEdition());
        if (!res.Success) { MessageBox.Show(this, res.Message, AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (GetSelectedDisplayMode() == DisplayModeChoice.BorderlessFullscreen && ChkAutoBorderlessOnLaunch.IsChecked == true) { var (w, h) = ParseResolutionInputs(); _graphicsService.StartAutoBorderlessWatcher(w, h); }
    }

    private PreLaunchAction ShowPreLaunchGraphicsDialog()
    {
        PreLaunchAction res = PreLaunchAction.Cancel; var (w, h) = ParseResolutionInputs(); var m = GetSelectedDisplayMode(); bool isB = m == DisplayModeChoice.BorderlessFullscreen && ChkAutoBorderlessOnLaunch.IsChecked == true;
        string rsFile = !string.IsNullOrWhiteSpace(_reShadeStatus.ActivePresetPath) ? $" [{Path.GetFileName(_reShadeStatus.ActivePresetPath)}]" : string.Empty;
        string engDesc = GetSelectedVoiceEngine() == VoiceEngineKind.BuiltInGameVoice ? "Built-In Game Voice (XLLN/GFWL)" : "FableFixer Auto Voice (XLLN mic silenced)";
        Window d = new() { Title = $"{AppMetadata.AppName} — Ready to Launch", Width = 600, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this, ResizeMode = ResizeMode.NoResize, Background = GetBrush("BgBaseBrush"), Foreground = GetBrush("TextPrimaryBrush") };
        AppUiHelper.ApplyWindowIcon(d); StackPanel root = new() { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock { Text = "Ready to Launch Fable III — Summary", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = GetBrush("AccentGoldBrush"), Margin = new Thickness(0, 0, 0, 8) });
        root.Children.Add(new Border { Background = GetBrush("BgSurfaceAltBrush"), BorderBrush = GetBrush("BorderSubtleBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Child = new TextBlock { Text = $"• Profile      : {(_lanStatus.IsXllnInstalled ? $"XLLN / LAN ({TxtLanProfileName.Text.Trim()})" : "Official GFWL")}\n• Display      : {w} × {h} ({m})\n• DXVK / FPS   : {(_dxvkStatus.IsInstalled ? _dxvkStatus.Summary : "Native DX9")}\n• ReShade      : {(_reShadeStatus.IsInstalled ? $"{_reShadeStatus.ActivePresetName}{rsFile}" : "Not installed")}\n• Voice Engine : {engDesc}", FontSize = 12, Foreground = GetBrush("TextPrimaryBrush"), TextWrapping = TextWrapping.Wrap, LineHeight = 20 } });
        CheckBox chk = new() { Content = "Don't ask again before launching", Margin = new Thickness(0, 10, 0, 10) }; root.Children.Add(chk);
        WrapPanel btns = new() { HorizontalAlignment = HorizontalAlignment.Right };
        Button bL = new() { Content = "Launch Fable III Now", Style = (Style)FindResource("SuccessButton"), Margin = new Thickness(0, 0, 8, 0) }; bL.Click += (_, _) => { res = PreLaunchAction.LaunchNow; d.DialogResult = true; }; btns.Children.Add(bL);
        if (!isB) { Button bB = new() { Content = "Enable Borderless & Launch", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 0) }; bB.Click += (_, _) => { res = PreLaunchAction.EnableBorderlessAndLaunch; d.DialogResult = true; }; btns.Children.Add(bB); }
        Button bG = new() { Content = "Graphics (Tab 6)", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 0) }; bG.Click += (_, _) => { res = PreLaunchAction.OpenGraphicsTab; d.DialogResult = true; }; btns.Children.Add(bG);
        Button bC = new() { Content = "Cancel", Style = (Style)FindResource("SecondaryButton") }; bC.Click += (_, _) => d.DialogResult = false; btns.Children.Add(bC);
        root.Children.Add(btns); d.Content = root; d.ShowDialog();
        if (chk.IsChecked == true && res != PreLaunchAction.Cancel) { ChkAskGraphicsBeforeLaunch.IsChecked = false; SaveCurrentSettings(); }
        return res;
    }

    private void BtnQuickVideoApplet_Click(object sender, RoutedEventArgs e) { var r = _gameSystemService.LaunchVideoOptionsApplet(_gameInfo); if (!r.Success) MessageBox.Show(this, r.Message, AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Warning); }
    private void BtnQuickDlcFolder_Click(object sender, RoutedEventArgs e) => ShellHelper.OpenFolder(AppMetadata.GetTargetDlcDirectory(), true, _log);
    private void BtnQuickGameFolder_Click(object sender, RoutedEventArgs e) { if (_gameInfo.IsDetected) ShellHelper.OpenFolder(_gameInfo.GameDirectory, false, _log); }
    private async void BtnRefreshAll_Click(object sender, RoutedEventArgs e) { _log.Info("Refreshing all status checks..."); _lanAdapters = await _lanService.DetectNetworkAdaptersAsync(); AutoSelectRadminModeIfOnline(); PopulateLanNetworkAdaptersUi(); await RefreshAllStatusesAsync(reloadVideoOptions: true); await RefreshDiscoveredLanPeersAsync(_gameInfo.HasXllnDll); _log.Success("Status dashboard refreshed."); }
    private void BtnOpenTroubleshooter_Click(object sender, RoutedEventArgs e) { new TroubleshooterDialog(_log) { Owner = this }.ShowDialog(); }
    private void BtnDonate_Click(object sender, RoutedEventArgs e) => AppUiHelper.OpenCreatorLink(this, AppMetadata.DonateUrl, "Donate", _log);
    private void BtnMoreApps_Click(object sender, RoutedEventArgs e) => AppUiHelper.OpenCreatorLink(this, AppMetadata.MoreAppsUrl, "More Apps", _log);
    private void BtnCopyLog_Click(object sender, RoutedEventArgs e) { try { string t = _log.GetAllText(); if (!string.IsNullOrEmpty(t)) Clipboard.SetText(t); } catch { } }
    private async void BtnExportLog_Click(object sender, RoutedEventArgs e) { SaveFileDialog d = new() { Filter = "Log (*.log)|*.log|Text (*.txt)|*.txt", FileName = $"FableFixer_Log_{DateTime.Now:yyyyMMdd_HHmmss}.log" }; if (d.ShowDialog(this) == true) await _log.ExportToFileAsync(d.FileName); }
    private void BtnClearLog_Click(object sender, RoutedEventArgs e) => _log.Clear();
    private void OnLogEntryAdded(LogEntry entry) => Dispatcher.BeginInvoke(() => { TxtLogConsole.AppendText(entry.FormattedLine + Environment.NewLine); TxtLogConsole.ScrollToEnd(); TxtLastLogPreview.Text = entry.FormattedLine; TxtLastLogPreview.Foreground = GetBrush(entry.Level switch { LogLevel.Success => "StatusGoodBrush", LogLevel.Warning => "StatusWarnBrush", LogLevel.Error => "StatusErrorBrush", _ => "TextSecondaryBrush" }); });
    private void OnLogCleared() => Dispatcher.BeginInvoke(() => { TxtLogConsole.Clear(); TxtLastLogPreview.Text = "Activity log cleared."; TxtLastLogPreview.Foreground = GetBrush("TextMutedBrush"); });

    private async Task RunBusyOperationAsync(string name, Func<IProgress<DownloadProgressInfo>, CancellationToken, Task> work)
    {
        if (_isBusy) return;
        _isBusy = true; _activeCts = new CancellationTokenSource(); SetBusyControls(true); ReportUiProgress($"{name}...", 0);
        Progress<DownloadProgressInfo> prog = new(i => { ProgressMain.IsIndeterminate = i.TotalBytes == null && i.Percentage <= 0; if (!ProgressMain.IsIndeterminate) ProgressMain.Value = Math.Clamp(i.Percentage, 0, 100); if (!string.IsNullOrWhiteSpace(i.StatusText)) TxtProgressStatus.Text = i.StatusText; });
        try { await work(prog, _activeCts.Token); ProgressMain.IsIndeterminate = false; ProgressMain.Value = 100; TxtProgressStatus.Text = $"{name} finished."; }
        catch (OperationCanceledException) { ProgressMain.IsIndeterminate = false; ProgressMain.Value = 0; TxtProgressStatus.Text = $"{name} cancelled."; }
        catch (Exception ex) { ProgressMain.IsIndeterminate = false; ProgressMain.Value = 0; TxtProgressStatus.Text = $"{name} failed."; _log.Error($"{name} error", ex); MessageBox.Show(this, $"{name} failed:\n\n{ex.Message}", AppMetadata.AppName, MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { _activeCts?.Dispose(); _activeCts = null; _isBusy = false; SetBusyControls(false); }
    }

    private void BtnCancelOperation_Click(object sender, RoutedEventArgs e) { if (_activeCts is { IsCancellationRequested: false }) { BtnCancelOperation.IsEnabled = false; _activeCts.Cancel(); } }

    private void SetBusyControls(bool busy)
    {
        BtnCancelOperation.Visibility = busy ? Visibility.Visible : Visibility.Collapsed; BtnCancelOperation.IsEnabled = busy;
        BtnExpressFixAll.IsEnabled = BtnRefreshAll.IsEnabled = BtnAutoDetectGame.IsEnabled = BtnBrowseGameFolder.IsEnabled = BtnQuarantineXlive.IsEnabled = BtnRestoreXlive.IsEnabled = BtnApplyFirewall.IsEnabled = BtnApplyLaa.IsEnabled = BtnRevertLaa.IsEnabled = !busy;
        BtnCleanReinstallGfwl.IsEnabled = BtnUninstallGfwlOnly.IsEnabled = BtnInstallManualGfwl.IsEnabled = BtnApplyCompatFlags.IsEnabled = BtnRepairNativeVoice.IsEnabled = !busy;
        BtnActivateGfwlProfile.IsEnabled = BtnActivateXllnProfile.IsEnabled = BtnSyncDetectedXllnXuid.IsEnabled = BtnCopyGfwlToXlln.IsEnabled = BtnCopyXllnToGfwl.IsEnabled = BtnBackupSelectedProfile.IsEnabled = BtnBackupSaves.IsEnabled = BtnAssignProfileGfwl.IsEnabled = BtnAssignProfileXlln.IsEnabled = BtnRenameProfileLabel.IsEnabled = BtnRestoreSelectedBackup.IsEnabled = BtnRestoreToSelectedProfile.IsEnabled = BtnRestoreCustomZip.IsEnabled = BtnDeleteSelectedBackup.IsEnabled = BtnQuickProfileGfwl.IsEnabled = BtnQuickProfileXlln.IsEnabled = !busy;
        BtnLookupXuid.IsEnabled = BtnScanLocalXuid.IsEnabled = BtnVerifySaveXuid.IsEnabled = BtnReapplyXuidLic.IsEnabled = !busy;
        BtnInstallAllDlc.IsEnabled = BtnPatchDlcOnly.IsEnabled = BtnAutoCleanDuplicateDlc.IsEnabled = BtnFinalizeCoinGolfPhase2.IsEnabled = BtnRemoveDlc.IsEnabled = !busy;
        BtnApplyAllGraphicsAndDxvk.IsEnabled = BtnSaveVideoOptionsOnly.IsEnabled = BtnBrowseManualDxvk.IsEnabled = BtnRemoveDxvk.IsEnabled = !busy;
        BtnApplyEngineVisualFixes.IsEnabled = BtnRestoreVanillaEngineVisuals.IsEnabled = BtnPresetEngineCrisp.IsEnabled = !busy;
        BtnInstallReShade.IsEnabled = !busy; BtnApplyReShadePresetOnly.IsEnabled = BtnUninstallReShade.IsEnabled = _reShadeStatus.IsInstalled && !busy;
        BtnRefreshLanAdapters.IsEnabled = BtnGenerateLanXuid.IsEnabled = BtnAutoBindRadminPeers.IsEnabled = !busy; UpdateLanControlsEnabledState();
        BtnRefreshEditorSlots.IsEnabled = BtnRepairSlotFailquest.IsEnabled = BtnCloneHeroSlot.IsEnabled = BtnLaunchTimeslipEditor.IsEnabled = BtnBrowseManualTimeslip.IsEnabled = BtnAutoSetupScriptInjector.IsEnabled = BtnImportScriptInjector.IsEnabled = BtnArmDuplicateCleaner.IsEnabled = BtnArmHeroStatsScript.IsEnabled = BtnAddSingleLuaItem.IsEnabled = BtnRemoveSingleLuaItem.IsEnabled = BtnSaveCustomLuaScript.IsEnabled = BtnDisarmScripts.IsEnabled = !busy;
    }

    private void ReportUiProgress(string text, double pct) => Dispatcher.Invoke(() => { ProgressMain.IsIndeterminate = false; ProgressMain.Value = Math.Clamp(pct, 0, 100); TxtProgressStatus.Text = text; });
    private void ShowOperationFeedback(string title, OperationResult res) => MessageBox.Show(this, string.IsNullOrWhiteSpace(res.Detail) ? res.Message : $"{res.Message}\n\n{res.Detail}", $"{AppMetadata.AppName} — {title}", MessageBoxButton.OK, res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isBusy) { if (MessageBox.Show(this, "Cancel running operation and exit?", AppMetadata.AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) { e.Cancel = true; return; } try { _activeCts?.Cancel(); } catch { } }
        try { _graphicsService.StopBorderlessWatcher(); } catch { }
        try { _voiceService.Dispose(); } catch { }
        try { _trayService.Dispose(); } catch { }
        SaveCurrentSettings();
    }

    private Brush GetBrush(string key) => (Brush)FindResource(key);
    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}