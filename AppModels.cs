using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace FableFixer;

/// <summary>
/// Central application metadata, branding, canonical Windows paths, and creator links.
/// </summary>
public static class AppMetadata
{
    public const string AppName = "FableFixer";
    public const string AppSubtitle = "Fable III PC Multiplayer, Auto Co-op Voice, Visual Fixes, ReShade, LAN, Save Editor & DLC Suite";
    public const string Version = "2.1";
    public const string Author = "TTT";
    public const string Copyright = "Copyright © 2026 TTT";

    // =========================================================================
    // CREATOR LINKS (TTT)
    // =========================================================================
    public const string DonateUrl = "https://www.paypal.com/donate/?hosted_button_id=PYUM7HFQNMU8W";
    public const string MoreAppsUrl = "https://tttbusiness.itch.io/";

    // Community reference, XLLN preservation, Script Injector, ReShade, Voice & XUID lookup links
    public const string SteamGuideUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=2604991812";
    public const string PcGamingWikiGfwlUrl = "https://community.pcgamingwiki.com/files/file/1012-microsoft-games-for-windows-live/";
    public const string XllnProjectUrl = "https://gitlab.com/GlitchyScripts/xlivelessness";
    public const string ScriptInjectorNexusUrl = "https://www.nexusmods.com/fableIII/mods/12";
    public const string RandomGamersFable3Url = "https://randomgamers.org/?page_id=46";
    public const string TimeslipSaveEditorNexusUrl = "https://www.nexusmods.com/fableIII/mods/15";
    public const string XuidLookupWebUrl1 = "https://cxkes.me/xbox/xuid";
    public const string XuidLookupWebUrl2 = "https://mcprofile.io/";
    public const string ReShadeHomeUrl = "https://reshade.me/";
    public const string XboxPrivacySettingsUrl = "https://account.xbox.com/settings";

    // Fable III & GFWL canonical identifiers
    public const string Fable3SteamAppId = "105400";
    public const string Fable3TitleId = "4D53090A";
    public const string DlcContentSubfolderId = "00000002";
    public const string DlcPackageFolderName = "D7FCB87DC6790538CC5EE45EC44EC782603B8ACB";
    public const string AppCompatLayerValue = "~ RUNASADMIN WIN7RTM";

    // Embedded resource logical names (matched in FableFixer.csproj)
    public const string EmbeddedXmbResourceName = "FableFixer.package_collection_info.xmb";
    public const string EmbeddedTkLicsResourceName = "FableFixer.Fable_3_TK_DLC_lics.zip";
    public const string EmbeddedTemplateLicResourceName = "FableFixer.0009000000CFE25F.LIC";
    public const string EmbeddedUniversalLicResourceName = "FableFixer.FFFFFFFFFFFFFFFF.LIC";
    public const string EmbeddedScriptInjectorBnkName = "FableFixer.ScriptInjector.bnk";
    public const string EmbeddedScriptInjectorDatName = "FableFixer.ScriptInjector.bnk.dat";
    public const string EmbeddedScriptInjectorZipName = "FableFixer.ScriptInjector.zip";

    // License filenames
    public const string UniversalLicFileName = "FFFFFFFFFFFFFFFF.LIC";
    public const string DefaultTemplateLicFileName = "0009000000CFE25F.LIC";

    public static bool IsConfiguredUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    public static string GetXliveTitleDlcRootDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Microsoft", "Xlive", "DLC", Fable3TitleId);
    }

    public static string GetXliveContentRootDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Microsoft", "Xlive", "Content");
    }

    public static string GetTargetDlcDirectory()
    {
        return Path.Combine(
            GetXliveTitleDlcRootDirectory(),
            DlcContentSubfolderId,
            DlcPackageFolderName);
    }

    public static string GetTargetDlcContentDirectory()
    {
        return Path.Combine(GetTargetDlcDirectory(), "content");
    }

    public static string GetCoinGolfPhase2CacheDirectory()
    {
        return Path.Combine(GetDownloadCacheDirectory(), "CoinGolf_Phase2");
    }

    public static string GetToolsCacheDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, AppName, "Tools");
    }

    public static string GetReShadeProgramDataDirectory()
    {
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return Path.Combine(programData, "ReShade");
    }

    public static string GetXllnConfigDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string xllnFull = Path.Combine(localAppData, "XLiveLessNess");
        string xllnShort = Path.Combine(localAppData, "XLLN");

        if (File.Exists(Path.Combine(xllnFull, "xlln-config-1.ini")))
            return xllnFull;
        if (File.Exists(Path.Combine(xllnShort, "xlln-config-1.ini")))
            return xllnShort;

        return xllnFull;
    }

    public static string GetXllnConfigFilePath()
    {
        return Path.Combine(GetXllnConfigDirectory(), "xlln-config-1.ini");
    }

    public static string GetSavesDirectory()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, "Saved Games", "Lionhead Studios", "Fable 3");
    }

    public static string GetSavesBackupDirectory()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, "Saved Games", "Lionhead Studios", "Fable3_FableFixer_Backups");
    }

    public static string GetVideoOptionsDirectory()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "Lionhead Studios", "Fable 3");
    }

    public static string GetVideoOptionsXmlPath()
    {
        return Path.Combine(GetVideoOptionsDirectory(), "VideoOptions.xml");
    }

    public static string GetAppDataDirectory()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, AppName);
    }

    public static string GetDownloadCacheDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, AppName, "Downloads");
    }

    public static string GetTempWorkDirectory()
    {
        return Path.Combine(Path.GetTempPath(), AppName, "Work");
    }
}

