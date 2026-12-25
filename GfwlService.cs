using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace FableFixer;

/// <summary>
/// Detects installed Games for Windows LIVE components, silently uninstalls broken legacy versions,
/// and installs the working Windows 10/11 GFWL v3.5.95.0 redistributable & marketplace client
/// via automatic multi-mirror downloads or manual local file import (.zip / .msi / .exe).
/// </summary>
public sealed class GfwlService
{
    private readonly LogService _log;
    private readonly MirrorDownloadService _downloader;

    public GfwlService(LogService log, MirrorDownloadService downloader)
    {
        _log = log;
        _downloader = downloader;
    }

    // =========================================================================
    // 1. STATUS DETECTION
    // =========================================================================

    public Task<GfwlStatus> InspectStatusAsync()
    {
        return Task.Run(InspectStatus);
    }

    public GfwlStatus InspectStatus()
    {
        List<GfwlInstalledEntry> entries = FindInstalledGfwlEntries();

        GfwlInstalledEntry? redist = entries.FirstOrDefault(e =>
            e.DisplayName.Contains("Redistributable", StringComparison.OrdinalIgnoreCase)
            || e.DisplayName.Equals("Microsoft Games for Windows - LIVE", StringComparison.OrdinalIgnoreCase));

        GfwlInstalledEntry? marketplace = entries.FirstOrDefault(e =>
            e.DisplayName.Contains("Marketplace", StringComparison.OrdinalIgnoreCase));

        // Fable III is 32-bit x86 -> loads xlive.dll from SysWOW64 on 64-bit Windows
        string sysWow64 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        string sys32 = Environment.SystemDirectory;
        string? xliveDllPath = null;

        if (!string.IsNullOrEmpty(sysWow64) && File.Exists(Path.Combine(sysWow64, "xlive.dll")))
            xliveDllPath = Path.Combine(sysWow64, "xlive.dll");
        else if (File.Exists(Path.Combine(sys32, "xlive.dll")))
            xliveDllPath = Path.Combine(sys32, "xlive.dll");

        string dllVersion = string.Empty;
        if (!string.IsNullOrEmpty(xliveDllPath))
        {
            try
            {
                FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(xliveDllPath);
                dllVersion = fvi.FileVersion ?? fvi.ProductVersion ?? string.Empty;
            }
            catch
            {
                dllVersion = "Unknown";
            }
        }

        string redistVersion = redist?.DisplayVersion ?? string.Empty;
        bool hasXlive = !string.IsNullOrEmpty(xliveDllPath);
        bool versionOk = IsWorkingGfwlVersion(dllVersion) || IsWorkingGfwlVersion(redistVersion);
        bool isWorking = (redist != null || hasXlive) && hasXlive && versionOk;

        string summary;
        if (isWorking && marketplace != null)
            summary = $"Working GFWL installed (xlive.dll {DisplayVer(dllVersion, redistVersion)}, Marketplace OK)";
        else if (isWorking)
            summary = $"GFWL Redistributable installed ({DisplayVer(dllVersion, redistVersion)}; Marketplace client optional)";
        else if (entries.Count > 0 || hasXlive)
            summary = $"Legacy or incomplete GFWL detected ({DisplayVer(dllVersion, redistVersion)}) — clean reinstall recommended";
        else
            summary = "Games for Windows LIVE is not installed";

        return new GfwlStatus
        {
            IsRedistInstalled = redist != null,
            IsMarketplaceInstalled = marketplace != null,
            HasXliveSystemDll = hasXlive,
            XliveDllVersion = dllVersion,
            RedistVersion = redistVersion,
            IsWorkingVersion = isWorking,
            InstalledEntries = entries,
            Summary = summary
        };
    }

    private static string DisplayVer(string dllVer, string regVer)
    {
        if (!string.IsNullOrWhiteSpace(dllVer)) return $"v{dllVer.Trim()}";
        if (!string.IsNullOrWhiteSpace(regVer)) return $"v{regVer.Trim()}";
        return "version unknown";
    }

