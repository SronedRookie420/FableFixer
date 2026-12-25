using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32;

namespace FableFixer;

/// <summary>
/// Manages optional, 100% Online-Safe ReShade Visual Filters &amp; Presets for Fable III:
/// • Automatically downloads standard ReShade + official shaders (crosire/reshade-shaders + SweetFX) with backup mirrors.
/// • Extracts ReShade32.dll &amp; ReShade32.json directly from ReShade_Setup_*.exe in pure C# (no external tools).
/// • Coexists seamlessly with DXVK via Admin-safe 32-bit Vulkan Implicit Layer (HKLM\WOW6432Node) scoped strictly
///   to Fable3.exe via ReShadeApps.ini, OR falls back cleanly to local d3d9.dll on Native DirectX 9.
/// • Binds overlay to INSERT and live toggle to SCROLL LOCK so HOME never conflicts with GFWL / XLLN.
/// • Saves each preset to its own clearly named .ini file (so the ReShade boot banner &amp; Tab 6 status always
///   display the exact active preset) with distinct, shadow-safe tuning + 1-click full uninstall.
/// </summary>
public sealed class ReShadeModService
{
    public const string ManagedPresetFileName = "FableFixer_ReShadePreset.ini";
    public const string AlbionRemasteredPresetFileName = "FableFixer_AlbionRemastered.ini";
    public const string ClassicFableWarmthPresetFileName = "FableFixer_ClassicFableWarmth.ini";
    public const string CrispVanillaPresetFileName = "FableFixer_CrispVanilla.ini";
    public const string CinematicHighContrastPresetFileName = "FableFixer_CinematicHighContrast.ini";
    public const string CustomPresetFileName = "FableFixer_CustomPreset.ini";

    private static readonly string[] AllManagedPresetFileNames =
    [
        ManagedPresetFileName,
        AlbionRemasteredPresetFileName,
        ClassicFableWarmthPresetFileName,
        CrispVanillaPresetFileName,
        CinematicHighContrastPresetFileName,
        CustomPresetFileName
    ];

    private const string VulkanImplicitLayersSubKey = @"SOFTWARE\Khronos\Vulkan\ImplicitLayers";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly LogService _log;
    private readonly MirrorDownloadService _downloader;

    public ReShadeModService(LogService log, MirrorDownloadService downloader)
    {
        _log = log;
        _downloader = downloader;
    }

    // =========================================================================
    // 1. LIVE STATUS INSPECTION
    // =========================================================================

    public Task<ReShadeStatus> InspectStatusAsync(GameInstallInfo gameInfo)
    {
        return Task.Run(() => InspectStatus(gameInfo));
    }

    public ReShadeStatus InspectStatus(GameInstallInfo gameInfo)
    {
        ReShadeStatus status = new();
        if (!gameInfo.IsDetected)
        {
            status.Summary = "Select your Fable III folder on Tab 1 first to manage ReShade visual filters.";
            return status;
        }

        string gameDir = gameInfo.GameDirectory;
        string d3d9Path = Path.Combine(gameDir, "d3d9.dll");
        string reshadeIniPath = Path.Combine(gameDir, "ReShade.ini");
        string shadersDir = Path.Combine(gameDir, "reshade-shaders", "Shaders");

        string progDataDir = AppMetadata.GetReShadeProgramDataDirectory();
        string progDllPath = Path.Combine(progDataDir, "ReShade32.dll");
        string progJsonPath = Path.Combine(progDataDir, "ReShade32.json");

        status.HasReShadeIni = File.Exists(reshadeIniPath);
        if (Directory.Exists(shadersDir))
        {
            try
            {
                status.InstalledShaderCount = Directory.EnumerateFiles(shadersDir, "*.fx", SearchOption.AllDirectories).Count();
            }
            catch { }
        }

        string dx9Ver = string.Empty;
        bool isDx9ReShade = File.Exists(d3d9Path) && GraphicsAndFpsService.IsReShadeDll(d3d9Path, out dx9Ver);
        bool hasVulkanFiles = File.Exists(progDllPath) && File.Exists(progJsonPath);
        status.IsVulkanLayerRegistered = hasVulkanFiles && IsVulkanImplicitLayerRegistered(progJsonPath);
        status.IsAppAllowListed = !string.IsNullOrEmpty(gameInfo.Fable3ExePath)
                                  && IsAppListedInReShadeAppsIni(progDataDir, gameInfo.Fable3ExePath);

        if (isDx9ReShade)
        {
            status.IsInstalled = true;
            status.InstallMode = ReShadeInstallMode.NativeDirectX9;
            status.Version = string.IsNullOrWhiteSpace(dx9Ver) ? "Installed" : $"v{dx9Ver}";
        }
        else if (status.IsVulkanLayerRegistered && status.IsAppAllowListed && status.HasReShadeIni)
        {
            status.IsInstalled = true;
            status.InstallMode = ReShadeInstallMode.VulkanImplicitLayer;
            GraphicsAndFpsService.IsReShadeDll(progDllPath, out string vkVer);
            status.Version = string.IsNullOrWhiteSpace(vkVer) ? "Installed" : $"v{vkVer}";
        }

        string presetFileName = string.Empty;
        if (status.HasReShadeIni)
        {
            status.ActivePresetPath = ReadIniKey(reshadeIniPath, "GENERAL", "PresetPath") ?? string.Empty;
            string resolvedPreset = ResolvePresetFullPath(gameDir, status.ActivePresetPath);
            presetFileName = Path.GetFileName(resolvedPreset);
            if (File.Exists(resolvedPreset))
            {
                status.ActivePresetName = ReadPresetFriendlyName(resolvedPreset);
            }
        }

        if (status.IsInstalled)
        {
            string modeDesc = status.InstallMode == ReShadeInstallMode.VulkanImplicitLayer
                ? "Vulkan Layer (DXVK Co-op Safe)"
                : "Native DirectX 9";
            string presetDesc = string.IsNullOrWhiteSpace(status.ActivePresetName) ? "Custom Preset" : status.ActivePresetName;
            string presetLabel = !string.IsNullOrWhiteSpace(presetFileName)
                ? $"{presetDesc} [{presetFileName}]"
                : presetDesc;
            status.Summary =
                $"ReShade {status.Version} ACTIVE [{modeDesc}] — Preset: {presetLabel} ({status.InstalledShaderCount} shaders)  |  Menu: INSERT • Toggle: SCROLL LOCK";
        }
        else
        {
            status.Summary =
                "ReShade Visual Filters not installed (100% optional & online-safe — 1-click install & uninstall anytime).";
        }

        return status;
    }