public enum GameEdition
{
    Steam,
    RetailDisc,
    OtherCustom
}

public enum HealthStatus
{
    Unknown,
    Good,
    Warning,
    Error,
    Skipped
}

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error,
    Debug
}

public enum ExpectedFileFormat
{
    Any,
    Cab,
    Zip,
    Gzip,
    Msi,
    Exe,
    Xml,
    Lic
}

public enum DisplayModeChoice
{
    BorderlessFullscreen,
    ExclusiveFullscreen,
    Windowed
}

public enum SyncModeChoice
{
    GsyncFreeSyncVrr,
    VSyncOffLowLatency,
    VSyncOnTearFree
}

public enum GraphicsPreset
{
    MaximumUltra,
    HighCrispNoBlur,
    MinimumSafe
}

public enum LanNetworkMode
{
    LocalLanWifi,
    RadminVpn,
    DirectIpHost,
    XllnOnlineHub,
    SoloOfflineOnly
}

public enum ActiveLauncherProfile
{
    OfficialGfwl,
    XllnLanLocal
}

public enum SaveProfileKind
{
    OfficialGfwl,
    XllnLanLocal,
    OtherUnknown
}

public enum SaveEncryptionKind
{
    UnknownEmpty,
    GfwlDpapiEncrypted,
    UnencryptedZlib
}

public enum ReShadePresetChoice
{
    AlbionRemastered,
    ClassicFableWarmth,
    CrispVanillaSharpen,
    CinematicHighContrast,
    CustomImported
}

public enum ReShadeInstallMode
{
    NotInstalled,
    VulkanImplicitLayer,
    NativeDirectX9
}

public enum VoiceTransmissionMode
{
    PushToTalk,
    OpenMicNoiseGate
}

public enum VoicePttKey
{
    V,
    CapsLock,
    LeftAlt,
    MouseXButton1,
    MouseXButton2
}

/// <summary>
/// Persisted user preferences saved to %APPDATA%\FableFixer\settings.json.
/// </summary>
public sealed class UserSettings
{
    public string GameDirectory { get; set; } = string.Empty;
    public GameEdition Edition { get; set; } = GameEdition.Steam;
    public ActiveLauncherProfile ActiveProfile { get; set; } = ActiveLauncherProfile.OfficialGfwl;

    // Official GFWL Account Profile
    public string Gamertag { get; set; } = string.Empty;
    public string HexXuid { get; set; } = string.Empty;
    public string OfficialSaveFolderOverride { get; set; } = string.Empty;

    public bool SkipDlc { get; set; } = false;
    public bool EnableLaaPatch { get; set; } = false;
    public bool ApplyFirewallRules { get; set; } = true;
    public string LastBackupZipPath { get; set; } = string.Empty;
    public DateTime? LastBackupUtc { get; set; }

    // Graphics, FPS, V-Sync, DXVK HUD, Borderless & Pre-Launch prompt preferences
    public DisplayModeChoice PreferredDisplayMode { get; set; } = DisplayModeChoice.BorderlessFullscreen;
    public SyncModeChoice PreferredSyncMode { get; set; } = SyncModeChoice.GsyncFreeSyncVrr;
    public int PreferredFpsCap { get; set; } = 120;
    public bool EnableDxvkHud { get; set; } = false;
    public bool? EnableDxvkHudFps { get; set; } = null;
    public bool EnableDxvkHudFrametimes { get; set; } = false;
    public bool EnableDxvkHudApi { get; set; } = false;
    public bool LockVideoOptionsReadOnly { get; set; } = false;
    public bool AutoBorderlessOnLaunch { get; set; } = true;
    public bool SkipPreLaunchGraphicsPrompt { get; set; } = false;

    // DXVK Visual Fidelity & Anti-Flicker Tweaks
    public bool DxvkForceAnisotropy16x { get; set; } = true;
    public bool DxvkSharpTerrainLodBias { get; set; } = false;
    public bool DxvkAntiFlickerPipeline { get; set; } = true;
    public bool DxvkStrictFloatEmulation { get; set; } = false;

    // Optional Native Engine Visual Fixes (VideoOptionsConfig.xml — 100% Online Safe & Reversible)
    public bool EngineRemoveFresnelOutline { get; set; } = false;
    public bool EngineDisableTemporalAA { get; set; } = false;
    public bool EngineDisableDepthOfField { get; set; } = false;
    public bool EngineDisableSaturationMask { get; set; } = false;
    public bool EngineDisableMotionBlurPass { get; set; } = false;
    public bool EngineDisableRadialBlur { get; set; } = false;
    public bool EngineDisableBloomPass { get; set; } = false;
    public bool EngineDisableSsaa { get; set; } = false;
    public bool EngineBoostDistantHillsAndLod { get; set; } = false;

