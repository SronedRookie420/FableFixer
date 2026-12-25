using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace FableFixer;

/// <summary>
/// Handles Fable III installation auto-detection, fake/blocking xlive.dll vs intentional
/// open-source XLiveLessNess (XLLN) detection &amp; quarantine, Windows 7 + Admin Compatibility flags,
/// Official GFWL Online service wake (wlidsvc, XblAuthManager, iphlpsvc via pipe-safe sc.exe),
/// Windows Firewall multiplayer rules (with instant Registry lookup &amp; pipe-safe netsh execution),
/// DirectX/VC++ checks, optional 4GB Large Address Aware (LAA) PE patching, and safe launching.
/// </summary>
public sealed class GameDetectionAndSystemService
{
    public const string XllnMarkerFileName = ".fablefixer_xlln_active";

    private const string AppCompatLayersSubKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    private const string FirewallRulesSubKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
    private const ushort ImageFileMachineI386 = 0x014C;
    private const ushort ImageFileLargeAddressAware = 0x0020;

    private static readonly (string Name, string DisplayName)[] GfwlOnlineServices =
    [
        ("wlidsvc", "Windows Live ID Sign-in Assistant"),
        ("XblAuthManager", "Xbox Live Auth Manager"),
        ("iphlpsvc", "IP Helper")
    ];

    private readonly LogService _log;

    public GameDetectionAndSystemService(LogService log)
    {
        _log = log;
    }

    // =========================================================================
    // 1. GAME INSTALLATION DETECTION
    // =========================================================================

    public Task<GameInstallInfo> DetectInstallationAsync(string? preferredDirectory = null)
    {
        return Task.Run(() => DetectInstallation(preferredDirectory));
    }