    // =========================================================================
    // 2. ONE-CLICK AUTO-DOWNLOAD & INSTALL (DXVK VULKAN OR NATIVE DX9)
    // =========================================================================

    public async Task<OperationResult> InstallOrUpdateReShadeAsync(
        GameInstallInfo gameInfo,
        ReShadePresetChoice preset,
        string? manualSetupPath = null,
        string? manualShadersPath = null,
        string? customPresetIniPath = null,
        bool forceRedownload = false,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!gameInfo.IsDetected || !gameInfo.HasFable3Exe)
            return OperationResult.Fail("Please select your Fable III installation folder on Tab 1 first.");

        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III before installing or updating ReShade.");

        string gameDir = gameInfo.GameDirectory;
        string d3d9Path = Path.Combine(gameDir, "d3d9.dll");
        bool isDxvkActive = File.Exists(d3d9Path) && !GraphicsAndFpsService.IsReShadeDll(d3d9Path, out _);

        try
        {
            // Step 1: Acquire ReShade32.dll + ReShade32.json (from manual file, cache, or mirrors)
            string tempExtractDir = Path.Combine(AppMetadata.GetTempWorkDirectory(), "ReShadeExtract_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tempExtractDir);

            try
            {
                string setupSourcePath;
                if (!string.IsNullOrWhiteSpace(manualSetupPath) && File.Exists(manualSetupPath))
                {
                    setupSourcePath = manualSetupPath;
                    _log.Info($"Using manual ReShade file: {Path.GetFileName(setupSourcePath)}");
                }
                else
                {
                    DownloadResult dlSetup = await _downloader.DownloadPackageAsync(
                        DownloadCatalog.ReShadeSetupPackage,
                        progress,
                        forceRedownload,
                        cancellationToken);

                    if (!dlSetup.Success)
                    {
                        return OperationResult.Fail(
                            "Could not download ReShade automatically from reshade.me mirrors.\n" +
                            "You can download ReShade_Setup_*.exe from reshade.me and import it manually in the Advanced drawer.",
                            dlSetup.ErrorMessage);
                    }

                    setupSourcePath = dlSetup.LocalFilePath;
                }

                OperationResult extractRes = await ExtractReShadeBinariesAsync(setupSourcePath, tempExtractDir, cancellationToken);
                if (!extractRes.Success)
                    return extractRes;

                string extractedDll = Path.Combine(tempExtractDir, "ReShade32.dll");
                string extractedJson = Path.Combine(tempExtractDir, "ReShade32.json");

                // Step 2: Download & install standard + SweetFX shaders cleanly (deduplicated)
                OperationResult shaderRes = await InstallShadersAsync(
                    gameDir,
                    manualShadersPath,
                    forceRedownload,
                    progress,
                    cancellationToken);

                if (!shaderRes.Success)
                    return shaderRes;

                // Step 3: Deploy ReShade binary in the exact right mode for DXVK vs Native DX9
                string modeMessage;
                if (isDxvkActive)
                {
                    await Task.Run(() => DeployVulkanImplicitLayer(gameInfo, extractedDll, extractedJson), cancellationToken);
                    modeMessage = "Vulkan Implicit Layer (Scoped strictly to Fable3.exe — works alongside DXVK!)";
                }
                else
                {
                    await Task.Run(() => DeployNativeDx9Dll(gameDir, extractedDll), cancellationToken);
                    modeMessage = "Native DirectX 9 (local d3d9.dll)";
                }

                // Step 4: Write chosen curated preset to its own named .ini + ReShade.ini (INSERT / SCROLL LOCK)
                var (presetName, presetFileName) = await Task.Run(() => WritePresetAndReShadeIni(gameDir, preset, customPresetIniPath), cancellationToken);

                ReShadeStatus verified = InspectStatus(gameInfo);
                _log.Success($"ReShade installed cleanly! Mode={verified.InstallMode}, Preset='{presetName}' [{presetFileName}], Shaders={verified.InstalledShaderCount}.");

                return OperationResult.Ok(
                    $"ReShade Visual Filters installed and configured!\n\n" +
                    $"• Render Mode : {modeMessage}\n" +
                    $"• Active Look : {presetName} ({presetFileName})\n" +
                    $"• Shaders     : {verified.InstalledShaderCount} official .fx shaders ready\n" +
                    $"• Hotkeys     : Press INSERT for ReShade menu  |  SCROLL LOCK to toggle effects On/Off\n" +
                    $"• Online Safe : HOME stays 100% reserved for GFWL / XLLN; zero depth-buffer or multiplayer conflicts!");
            }
            finally
            {
                TryDeleteDirectory(tempExtractDir);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error("ReShade installation failed", ex);
            return OperationResult.Fail($"ReShade installation failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Instantly switches the active ReShade preset to its own named .ini without re-downloading ReShade or shaders.
    /// </summary>
    public Task<OperationResult> ApplyPresetOnlyAsync(
        GameInstallInfo gameInfo,
        ReShadePresetChoice preset,
        string? customPresetIniPath = null)
    {
        return Task.Run(() =>
        {
            if (!gameInfo.IsDetected)
                return OperationResult.Fail("Please select your Fable III folder on Tab 1 first.");

            ReShadeStatus status = InspectStatus(gameInfo);
            if (!status.IsInstalled)
                return OperationResult.Fail("ReShade is not installed yet — click 'Auto-Install / Update ReShade' first.");

            try
            {
                var (presetName, presetFileName) = WritePresetAndReShadeIni(gameInfo.GameDirectory, preset, customPresetIniPath);
                _log.Success($"Switched active ReShade preset -> '{presetName}' [{presetFileName}].");
                return OperationResult.Ok(
                    $"Switched ReShade preset to: {presetName}\n" +
                    $"File: {presetFileName}\n\n" +
                    "Tip: Press SCROLL LOCK in-game to compare Before/After, or INSERT to tweak any effect live.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed applying ReShade preset", ex);
                return OperationResult.Fail($"Could not write ReShade preset: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Automatically migrates an installed ReShade setup if the user installs or removes DXVK later,
    /// so ReShade never breaks or stops loading after switching renderers.
    /// </summary>
    public Task SyncWithRendererModeIfInstalledAsync(GameInstallInfo gameInfo)
    {
        return Task.Run(() =>
        {
            if (!gameInfo.IsDetected || !gameInfo.HasFable3Exe)
                return;

            string gameDir = gameInfo.GameDirectory;
            string d3d9Path = Path.Combine(gameDir, "d3d9.dll");
            string reshadeIni = Path.Combine(gameDir, "ReShade.ini");
            if (!File.Exists(reshadeIni))
                return;

            bool isDxvkActive = File.Exists(d3d9Path) && !GraphicsAndFpsService.IsReShadeDll(d3d9Path, out _);
            string progDataDir = AppMetadata.GetReShadeProgramDataDirectory();
            string progDll = Path.Combine(progDataDir, "ReShade32.dll");
            string progJson = Path.Combine(progDataDir, "ReShade32.json");

            try
            {
                if (isDxvkActive)
                {
                    if (File.Exists(progDll))
                    {
                        if (!File.Exists(progJson))
                            File.WriteAllText(progJson, BuildDefaultVulkanLayerJson(), Utf8NoBom);
                        RegisterVulkanImplicitLayer(progJson);
                        AddAppToReShadeAppsIni(progDataDir, gameInfo.Fable3ExePath);
                        _log.Info("Synced existing ReShade installation to Vulkan Implicit Layer for DXVK.");
                    }
                }
                else
                {
                    if (!File.Exists(d3d9Path) && File.Exists(progDll))
                    {
                        DeployNativeDx9Dll(gameDir, progDll);
                        RemoveAppFromReShadeAppsIni(progDataDir, gameInfo.Fable3ExePath);
                        _log.Info("Migrated existing ReShade installation to Native DirectX 9 (d3d9.dll).");
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"ReShade renderer sync note: {ex.Message}");
            }
        });
    }

    // =========================================================================
    // 3. ONE-CLICK CLEAN UNINSTALL (LEAVES DXVK & OTHER GAMES UNTOUCHED!)
    // =========================================================================

    public Task<OperationResult> UninstallReShadeAsync(GameInstallInfo gameInfo)
    {
        return Task.Run(() =>
        {
            if (!gameInfo.IsDetected)
                return OperationResult.Fail("Please select your Fable III folder on Tab 1 first.");

            if (GameDetectionAndSystemService.IsGameProcessRunning())
                return OperationResult.Fail("Please close Fable III before uninstalling ReShade.");

            string gameDir = gameInfo.GameDirectory;
            int removedCount = 0;

            try
            {
                // 1) Remove local d3d9.dll ONLY if it belongs to ReShade (never delete DXVK!)
                string d3d9Path = Path.Combine(gameDir, "d3d9.dll");
                if (File.Exists(d3d9Path) && GraphicsAndFpsService.IsReShadeDll(d3d9Path, out _))
                {
                    File.SetAttributes(d3d9Path, FileAttributes.Normal);
                    File.Delete(d3d9Path);
                    removedCount++;
                }

                // 2) Remove FableFixer ReShade config, ALL managed preset .ini files, logs, marker & shaders folder
                List<string> filesToDelete =
                [
                    "ReShade.ini",
                    "ReShade.log",
                    "ReShadePreset.ini",
                    GraphicsAndFpsService.ReShadeDx9MarkerFileName,
                    .. AllManagedPresetFileNames
                ];

                foreach (string name in filesToDelete.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string full = Path.Combine(gameDir, name);
                    if (File.Exists(full))
                    {
                        File.SetAttributes(full, FileAttributes.Normal);
                        File.Delete(full);
                        removedCount++;
                    }
                }

                string shadersRoot = Path.Combine(gameDir, "reshade-shaders");
                if (Directory.Exists(shadersRoot))
                {
                    TryDeleteDirectory(shadersRoot);
                    removedCount++;
                }

                // 3) Remove Fable3.exe from C:\ProgramData\ReShade\ReShadeApps.ini
                string progDataDir = AppMetadata.GetReShadeProgramDataDirectory();
                int remainingOtherApps = RemoveAppFromReShadeAppsIni(progDataDir, gameInfo.Fable3ExePath);

                // Clean Vulkan Implicit Layer ONLY if no other games use C:\ProgramData\ReShade
                if (remainingOtherApps == 0)
                {
                    string progJson = Path.Combine(progDataDir, "ReShade32.json");
                    string progDll = Path.Combine(progDataDir, "ReShade32.dll");
                    UnregisterVulkanImplicitLayer(progJson);

                    if (File.Exists(progJson)) File.Delete(progJson);
                    if (File.Exists(progDll)) File.Delete(progDll);
                }

                _log.Success($"Uninstalled ReShade cleanly ({removedCount} item(s) removed; DXVK & other games untouched).");
                return OperationResult.Ok(
                    "ReShade Visual Filters uninstalled completely!\n\n" +
                    "• Removed ReShade shaders, all managed preset .ini files & Fable3.exe Vulkan layer registration.\n" +
                    "• Your DXVK installation, VideoOptions.xml & online co-op settings remain completely intact.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed uninstalling ReShade", ex);
                return OperationResult.Fail($"Could not uninstall ReShade cleanly: {ex.Message}");
            }
        });
    }

    // =========================================================================
    // 4. PURE C# RESHADE SETUP SFX-ZIP EXTRACTOR (NO EXTERNAL 7-ZIP REQUIRED)
    // =========================================================================

    private Task<OperationResult> ExtractReShadeBinariesAsync(
        string sourcePath,
        string destDir,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            string outDll = Path.Combine(destDir, "ReShade32.dll");
            string outJson = Path.Combine(destDir, "ReShade32.json");

            if (ext == ".dll")
            {
                File.Copy(sourcePath, outDll, overwrite: true);
                File.WriteAllText(outJson, BuildDefaultVulkanLayerJson(), Utf8NoBom);
                return OperationResult.Ok("Prepared manual ReShade32.dll.");
            }

            byte[] fileBytes = File.ReadAllBytes(sourcePath);

            int zipStartOffset = FindEmbeddedZipStartOffset(fileBytes);
            if (zipStartOffset < 0)
            {
                return OperationResult.Fail(
                    "Could not locate embedded ReShade archive inside the downloaded installer.\n" +
                    "Please make sure you selected an official ReShade_Setup_*.exe, .zip, or ReShade32.dll.");
            }

            using MemoryStream ms = new(fileBytes, zipStartOffset, fileBytes.Length - zipStartOffset, writable: false);
            using ZipArchive archive = new(ms, ZipArchiveMode.Read);

            ZipArchiveEntry? dllEntry = archive.Entries.FirstOrDefault(e =>
                e.Name.Equals("ReShade32.dll", StringComparison.OrdinalIgnoreCase));
            ZipArchiveEntry? jsonEntry = archive.Entries.FirstOrDefault(e =>
                e.Name.Equals("ReShade32.json", StringComparison.OrdinalIgnoreCase));

            if (dllEntry == null)
                return OperationResult.Fail("Could not find 'ReShade32.dll' inside the ReShade setup archive.");

            cancellationToken.ThrowIfCancellationRequested();
            dllEntry.ExtractToFile(outDll, overwrite: true);

            if (jsonEntry != null)
            {
                jsonEntry.ExtractToFile(outJson, overwrite: true);
            }
            else
            {
                File.WriteAllText(outJson, BuildDefaultVulkanLayerJson(), Utf8NoBom);
            }

            _log.Success($"Extracted ReShade32.dll ({ShellHelper.FormatBytes(new FileInfo(outDll).Length)}) & ReShade32.json cleanly.");
            return OperationResult.Ok("Extracted ReShade32 binaries.");
        }, cancellationToken);
    }

    private static int FindEmbeddedZipStartOffset(byte[] data)
    {
        if (data.Length < 22)
            return -1;

        if (data[0] == 0x50 && data[1] == 0x4B && data[2] == 0x03 && data[3] == 0x04)
            return 0;

        int searchMin = Math.Max(0, data.Length - 65_557);
        for (int i = data.Length - 22; i >= searchMin; i--)
        {
            if (data[i] == 0x50 && data[i + 1] == 0x4B && data[i + 2] == 0x05 && data[i + 3] == 0x06)
            {
                uint cdSize = BitConverter.ToUInt32(data, i + 12);
                uint cdOffsetDeclared = BitConverter.ToUInt32(data, i + 16);
                long actualCdPos = i - (long)cdSize;
                long zipStart = actualCdPos - cdOffsetDeclared;

                if (zipStart >= 0 && zipStart + 4 <= data.Length
                    && data[zipStart] == 0x50 && data[zipStart + 1] == 0x4B)
                {
                    return (int)zipStart;
                }
            }
        }

        return -1;
    }

    // =========================================================================
    // 5. SHADER REPOSITORY DOWNLOAD & DEDUPLICATED EXTRACTION
    // =========================================================================

    private async Task<OperationResult> InstallShadersAsync(
        string gameDir,
        string? manualShadersZipPath,
        bool forceRedownload,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        string shadersTarget = Path.Combine(gameDir, "reshade-shaders", "Shaders");
        string texturesTarget = Path.Combine(gameDir, "reshade-shaders", "Textures");
        Directory.CreateDirectory(shadersTarget);
        Directory.CreateDirectory(texturesTarget);

        HashSet<string> installedFileNames = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(manualShadersZipPath) && File.Exists(manualShadersZipPath))
        {
            int count = await ExtractShaderZipDeduplicatedAsync(
                manualShadersZipPath, shadersTarget, texturesTarget, installedFileNames, cancellationToken);
            if (count == 0)
                return OperationResult.Fail("No .fx / .fxh shader files were found in the selected manual shader archive.");

            _log.Success($"Extracted {count} shader/texture file(s) from manual archive.");
            return OperationResult.Ok($"Installed {count} shaders.");
        }

        DownloadResult stdDl = await _downloader.DownloadPackageAsync(
            DownloadCatalog.ReShadeStandardShadersPackage,
            progress,
            forceRedownload,
            cancellationToken);

        int totalCopied = 0;
        if (stdDl.Success)
        {
            totalCopied += await ExtractShaderZipDeduplicatedAsync(
                stdDl.LocalFilePath, shadersTarget, texturesTarget, installedFileNames, cancellationToken);
        }

        DownloadResult sfxDl = await _downloader.DownloadPackageAsync(
            DownloadCatalog.ReShadeSweetFxPackage,
            progress,
            forceRedownload,
            cancellationToken);

        if (sfxDl.Success)
        {
            totalCopied += await ExtractShaderZipDeduplicatedAsync(
                sfxDl.LocalFilePath, shadersTarget, texturesTarget, installedFileNames, cancellationToken);
        }

        if (totalCopied == 0)
        {
            return OperationResult.Fail(
                "Could not download ReShade shader packs from GitHub mirrors.\n" +
                "You can manually import a reshade-shaders .zip archive in the Advanced drawer.",
                stdDl.ErrorMessage + "\n" + sfxDl.ErrorMessage);
        }

        _log.Success($"Installed {totalCopied} deduplicated official ReShade & SweetFX shader/texture files.");
        return OperationResult.Ok($"Installed {totalCopied} shader files.");
    }

    private static Task<int> ExtractShaderZipDeduplicatedAsync(
        string zipPath,
        string shadersTargetDir,
        string texturesTargetDir,
        HashSet<string> alreadyInstalledNames,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            int copied = 0;
            using ZipArchive zip = ZipFile.OpenRead(zipPath);

            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Name))
                    continue;

                string norm = entry.FullName.Replace('\\', '/');
                string ext = Path.GetExtension(entry.Name).ToLowerInvariant();

                bool isShader = ext is ".fx" or ".fxh";
                bool isTexture = ext is ".png" or ".dds" or ".jpg" or ".jpeg" or ".bmp" or ".tga";
                if (!isShader && !isTexture)
                    continue;

                string destRoot;
                string relativePath;

                int shadersIdx = norm.IndexOf("/Shaders/", StringComparison.OrdinalIgnoreCase);
                int texturesIdx = norm.IndexOf("/Textures/", StringComparison.OrdinalIgnoreCase);

                if (isShader)
                {
                    if (!alreadyInstalledNames.Add("fx:" + entry.Name))
                        continue;

                    destRoot = shadersTargetDir;
                    relativePath = shadersIdx >= 0
                        ? norm[(shadersIdx + "/Shaders/".Length)..]
                        : entry.Name;
                }
                else
                {
                    if (!alreadyInstalledNames.Add("tex:" + entry.Name))
                        continue;

                    destRoot = texturesTargetDir;
                    relativePath = texturesIdx >= 0
                        ? norm[(texturesIdx + "/Textures/".Length)..]
                        : entry.Name;
                }

                string cleanRel = relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                string fullOutPath = Path.GetFullPath(Path.Combine(destRoot, cleanRel));
                if (!fullOutPath.StartsWith(Path.GetFullPath(destRoot), StringComparison.OrdinalIgnoreCase))
                    continue;

                string? outDir = Path.GetDirectoryName(fullOutPath);
                if (!string.IsNullOrEmpty(outDir))
                    Directory.CreateDirectory(outDir);

                entry.ExtractToFile(fullOutPath, overwrite: true);
                copied++;
            }

            return copied;
        }, cancellationToken);
    }

    // =========================================================================
    // 6. VULKAN IMPLICIT LAYER (ADMIN-SAFE) & NATIVE DX9 DEPLOYMENT
    // =========================================================================

    private void DeployVulkanImplicitLayer(GameInstallInfo gameInfo, string extractedDll, string extractedJson)
    {
        string progDataDir = AppMetadata.GetReShadeProgramDataDirectory();
        Directory.CreateDirectory(progDataDir);

        string targetDll = Path.Combine(progDataDir, "ReShade32.dll");
        string targetJson = Path.Combine(progDataDir, "ReShade32.json");

        File.Copy(extractedDll, targetDll, overwrite: true);
        File.Copy(extractedJson, targetJson, overwrite: true);

        RegisterVulkanImplicitLayer(targetJson);
        AddAppToReShadeAppsIni(progDataDir, gameInfo.Fable3ExePath);

        string marker = Path.Combine(gameInfo.GameDirectory, GraphicsAndFpsService.ReShadeDx9MarkerFileName);
        if (File.Exists(marker))
            File.Delete(marker);

        _log.Success($"Registered 32-bit ReShade Vulkan Implicit Layer in HKLM (WOW6432Node) scoped strictly to {Path.GetFileName(gameInfo.Fable3ExePath)}.");
    }

    private void DeployNativeDx9Dll(string gameDir, string extractedDll)
    {
        string targetDll = Path.Combine(gameDir, "d3d9.dll");
        if (File.Exists(targetDll))
            File.SetAttributes(targetDll, FileAttributes.Normal);

        File.Copy(extractedDll, targetDll, overwrite: true);
        File.WriteAllText(
            Path.Combine(gameDir, GraphicsAndFpsService.ReShadeDx9MarkerFileName),
            $"ReShade DX9 installed by {AppMetadata.AppName} v{AppMetadata.Version} at {DateTime.UtcNow:O}",
            Utf8NoBom);

        try
        {
            string progDataDir = AppMetadata.GetReShadeProgramDataDirectory();
            Directory.CreateDirectory(progDataDir);
            File.Copy(extractedDll, Path.Combine(progDataDir, "ReShade32.dll"), overwrite: true);
        }
        catch { }

        _log.Success($"Installed ReShade32.dll as Native DirectX 9 wrapper -> {targetDll}");
    }

    private static void RegisterVulkanImplicitLayer(string jsonPath)
    {
        using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using RegistryKey key = baseKey.CreateSubKey(VulkanImplicitLayersSubKey, writable: true);
        key.SetValue(jsonPath, 0, RegistryValueKind.DWord);
    }

    private static void UnregisterVulkanImplicitLayer(string jsonPath)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using RegistryKey? key = baseKey.OpenSubKey(VulkanImplicitLayersSubKey, writable: true);
            key?.DeleteValue(jsonPath, throwOnMissingValue: false);
        }
        catch { }
    }