    // Optional Online-Safe ReShade Filters & Presets
    public ReShadePresetChoice PreferredReShadePreset { get; set; } = ReShadePresetChoice.AlbionRemastered;
    public string ManualReShadeSetupPath { get; set; } = string.Empty;
    public string ManualReShadeShadersPath { get; set; } = string.Empty;
    public string ManualReShadePresetPath { get; set; } = string.Empty;

    // Built-In FableFixer Automatic Multi-Peer Co-op Voice Chat (GFWL Online, Orbs, Radmin VPN & LAN)
    public bool VoiceAutoStartWithApp { get; set; } = false;
    public string VoicePreferredInputDevice { get; set; } = string.Empty;
    public string VoicePreferredOutputDevice { get; set; } = string.Empty;
    public string VoiceRemoteHostIp { get; set; } = string.Empty;
    public int VoicePort { get; set; } = 27960;
    public VoiceTransmissionMode VoiceTransmissionMode { get; set; } = VoiceTransmissionMode.PushToTalk;
    public VoicePttKey VoicePttKey { get; set; } = VoicePttKey.V;
    public int VoiceNoiseGatePercent { get; set; } = 12;
    public int VoiceOutputVolumePercent { get; set; } = 100;

    // System Tray & UI Preferences
    public bool MinimizeToTray { get; set; } = true;
    public bool AutoClearAbnormalShutdown { get; set; } = true;
    public bool IsLogDrawerExpanded { get; set; } = false;

    // Legacy / Offline GFWL & Multi-PC LAN / Wi-Fi / Radmin VPN Failsafe (XLiveLessNess v1.6.2.1)
    public bool ConfirmedOwnershipForLegacyGfwl { get; set; } = false;
    public string LanLocalProfileName { get; set; } = string.Empty;
    public string LanLocalHexXuid { get; set; } = string.Empty;
    public string XllnSaveFolderOverride { get; set; } = string.Empty;
    public LanNetworkMode LanNetworkMode { get; set; } = LanNetworkMode.LocalLanWifi;
    public string LanBroadcastAddress { get; set; } = string.Empty;
    public int LanBasePort { get; set; } = 39000;
    public bool LanEnableVoiceChat { get; set; } = true;

    // Custom friendly nicknames keyed by raw save folder name
    public Dictionary<string, string> CustomSaveFolderLabels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Optional remembered manual file paths
    public string ManualGfwlPath { get; set; } = string.Empty;
    public string ManualInquisitorCabPath { get; set; } = string.Empty;
    public string ManualUnderstoneCabPath { get; set; } = string.Empty;
    public string ManualTraitorsKeepCabPath { get; set; } = string.Empty;
    public string ManualTkLicensesPath { get; set; } = string.Empty;
    public string ManualXmbPath { get; set; } = string.Empty;
    public string ManualCoinGolfPath { get; set; } = string.Empty;
    public string ManualTkFixesPath { get; set; } = string.Empty;
    public string ManualDxvkPath { get; set; } = string.Empty;
    public string ManualXllnPath { get; set; } = string.Empty;
    public string ManualScriptInjectorPath { get; set; } = string.Empty;
    public string ManualTimeslipEditorPath { get; set; } = string.Empty;
}

public sealed class LogEntry
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public LogLevel Level { get; init; } = LogLevel.Info;
    public string Message { get; init; } = string.Empty;

    public string LevelTag => Level switch
    {
        LogLevel.Success => "OK  ",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERR ",
        LogLevel.Debug => "DBG ",
        _ => "INFO"
    };

    public string FormattedLine => $"[{Timestamp:HH:mm:ss}] [{LevelTag}] {Message}";
}

public sealed class DownloadMirror
{
    public string Name { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string? Referer { get; init; }
    public bool IsGoogleDrive { get; init; }
    public bool IsPcGamingWikiPage { get; init; }
    public bool IsRandomGamersPage { get; init; }
    public bool IsReShadePage { get; init; }
}

public sealed class DownloadPackageSpec
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public ExpectedFileFormat ExpectedFormat { get; init; } = ExpectedFileFormat.Any;
    public long MinBytes { get; init; } = 1024;
    public long MaxBytes { get; init; } = 2_000_000_000;
    public List<DownloadMirror> Mirrors { get; init; } = new();
}

public sealed class DownloadProgressInfo
{
    public string PackageName { get; init; } = string.Empty;
    public string MirrorName { get; init; } = string.Empty;
    public long BytesReceived { get; init; }
    public long? TotalBytes { get; init; }
    public double Percentage { get; init; }
    public double SpeedBytesPerSec { get; init; }
    public string StatusText { get; init; } = string.Empty;
}

