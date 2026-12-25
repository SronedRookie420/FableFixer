using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FableFixer;

/// <summary>
/// Commercial-grade Fable III Profile & Save Manager:
/// - Auto-discovers & labels Official GFWL vs XLLN/LAN save folders (mapping 13-char Fable folders <-> 16-char Hex XUIDs)
/// - Inspects binary save headers to identify GFWL DPAPI-encrypted saves vs XLLN unencrypted zlib saves
/// - Creates profile-labeled single-profile or full all-profiles .zip backups with embedded metadata
/// - Performs non-destructive single-profile restores (without wiping your other profile!) or full restores
/// - Safely copies/syncs Hero saves with mandatory Pre-Transfer safety backups of both profiles
/// </summary>
public sealed class SaveBackupService
{
    private const string BackupMetaFileName = "fablefixer_backup_meta.json";

    private static readonly Regex HeroSlotFileRegex = new(
        @"hero(?<num>\d+)(?<auto>_?autosave)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions MetaJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly LogService _log;

    public SaveBackupService(LogService log)
    {
        _log = log;
    }

    // =========================================================================
    // 1. PROFILE-AWARE SAVE & BACKUP INSPECTION
    // =========================================================================

    public Task<SaveFolderStatus> InspectSavesAsync(UserSettings? settings = null, bool isXllnActive = false)
    {
        return Task.Run(() => InspectSaves(settings, isXllnActive));
    }

    public SaveFolderStatus InspectSaves(UserSettings? settings = null, bool isXllnActive = false)
    {
        string savesDir = AppMetadata.GetSavesDirectory();
        string backupDir = AppMetadata.GetSavesBackupDirectory();

        SaveFolderStatus status = new()
        {
            SavesFolderPath = savesDir,
            BackupFolderPath = backupDir,
            FolderExists = Directory.Exists(savesDir)
        };

        string officialHex = string.Empty;
        if (!string.IsNullOrWhiteSpace(settings?.HexXuid)
            && XuidService.TryNormalizeHexXuid(settings.HexXuid, out string normOff, out _, out _))
        {
            officialHex = normOff;
        }

        string xllnHex = string.Empty;
        if (!string.IsNullOrWhiteSpace(settings?.LanLocalHexXuid)
            && XuidService.TryNormalizeHexXuid(settings.LanLocalHexXuid, out string normLan, out _, out _))
        {
            xllnHex = normLan;
        }

        string officialOverride = settings?.OfficialSaveFolderOverride?.Trim() ?? string.Empty;
        string xllnOverride = settings?.XllnSaveFolderOverride?.Trim() ?? string.Empty;

        if (status.FolderExists)
        {
            try
            {
                DirectoryInfo root = new(savesDir);
                DirectoryInfo[] subDirs = root.GetDirectories();

                status.ProfileFolders = subDirs
                    .Select(d => d.Name)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                FileInfo[] allFiles = root.GetFiles("*", SearchOption.AllDirectories);
                status.TotalSaveFiles = allFiles.Length;
                status.TotalBytes = allFiles.Sum(f => f.Length);

                List<DetectedSaveProfile> profiles = new();
                foreach (DirectoryInfo dir in subDirs)
                {
                    FileInfo[] dirFiles = dir.GetFiles("*", SearchOption.AllDirectories);
                    XuidService.TryNormalizeSaveFolderToHexXuid(dir.Name, out string hex16);

                    int heroSlots = CountUniqueHeroSlots(dirFiles);
                    SaveEncryptionKind encKind = DetectProfileEncryptionKind(dirFiles);

                    DateTime lastMod = dirFiles.Length > 0
                        ? dirFiles.Max(f => f.LastWriteTime)
                        : dir.LastWriteTime;

                    SaveProfileKind kind = SaveProfileKind.OtherUnknown;
                    if (!string.IsNullOrEmpty(officialOverride)
                        && dir.Name.Equals(officialOverride, StringComparison.OrdinalIgnoreCase))
                    {
                        kind = SaveProfileKind.OfficialGfwl;
                    }
                    else if (!string.IsNullOrEmpty(xllnOverride)
                             && dir.Name.Equals(xllnOverride, StringComparison.OrdinalIgnoreCase))
                    {
                        kind = SaveProfileKind.XllnLanLocal;
                    }
                    else if (!string.IsNullOrEmpty(officialHex)
                             && hex16.Equals(officialHex, StringComparison.OrdinalIgnoreCase))
                    {
                        kind = SaveProfileKind.OfficialGfwl;
                    }
                    else if (!string.IsNullOrEmpty(xllnHex)
                             && hex16.Equals(xllnHex, StringComparison.OrdinalIgnoreCase))
                    {
                        kind = SaveProfileKind.XllnLanLocal;
                    }

                    profiles.Add(new DetectedSaveProfile
                    {
                        FolderName = dir.Name,
                        FullPath = dir.FullName,
                        NormalizedHexXuid = hex16,
                        Kind = kind,
                        EncryptionKind = encKind,
                        FileCount = dirFiles.Length,
                        HeroSlotCount = heroSlots,
                        TotalBytes = dirFiles.Sum(f => f.Length),
                        LastModifiedLocal = lastMod
                    });
                }

                // Smart Auto-Classification: if XLLN created its own 9000.../E000... save folder (e.g. 900009028BC11)
                // that doesn't match the Official GFWL Hex XUID, automatically identify it as the XLLN / LAN profile!
                bool hasXllnProfile = profiles.Any(p => p.Kind == SaveProfileKind.XllnLanLocal);
                if (!hasXllnProfile && (isXllnActive || !string.IsNullOrWhiteSpace(settings?.LanLocalProfileName)))
                {
                    DetectedSaveProfile? candidate = profiles
                        .Where(p => p.Kind == SaveProfileKind.OtherUnknown && !string.IsNullOrEmpty(p.NormalizedHexXuid))
                        .OrderByDescending(p => p.EncryptionKind == SaveEncryptionKind.UnencryptedZlib)
                        .ThenByDescending(p => p.LastModifiedLocal)
                        .FirstOrDefault();

                    if (candidate != null)
                    {
                        candidate.Kind = SaveProfileKind.XllnLanLocal;
                    }
                }

                // Assign human-friendly names & Active indicator
                foreach (DetectedSaveProfile p in profiles)
                {
                    if (settings?.CustomSaveFolderLabels != null
                        && settings.CustomSaveFolderLabels.TryGetValue(p.FolderName, out string? customLabel)
                        && !string.IsNullOrWhiteSpace(customLabel))
                    {
                        p.ProfileName = customLabel.Trim();
                    }
                    else if (p.Kind == SaveProfileKind.OfficialGfwl)
                    {
                        p.ProfileName = !string.IsNullOrWhiteSpace(settings?.Gamertag)
                            ? settings.Gamertag.Trim()
                            : "Microsoft Account";
                    }
                    else if (p.Kind == SaveProfileKind.XllnLanLocal)
                    {
                        p.ProfileName = !string.IsNullOrWhiteSpace(settings?.LanLocalProfileName)
                            ? settings.LanLocalProfileName.Trim()
                            : "XLLN Local Profile";
                    }
                    else
                    {
                        p.ProfileName = "Unassigned Save Profile";
                    }

                    p.IsActiveForCurrentMode = isXllnActive
                        ? p.Kind == SaveProfileKind.XllnLanLocal
                        : p.Kind == SaveProfileKind.OfficialGfwl;
                }

                status.DetectedProfiles = profiles
                    .OrderByDescending(p => p.IsActiveForCurrentMode)
                    .ThenBy(p => p.Kind)
                    .ThenByDescending(p => p.LastModifiedLocal)
                    .ToList();
            }
            catch (Exception ex)
            {
                _log.Warn($"Could not fully enumerate saves directory: {ex.Message}");
            }
        }

        if (Directory.Exists(backupDir))
        {
            try
            {
                status.ExistingBackups = new DirectoryInfo(backupDir)
                    .GetFiles("*.zip")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Select(InspectBackupEntry)
                    .ToList();
            }
            catch (Exception ex)
            {
                _log.Warn($"Could not list existing save backups: {ex.Message}");
            }
        }

        return status;
    }

    private static int CountUniqueHeroSlots(FileInfo[] dirFiles)
    {
        HashSet<(int HeroNum, bool IsAuto)> uniqueSlots = new();

        foreach (FileInfo fi in dirFiles)
        {
            Match m = HeroSlotFileRegex.Match(fi.Name);
            if (!m.Success || !int.TryParse(m.Groups["num"].Value, out int num))
                continue;

            bool isAuto = m.Groups["auto"].Success
                          || fi.Name.Contains("autosave", StringComparison.OrdinalIgnoreCase);
            uniqueSlots.Add((num, isAuto));
        }

        return uniqueSlots.Count;
    }

    public static SaveEncryptionKind DetectProfileEncryptionKind(FileInfo[] dirFiles)
    {
        if (dirFiles == null || dirFiles.Length == 0)
            return SaveEncryptionKind.UnknownEmpty;

        FileInfo? probe =
            dirFiles.FirstOrDefault(f => f.Name.Contains("herosave", StringComparison.OrdinalIgnoreCase)
                                         && !f.Name.Contains("failquest", StringComparison.OrdinalIgnoreCase)
                                         && f.Length >= 16)
            ?? dirFiles.FirstOrDefault(f => f.Name.Contains("mainsave", StringComparison.OrdinalIgnoreCase)
                                            && !f.Name.Contains("failquest", StringComparison.OrdinalIgnoreCase)
                                            && f.Length >= 16)
            ?? dirFiles.FirstOrDefault(f => (f.Extension.Equals(".bin", StringComparison.OrdinalIgnoreCase)
                                             || f.Extension.Equals(".sav", StringComparison.OrdinalIgnoreCase))
                                            && f.Length >= 16);

        if (probe == null)
            return SaveEncryptionKind.UnknownEmpty;

        try
        {
            byte[] buf = new byte[16];
            using FileStream fs = new(probe.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.Read(buf, 0, buf.Length);
            if (read < 6)
                return SaveEncryptionKind.UnknownEmpty;

            bool hasZlib = (buf[0] == 0x78 && (buf[1] == 0x9C || buf[1] == 0xDA || buf[1] == 0x01))
                           || (buf[4] == 0x78 && (buf[5] == 0x9C || buf[5] == 0xDA || buf[5] == 0x01));

            return hasZlib ? SaveEncryptionKind.UnencryptedZlib : SaveEncryptionKind.GfwlDpapiEncrypted;
        }
        catch
        {
            return SaveEncryptionKind.UnknownEmpty;
        }
    }

    private static SaveBackupEntry InspectBackupEntry(FileInfo fi)
    {
        SaveBackupEntry entry = new()
        {
            FileName = fi.Name,
            FullPath = fi.FullName,
            CreatedLocal = fi.LastWriteTime,
            SizeBytes = fi.Length,
            IsSingleProfileBackup = false,
            ProfileTagLabel = "ALL PROFILES"
        };

        try
        {
            using ZipArchive archive = ZipFile.OpenRead(fi.FullName);
            ZipArchiveEntry? metaEntry = archive.GetEntry(BackupMetaFileName);
            if (metaEntry != null)
            {
                using StreamReader sr = new(metaEntry.Open(), Encoding.UTF8);
                SaveBackupMetadata? meta = JsonSerializer.Deserialize<SaveBackupMetadata>(sr.ReadToEnd(), MetaJsonOptions);
                if (meta != null)
                {
                    entry.IsSingleProfileBackup = meta.Scope.Equals("SingleProfile", StringComparison.OrdinalIgnoreCase);
                    entry.ProfileKind = meta.ProfileKind;
                    entry.TargetFolderName = meta.FolderName;
                    entry.ProfileDisplayName = meta.ProfileName;
                    entry.ProfileTagLabel = entry.IsSingleProfileBackup
                        ? meta.ProfileKind switch
                        {
                            SaveProfileKind.OfficialGfwl => "OFFICIAL GFWL",
                            SaveProfileKind.XllnLanLocal => "XLLN / LAN",
                            _ => "PROFILE"
                        }
                        : "ALL PROFILES";
                    return entry;
                }
            }
        }
        catch
        {
            // Fall back to filename hints for legacy backups without embedded metadata.
        }

        if (fi.Name.Contains("[GFWL", StringComparison.OrdinalIgnoreCase))
            entry.ProfileTagLabel = "OFFICIAL GFWL";
        else if (fi.Name.Contains("[XLLN", StringComparison.OrdinalIgnoreCase))
            entry.ProfileTagLabel = "XLLN / LAN";

        return entry;
    }

    // =========================================================================
    // 2. CREATE FULL ALL-PROFILES BACKUP & SINGLE-PROFILE LABELED BACKUP
    // =========================================================================

    /// <summary>
    /// Creates a timestamped full backup of ALL profiles in %USERPROFILE%\Saved Games\Lionhead Studios\Fable 3.
    /// </summary>
    public Task<(OperationResult Result, string BackupZipPath)> CreateBackupAsync(string label = "AllProfiles")
    {
        return Task.Run(() =>
        {
            if (GameDetectionAndSystemService.IsGameProcessRunning())
                return (OperationResult.Fail("Please close Fable III before backing up your save files."), string.Empty);

            string savesDir = AppMetadata.GetSavesDirectory();
            if (!Directory.Exists(savesDir))
            {
                _log.Info("Fable III saves folder does not exist yet (no saves to back up).");
                return (OperationResult.Ok(
                    "No Fable III saves folder exists yet — you have a clean fresh profile.",
                    savesDir), string.Empty);
            }

            FileInfo[] files = new DirectoryInfo(savesDir).GetFiles("*", SearchOption.AllDirectories);
            if (files.Length == 0)
            {
                _log.Info("Fable III saves folder is empty (no save files found yet).");
                return (OperationResult.Ok(
                    "Saves folder exists but contains no save files yet.",
                    savesDir), string.Empty);
            }

            try
            {
                string backupDir = AppMetadata.GetSavesBackupDirectory();
                Directory.CreateDirectory(backupDir);

                string safeLabel = SanitizeFileToken(label, "Backup");
                string fileName = $"Fable3_[ALL_PROFILES]_{safeLabel}_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
                string finalZipPath = Path.Combine(backupDir, fileName);
                string tempZipPath = finalZipPath + ".tmp";

                if (File.Exists(tempZipPath))
                    File.Delete(tempZipPath);

                ZipFile.CreateFromDirectory(
                    savesDir,
                    tempZipPath,
                    CompressionLevel.Optimal,
                    includeBaseDirectory: false);

                SaveBackupMetadata meta = new()
                {
                    Scope = "AllProfiles",
                    ProfileKind = SaveProfileKind.OtherUnknown,
                    ProfileName = "All Detected Profiles",
                    Note = label,
                    CreatedUtc = DateTime.UtcNow
                };
                AppendBackupMetadata(tempZipPath, meta);

                int entryCount;
                using (ZipArchive verifyZip = ZipFile.OpenRead(tempZipPath))
                    entryCount = verifyZip.Entries.Count;

                File.Move(tempZipPath, finalZipPath, overwrite: true);
                long zipSize = new FileInfo(finalZipPath).Length;

                _log.Success($"Full save backup created: {fileName} ({entryCount} items, {ShellHelper.FormatBytes(zipSize)})");
                return (OperationResult.Ok(
                    $"Backed up ALL profiles ({files.Length} file(s)) to {fileName} ({ShellHelper.FormatBytes(zipSize)}).",
                    finalZipPath), finalZipPath);
            }
            catch (Exception ex)
            {
                _log.Error("Failed to create full save backup", ex);
                return (OperationResult.Fail($"Save backup failed: {ex.Message}"), string.Empty);
            }
        });
    }

    /// <summary>
    /// Creates a profile-labeled timestamped .zip backup containing ONLY the specified profile folder.
    /// </summary>
    public Task<(OperationResult Result, string BackupZipPath)> CreateProfileBackupAsync(
        DetectedSaveProfile profile,
        string label = "Manual")
    {
        return Task.Run(() =>
        {
            if (GameDetectionAndSystemService.IsGameProcessRunning())
                return (OperationResult.Fail("Please close Fable III before backing up your save files."), string.Empty);

            if (string.IsNullOrWhiteSpace(profile.FullPath) || !Directory.Exists(profile.FullPath))
                return (OperationResult.Fail($"Profile save folder '{profile.FolderName}' does not exist."), string.Empty);

            FileInfo[] files = new DirectoryInfo(profile.FullPath).GetFiles("*", SearchOption.AllDirectories);
            if (files.Length == 0)
                return (OperationResult.Fail($"Profile '{profile.ProfileName}' ({profile.FolderName}) has no save files yet."), string.Empty);

            try
            {
                string backupDir = AppMetadata.GetSavesBackupDirectory();
                Directory.CreateDirectory(backupDir);

                string kindPrefix = profile.Kind switch
                {
                    SaveProfileKind.OfficialGfwl => "GFWL",
                    SaveProfileKind.XllnLanLocal => "XLLN",
                    _ => "PROFILE"
                };

                string safeName = SanitizeFileToken(profile.ProfileName, profile.FolderName);
                string safeLabel = SanitizeFileToken(label, "Manual");
                string fileName = $"Fable3_[{kindPrefix}_{safeName}]_{safeLabel}_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
                string finalZipPath = Path.Combine(backupDir, fileName);
                string tempZipPath = finalZipPath + ".tmp";

                if (File.Exists(tempZipPath))
                    File.Delete(tempZipPath);

                ZipFile.CreateFromDirectory(
                    profile.FullPath,
                    tempZipPath,
                    CompressionLevel.Optimal,
                    includeBaseDirectory: false);

                SaveBackupMetadata meta = new()
                {
                    Scope = "SingleProfile",
                    ProfileKind = profile.Kind,
                    ProfileName = profile.ProfileName,
                    FolderName = profile.FolderName,
                    NormalizedHexXuid = profile.NormalizedHexXuid,
                    Note = label,
                    CreatedUtc = DateTime.UtcNow
                };
                AppendBackupMetadata(tempZipPath, meta);

                File.Move(tempZipPath, finalZipPath, overwrite: true);
                long zipSize = new FileInfo(finalZipPath).Length;

                _log.Success($"Profile backup created for [{profile.KindTag}] {profile.ProfileName}: {fileName} ({ShellHelper.FormatBytes(zipSize)})");
                return (OperationResult.Ok(
                    $"Backed up [{profile.KindTag}] {profile.ProfileName} ({files.Length} file(s)) to {fileName}.",
                    finalZipPath), finalZipPath);
            }
            catch (Exception ex)
            {
                _log.Error($"Failed to create profile backup for '{profile.ProfileName}'", ex);
                return (OperationResult.Fail($"Profile backup failed: {ex.Message}"), string.Empty);
            }
        });
    }

    private static void AppendBackupMetadata(string zipPath, SaveBackupMetadata meta)
    {
        using ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Update);
        ZipArchiveEntry entry = archive.CreateEntry(BackupMetaFileName, CompressionLevel.Optimal);
        using StreamWriter sw = new(entry.Open(), new UTF8Encoding(false));
        sw.Write(JsonSerializer.Serialize(meta, MetaJsonOptions));
    }

    // =========================================================================
    // 3. SMART PROFILE-AWARE RESTORE (SINGLE-PROFILE OR FULL ALL-PROFILES)
    // =========================================================================

    public async Task<OperationResult> RestoreBackupAsync(string backupZipPath, string? overrideTargetFolderName = null)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III before restoring saves.");

        if (string.IsNullOrWhiteSpace(backupZipPath) || !File.Exists(backupZipPath))
            return OperationResult.Fail("Selected backup archive does not exist.");

        SaveBackupEntry info = InspectBackupEntry(new FileInfo(backupZipPath));
        string savesDir = AppMetadata.GetSavesDirectory();

        bool restoreSingle = info.IsSingleProfileBackup
                             && (!string.IsNullOrWhiteSpace(overrideTargetFolderName)
                                 || !string.IsNullOrWhiteSpace(info.TargetFolderName));

        string targetFolderName = !string.IsNullOrWhiteSpace(overrideTargetFolderName)
            ? overrideTargetFolderName.Trim()
            : info.TargetFolderName;

        if (restoreSingle)
        {
            string targetProfileDir = Path.Combine(savesDir, targetFolderName);
            if (Directory.Exists(targetProfileDir) && Directory.EnumerateFiles(targetProfileDir, "*", SearchOption.AllDirectories).Any())
            {
                _log.Info($"Creating automatic Pre-Restore safety snapshot of profile folder '{targetFolderName}'...");
                DetectedSaveProfile existingStub = new()
                {
                    FolderName = targetFolderName,
                    FullPath = targetProfileDir,
                    Kind = info.ProfileKind,
                    ProfileName = string.IsNullOrWhiteSpace(info.ProfileDisplayName) ? targetFolderName : info.ProfileDisplayName
                };
                var (snapRes, _) = await CreateProfileBackupAsync(existingStub, "PreRestore");
                if (!snapRes.Success)
                    return OperationResult.Fail($"Aborted restore because Pre-Restore safety backup failed: {snapRes.Message}");
            }

            return await Task.Run(() => ExtractZipCleanlyToDirectory(
                backupZipPath,
                targetProfileDir,
                $"profile '{info.ProfileDisplayName}' ({targetFolderName}) — your other save profiles were NOT touched!"));
        }

        // Full all-profiles restore
        if (Directory.Exists(savesDir) && Directory.EnumerateFiles(savesDir, "*", SearchOption.AllDirectories).Any())
        {
            _log.Info("Creating automatic Pre-Restore full safety backup of all current saves...");
            var (snapResult, _) = await CreateBackupAsync("PreRestore");
            if (!snapResult.Success)
                return OperationResult.Fail($"Aborted restore because automatic pre-restore safety backup failed: {snapResult.Message}");
        }

        return await Task.Run(() => ExtractZipCleanlyToDirectory(backupZipPath, savesDir, "Fable III saves folder (All Profiles)"));
    }