    private static bool IsVulkanImplicitLayerRegistered(string jsonPath)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using RegistryKey? key = baseKey.OpenSubKey(VulkanImplicitLayersSubKey, writable: false);
            object? val = key?.GetValue(jsonPath);
            return val is int i && i == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void AddAppToReShadeAppsIni(string progDataDir, string exePath)
    {
        string iniPath = Path.Combine(progDataDir, "ReShadeApps.ini");
        string fullExe = Path.GetFullPath(exePath);
        List<string> apps = ReadReShadeAppsList(iniPath);

        if (!apps.Any(a => a.Equals(fullExe, StringComparison.OrdinalIgnoreCase)))
            apps.Add(fullExe);

        string line = "Apps=" + string.Join(",", apps) + ",";
        File.WriteAllText(iniPath, line + Environment.NewLine, Utf8NoBom);
    }

    private static int RemoveAppFromReShadeAppsIni(string progDataDir, string exePath)
    {
        string iniPath = Path.Combine(progDataDir, "ReShadeApps.ini");
        if (!File.Exists(iniPath))
            return 0;

        List<string> apps = ReadReShadeAppsList(iniPath);
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            string fullExe = Path.GetFullPath(exePath);
            apps.RemoveAll(a => a.Equals(fullExe, StringComparison.OrdinalIgnoreCase));
        }