public sealed class DownloadResult
{
    public bool Success { get; init; }
    public string LocalFilePath { get; init; } = string.Empty;
    public string UsedMirrorName { get; init; } = string.Empty;
    public bool UsedCache { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
}

public sealed class GameInstallInfo
{
    public bool IsDetected { get; set; }
    public string GameDirectory { get; set; } = string.Empty;
    public string Fable3ExePath { get; set; } = string.Empty;
    public string FableLauncherExePath { get; set; } = string.Empty;
    public string VideoOptionsAppletPath { get; set; } = string.Empty;
    public GameEdition DetectedEditionHint { get; set; } = GameEdition.Steam;
    public string DetectionSource { get; set; } = "Not detected";
    public bool HasFakeXliveDll { get; set; }
    public string FakeXliveDllPath { get; set; } = string.Empty;
    public bool HasXllnDll { get; set; }
    public string XllnVersion { get; set; } = string.Empty;
    public bool HasQuarantinedXliveDll { get; set; }
    public string QuarantinedXliveDllPath { get; set; } = string.Empty;

    public bool HasFable3Exe => !string.IsNullOrEmpty(Fable3ExePath) && File.Exists(Fable3ExePath);
    public bool HasFableLauncherExe => !string.IsNullOrEmpty(FableLauncherExePath) && File.Exists(FableLauncherExePath);
    public bool HasVideoOptionsApplet => !string.IsNullOrEmpty(VideoOptionsAppletPath) && File.Exists(VideoOptionsAppletPath);
}

public sealed class SystemPrereqStatus
{
    public bool CompatFlagsFable3Ok { get; set; }
    public bool CompatFlagsLauncherOk { get; set; }
    public bool CompatFlagsAllOk => CompatFlagsFable3Ok && CompatFlagsLauncherOk;
    public bool FirewallRulesConfigured { get; set; }
    public bool IsLaaPatched { get; set; }
    public bool HasLaaBackup { get; set; }
    public bool HasDirectX9Runtime { get; set; }
    public bool HasVcRedistX86 { get; set; }
    public string Summary { get; set; } = string.Empty;
}

public sealed class GfwlInstalledEntry
{
    public string DisplayName { get; set; } = string.Empty;
    public string DisplayVersion { get; set; } = string.Empty;
    public string ProductCode { get; set; } = string.Empty;
    public string UninstallString { get; set; } = string.Empty;
    public string RegistryPath { get; set; } = string.Empty;
}

public sealed class GfwlStatus
{
    public bool IsRedistInstalled { get; set; }
    public bool IsMarketplaceInstalled { get; set; }
    public bool HasXliveSystemDll { get; set; }
    public string XliveDllVersion { get; set; } = string.Empty;
    public string RedistVersion { get; set; } = string.Empty;
    public bool IsWorkingVersion { get; set; }
    public List<GfwlInstalledEntry> InstalledEntries { get; set; } = new();
    public string Summary { get; set; } = string.Empty;
}

// =============================================================================
// PROFILE-AWARE SAVE & BACKUP MANAGER MODELS
// =============================================================================

public sealed class DetectedSaveProfile
{
    public string FolderName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string NormalizedHexXuid { get; set; } = string.Empty;
    public SaveProfileKind Kind { get; set; } = SaveProfileKind.OtherUnknown;
    public SaveEncryptionKind EncryptionKind { get; set; } = SaveEncryptionKind.UnknownEmpty;
    public string ProfileName { get; set; } = string.Empty;
    public bool IsActiveForCurrentMode { get; set; }
    public int FileCount { get; set; }
    public int HeroSlotCount { get; set; }
    public long TotalBytes { get; set; }
    public DateTime LastModifiedLocal { get; set; }

    public string KindTag => Kind switch
    {
        SaveProfileKind.OfficialGfwl => "OFFICIAL GFWL",
        SaveProfileKind.XllnLanLocal => "XLLN / LAN",
        _ => "UNASSIGNED"
    };

    public string EncryptionTag => EncryptionKind switch
    {
        SaveEncryptionKind.GfwlDpapiEncrypted => "GFWL Encrypted",
        SaveEncryptionKind.UnencryptedZlib => "XLLN Unencrypted",
        _ => "Empty / Unknown"
    };

    public string DisplayLabel
    {
        get
        {
            string activeStar = IsActiveForCurrentMode ? "★ ACTIVE  " : string.Empty;
            string namePart = string.IsNullOrWhiteSpace(ProfileName) ? "Unnamed Profile" : ProfileName;
            string xuidPart = string.IsNullOrWhiteSpace(NormalizedHexXuid) ? FolderName : NormalizedHexXuid;
            string slotsPart = HeroSlotCount > 0 ? $"{HeroSlotCount} Hero slot(s), {FileCount} files" : $"{FileCount} file(s)";
            return $"{activeStar}[{KindTag}]  {namePart}  •  {EncryptionTag}  •  XUID: {xuidPart} (Folder: {FolderName})  •  {slotsPart} ({ShellHelper.FormatBytes(TotalBytes)})  •  Updated: {LastModifiedLocal:yyyy-MM-dd HH:mm}";
        }
    }