    private static bool IsWorkingGfwlVersion(string rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
            return false;

        // Parse leading numeric components (e.g. "3.5.95.0" or "3.5.0089.0")
        Match m = Regex.Match(rawVersion, @"(\d+)\.(\d+)(?:\.(\d+))?(?:\.(\d+))?");
        if (!m.Success)
            return false;

        int major = int.Parse(m.Groups[1].Value);
        int minor = int.Parse(m.Groups[2].Value);
        int build = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;

        if (major > 3) return true;
        if (major == 3 && minor > 5) return true;
        if (major == 3 && minor == 5 && build >= 50) return true;
        return false;
    }

    private static List<GfwlInstalledEntry> FindInstalledGfwlEntries()
    {
        List<GfwlInstalledEntry> found = new();
        HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);

        (RegistryHive Hive, RegistryView View, string SubKey)[] roots =
        [
            (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.CurrentUser, RegistryView.Default, @"Software\Microsoft\Windows\CurrentVersion\Uninstall")
        ];

        foreach (var (hive, view, rootPath) in roots)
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

                    string displayName = appKey.GetValue("DisplayName")?.ToString()?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(displayName))
                        continue;

                    bool isGfwl =
                        displayName.Contains("Games for Windows - LIVE", StringComparison.OrdinalIgnoreCase)
                        || displayName.Contains("Games for Windows LIVE", StringComparison.OrdinalIgnoreCase)
                        || displayName.Contains("Games for Windows Marketplace", StringComparison.OrdinalIgnoreCase);

                    if (!isGfwl)
                        continue;

                    string uninstallStr = appKey.GetValue("UninstallString")?.ToString()?.Trim() ?? string.Empty;
                    string productCode = ExtractGuid(subName) ?? ExtractGuid(uninstallStr) ?? string.Empty;
                    string dedupeKey = !string.IsNullOrEmpty(productCode)
                        ? productCode
                        : $"{displayName}|{uninstallStr}";

                    if (!seenKeys.Add(dedupeKey))
                        continue;

                    found.Add(new GfwlInstalledEntry
                    {
                        DisplayName = displayName,
                        DisplayVersion = appKey.GetValue("DisplayVersion")?.ToString()?.Trim() ?? string.Empty,
                        ProductCode = productCode,
                        UninstallString = uninstallStr,
                        RegistryPath = $"{hive}\\{rootPath}\\{subName}"
                    });
                }
            }
            catch
            {
                // Ignore restricted registry branches.
            }
        }

        // Order Marketplace before Redistributable for cleaner uninstall ordering
        return found
            .OrderByDescending(e => e.DisplayName.Contains("Marketplace", StringComparison.OrdinalIgnoreCase))
            .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? ExtractGuid(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        Match m = Regex.Match(text, @"\{[0-9A-Fa-f]{8}\-[0-9A-Fa-f]{4}\-[0-9A-Fa-f]{4}\-[0-9A-Fa-f]{4}\-[0-9A-Fa-f]{12}\}");
        return m.Success ? m.Value : null;
    }

    // =========================================================================
    // 2. STEP A — SILENT UNINSTALL OF EXISTING / BROKEN GFWL PACKAGES
    // =========================================================================

    public async Task<OperationResult> UninstallExistingGfwlAsync(CancellationToken cancellationToken = default)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III / FableLauncher before uninstalling GFWL.");

        TerminateGfwlClientProcesses();

        List<GfwlInstalledEntry> entries = await Task.Run(FindInstalledGfwlEntries, cancellationToken);
        if (entries.Count == 0)
        {
            _log.Info("No existing Games for Windows LIVE entries were found to uninstall.");
            return OperationResult.Ok("No legacy GFWL installation detected.");
        }

        _log.Info($"Found {entries.Count} existing GFWL package(s) to remove cleanly...");
        int removedCount = 0;
        List<string> warnings = new();

        foreach (GfwlInstalledEntry entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _log.Info($"Uninstalling '{entry.DisplayName}' (v{entry.DisplayVersion})...");

            bool ok;
            if (!string.IsNullOrWhiteSpace(entry.ProductCode))
            {
                int exitCode = await RunMsiExecAsync($"/x {entry.ProductCode} /qn /norestart", cancellationToken);
                ok = exitCode is 0 or 3010 or 1605;
                if (!ok)
                {
                    string msg = $"msiexec /x {entry.ProductCode} exited with code {exitCode} ({DescribeMsiExitCode(exitCode)})";
                    _log.Warn(msg);
                    warnings.Add(msg);
                }
            }
            else if (!string.IsNullOrWhiteSpace(entry.UninstallString))
            {
                ok = await RunCustomUninstallStringAsync(entry.UninstallString, cancellationToken);
                if (!ok)
                {
                    string msg = $"Uninstall command for '{entry.DisplayName}' did not report clean exit.";
                    _log.Warn(msg);
                    warnings.Add(msg);
                }
            }
            else
            {
                ok = false;
                warnings.Add($"No uninstall command registered for '{entry.DisplayName}'.");
            }

            if (ok)
            {
                removedCount++;
                _log.Success($"Removed '{entry.DisplayName}'.");
            }
        }

        if (warnings.Count > 0 && removedCount == 0)
        {
            return OperationResult.Fail("Could not cleanly uninstall existing GFWL entries.", string.Join("\n", warnings));
        }

        return OperationResult.Ok(
            $"Uninstalled {removedCount} legacy GFWL package(s).",
            warnings.Count > 0 ? string.Join("\n", warnings) : string.Empty);
    }

    // =========================================================================
    // 3. STEP B — INSTALL WORKING GFWL (AUTO-DOWNLOAD OR MANUAL FILE IMPORT)
    // =========================================================================

    public async Task<OperationResult> CleanAndReinstallGfwlAsync(
        string? manualFilePath = null,
        IProgress<DownloadProgressInfo>? progress = null,
        bool forceRedownload = false,
        CancellationToken cancellationToken = default)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III / FableLauncher before reinstalling GFWL.");

        // Step A: Uninstall any broken/existing GFWL first
        _log.Info("GFWL Step 1/2: Removing any existing or broken GFWL installations...");
        OperationResult uninstallRes = await UninstallExistingGfwlAsync(cancellationToken);
        if (!uninstallRes.Success)
        {
            _log.Warn($"Legacy GFWL uninstall reported an issue ({uninstallRes.Message}); proceeding with fresh install...");
        }

        await Task.Delay(1200, cancellationToken);

        // Step B: Install working GFWL
        _log.Info("GFWL Step 2/2: Acquiring & installing working Games for Windows LIVE v3.5.95.0...");
        if (!string.IsNullOrWhiteSpace(manualFilePath))
        {
            return await InstallFromLocalFileAsync(manualFilePath, cancellationToken);
        }

        return await DownloadAndInstallGfwlAsync(progress, forceRedownload, cancellationToken);
    }

    public async Task<OperationResult> DownloadAndInstallGfwlAsync(
        IProgress<DownloadProgressInfo>? progress = null,
        bool forceRedownload = false,
        CancellationToken cancellationToken = default)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III / FableLauncher before installing GFWL.");

        // Primary Path: Download complete GFWL v3.5.95.0 zip (PCGamingWiki -> Internet Archive mirrors)
        DownloadResult bundleDownload = await _downloader.DownloadPackageAsync(
            DownloadCatalog.GfwlBundleZip,
            progress,
            forceRedownload,
            cancellationToken);

        if (bundleDownload.Success)
        {
            return await InstallFromLocalFileAsync(bundleDownload.LocalFilePath, cancellationToken);
        }

        // Fast Secondary Path: Download standalone xliveredist.msi + gfwlclient.msi directly from GitHub CDN mirrors
        _log.Warn("Full GFWL .zip mirrors were unavailable — switching automatically to direct MSI CDN mirrors...");

        DownloadResult redistDownload = await _downloader.DownloadPackageAsync(
            DownloadCatalog.GfwlRedistMsi,
            progress,
            forceRedownload,
            cancellationToken);

        if (!redistDownload.Success)
        {
            return OperationResult.Fail(
                "Automatic GFWL download failed across all archive and direct MSI mirrors. " +
                "Please use 'Import Local GFWL Archive/Installer' or click 'Open PCGamingWiki Download Page' to download it in your browser.",
                redistDownload.ErrorMessage);
        }

        DownloadResult clientDownload = await _downloader.DownloadPackageAsync(
            DownloadCatalog.GfwlClientMsi,
            progress,
            forceRedownload,
            cancellationToken);

        _log.Info("Installing Games for Windows LIVE Redistributable (xliveredist.msi) silently...");
        int redistExit = await RunMsiExecAsync($"/i \"{redistDownload.LocalFilePath}\" /qn /norestart", cancellationToken);
        if (redistExit is not (0 or 3010 or 1638))
        {
            return OperationResult.Fail(
                $"xliveredist.msi installation failed (exit code {redistExit}: {DescribeMsiExitCode(redistExit)}).");
        }
        _log.Success("Installed xliveredist.msi successfully.");

        if (clientDownload.Success)
        {
            _log.Info("Installing Games for Windows Marketplace Client (gfwlclient.msi) silently...");
            int clientExit = await RunMsiExecAsync($"/i \"{clientDownload.LocalFilePath}\" /qn /norestart", cancellationToken);
            if (clientExit is 0 or 3010 or 1638)
            {
                _log.Success("Installed gfwlclient.msi successfully.");
            }
            else
            {
                _log.Warn($"gfwlclient.msi returned code {clientExit} ({DescribeMsiExitCode(clientExit)}); core xlive redistributable is installed.");
            }
        }
        else
        {
            _log.Warn("gfwlclient.msi mirror failed, but core xliveredist.msi installed successfully.");
        }

        return await VerifyGfwlPostInstallAsync();
    }

    public async Task<OperationResult> InstallFromLocalFileAsync(string localFilePath, CancellationToken cancellationToken = default)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III / FableLauncher before installing GFWL.");

        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
            return OperationResult.Fail("Selected local GFWL file does not exist.");

        string ext = Path.GetExtension(localFilePath).ToLowerInvariant();
        _log.Info($"Installing GFWL from local file: {Path.GetFileName(localFilePath)}");

        if (ext == ".msi")
        {
            if (!MirrorDownloadService.ValidateLocalFile(localFilePath, ExpectedFileFormat.Msi, 100_000, 300_000_000, out string badReason))
                return OperationResult.Fail($"Invalid MSI file: {badReason}");

            int code = await RunMsiExecAsync($"/i \"{localFilePath}\" /qn /norestart", cancellationToken);
            if (code is not (0 or 3010 or 1638))
                return OperationResult.Fail($"MSI install failed (exit code {code}: {DescribeMsiExitCode(code)}).");

            _log.Success($"Installed {Path.GetFileName(localFilePath)} silently.");
            return await VerifyGfwlPostInstallAsync();
        }

        if (ext == ".exe")
        {
            if (!MirrorDownloadService.ValidateLocalFile(localFilePath, ExpectedFileFormat.Exe, 100_000, 300_000_000, out string badReason))
                return OperationResult.Fail($"Invalid EXE installer: {badReason}");

            return await RunGfwlExeInstallerAsync(localFilePath, cancellationToken);
        }

        if (ext == ".zip")
        {
            if (!MirrorDownloadService.ValidateLocalFile(localFilePath, ExpectedFileFormat.Zip, 100_000, 400_000_000, out string badReason))
                return OperationResult.Fail($"Invalid ZIP archive: {badReason}");

            string workDir = Path.Combine(AppMetadata.GetTempWorkDirectory(), $"gfwl_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(workDir);
                _log.Info("Extracting GFWL archive...");
                await Task.Run(() => ZipFile.ExtractToDirectory(localFilePath, workDir, overwriteFiles: true), cancellationToken);

                List<string> allFiles = Directory.GetFiles(workDir, "*.*", SearchOption.AllDirectories).ToList();

                // Prefer direct MSI installation on Windows 10/11 (avoids gfwlivesetup.exe trying dead Microsoft fwlinks for wllogin)
                string? xliveRedistMsi = allFiles.FirstOrDefault(f =>
                    Path.GetFileName(f).Contains("xliveredist", StringComparison.OrdinalIgnoreCase)
                    && f.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));

                string? gfwlClientMsi = allFiles.FirstOrDefault(f =>
                    (Path.GetFileName(f).Contains("gfwlclient", StringComparison.OrdinalIgnoreCase)
                     || Path.GetFileName(f).Contains("marketplace", StringComparison.OrdinalIgnoreCase))
                    && f.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));

                if (!string.IsNullOrEmpty(xliveRedistMsi) || !string.IsNullOrEmpty(gfwlClientMsi))
                {
                    if (!string.IsNullOrEmpty(xliveRedistMsi))
                    {
                        _log.Info($"Installing {Path.GetFileName(xliveRedistMsi)} silently...");
                        int code = await RunMsiExecAsync($"/i \"{xliveRedistMsi}\" /qn /norestart", cancellationToken);
                        if (code is not (0 or 3010 or 1638))
                            return OperationResult.Fail($"xliveredist.msi failed (code {code}: {DescribeMsiExitCode(code)}).");
                        _log.Success("Installed xliveredist.msi.");
                    }

                    if (!string.IsNullOrEmpty(gfwlClientMsi))
                    {
                        _log.Info($"Installing {Path.GetFileName(gfwlClientMsi)} silently...");
                        int code = await RunMsiExecAsync($"/i \"{gfwlClientMsi}\" /qn /norestart", cancellationToken);
                        if (code is 0 or 3010 or 1638)
                            _log.Success("Installed gfwlclient.msi.");
                        else
                            _log.Warn($"gfwlclient.msi returned code {code} ({DescribeMsiExitCode(code)}).");
                    }

                    return await VerifyGfwlPostInstallAsync();
                }

                // Fallback: look for gfwlivesetup.exe or any setup .exe inside the zip
                string? setupExe = allFiles.FirstOrDefault(f =>
                                       Path.GetFileName(f).Contains("gfwlivesetup", StringComparison.OrdinalIgnoreCase)
                                       && f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                                   ?? allFiles.FirstOrDefault(f =>
                                       f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

                if (!string.IsNullOrEmpty(setupExe))
                {
                    return await RunGfwlExeInstallerAsync(setupExe, cancellationToken);
                }

                // Final fallback: any .msi inside the zip (excluding wllogin which fails on Win 10/11)
                List<string> otherMsis = allFiles
                    .Where(f => f.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)
                                && !Path.GetFileName(f).Contains("wllogin", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (otherMsis.Count > 0)
                {
                    foreach (string msi in otherMsis)
                    {
                        _log.Info($"Installing {Path.GetFileName(msi)}...");
                        await RunMsiExecAsync($"/i \"{msi}\" /qn /norestart", cancellationToken);
                    }
                    return await VerifyGfwlPostInstallAsync();
                }

                return OperationResult.Fail("No GFWL installer (.msi or gfwlivesetup.exe) was found inside the selected .zip archive.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Error("Error extracting/installing GFWL .zip archive", ex);
                return OperationResult.Fail($"GFWL archive installation failed: {ex.Message}");
            }
            finally
            {
                TryDeleteDirectory(workDir);
            }
        }

        return OperationResult.Fail($"Unsupported GFWL installer file type '{ext}'. Please provide a .zip, .msi, or .exe file.");
    }

    private async Task<OperationResult> RunGfwlExeInstallerAsync(string exePath, CancellationToken cancellationToken)
    {
        _log.Info($"Running GFWL installer: {Path.GetFileName(exePath)} (please wait)...");

        try
        {
            using Process proc = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "/quiet /norestart",
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            proc.Start();
            await proc.WaitForExitAsync(cancellationToken);
            _log.Info($"{Path.GetFileName(exePath)} finished with exit code {proc.ExitCode}.");

            GfwlStatus status = await InspectStatusAsync();
            if (status.IsWorkingVersion)
            {
                return OperationResult.Ok($"Games for Windows LIVE installed and verified ({status.Summary}).");
            }

            // Some legacy gfwlivesetup.exe wrappers ignore /quiet; offer interactive launch if silent didn't install
            _log.Warn("Silent EXE run did not complete GFWL registration; launching installer interactively so you can finish setup...");
            using Process interactive = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                    UseShellExecute = true
                }
            };
            interactive.Start();
            await interactive.WaitForExitAsync(cancellationToken);

            return await VerifyGfwlPostInstallAsync();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error("Error running GFWL executable installer", ex);
            return OperationResult.Fail($"Could not run GFWL installer: {ex.Message}");
        }
    }

    private async Task<OperationResult> VerifyGfwlPostInstallAsync()
    {
        GfwlStatus post = await InspectStatusAsync();
        if (post.IsWorkingVersion)
        {
            _log.Success($"Verified GFWL installation: {post.Summary}");
            return OperationResult.Ok($"Games for Windows LIVE installed and verified! ({post.Summary})");
        }

        if (post.HasXliveSystemDll)
        {
            _log.Warn($"xlive.dll is present ({post.XliveDllVersion}), but full verification reported: {post.Summary}");
            return OperationResult.Ok($"GFWL installation completed ({post.Summary}).");
        }

        return OperationResult.Fail(
            "GFWL installer exited, but xlive.dll was not detected in Windows system directories. " +
            "Try rebooting or importing xliveredist.msi manually.");
    }

    // =========================================================================
    // 4. MSIEXEC & PROCESS HELPERS
    // =========================================================================

    private async Task<int> RunMsiExecAsync(string arguments, CancellationToken cancellationToken)
    {
        string msiexecPath = Path.Combine(Environment.SystemDirectory, "msiexec.exe");

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using Process proc = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = msiexecPath,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            proc.Start();
            await proc.WaitForExitAsync(cancellationToken);

            // Exit code 1618 = another Windows Installer transaction is busy -> brief retry
            if (proc.ExitCode == 1618 && attempt < 3)
            {
                _log.Warn($"Windows Installer is busy (code 1618). Retrying in 3 seconds (attempt {attempt + 1}/3)...");
                await Task.Delay(3000, cancellationToken);
                continue;
            }

            return proc.ExitCode;
        }

        return 1618;
    }

    private async Task<bool> RunCustomUninstallStringAsync(string rawUninstallString, CancellationToken cancellationToken)
    {
        try
        {
            string trimmed = rawUninstallString.Trim();
            string fileName;
            string args;

            if (trimmed.StartsWith('"'))
            {
                int closingQuote = trimmed.IndexOf('"', 1);
                if (closingQuote > 1)
                {
                    fileName = trimmed[1..closingQuote];
                    args = trimmed[(closingQuote + 1)..].Trim();
                }
                else
                {
                    fileName = trimmed.Trim('"');
                    args = string.Empty;
                }
            }
            else
            {
                int firstSpace = trimmed.IndexOf(' ');
                if (firstSpace > 0)
                {
                    fileName = trimmed[..firstSpace];
                    args = trimmed[(firstSpace + 1)..].Trim();
                }
                else
                {
                    fileName = trimmed;
                    args = string.Empty;
                }
            }

            if (fileName.Contains("msiexec", StringComparison.OrdinalIgnoreCase))
            {
                args = Regex.Replace(args, @"/I\b", "/X", RegexOptions.IgnoreCase);
                if (!args.Contains("/q", StringComparison.OrdinalIgnoreCase))
                    args += " /qn /norestart";
                int code = await RunMsiExecAsync(args, cancellationToken);
                return code is 0 or 3010 or 1605;
            }

            if (!args.Contains("/quiet", StringComparison.OrdinalIgnoreCase)
                && !args.Contains("/s", StringComparison.OrdinalIgnoreCase))
            {
                args = (args + " /quiet /norestart").Trim();
            }

            using Process proc = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            proc.Start();
            await proc.WaitForExitAsync(cancellationToken);
            return proc.ExitCode is 0 or 3010;
        }
        catch (Exception ex)
        {
            _log.Warn($"Custom uninstall string failed: {ex.Message}");
            return false;
        }
    }

    private void TerminateGfwlClientProcesses()
    {
        foreach (string procName in new[] { "GFWLClient", "GFWLive" })
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName(procName))
                {
                    using (p)
                    {
                        _log.Info($"Closing background {procName} process before GFWL maintenance...");
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(3000);
                    }
                }
            }
            catch
            {
                // Ignore if process already exited.
            }
        }
    }

    private static string DescribeMsiExitCode(int code) => code switch
    {
        0 => "Success",
        1602 => "Cancelled by user",
        1603 => "Fatal installation error (try rebooting or running cleanup again)",
        1605 => "Product is already uninstalled",
        1618 => "Another Windows Installer setup is currently running",
        1619 => "Installer package could not be opened or is corrupted",
        1625 => "Blocked by Windows system policy",
        1638 => "Same or newer version is already installed",
        3010 => "Success (restart recommended)",
        _ => "Windows Installer status"
    };

    private static void TryDeleteDirectory(string dirPath)
    {
        try
        {
            if (Directory.Exists(dirPath))
                Directory.Delete(dirPath, recursive: true);
        }
        catch
        {
            // Ignore temp directory cleanup failures.
        }
    }
}