        if (apps.Count == 0)
        {
            try { File.Delete(iniPath); } catch { }
            return 0;
        }

        string line = "Apps=" + string.Join(",", apps) + ",";
        File.WriteAllText(iniPath, line + Environment.NewLine, Utf8NoBom);
        return apps.Count;
    }

    private static bool IsAppListedInReShadeAppsIni(string progDataDir, string exePath)
    {
        string iniPath = Path.Combine(progDataDir, "ReShadeApps.ini");
        string fullExe = Path.GetFullPath(exePath);
        return ReadReShadeAppsList(iniPath)
            .Any(a => a.Equals(fullExe, StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> ReadReShadeAppsList(string iniPath)
    {
        List<string> result = new();
        if (!File.Exists(iniPath))
            return result;

        try
        {
            foreach (string rawLine in File.ReadAllLines(iniPath))
            {
                string line = rawLine.Trim().TrimStart('\uFEFF');
                if (!line.StartsWith("Apps=", StringComparison.OrdinalIgnoreCase))
                    continue;

                string val = line["Apps=".Length..];
                foreach (string entry in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!string.IsNullOrWhiteSpace(entry) && !result.Any(r => r.Equals(entry, StringComparison.OrdinalIgnoreCase)))
                        result.Add(entry);
                }
            }
        }
        catch { }

        return result;
    }

    private static string BuildDefaultVulkanLayerJson() =>
"""
{
  "file_format_version": "1.0.0",
  "layer": {
    "name": "VK_LAYER_reshade",
    "type": "GLOBAL",
    "library_path": ".\\ReShade32.dll",
    "api_version": "1.4.0",
    "implementation_version": "1",
    "description": "Crosire's ReShade post-processing injector",
    "disable_environment": {
      "DISABLE_VK_LAYER_RESHADE_1": "1"
    }
  }
}
""";

    // =========================================================================
    // 7. DISTINCT, SHADOW-SAFE CURATED PRESETS & RESHADE.INI WRITER
    // =========================================================================

    public static string GetPresetFileName(ReShadePresetChoice preset) => preset switch
    {
        ReShadePresetChoice.AlbionRemastered => AlbionRemasteredPresetFileName,
        ReShadePresetChoice.ClassicFableWarmth => ClassicFableWarmthPresetFileName,
        ReShadePresetChoice.CrispVanillaSharpen => CrispVanillaPresetFileName,
        ReShadePresetChoice.CinematicHighContrast => CinematicHighContrastPresetFileName,
        ReShadePresetChoice.CustomImported => CustomPresetFileName,
        _ => AlbionRemasteredPresetFileName
    };

    private (string FriendlyName, string PresetFileName) WritePresetAndReShadeIni(
        string gameDir,
        ReShadePresetChoice preset,
        string? customPresetIniPath)
    {
        string presetFileName = GetPresetFileName(preset);
        string presetFilePath = Path.Combine(gameDir, presetFileName);
        string shadersDir = Path.Combine(gameDir, "reshade-shaders", "Shaders");
        HashSet<string> availableFx = Directory.Exists(shadersDir)
            ? Directory.EnumerateFiles(shadersDir, "*.fx", SearchOption.AllDirectories)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n))
                .Select(n => n!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string friendlyName;

        if (preset == ReShadePresetChoice.CustomImported
            && !string.IsNullOrWhiteSpace(customPresetIniPath)
            && File.Exists(customPresetIniPath))
        {
            File.Copy(customPresetIniPath, presetFilePath, overwrite: true);
            friendlyName = $"Custom ({Path.GetFileNameWithoutExtension(customPresetIniPath)})";
        }
        else
        {
            friendlyName = GetPresetFriendlyName(preset);
            string presetContent = BuildCuratedPresetContent(preset, friendlyName, availableFx);
            File.WriteAllText(presetFilePath, presetContent, Utf8NoBom);
        }

        WriteReShadeIni(gameDir, $".\\{presetFileName}");
        return (friendlyName, presetFileName);
    }

    public static string GetPresetFriendlyName(ReShadePresetChoice preset) => preset switch
    {
        ReShadePresetChoice.AlbionRemastered => "Albion Remastered (Crisp & Vibrant — Recommended)",
        ReShadePresetChoice.ClassicFableWarmth => "Classic Fable Warmth (Fairy-Tale Golden Palette)",
        ReShadePresetChoice.CrispVanillaSharpen => "Crisp Vanilla (Color-Accurate Sharpen & SMAA Only)",
        ReShadePresetChoice.CinematicHighContrast => "Cinematic High-Contrast (Balanced HDR Depth)",
        ReShadePresetChoice.CustomImported => "Custom Imported (.ini)",
        _ => "Albion Remastered"
    };

    private static string BuildCuratedPresetContent(
        ReShadePresetChoice preset,
        string friendlyName,
        HashSet<string> availableFx)
    {
        bool HasFx(string fileName) => availableFx.Count == 0 || availableFx.Contains(fileName);

        List<string> techniques = new();
        StringBuilder sections = new();

        void AddIfAvailable(string fxFile, string techniqueName, string sectionBody)
        {
            if (!HasFx(fxFile))
                return;
            techniques.Add($"{techniqueName}@{fxFile}");
            sections.AppendLine();
            sections.AppendLine($"[{fxFile}]");
            sections.AppendLine(sectionBody.Trim());
        }

        switch (preset)
        {
            case ReShadePresetChoice.ClassicFableWarmth:
                // Unmistakably golden fairy-tale Fable I / II palette with bright, readable shadows
                if (HasFx("CAS.fx"))
                    AddIfAvailable("CAS.fx", "ContrastAdaptiveSharpen", "Contrast=0.160000\nSharpening=0.520000");
                else
                    AddIfAvailable("LumaSharpen.fx", "LumaSharpen", "sharp_strength=0.550000\nsharp_clamp=0.035000\npattern=2\noffset_bias=1.000000");

                AddIfAvailable("Technicolor2.fx", "Technicolor2", "Brightness=1.060000\nColorStrength=0.300000,0.240000,0.140000\nSaturation=1.180000\nStrength=0.450000");
                AddIfAvailable("LiftGammaGain.fx", "LiftGammaGain", "RGB_Gain=1.075000,1.025000,0.910000\nRGB_Gamma=1.055000,1.015000,0.930000\nRGB_Lift=1.006000,1.000000,0.990000");
                AddIfAvailable("Curves.fx", "Curves", "Contrast=0.070000\nFormula=4\nMode=0");
                AddIfAvailable("Deband.fx", "Deband", "iterations=1\nrange=16.000000\nthreshold_preset=0");
                break;

            case ReShadePresetChoice.CrispVanillaSharpen:
                // Pure, zero-tint neutral sharpening & anti-aliasing only
                if (HasFx("CAS.fx"))
                    AddIfAvailable("CAS.fx", "ContrastAdaptiveSharpen", "Contrast=0.220000\nSharpening=0.780000");
                else
                    AddIfAvailable("LumaSharpen.fx", "LumaSharpen", "sharp_strength=0.780000\nsharp_clamp=0.035000\npattern=2\noffset_bias=1.000000");

                AddIfAvailable("SMAA.fx", "SMAA", "CornerRounding=25\nDepthEdgeDetectionThreshold=0.010000\nEdgeDetectionThreshold=0.100000\nEdgeDetectionType=1\nMaxSearchSteps=32\nMaxSearchStepsDiagonal=16");
                AddIfAvailable("Deband.fx", "Deband", "iterations=1\nrange=16.000000\nthreshold_preset=0");
                break;

            case ReShadePresetChoice.CinematicHighContrast:
                // Punchy HDR depth & crisp highlights WITHOUT crushing dark caves / night scenes
                if (HasFx("CAS.fx"))
                    AddIfAvailable("CAS.fx", "ContrastAdaptiveSharpen", "Contrast=0.300000\nSharpening=0.720000");
                else
                    AddIfAvailable("LumaSharpen.fx", "LumaSharpen", "sharp_strength=0.720000\nsharp_clamp=0.035000\npattern=2\noffset_bias=1.000000");

                AddIfAvailable("FakeHDR.fx", "HDR", "HDRPower=1.150000\nradius1=0.793000\nradius2=0.820000");
                AddIfAvailable("Levels.fx", "Levels", "BlackPoint=2\nWhitePoint=246\nHighlightClipping=0");
                AddIfAvailable("Curves.fx", "Curves", "Contrast=0.100000\nFormula=4\nMode=0");
                AddIfAvailable("Vibrance.fx", "Vibrance", "Vibrance=0.220000\nVibranceRGBBalance=1.000000,1.000000,1.000000");
                AddIfAvailable("Deband.fx", "Deband", "iterations=1\nrange=16.000000\nthreshold_preset=0");
                break;

            default:
                // Albion Remastered: unmistakably crisp & vibrant daytime look with clean, non-crushed shadows
                if (HasFx("CAS.fx"))
                    AddIfAvailable("CAS.fx", "ContrastAdaptiveSharpen", "Contrast=0.260000\nSharpening=0.680000");
                else
                    AddIfAvailable("LumaSharpen.fx", "LumaSharpen", "sharp_strength=0.680000\nsharp_clamp=0.035000\npattern=2\noffset_bias=1.000000");

                AddIfAvailable("Vibrance.fx", "Vibrance", "Vibrance=0.280000\nVibranceRGBBalance=1.030000,1.010000,0.980000");
                AddIfAvailable("Curves.fx", "Curves", "Contrast=0.100000\nFormula=4\nMode=0");
                AddIfAvailable("LiftGammaGain.fx", "LiftGammaGain", "RGB_Gain=1.035000,1.020000,1.000000\nRGB_Gamma=1.020000,1.010000,1.000000\nRGB_Lift=1.002000,1.000000,1.002000");
                AddIfAvailable("Deband.fx", "Deband", "iterations=1\nrange=16.000000\nthreshold_preset=0");
                break;
        }

        StringBuilder sb = new();
        sb.AppendLine($"# FableFixerPresetName={friendlyName}");
        sb.AppendLine($"# Generated by {AppMetadata.AppName} v{AppMetadata.Version} (by {AppMetadata.Author}) — 100% Online Co-op Safe");
        sb.AppendLine("PreprocessorDefinitions=");
        sb.AppendLine($"Techniques={string.Join(",", techniques)}");
        sb.AppendLine($"TechniqueSorting={string.Join(",", techniques)}");
        sb.Append(sections);

        return sb.ToString();
    }

    private static void WriteReShadeIni(string gameDir, string relativePresetPath)
    {
        string iniPath = Path.Combine(gameDir, "ReShade.ini");
        StringBuilder sb = new();
        sb.AppendLine($"# Managed by {AppMetadata.AppName} v{AppMetadata.Version} (by {AppMetadata.Author})");
        sb.AppendLine("# Hotkeys chosen to NEVER conflict with Games for Windows LIVE / XLLN (HOME):");
        sb.AppendLine("#   INSERT      = Open/Close ReShade Menu");
        sb.AppendLine("#   SCROLL LOCK = Instant Before/After Effects Toggle");
        sb.AppendLine();
        sb.AppendLine("[GENERAL]");
        sb.AppendLine(@"EffectSearchPaths=.\reshade-shaders\Shaders\**");
        sb.AppendLine(@"TextureSearchPaths=.\reshade-shaders\Textures\**");
        sb.AppendLine($"PresetPath={relativePresetPath}");
        sb.AppendLine("PerformanceMode=1");
        sb.AppendLine("SkipLoadingDisabledEffects=1");
        sb.AppendLine("NoReloadOnInit=0");
        sb.AppendLine();
        sb.AppendLine("[INPUT]");
        sb.AppendLine("ForceShortcutModifiers=0");
        sb.AppendLine("InputProcessing=2");
        sb.AppendLine("KeyOverlay=45,0,0,0");
        sb.AppendLine("KeyEffects=145,0,0,0");
        sb.AppendLine();
        sb.AppendLine("[OVERLAY]");
        sb.AppendLine("TutorialProgress=4");
        sb.AppendLine("ShowClock=0");
        sb.AppendLine("ShowFPS=0");
        sb.AppendLine("ShowFrameTime=0");

        File.WriteAllText(iniPath, sb.ToString(), Utf8NoBom);
    }

    private static string? ReadIniKey(string iniPath, string section, string key)
    {
        try
        {
            string currentSection = string.Empty;
            foreach (string rawLine in File.ReadAllLines(iniPath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                    continue;

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    currentSection = line[1..^1].Trim();
                    continue;
                }

                if (!currentSection.Equals(section, StringComparison.OrdinalIgnoreCase))
                    continue;

                int eq = line.IndexOf('=');
                if (eq > 0 && line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                    return line[(eq + 1)..].Trim();
            }
        }
        catch { }

        return null;
    }

    private static string ResolvePresetFullPath(string gameDir, string rawPresetPath)
    {
        if (string.IsNullOrWhiteSpace(rawPresetPath))
            return Path.Combine(gameDir, ManagedPresetFileName);

        if (Path.IsPathRooted(rawPresetPath))
            return rawPresetPath;

        return Path.GetFullPath(Path.Combine(gameDir, rawPresetPath));
    }

    private static string ReadPresetFriendlyName(string presetFilePath)
    {
        try
        {
            foreach (string line in File.ReadLines(presetFilePath).Take(5))
            {
                const string prefix = "# FableFixerPresetName=";
                if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return line[prefix.Length..].Trim();
            }
        }
        catch { }

        return Path.GetFileNameWithoutExtension(presetFilePath);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}