    private OperationResult ExtractZipCleanlyToDirectory(string zipPath, string destinationDir, string friendlyTarget)
    {
        try
        {
            using (ZipArchive testArchive = ZipFile.OpenRead(zipPath))
            {
                if (testArchive.Entries.Count == 0)
                    return OperationResult.Fail("The selected backup .zip archive is empty.");
            }

            if (Directory.Exists(destinationDir))
                Directory.Delete(destinationDir, recursive: true);

            Directory.CreateDirectory(destinationDir);

            string fullDestRoot = Path.GetFullPath(destinationDir);
            if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar))
                fullDestRoot += Path.DirectorySeparatorChar;

            int restoredFiles = 0;
            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    // Never write FableFixer's internal metadata file into Fable III's saves folder
                    if (entry.FullName.Equals(BackupMetaFileName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string destinationPath = Path.GetFullPath(Path.Combine(destinationDir, entry.FullName));
                    if (!destinationPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"Blocked unsafe archive entry path: {entry.FullName}");

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destinationPath);
                    }
                    else
                    {
                        string? entryDir = Path.GetDirectoryName(destinationPath);
                        if (!string.IsNullOrWhiteSpace(entryDir))
                            Directory.CreateDirectory(entryDir);

                        entry.ExtractToFile(destinationPath, overwrite: true);
                        restoredFiles++;
                    }
                }
            }

            _log.Success($"Restored {restoredFiles} file(s) from '{Path.GetFileName(zipPath)}' into {friendlyTarget}.");
            return OperationResult.Ok($"Successfully restored {restoredFiles} file(s) into {friendlyTarget}.");
        }
        catch (Exception ex)
        {
            _log.Error("Save restore failed", ex);
            return OperationResult.Fail($"Could not restore saves: {ex.Message}");
        }
    }

    // =========================================================================
    // 4. SAFE SAVE COPY / SYNC BETWEEN PROFILES (WITH MANDATORY BACKUPS)
    // =========================================================================

    public async Task<OperationResult> CopyProfileSavesAsync(
        DetectedSaveProfile sourceProfile,
        string targetFolderName,
        SaveProfileKind targetKind,
        string targetDisplayName,
        string? targetHexXuid = null)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III before copying or syncing save files.");

        if (!Directory.Exists(sourceProfile.FullPath))
            return OperationResult.Fail($"Source save folder '{sourceProfile.FolderName}' does not exist.");

        if (string.IsNullOrWhiteSpace(targetFolderName))
            return OperationResult.Fail("Target profile folder name is empty.");

        if (sourceProfile.FolderName.Equals(targetFolderName, StringComparison.OrdinalIgnoreCase))
            return OperationResult.Fail("Source and target profile folders are the same!");

        string savesRoot = AppMetadata.GetSavesDirectory();
        string targetDir = Path.Combine(savesRoot, targetFolderName);

        // Step 1: Mandatory Pre-Transfer safety backup of BOTH profiles!
        _log.Info($"Creating Pre-Transfer safety backup of source [{sourceProfile.KindTag}] {sourceProfile.ProfileName}...");
        var (srcSnap, _) = await CreateProfileBackupAsync(sourceProfile, "PreTransferSrc");
        if (!srcSnap.Success)
            return OperationResult.Fail($"Aborted save copy because source safety backup failed: {srcSnap.Message}");

        if (Directory.Exists(targetDir) && Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories).Any())
        {
            _log.Info($"Creating Pre-Transfer safety backup of target {targetDisplayName} ({targetFolderName})...");
            DetectedSaveProfile targetStub = new()
            {
                FolderName = targetFolderName,
                FullPath = targetDir,
                Kind = targetKind,
                ProfileName = targetDisplayName,
                NormalizedHexXuid = targetHexXuid ?? string.Empty
            };
            var (dstSnap, _) = await CreateProfileBackupAsync(targetStub, "PreTransferDst");
            if (!dstSnap.Success)
                return OperationResult.Fail($"Aborted save copy because target safety backup failed: {dstSnap.Message}");
        }

        // Step 2: Copy all save files cleanly from source -> target (source untouched!)
        return await Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);

                Directory.CreateDirectory(targetDir);
                int copiedFiles = CopyDirectoryRecursive(sourceProfile.FullPath, targetDir);

                bool mirroredXliveContent = TryMirrorXliveTitleData(sourceProfile.NormalizedHexXuid, targetHexXuid);

                _log.Success(
                    $"Copied {copiedFiles} save file(s) from [{sourceProfile.KindTag}] {sourceProfile.ProfileName} ({sourceProfile.FolderName}) " +
                    $"-> {targetDisplayName} ({targetFolderName}). Original save untouched & Pre-Transfer backups saved!");

                string encAdvice = (sourceProfile.EncryptionKind == SaveEncryptionKind.GfwlDpapiEncrypted && targetKind == SaveProfileKind.XllnLanLocal)
                    ? "\nNote: Official GFWL saves are encrypted with Windows DPAPI keys; if XLLN reports the copied Hero as unreadable, use 'Restore Selected Backup' on Tab 3 to revert cleanly."
                    : (sourceProfile.EncryptionKind == SaveEncryptionKind.UnencryptedZlib && targetKind == SaveProfileKind.OfficialGfwl)
                        ? "\nNote: XLLN saves are unencrypted while Official GFWL expects Windows DPAPI encryption; if Official GFWL reports the copied Hero as unreadable, click 'Restore Selected Backup' on Tab 3 to revert cleanly."
                        : string.Empty;

                string detail =
                    $"• Copied {copiedFiles} file(s): {sourceProfile.FolderName} → {targetFolderName}\n" +
                    $"• Original [{sourceProfile.KindTag}] save was NOT modified.\n" +
                    "• Automatic Pre-Transfer backups were saved so you can Undo/Restore in 1 click anytime.\n" +
                    (mirroredXliveContent ? "• Also synced matching Xlive Content title metadata.\n" : string.Empty) +
                    encAdvice;

                return OperationResult.Ok(
                    $"Copied save from '{sourceProfile.ProfileName}' to '{targetDisplayName}'!",
                    detail);
            }
            catch (Exception ex)
            {
                _log.Error("Save transfer failed", ex);
                return OperationResult.Fail($"Could not copy saves: {ex.Message}");
            }
        });
    }

    public Task<OperationResult> DeleteBackupAsync(string backupZipPath)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(backupZipPath) || !File.Exists(backupZipPath))
                return OperationResult.Fail("Backup file not found.");

            try
            {
                string name = Path.GetFileName(backupZipPath);
                File.Delete(backupZipPath);
                _log.Info($"Deleted save backup: {name}");
                return OperationResult.Ok($"Deleted backup '{name}'.");
            }
            catch (Exception ex)
            {
                _log.Error("Could not delete backup file", ex);
                return OperationResult.Fail($"Delete failed: {ex.Message}");
            }
        });
    }

    private static int CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        int count = 0;

        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            string dest = Path.Combine(destinationDir, Path.GetFileName(file));
            if (File.Exists(dest))
                File.SetAttributes(dest, FileAttributes.Normal);
            File.Copy(file, dest, overwrite: true);
            count++;
        }

        foreach (string subDir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            count += CopyDirectoryRecursive(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
        }

        return count;
    }

    private bool TryMirrorXliveTitleData(string? sourceHex16, string? targetHex16)
    {
        if (string.IsNullOrWhiteSpace(sourceHex16) || string.IsNullOrWhiteSpace(targetHex16))
            return false;

        try
        {
            string xliveRoot = AppMetadata.GetXliveContentRootDirectory();
            string srcTitleDir = Path.Combine(xliveRoot, sourceHex16.ToUpperInvariant(), AppMetadata.Fable3TitleId);
            if (!Directory.Exists(srcTitleDir))
                return false;

            string dstTitleDir = Path.Combine(xliveRoot, targetHex16.ToUpperInvariant(), AppMetadata.Fable3TitleId);
            CopyDirectoryRecursive(srcTitleDir, dstTitleDir);
            _log.Debug($"Mirrored Xlive Content title folder: {sourceHex16} -> {targetHex16}");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string SanitizeFileToken(string? input, string fallback)
    {
        if (string.IsNullOrWhiteSpace(input))
            return fallback;

        string safe = string.Concat(input.Where(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-'));
        if (string.IsNullOrWhiteSpace(safe))
            return fallback;

        return safe.Length > 28 ? safe[..28] : safe;
    }
}