    public GameInstallInfo DetectInstallation(string? preferredDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredDirectory))
        {
            GameInstallInfo saved = InspectDirectory(preferredDirectory, "Saved Configuration");
            if (saved.IsDetected)
                return saved;
        }

        foreach (string steamLib in GetSteamLibraryFolders())
        {
            string? manifestDir = TryReadSteamAppInstallDir(steamLib, AppMetadata.Fable3SteamAppId);
            if (!string.IsNullOrWhiteSpace(manifestDir))
            {
                string fullManifestPath = Path.Combine(steamLib, "steamapps", "common", manifestDir);
                GameInstallInfo fromManifest = InspectDirectory(fullManifestPath, "Steam Manifest (AppID 105400)");
                if (fromManifest.IsDetected)
                    return fromManifest;
            }

            foreach (string folderName in new[] { "Fable 3", "Fable III", "Fable3" })
            {
                string candidate = Path.Combine(steamLib, "steamapps", "common", folderName);
                GameInstallInfo found = InspectDirectory(candidate, "Steam Library Scan");
                if (found.IsDetected)
                    return found;
            }
        }

        foreach (string regDir in GetRegistryCandidateFolders())
        {
            GameInstallInfo found = InspectDirectory(regDir, "Windows Registry");
            if (found.IsDetected)
                return found;
        }

        foreach (string commonDir in GetCommonPathCandidates())
        {
            GameInstallInfo found = InspectDirectory(commonDir, "Common Drive Path Scan");
            if (found.IsDetected)
                return found;
        }

        return new GameInstallInfo
        {
            IsDetected = false,
            DetectionSource = "Not automatically detected — click 'Browse Folder' to select your Fable III directory."
        };
    }

    public GameInstallInfo InspectDirectory(string? directoryPath, string source = "Manual Selection")
    {
        GameInstallInfo info = new() { DetectionSource = source };
        if (string.IsNullOrWhiteSpace(directoryPath))
            return info;

        string normalized;
        try
        {
            normalized = Path.GetFullPath(directoryPath.Trim().Trim('"'));
        }
        catch
        {
            return info;
        }

        if (!Directory.Exists(normalized))
            return info;

        string fable3Exe = Path.Combine(normalized, "Fable3.exe");
        string launcherExe = Path.Combine(normalized, "FableLauncher.exe");

        if (!File.Exists(fable3Exe) && !File.Exists(launcherExe))
        {
            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(normalized))
                {
                    string subFable3 = Path.Combine(subDir, "Fable3.exe");
                    string subLauncher = Path.Combine(subDir, "FableLauncher.exe");
                    if (File.Exists(subFable3) || File.Exists(subLauncher))
                    {
                        normalized = subDir;
                        fable3Exe = subFable3;
                        launcherExe = subLauncher;
                        break;
                    }
                }
            }
            catch { }
        }

        if (!File.Exists(fable3Exe) && !File.Exists(launcherExe))
            return info;

        info.IsDetected = true;
        info.GameDirectory = normalized;
        info.Fable3ExePath = File.Exists(fable3Exe) ? fable3Exe : string.Empty;
        info.FableLauncherExePath = File.Exists(launcherExe) ? launcherExe : string.Empty;
        info.VideoOptionsAppletPath = FindVideoOptionsApplet(normalized);

        bool hasSteamMarkers =
            normalized.Contains("steamapps", StringComparison.OrdinalIgnoreCase)
            || File.Exists(Path.Combine(normalized, "steam_api.dll"))
            || File.Exists(Path.Combine(normalized, "installscript.vdf"));

        bool hasRetailMarkers =
            normalized.Contains("Microsoft Games", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("Lionhead Studios", StringComparison.OrdinalIgnoreCase);

        info.DetectedEditionHint = hasSteamMarkers
            ? GameEdition.Steam
            : hasRetailMarkers ? GameEdition.RetailDisc : GameEdition.OtherCustom;

        string localXlive = Path.Combine(normalized, "xlive.dll");
        string quarantinedXlive = Path.Combine(normalized, "xlive.dll.fablefixer.disabled");
        if (File.Exists(localXlive))
        {
            if (IsXllnDll(localXlive, out string xllnVer))
            {
                info.HasXllnDll = true;
                info.XllnVersion = xllnVer;
                info.HasFakeXliveDll = false;
                info.FakeXliveDllPath = string.Empty;
            }
            else
            {
                info.HasXllnDll = false;
                info.HasFakeXliveDll = true;
                info.FakeXliveDllPath = localXlive;
            }
        }

        info.HasQuarantinedXliveDll = File.Exists(quarantinedXlive);
        info.QuarantinedXliveDllPath = info.HasQuarantinedXliveDll ? quarantinedXlive : string.Empty;

        return info;
    }

    public static bool IsXllnDll(string dllPath, out string detectedVersion)
    {
        detectedVersion = string.Empty;
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            return false;

        try
        {
            FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(dllPath);
            string combined = $"{fvi.ProductName} {fvi.FileDescription} {fvi.CompanyName} {fvi.InternalName} {fvi.LegalCopyright}";
            string ver = !string.IsNullOrWhiteSpace(fvi.ProductVersion)
                ? fvi.ProductVersion.Trim()
                : fvi.FileVersion?.Trim() ?? string.Empty;

            if (combined.Contains("XLiveLessNess", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("GlitchyScripts", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("XLLN", StringComparison.OrdinalIgnoreCase))
            {
                detectedVersion = string.IsNullOrWhiteSpace(ver) ? "Installed" : $"v{ver}";
                return true;
            }

            string? dir = Path.GetDirectoryName(dllPath);
            if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, XllnMarkerFileName)))
            {
                detectedVersion = string.IsNullOrWhiteSpace(ver) ? "Active" : $"v{ver}";
                return true;
            }
        }
        catch { }

        return false;
    }

    private static string FindVideoOptionsApplet(string gameDir)
    {
        string[] directCandidates =
        [
            Path.Combine(gameDir, "PCVideoOptionsApplet", "PCVideoOptionsApplet.exe"),
            Path.Combine(gameDir, "PCVideoOptionsApplet.exe"),
            Path.Combine(gameDir, "VideoOptions", "PCVideoOptionsApplet.exe")
        ];

        foreach (string path in directCandidates)
        {
            if (File.Exists(path))
                return path;
        }

        try
        {
            string? found = Directory
                .EnumerateFiles(gameDir, "PCVideoOptionsApplet.exe", SearchOption.AllDirectories)
                .FirstOrDefault();
            return found ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static IEnumerable<string> GetSteamLibraryFolders()
    {
        HashSet<string> libraries = new(StringComparer.OrdinalIgnoreCase);
        List<string> steamRoots = new();

        TryAddSteamRootFromRegistry(RegistryHive.CurrentUser, RegistryView.Default, @"Software\Valve\Steam", "SteamPath", steamRoots);
        TryAddSteamRootFromRegistry(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", "InstallPath", steamRoots);
        TryAddSteamRootFromRegistry(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Valve\Steam", "InstallPath", steamRoots);

        steamRoots.Add(@"C:\Program Files (x86)\Steam");
        steamRoots.Add(@"C:\Program Files\Steam");

        foreach (string root in steamRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            libraries.Add(root);

            string vdfPath = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdfPath))
                continue;

            try
            {
                string content = File.ReadAllText(vdfPath);
                foreach (Match m in Regex.Matches(content, "\"(?:path|\\d+)\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase))
                {
                    string raw = m.Groups[1].Value.Replace(@"\\", @"\").Trim();
                    if (raw.Length >= 3 && raw[1] == ':' && Directory.Exists(raw))
                        libraries.Add(raw);
                }
            }
            catch { }
        }

        return libraries;
    }

    private static void TryAddSteamRootFromRegistry(RegistryHive hive, RegistryView view, string subKey, string valueName, List<string> results)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? key = baseKey.OpenSubKey(subKey);
            string? val = key?.GetValue(valueName)?.ToString();
            if (!string.IsNullOrWhiteSpace(val))
                results.Add(val.Replace('/', '\\'));
        }
        catch { }
    }

    private static string? TryReadSteamAppInstallDir(string steamLibrary, string appId)
    {
        string acfPath = Path.Combine(steamLibrary, "steamapps", $"appmanifest_{appId}.acf");
        if (!File.Exists(acfPath))
            return null;

        try
        {
            string text = File.ReadAllText(acfPath);
            Match m = Regex.Match(text, "\"installdir\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> GetRegistryCandidateFolders()
    {
        HashSet<string> candidates = new(StringComparer.OrdinalIgnoreCase);

        (RegistryHive Hive, RegistryView View, string Path)[] uninstallRoots =
        [
            (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.CurrentUser, RegistryView.Default, @"Software\Microsoft\Windows\CurrentVersion\Uninstall")
        ];

        foreach (var (hive, view, rootPath) in uninstallRoots)
        {
            try
            {
                using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
                using RegistryKey? uninstall = baseKey.OpenSubKey(rootPath);
                if (uninstall == null) continue;

                foreach (string subName in uninstall.GetSubKeyNames())
                {
                    using RegistryKey? appKey = uninstall.OpenSubKey(subName);
                    if (appKey == null) continue;

                    string displayName = appKey.GetValue("DisplayName")?.ToString() ?? string.Empty;
                    bool isFable3 =
                        subName.Equals($"Steam App {AppMetadata.Fable3SteamAppId}", StringComparison.OrdinalIgnoreCase)
                        || displayName.Contains("Fable III", StringComparison.OrdinalIgnoreCase)
                        || displayName.Contains("Fable 3", StringComparison.OrdinalIgnoreCase);

                    if (!isFable3) continue;

                    string? installLoc = appKey.GetValue("InstallLocation")?.ToString();
                    if (!string.IsNullOrWhiteSpace(installLoc))
                        candidates.Add(installLoc.Trim().Trim('"'));

                    string? displayIcon = appKey.GetValue("DisplayIcon")?.ToString();
                    if (!string.IsNullOrWhiteSpace(displayIcon))
                    {
                        string cleanIcon = displayIcon.Split(',')[0].Trim().Trim('"');
                        string? iconDir = Path.GetDirectoryName(cleanIcon);
                        if (!string.IsNullOrWhiteSpace(iconDir))
                            candidates.Add(iconDir);
                    }
                }
            }
            catch { }
        }

        string[] directKeys = [@"SOFTWARE\Lionhead Studios\Fable III", @"SOFTWARE\Microsoft\Games\Fable III"];
        foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            foreach (string keyPath in directKeys)
            {
                try
                {
                    using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using RegistryKey? k = baseKey.OpenSubKey(keyPath);
                    if (k == null) continue;

                    foreach (string valName in new[] { "InstallDir", "InstallPath", "Path" })
                    {
                        string? val = k.GetValue(valName)?.ToString();
                        if (!string.IsNullOrWhiteSpace(val))
                            candidates.Add(val.Trim().Trim('"'));
                    }
                }
                catch { }
            }
        }

        return candidates;
    }

    private static IEnumerable<string> GetCommonPathCandidates()
    {
        List<string> results = new();
        string[] relativeFolders =
        [
            @"Program Files (x86)\Steam\steamapps\common\Fable 3",
            @"Program Files (x86)\Steam\steamapps\common\Fable III",
            @"Program Files (x86)\Microsoft Games\Fable III",
            @"Program Files\Microsoft Games\Fable III",
            @"Program Files (x86)\Lionhead Studios\Fable III",
            @"SteamLibrary\steamapps\common\Fable 3",
            @"SteamLibrary\steamapps\common\Fable III",
            @"Steam\steamapps\common\Fable 3",
            @"Games\Fable 3",
            @"Games\Fable III"
        ];

        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                foreach (string rel in relativeFolders)
                    results.Add(Path.Combine(drive.RootDirectory.FullName, rel));
            }
        }
        catch { }

        return results;
    }

    // =========================================================================
    // 2. FAKE / BLOCKING XLIVE.DLL QUARANTINE
    // =========================================================================

    public Task<OperationResult> QuarantineFakeXliveAsync(GameInstallInfo info)
    {
        return Task.Run(() =>
        {
            if (!info.IsDetected) return OperationResult.Fail("Fable III installation folder is not selected.");
            if (IsGameProcessRunning()) return OperationResult.Fail("Please close Fable III / FableLauncher before quarantining xlive.dll.");

            string xlivePath = Path.Combine(info.GameDirectory, "xlive.dll");
            if (!File.Exists(xlivePath)) return OperationResult.Ok("No local fake xlive.dll found in the game directory.");

            try
            {
                string disabledDll = Path.Combine(info.GameDirectory, "xlive.dll.fablefixer.disabled");
                File.Move(xlivePath, disabledDll, overwrite: true);
                _log.Success($"Quarantined blocking xlive.dll -> {Path.GetFileName(disabledDll)}");

                string xliveIni = Path.Combine(info.GameDirectory, "xlive.ini");
                if (File.Exists(xliveIni))
                {
                    string disabledIni = Path.Combine(info.GameDirectory, "xlive.ini.fablefixer.disabled");
                    File.Move(xliveIni, disabledIni, overwrite: true);
                }

                string marker = Path.Combine(info.GameDirectory, XllnMarkerFileName);
                if (File.Exists(marker)) File.Delete(marker);

                return OperationResult.Ok("Fake xlive.dll quarantined! Real Games for Windows LIVE can now load for online co-op.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed to quarantine local xlive.dll", ex);
                return OperationResult.Fail($"Could not rename xlive.dll: {ex.Message}");
            }
        });
    }

    public Task<OperationResult> RestoreFakeXliveAsync(GameInstallInfo info)
    {
        return Task.Run(() =>
        {
            if (!info.IsDetected) return OperationResult.Fail("Fable III installation folder is not selected.");
            if (IsGameProcessRunning()) return OperationResult.Fail("Please close Fable III before restoring xlive.dll.");

            string disabledDll = Path.Combine(info.GameDirectory, "xlive.dll.fablefixer.disabled");
            if (!File.Exists(disabledDll)) return OperationResult.Fail("No quarantined xlive.dll backup was found.");

            try
            {
                File.Move(disabledDll, Path.Combine(info.GameDirectory, "xlive.dll"), overwrite: true);
                string disabledIni = Path.Combine(info.GameDirectory, "xlive.ini.fablefixer.disabled");
                if (File.Exists(disabledIni))
                    File.Move(disabledIni, Path.Combine(info.GameDirectory, "xlive.ini"), overwrite: true);

                _log.Warn("Restored local xlive.dll (Note: offline xlive.dll blocks official Xbox Live online co-op).");
                return OperationResult.Ok("Restored quarantined xlive.dll.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed to restore xlive.dll", ex);
                return OperationResult.Fail($"Could not restore xlive.dll: {ex.Message}");
            }
        });
    }

    // =========================================================================
    // 3. OFFICIAL GFWL ONLINE SERVICE WAKE (COLD-BOOT SIGN-IN RELIABILITY)
    // =========================================================================

    /// <summary>
    /// Ensures Windows Live ID Sign-in Assistant (wlidsvc), Xbox Live Auth Manager (XblAuthManager),
    /// and IP Helper (iphlpsvc) are enabled (Manual if Disabled) and started via pipe-safe sc.exe.
    /// Prevents Windows 11 cold-boot "The LIVE service may be unavailable" hangs.
    /// </summary>
    public Task<OperationResult> EnsureGfwlOnlineServicesRunningAsync()
    {
        return Task.Run(() =>
        {
            List<string> ready = new();
            List<string> notes = new();

            foreach (var (svcName, displayName) in GfwlOnlineServices)
            {
                try
                {
                    var (qExit, qOut) = RunSc($"query \"{svcName}\"");
                    if (qExit != 0 && (qOut.Contains("1060", StringComparison.OrdinalIgnoreCase)
                                       || qOut.Contains("does not exist", StringComparison.OrdinalIgnoreCase)))
                    {
                        notes.Add($"{svcName}: not present on this Windows build");
                        continue;
                    }

                    if (qOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
                    {
                        ready.Add(svcName);
                        continue;
                    }

                    var (_, qcOut) = RunSc($"qc \"{svcName}\"");
                    if (qcOut.Contains("DISABLED", StringComparison.OrdinalIgnoreCase))
                    {
                        var (cfgExit, _) = RunSc($"config \"{svcName}\" start= demand");
                        if (cfgExit == 0)
                            _log.Info($"Changed service '{svcName}' ({displayName}) from Disabled -> Manual.");
                    }

                    var (startExit, startOut) = RunSc($"start \"{svcName}\"");
                    if (startExit == 0
                        || startOut.Contains("1056", StringComparison.OrdinalIgnoreCase) // already running
                        || startOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)
                        || startOut.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase))
                    {
                        // Give Windows up to ~2.5s to transition cleanly from START_PENDING -> RUNNING
                        bool isRunning = startOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
                        for (int attempt = 0; !isRunning && attempt < 5; attempt++)
                        {
                            Thread.Sleep(500);
                            var (_, pollOut) = RunSc($"query \"{svcName}\"");
                            if (pollOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
                                isRunning = true;
                        }

                        ready.Add(isRunning ? svcName : $"{svcName} (starting)");
                    }
                    else
                    {
                        notes.Add($"{svcName} ({displayName}): exit {startExit}");
                    }
                }
                catch (Exception ex)
                {
                    notes.Add($"{svcName}: {ex.Message}");
                }
            }

            if (ready.Count > 0)
                _log.Success($"Official GFWL auth services ready: {string.Join(", ", ready)}.");

            if (notes.Count > 0)
                _log.Warn($"GFWL service wake note: {string.Join(" | ", notes)}");

            if (ready.Count == 0 && notes.Count > 0)
                return OperationResult.Fail($"Could not start Official GFWL services: {string.Join("; ", notes)}");

            string summary = ready.Count > 0
                ? $"GFWL services ready: {string.Join(", ", ready)}."
                : "No GFWL auth services needed adjustment.";
            return OperationResult.Ok(summary, notes.Count > 0 ? string.Join("\n", notes) : null);
        });
    }

    // =========================================================================
    // 4. SYSTEM PREREQUISITES, COMPATIBILITY FLAGS, FIREWALL & LAA STATUS
    // =========================================================================

    public Task<SystemPrereqStatus> InspectSystemStatusAsync(GameInstallInfo info) => Task.Run(() => InspectSystemStatus(info));

    public SystemPrereqStatus InspectSystemStatus(GameInstallInfo info)
    {
        SystemPrereqStatus status = new()
        {
            HasDirectX9Runtime = CheckDirectX9Runtime(),
            HasVcRedistX86 = CheckVcRedistX86(),
            FirewallRulesConfigured = CheckFirewallRuleExists("FableFixer - Fable III Game (In)")
        };

        if (info.HasFable3Exe)
        {
            status.CompatFlagsFable3Ok = CheckCompatibilityFlag(info.Fable3ExePath);
            status.IsLaaPatched = CheckIsLargeAddressAware(info.Fable3ExePath);
            status.HasLaaBackup = File.Exists(info.Fable3ExePath + ".laa.bak");
        }

        if (info.HasFableLauncherExe)
            status.CompatFlagsLauncherOk = CheckCompatibilityFlag(info.FableLauncherExePath);
        else if (info.HasFable3Exe)
            status.CompatFlagsLauncherOk = true;

        List<string> notes = new();
        notes.Add(status.CompatFlagsAllOk ? "Win7+Admin OK" : "Compat Flags Missing");
        notes.Add(status.FirewallRulesConfigured ? "Firewall OK" : "Firewall Not Set");
        notes.Add(status.IsLaaPatched ? "4GB LAA Active" : "4GB LAA Off");
        if (!status.HasDirectX9Runtime) notes.Add("DX9 Runtime Missing");
        if (!status.HasVcRedistX86) notes.Add("VC++ 2010 x86 Missing");

        status.Summary = string.Join(" | ", notes);
        return status;
    }

    public Task<OperationResult> ApplyCompatibilityFlagsAsync(GameInstallInfo info)
    {
        return Task.Run(() =>
        {
            if (!info.IsDetected) return OperationResult.Fail("Detect or browse for your Fable III folder first.");

            List<string> targets = new();
            if (info.HasFableLauncherExe) targets.Add(info.FableLauncherExePath);
            if (info.HasFable3Exe) targets.Add(info.Fable3ExePath);
            if (targets.Count == 0) return OperationResult.Fail("Neither Fable3.exe nor FableLauncher.exe was found in the selected folder.");

            try
            {
                foreach (string exePath in targets)
                {
                    WriteCompatFlag(RegistryHive.CurrentUser, RegistryView.Default, exePath, AppMetadata.AppCompatLayerValue);
                    try { WriteCompatFlag(RegistryHive.LocalMachine, RegistryView.Registry64, exePath, AppMetadata.AppCompatLayerValue); }
                    catch { }

                    if (CheckCompatibilityFlag(exePath))
                        _log.Success($"Verified Windows 7 + Run as Admin compatibility flag on {Path.GetFileName(exePath)}");
                    else
                        return OperationResult.Fail($"Verification failed after writing compatibility flag for {Path.GetFileName(exePath)}.");
                }

                return OperationResult.Ok("Windows 7 Compatibility Mode & Run as Administrator applied and verified for FableLauncher.exe and Fable3.exe.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed writing Windows Compatibility Registry keys", ex);
                return OperationResult.Fail($"Registry error: {ex.Message}");
            }
        });
    }

    private static void WriteCompatFlag(RegistryHive hive, RegistryView view, string exePath, string value)
    {
        using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
        using RegistryKey key = baseKey.CreateSubKey(AppCompatLayersSubKey, writable: true);
        key.SetValue(exePath, value, RegistryValueKind.String);
    }

    public static bool CheckCompatibilityFlag(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        if (HasRequiredCompatTokens(ReadCompatFlag(RegistryHive.CurrentUser, RegistryView.Default, exePath))) return true;
        return HasRequiredCompatTokens(ReadCompatFlag(RegistryHive.LocalMachine, RegistryView.Registry64, exePath));
    }

    private static string? ReadCompatFlag(RegistryHive hive, RegistryView view, string exePath)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? key = baseKey.OpenSubKey(AppCompatLayersSubKey, writable: false);
            return key?.GetValue(exePath)?.ToString();
        }
        catch { return null; }
    }

    private static bool HasRequiredCompatTokens(string? rawValue) =>
        !string.IsNullOrWhiteSpace(rawValue)
        && rawValue.Contains("WIN7RTM", StringComparison.OrdinalIgnoreCase)
        && rawValue.Contains("RUNASADMIN", StringComparison.OrdinalIgnoreCase);

    // =========================================================================
    // 5. WINDOWS FIREWALL CO-OP RULES (INSTANT REGISTRY CHECK + PIPE-SAFE EXEC)
    // =========================================================================

    public Task<OperationResult> ApplyFirewallRulesAsync(GameInstallInfo info)
    {
        return Task.Run(() =>
        {
            if (!info.IsDetected || !info.HasFable3Exe)
                return OperationResult.Fail("Detect or browse for your Fable III folder first.");

            try
            {
                _log.Info("Configuring Windows Defender Firewall multiplayer rules for Fable III & Xbox Live...");

                AddOrReplaceProgramFirewallRule("FableFixer - Fable III Game (In)", info.Fable3ExePath, "in");
                AddOrReplaceProgramFirewallRule("FableFixer - Fable III Game (Out)", info.Fable3ExePath, "out");

                if (info.HasFableLauncherExe)
                {
                    AddOrReplaceProgramFirewallRule("FableFixer - Fable III Launcher (In)", info.FableLauncherExePath, "in");
                    AddOrReplaceProgramFirewallRule("FableFixer - Fable III Launcher (Out)", info.FableLauncherExePath, "out");
                }

                AddOrReplacePortFirewallRule("FableFixer - Xbox Live GFWL UDP 88", "UDP", "88", "in");
                AddOrReplacePortFirewallRule("FableFixer - Xbox Live GFWL UDP 3074", "UDP", "3074", "in");
                AddOrReplacePortFirewallRule("FableFixer - Xbox Live GFWL TCP 3074", "TCP", "3074", "in");

                _log.Success("Windows Firewall rules added for Fable3.exe, FableLauncher.exe, and Xbox Live ports (UDP 88, TCP/UDP 3074).");
                return OperationResult.Ok("Multiplayer Windows Firewall rules configured.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed configuring Windows Firewall rules", ex);
                return OperationResult.Fail($"Firewall configuration error: {ex.Message}");
            }
        });
    }

    private static void AddOrReplaceProgramFirewallRule(string ruleName, string exePath, string direction)
    {
        RunNetsh($"advfirewall firewall delete rule name=\"{ruleName}\"");
        int exitCode = RunNetsh($"advfirewall firewall add rule name=\"{ruleName}\" dir={direction} action=allow program=\"{exePath}\" enable=yes profile=any");
        if (exitCode != 0) throw new InvalidOperationException($"netsh returned exit code {exitCode} while adding rule '{ruleName}'.");
    }

    private static void AddOrReplacePortFirewallRule(string ruleName, string protocol, string port, string direction)
    {
        RunNetsh($"advfirewall firewall delete rule name=\"{ruleName}\"");
        int exitCode = RunNetsh($"advfirewall firewall add rule name=\"{ruleName}\" dir={direction} action=allow protocol={protocol} localport={port} enable=yes profile=any");
        if (exitCode != 0) throw new InvalidOperationException($"netsh returned exit code {exitCode} while adding port rule '{ruleName}'.");
    }

    /// <summary>
    /// Instant (< 2ms) Registry check of Windows Defender Firewall rules — eliminates spawning slow netsh.exe
    /// child processes during startup &amp; status refreshes!
    /// </summary>
    public static bool CheckFirewallRuleExists(string ruleName)
    {
        if (string.IsNullOrWhiteSpace(ruleName))
            return false;

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(FirewallRulesSubKey, writable: false);
            if (key != null)
            {
                string exactToken = $"Name={ruleName}|";
                string endToken = $"Name={ruleName}";
                foreach (string valueName in key.GetValueNames())
                {
                    if (key.GetValue(valueName) is string raw
                        && (raw.Contains(exactToken, StringComparison.OrdinalIgnoreCase)
                            || raw.EndsWith(endToken, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
                return false;
            }
        }
        catch { }

        // Safe fallback only if registry is inaccessible
        try { return RunNetsh($"advfirewall firewall show rule name=\"{ruleName}\"") == 0; }
        catch { return false; }
    }

    /// <summary>
    /// Executes netsh.exe while asynchronously draining stdout/stderr so the 4 KB pipe buffer can NEVER deadlock.
    /// </summary>
    public static int RunNetsh(string arguments)
    {
        using Process proc = new()
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };

        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, _) => { };
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        if (!proc.WaitForExit(10_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return -1;
        }

        proc.WaitForExit();
        return proc.ExitCode;
    }

    /// <summary>
    /// Executes sc.exe with pipe-safe async stdout/stderr capture and timeout.
    /// </summary>
    private static (int ExitCode, string Output) RunSc(string arguments)
    {
        StringBuilder sb = new();
        object sbLock = new();

        using Process proc = new()
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "sc.exe"),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                lock (sbLock) sb.AppendLine(e.Data);
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                lock (sbLock) sb.AppendLine(e.Data);
            }
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        if (!proc.WaitForExit(10_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, string.Empty);
        }

        proc.WaitForExit();
        lock (sbLock)
            return (proc.ExitCode, sb.ToString());
    }

    // =========================================================================
    // 6. OPTIONAL 4GB / LARGE ADDRESS AWARE (LAA) PE PATCHER FOR Fable3.exe
    // =========================================================================

    public static bool CheckIsLargeAddressAware(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return false;

        try
        {
            using FileStream fs = new(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using BinaryReader br = new(fs);
            if (fs.Length < 0x40 || br.ReadUInt16() != 0x5A4D) return false;
            fs.Seek(0x3C, SeekOrigin.Begin);
            int peOffset = br.ReadInt32();
            if (peOffset < 0 || peOffset + 24 > fs.Length) return false;
            fs.Seek(peOffset, SeekOrigin.Begin);
            if (br.ReadUInt32() != 0x00004550) return false;
            if (br.ReadUInt16() != ImageFileMachineI386) return false;
            fs.Seek(peOffset + 22, SeekOrigin.Begin);
            return (br.ReadUInt16() & ImageFileLargeAddressAware) != 0;
        }
        catch { return false; }
    }

    public Task<OperationResult> ApplyLaaPatchAsync(GameInstallInfo info)
    {
        return Task.Run(() =>
        {
            if (!info.HasFable3Exe) return OperationResult.Fail("Fable3.exe was not found.");
            if (IsGameProcessRunning()) return OperationResult.Fail("Please close Fable III before applying the 4GB LAA patch.");
            if (CheckIsLargeAddressAware(info.Fable3ExePath)) return OperationResult.Ok("Fable3.exe is already 4GB / Large Address Aware.");

            try
            {
                string backupPath = info.Fable3ExePath + ".laa.bak";
                if (!File.Exists(backupPath)) File.Copy(info.Fable3ExePath, backupPath, overwrite: false);

                byte[] bytes = File.ReadAllBytes(info.Fable3ExePath);
                int peOffset = BitConverter.ToInt32(bytes, 0x3C);
                if (peOffset < 0 || peOffset + 0x60 > bytes.Length || BitConverter.ToUInt32(bytes, peOffset) != 0x00004550)
                    return OperationResult.Fail("Invalid PE header in Fable3.exe.");
                if (BitConverter.ToUInt16(bytes, peOffset + 4) != ImageFileMachineI386)
                    return OperationResult.Fail("Fable3.exe is not a 32-bit x86 binary.");

                ushort characteristics = (ushort)(BitConverter.ToUInt16(bytes, peOffset + 22) | ImageFileLargeAddressAware);
                byte[] updated = BitConverter.GetBytes(characteristics);
                bytes[peOffset + 22] = updated[0];
                bytes[peOffset + 23] = updated[1];

                int checksumOffset = peOffset + 88;
                if (checksumOffset + 4 <= bytes.Length && BitConverter.ToUInt32(bytes, checksumOffset) != 0)
                    Buffer.BlockCopy(BitConverter.GetBytes(ComputePeChecksum(bytes, checksumOffset)), 0, bytes, checksumOffset, 4);

                File.WriteAllBytes(info.Fable3ExePath, bytes);
                _log.Success("Applied 4GB / Large Address Aware (LAA) patch to Fable3.exe!");
                return OperationResult.Ok("Fable3.exe patched for 4GB / Large Address Aware (backed up to Fable3.exe.laa.bak).");
            }
            catch (Exception ex)
            {
                _log.Error("Failed to apply 4GB LAA patch", ex);
                return OperationResult.Fail($"4GB LAA patch error: {ex.Message}");
            }
        });
    }

    public Task<OperationResult> RevertLaaPatchAsync(GameInstallInfo info)
    {
        return Task.Run(() =>
        {
            if (!info.HasFable3Exe) return OperationResult.Fail("Fable3.exe was not found.");
            if (IsGameProcessRunning()) return OperationResult.Fail("Please close Fable III before reverting the 4GB LAA patch.");

            string backupPath = info.Fable3ExePath + ".laa.bak";
            try
            {
                if (File.Exists(backupPath))
                {
                    File.Copy(backupPath, info.Fable3ExePath, overwrite: true);
                    _log.Success("Restored original Fable3.exe from Fable3.exe.laa.bak.");
                    return OperationResult.Ok("Reverted Fable3.exe to original unpatched binary from backup.");
                }

                byte[] bytes = File.ReadAllBytes(info.Fable3ExePath);
                int peOffset = BitConverter.ToInt32(bytes, 0x3C);
                ushort characteristics = (ushort)(BitConverter.ToUInt16(bytes, peOffset + 22) & ~ImageFileLargeAddressAware);
                byte[] updated = BitConverter.GetBytes(characteristics);
                bytes[peOffset + 22] = updated[0];
                bytes[peOffset + 23] = updated[1];

                int checksumOffset = peOffset + 88;
                if (checksumOffset + 4 <= bytes.Length && BitConverter.ToUInt32(bytes, checksumOffset) != 0)
                    Buffer.BlockCopy(BitConverter.GetBytes(ComputePeChecksum(bytes, checksumOffset)), 0, bytes, checksumOffset, 4);

                File.WriteAllBytes(info.Fable3ExePath, bytes);
                return OperationResult.Ok("Cleared 4GB LAA flag on Fable3.exe.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed to revert 4GB LAA patch", ex);
                return OperationResult.Fail($"Revert failed: {ex.Message}");
            }
        });
    }

    private static uint ComputePeChecksum(byte[] buffer, int checksumOffset)
    {
        ulong sum = 0;
        for (int i = 0; i < buffer.Length; i += 2)
        {
            if (i == checksumOffset || i == checksumOffset + 2) continue;
            ushort word = (i + 1 < buffer.Length) ? (ushort)(buffer[i] | (buffer[i + 1] << 8)) : buffer[i];
            sum += word;
            if (sum > 0xFFFF) sum = (sum & 0xFFFF) + (sum >> 16);
        }
        sum = (sum & 0xFFFF) + (sum >> 16);
        return (uint)(sum + (ulong)buffer.Length);
    }

    // =========================================================================
    // 7. PREREQUISITE CHECKS & SAFE LAUNCHERS
    // =========================================================================

    private static bool CheckDirectX9Runtime()
    {
        string sysWow64 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        if (string.IsNullOrEmpty(sysWow64)) sysWow64 = Environment.SystemDirectory;
        return File.Exists(Path.Combine(sysWow64, "d3dx9_43.dll")) || File.Exists(Path.Combine(sysWow64, "d3dx9_41.dll"));
    }

    private static bool CheckVcRedistX86()
    {
        string sysWow64 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        if (string.IsNullOrEmpty(sysWow64)) sysWow64 = Environment.SystemDirectory;
        return File.Exists(Path.Combine(sysWow64, "msvcr100.dll")) && File.Exists(Path.Combine(sysWow64, "msvcp100.dll"));
    }

    public static bool IsGameProcessRunning()
    {
        return IsProcessRunningByName("Fable3") || IsProcessRunningByName("FableLauncher");
    }

    private static bool IsProcessRunningByName(string processName)
    {
        Process[]? procs = null;
        try
        {
            procs = Process.GetProcessesByName(processName);
            return procs.Length > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (procs != null)
            {
                foreach (Process p in procs)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
    }

    public OperationResult LaunchGame(GameInstallInfo info, GameEdition edition)
    {
        if (!info.IsDetected) return OperationResult.Fail("Fable III installation is not detected.");

        try
        {
            string exeToLaunch = info.HasFableLauncherExe ? info.FableLauncherExePath : info.Fable3ExePath;
            if (string.IsNullOrWhiteSpace(exeToLaunch) || !File.Exists(exeToLaunch))
                return OperationResult.Fail("Game executable not found.");

            Process.Start(new ProcessStartInfo
            {
                FileName = exeToLaunch,
                WorkingDirectory = info.GameDirectory,
                UseShellExecute = true
            });

            string modeHint = info.HasXllnDll
                ? "Legacy/LAN Mode (XLiveLessNess v1.6.2.1 — Auto-Login ON & FPS Limit Unlocked)!"
                : "Remember: press HOME in-game to sign in to Games for Windows LIVE!";

            _log.Success($"Launched {Path.GetFileName(exeToLaunch)} ({edition} edition). {modeHint}");
            return OperationResult.Ok($"Launched {Path.GetFileName(exeToLaunch)}.");
        }
        catch (Exception ex)
        {
            _log.Error("Failed to launch Fable III", ex);
            return OperationResult.Fail($"Could not launch game: {ex.Message}");
        }
    }

    public OperationResult LaunchVideoOptionsApplet(GameInstallInfo info)
    {
        if (!info.HasVideoOptionsApplet) return OperationResult.Fail("PCVideoOptionsApplet.exe was not found inside your Fable III folder.");
        try
        {
            Process.Start(new ProcessStartInfo { FileName = info.VideoOptionsAppletPath, WorkingDirectory = Path.GetDirectoryName(info.VideoOptionsAppletPath) ?? info.GameDirectory, UseShellExecute = true });
            return OperationResult.Ok("Opened PCVideoOptionsApplet.exe.");
        }
        catch (Exception ex) { return OperationResult.Fail($"Could not open PCVideoOptionsApplet.exe: {ex.Message}"); }
    }
}