    public override string ToString() => DisplayLabel;
}

public sealed class SaveBackupMetadata
{
    public string Scope { get; set; } = "AllProfiles";
    public SaveProfileKind ProfileKind { get; set; } = SaveProfileKind.OtherUnknown;
    public string ProfileName { get; set; } = string.Empty;
    public string FolderName { get; set; } = string.Empty;
    public string NormalizedHexXuid { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SaveBackupEntry
{
    public string FileName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public DateTime CreatedLocal { get; set; }
    public long SizeBytes { get; set; }
    public bool IsSingleProfileBackup { get; set; }
    public SaveProfileKind ProfileKind { get; set; } = SaveProfileKind.OtherUnknown;
    public string ProfileTagLabel { get; set; } = "ALL PROFILES";
    public string TargetFolderName { get; set; } = string.Empty;
    public string ProfileDisplayName { get; set; } = string.Empty;

    public string DisplayLabel
    {
        get
        {
            string sizeStr = ShellHelper.FormatBytes(SizeBytes);
            string who = string.IsNullOrWhiteSpace(ProfileDisplayName)
                ? ProfileTagLabel
                : $"{ProfileTagLabel}: {ProfileDisplayName}";
            return $"{CreatedLocal:yyyy-MM-dd HH:mm:ss}  •  [{who}]  —  {FileName} ({sizeStr})";
        }
    }
}

public sealed class SaveFolderStatus
{
    public string SavesFolderPath { get; set; } = AppMetadata.GetSavesDirectory();
    public bool FolderExists { get; set; }
    public List<string> ProfileFolders { get; set; } = new();
    public List<DetectedSaveProfile> DetectedProfiles { get; set; } = new();
    public DetectedSaveProfile? OfficialGfwlProfile =>
        DetectedProfiles.FirstOrDefault(p => p.Kind == SaveProfileKind.OfficialGfwl);
    public DetectedSaveProfile? XllnLanProfile =>
        DetectedProfiles.FirstOrDefault(p => p.Kind == SaveProfileKind.XllnLanLocal);
    public int TotalSaveFiles { get; set; }
    public long TotalBytes { get; set; }
    public string BackupFolderPath { get; set; } = AppMetadata.GetSavesBackupDirectory();
    public List<SaveBackupEntry> ExistingBackups { get; set; } = new();
    public bool HasBackup => ExistingBackups.Count > 0;
}

// =============================================================================
// HERO SAVE SLOT INSPECTOR & LIVE LUA SCRIPT EDITOR MODELS (TAB 8)
// =============================================================================

public sealed class HeroSaveSlotInfo
{
    public string ProfileFolderName { get; set; } = string.Empty;
    public string ProfileDirectory { get; set; } = string.Empty;
    public int HeroNumber { get; set; } = 1;
    public bool IsAutosave { get; set; }
    public string SlotPrefix { get; set; } = string.Empty;
    public int ComponentFileCount { get; set; }
    public long TotalBytes { get; set; }
    public DateTime LastModifiedLocal { get; set; }
    public bool HasHeroSave { get; set; }
    public bool HasMainSave { get; set; }
    public bool HasChecksumSave { get; set; }
    public bool HasFailquestRecovery { get; set; }
    public bool IsGfwlEncrypted { get; set; }
    public bool HasZlibHeader { get; set; }
    public string IntegritySummary { get; set; } = string.Empty;
    public List<string> ComponentFiles { get; set; } = new();

    public string SlotKindLabel => IsAutosave ? "Autosave" : "Manual Save";

    public string EncryptionLabel => IsGfwlEncrypted
        ? "Official GFWL Protected"
        : HasZlibHeader ? "Unencrypted / XLLN Zlib" : "Unencrypted Binary";

    public string DisplayLabel
    {
        get
        {
            string fq = HasFailquestRecovery ? "  |  Failquest Recovery ✓" : string.Empty;
            string ok = HasHeroSave && HasMainSave && HasChecksumSave ? "Complete ✓" : "Incomplete ⚠";
            return $"Hero {HeroNumber} ({SlotKindLabel})  •  {ok}  •  {EncryptionLabel}  •  {ComponentFileCount} files ({ShellHelper.FormatBytes(TotalBytes)})  •  {LastModifiedLocal:yyyy-MM-dd HH:mm}{fq}";
        }
    }

    public override string ToString() => DisplayLabel;
}

public sealed class ScriptInjectorStatus
{
    public bool HasScriptInjectorBnkInDlc { get; set; }
    public bool IsScriptInjectorRegisteredInXmb { get; set; }
    public bool HasScriptFilesInGame { get; set; }
    public bool HasManifestEntries { get; set; }
    public bool HasMyModFolder { get; set; }
    public bool HasActiveScript01 { get; set; }
    public bool HasActiveScript02 { get; set; }
    public string Script01Path { get; set; } = string.Empty;
    public string Script02Path { get; set; } = string.Empty;
    public string DirManifestPath { get; set; } = string.Empty;
    public string ActiveScript01Preview { get; set; } = string.Empty;
    public bool IsFullyArmed =>
        HasScriptInjectorBnkInDlc
        && IsScriptInjectorRegisteredInXmb
        && HasManifestEntries
        && HasMyModFolder;
    public string Summary { get; set; } = "Script Injector not configured yet.";
}

public sealed class FableLuaCatalogItem
{
    public string Category { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ObjectId { get; init; } = string.Empty;
    public string CommandKind { get; init; } = "Inventory";

    public string DisplayLabel => $"[{Category}] {DisplayName}  ({ObjectId})";
    public override string ToString() => DisplayLabel;
}

public sealed class XuidLookupResult
{
    public bool Success { get; init; }
    public string Gamertag { get; init; } = string.Empty;
    public string HexXuid { get; init; } = string.Empty;
    public string DecimalXuid { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
}

public sealed class DlcStatus
{
    public string TargetDirectory { get; set; } = AppMetadata.GetTargetDlcDirectory();
    public string ContentDirectory { get; set; } = AppMetadata.GetTargetDlcContentDirectory();
    public bool TargetDirectoryExists { get; set; }

    public bool HasInquisitorPack { get; set; }
    public bool HasUnderstonePack { get; set; }
    public bool HasTraitorsKeepPack { get; set; }

    public bool HasUniversalLic { get; set; }
    public bool HasUserXuidLic { get; set; }
    public List<string> DetectedUserLicFiles { get; set; } = new();
    public bool MatchesConfiguredXuid { get; set; }
    public int TotalLicenseFoldersScanned { get; set; }
    public int TotalUserLicFilesMatched { get; set; }

    public bool HasDlc2PaidDat { get; set; }
    public bool IsDlc2PaidPatched { get; set; }
    public int TotalBnkDatFiles { get; set; }
    public int PatchedBnkDatFiles { get; set; }
    public bool AllBnkDatPatched => TotalBnkDatFiles > 0 && PatchedBnkDatFiles == TotalBnkDatFiles;
    public bool HasUpdatedXmb { get; set; }
    public int DuplicateXmbPackageCount { get; set; }

    public bool HasCoinGolfWeapons { get; set; }
    public bool IsCoinGolfRegisteredInXmb { get; set; }
    public bool IsCoinGolfPhase2Available { get; set; }
    public bool IsCoinGolfFinalized { get; set; }

    public bool HasTraitorsKeepFixes { get; set; }
    public bool IsTkFixesRegisteredInXmb { get; set; }

    public bool HasScriptInjector { get; set; }
    public bool IsScriptInjectorRegisteredInXmb { get; set; }

    public bool AllCorePacksPresent => HasInquisitorPack && HasUnderstonePack && HasTraitorsKeepPack;

    public bool AllPatchedAndReady =>
        AllCorePacksPresent
        && HasUniversalLic
        && HasUserXuidLic
        && MatchesConfiguredXuid
        && HasDlc2PaidDat
        && IsDlc2PaidPatched
        && AllBnkDatPatched
        && HasUpdatedXmb
        && DuplicateXmbPackageCount == 0;

    public bool AllUnifiedDlcAndExtrasReady =>
        AllPatchedAndReady
        && HasCoinGolfWeapons
        && IsCoinGolfRegisteredInXmb
        && HasTraitorsKeepFixes
        && IsTkFixesRegisteredInXmb;

    public string Summary { get; set; } = string.Empty;
}

public sealed class DlcInstallRequest
{
    public string UserHexXuid { get; set; } = string.Empty;
    public List<string> AdditionalHexXuids { get; set; } = new();
    public string? ManualInquisitorCab { get; set; }
    public string? ManualUnderstoneCab { get; set; }
    public string? ManualTraitorsKeepCab { get; set; }
    public string? ManualTkLicensesPath { get; set; }
    public string? ManualXmbPath { get; set; }
    public string? ManualCoinGolfPath { get; set; }
    public string? ManualTkFixesPath { get; set; }
    public bool ForceRedownload { get; set; }
}

// =============================================================================
// GRAPHICS, DISPLAY, VIDEOOPTIONS.XML, ENGINE VISUAL FIXES, DXVK & RESHADE MODELS
// =============================================================================

public sealed class DisplayResolutionOption
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int MaxRefreshHz { get; init; }

    public string DisplayLabel => $"{Width} × {Height}  (up to {MaxRefreshHz} Hz)";

    public override string ToString() => DisplayLabel;
}

public sealed class MonitorAndGpuInfo
{
    public string GpuName { get; set; } = "Unknown Display Adapter";
    public string GpuVendor { get; set; } = "Other";
    public int CurrentWidth { get; set; } = 1920;
    public int CurrentHeight { get; set; } = 1080;
    public int CurrentRefreshHz { get; set; } = 60;
    public int MaxRefreshHz { get; set; } = 60;
    public List<DisplayResolutionOption> SupportedResolutions { get; set; } = new();

    public int RecommendedVrrFpsCap => MaxRefreshHz >= 65 ? Math.Max(60, MaxRefreshHz - 3) : 60;
}

public sealed class VideoOptionSettingItem : INotifyPropertyChanged
{
    private string _rawValue = string.Empty;
    private int _intValue;
    private bool _boolValue;
    private double _floatValue;

    public string XmlKey { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ValueType { get; init; } = "int";
    public int MinInt { get; init; } = 0;
    public int MaxInt { get; init; } = 4;
    public string Description { get; init; } = string.Empty;

    public bool IsBool => ValueType.Equals("bool", StringComparison.OrdinalIgnoreCase);
    public bool IsInt => ValueType.Equals("int", StringComparison.OrdinalIgnoreCase);
    public bool IsFloatOrString => !IsBool && !IsInt;

    public string RawValue
    {
        get => _rawValue;
        set
        {
            if (_rawValue == value) return;
            _rawValue = value;
            OnPropertyChanged();
        }
    }

    public int IntValue
    {
        get => _intValue;
        set
        {
            if (_intValue == value) return;
            _intValue = value;
            _rawValue = value.ToString();
            OnPropertyChanged();
            OnPropertyChanged(nameof(RawValue));
        }
    }

    public bool BoolValue
    {
        get => _boolValue;
        set
        {
            if (_boolValue == value) return;
            _boolValue = value;
            _rawValue = value ? "True" : "False";
            OnPropertyChanged();
            OnPropertyChanged(nameof(RawValue));
        }
    }

    public double FloatValue
    {
        get => _floatValue;
        set
        {
            if (Math.Abs(_floatValue - value) < 0.0001) return;
            _floatValue = value;
            _rawValue = value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            OnPropertyChanged();
            OnPropertyChanged(nameof(RawValue));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
}

public sealed class VideoOptionsConfig
{
    public string FilePath { get; set; } = AppMetadata.GetVideoOptionsXmlPath();
    public bool FileExists { get; set; }
    public bool IsReadOnly { get; set; }
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public bool Fullscreen { get; set; } = false;
    public bool VSync { get; set; } = false;
    public List<VideoOptionSettingItem> DynamicSettings { get; set; } = new();
    public Dictionary<string, (string TypeAttr, string RawValue)> PreservedMetadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class EngineVisualFixesConfig
{
    public string FilePath { get; set; } = string.Empty;
    public bool FileExists { get; set; }
    public bool HasOriginalBackup { get; set; }

    public bool RemoveFresnelOutline { get; set; }
    public bool DisableTemporalAA { get; set; }
    public bool DisableDepthOfField { get; set; }
    public bool DisableSaturationMask { get; set; }
    public bool DisableMotionBlurPass { get; set; }
    public bool DisableRadialBlur { get; set; }
    public bool DisableBloomPass { get; set; }
    public bool DisableSsaa { get; set; }
    public bool BoostDistantHillsAndLod { get; set; }

    public int ActiveFixCount =>
        (RemoveFresnelOutline ? 1 : 0)
        + (DisableTemporalAA ? 1 : 0)
        + (DisableDepthOfField ? 1 : 0)
        + (DisableSaturationMask ? 1 : 0)
        + (DisableMotionBlurPass ? 1 : 0)
        + (DisableRadialBlur ? 1 : 0)
        + (DisableBloomPass ? 1 : 0)
        + (DisableSsaa ? 1 : 0)
        + (BoostDistantHillsAndLod ? 1 : 0);

    public string Summary { get; set; } = "Vanilla Fable III engine shaders (no custom VideoOptionsConfig.xml overrides).";
}

public sealed class DxvkFidelityOptions
{
    public bool ForceAnisotropy16x { get; set; } = true;
    public bool SharpTerrainLodBias { get; set; } = false;
    public bool AntiFlickerPipeline { get; set; } = true;
    public bool StrictFloatEmulation { get; set; } = false;
}

public sealed class DxvkStatus
{
    public bool IsInstalled { get; set; }
    public bool IsReShadeD3d9Instead { get; set; }
    public string DllPath { get; set; } = string.Empty;
    public string ConfigPath { get; set; } = string.Empty;
    public bool HasConfig { get; set; }
    public int ConfiguredMaxFps { get; set; }
    public int ConfiguredPresentInterval { get; set; } = 0;
    public bool ConfiguredHud { get; set; }
    public bool ConfiguredHudFps { get; set; }
    public bool ConfiguredHudFrametimes { get; set; }
    public bool ConfiguredHudApi { get; set; }
    public int ConfiguredAnisotropy { get; set; } = 0;
    public bool ConfiguredSharpLodBias { get; set; }
    public bool ConfiguredAntiFlickerGpl { get; set; }
    public bool ConfiguredStrictFloat { get; set; }
    public string Summary { get; set; } = "DXVK not installed (using native Windows DirectX 9)";
}

public sealed class ReShadeStatus
{
    public bool IsInstalled { get; set; }
    public ReShadeInstallMode InstallMode { get; set; } = ReShadeInstallMode.NotInstalled;
    public string Version { get; set; } = string.Empty;
    public int InstalledShaderCount { get; set; }
    public string ActivePresetName { get; set; } = string.Empty;
    public string ActivePresetPath { get; set; } = string.Empty;
    public bool IsVulkanLayerRegistered { get; set; }
    public bool IsAppAllowListed { get; set; }
    public bool HasReShadeIni { get; set; }
    public string Summary { get; set; } = "ReShade Visual Filters not installed (100% optional & online-safe).";
}

// =============================================================================
// NATIVE GFWL VOICE DIAGNOSTICS & AUTOMATIC MULTI-PEER CO-OP VOICE MODELS
// =============================================================================

public sealed class AudioDeviceInfo
{
    public int DeviceIndex { get; init; } = -1;
    public string Name { get; init; } = string.Empty;
    public bool IsVirtualMixer { get; init; }

    public string DisplayLabel => DeviceIndex < 0
        ? Name
        : IsVirtualMixer ? $"{Name}  [Virtual Mixer]" : Name;

    public override string ToString() => DisplayLabel;
}

public sealed class NativeVoiceDiagnosticStatus
{
    public bool MicPrivacyGlobalAllowed { get; set; }
    public bool MicPrivacyDesktopAppsAllowed { get; set; }
    public bool HasXboxLiveFirewallRules { get; set; }
    public int InputDeviceCount { get; set; }
    public int OutputDeviceCount { get; set; }
    public List<string> DetectedVirtualMixers { get; set; } = new();
    public List<AudioDeviceInfo> InputDevices { get; set; } = new();
    public List<AudioDeviceInfo> OutputDevices { get; set; } = new();
    public bool AllNativeChecksPassing =>
        MicPrivacyGlobalAllowed && MicPrivacyDesktopAppsAllowed && HasXboxLiveFirewallRules && InputDeviceCount > 0;
    public string Summary { get; set; } = "Scanning Windows audio & GFWL voice settings...";
}

public sealed class CoopVoiceSessionState
{
    public bool IsActive { get; init; }
    public bool IsAutoMode { get; init; }
    public bool IsMicTestMode { get; init; }
    public int LocalPort { get; init; }
    public int ConnectedPeerCount { get; init; }
    public string PeerSummary { get; init; } = string.Empty;
    public bool IsGfwlEtwWatcherActive { get; init; }
    public bool IsUpnpMapped { get; init; }
    public bool IsMuted { get; init; }
    public bool IsTransmitting { get; init; }
    public long PacketsSent { get; init; }
    public long PacketsReceived { get; init; }
    public string StatusText { get; init; } = "Stopped (Standby)";
}

// =============================================================================
// LEGACY / OFFLINE GFWL & MULTI-PC LAN / WI-FI / RADMIN VPN (XLIVELESSNESS) MODELS
// =============================================================================

public sealed class LanNetworkAdapterInfo
{
    public string AdapterGuid { get; init; } = string.Empty;
    public string AdapterName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string IpAddress { get; init; } = string.Empty;
    public string SubnetMask { get; init; } = string.Empty;
    public string BroadcastAddress { get; init; } = string.Empty;
    public bool IsRadminVpn { get; init; }
    public bool IsVirtualVpn { get; init; }

    public string DisplayLabel
    {
        get
        {
            string tag = IsRadminVpn ? "[RADMIN VPN] " : IsVirtualVpn ? "[VPN] " : "[LAN/Wi-Fi] ";
            return $"{tag}{AdapterName} — IP: {IpAddress} (Broadcast: {BroadcastAddress})";
        }
    }

    public override string ToString() => DisplayLabel;
}

public sealed class LanLegacyStatus
{
    public bool IsXllnInstalled { get; set; }
    public string XllnDllPath { get; set; } = string.Empty;
    public string XllnVersion { get; set; } = string.Empty;
    public bool HasXllnConfig { get; set; }
    public string XllnConfigPath { get; set; } = AppMetadata.GetXllnConfigFilePath();
    public string ConfiguredProfileName { get; set; } = string.Empty;
    public string ConfiguredBroadcast { get; set; } = string.Empty;
    public int ConfiguredBasePort { get; set; } = 39000;
    public int ConfiguredFpsLimit { get; set; } = 60;
    public bool ConfiguredAutoLogin { get; set; }
    public bool HasLanFirewallRules { get; set; }
    public string Summary { get; set; } = "Official GFWL Online Mode active (XLiveLessNess LAN layer is inactive).";
}

public sealed class LanLegacySetupRequest
{
    public bool ConfirmedOwnershipAndRisk { get; set; }
    public string LocalProfileName { get; set; } = string.Empty;
    public string LocalHexXuid { get; set; } = string.Empty;
    public LanNetworkMode NetworkMode { get; set; } = LanNetworkMode.LocalLanWifi;
    public string BroadcastAddress { get; set; } = string.Empty;
    public int BasePort { get; set; } = 39000;
    public bool EnableVoiceChat { get; set; } = true;
    public string SelectedAdapterName { get; set; } = string.Empty;
    public string SelectedAdapterGuid { get; set; } = string.Empty;
    public string VoiceInputDeviceName { get; set; } = string.Empty;
    public string VoiceOutputDeviceName { get; set; } = string.Empty;
    public string? ManualXllnPath { get; set; }
    public bool ForceRedownload { get; set; }
}

public sealed class OperationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;

    public static OperationResult Ok(string message, string detail = "") =>
        new() { Success = true, Message = message, Detail = detail };

    public static OperationResult Fail(string message, string detail = "") =>
        new() { Success = false, Message = message, Detail = detail };
}