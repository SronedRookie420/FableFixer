using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace FableFixer;

/// <summary>
/// Dual-layer Fable III Save & Hero Editor:
/// 1) Disk-level Hero Slot Inspector, Failquest Corruption Repair, Slot Cloner & Timeslip v0.8 launcher.
/// 2) Live In-Game Hero & Duplicate Weapon Cleaner powered by Fable III's ScriptInjector
///    (automatically installs ScriptInjector.bnk into Xlive content\ + package_collection_info.xmb
///     and writes data\scripts\MyMod\MyScript01.lua + MyScript02.lua + dir.manifest).
/// </summary>
public sealed class SaveEditorService
{
    private readonly LogService _log;
    private readonly MirrorDownloadService _downloader;
    private readonly SaveBackupService _backupService;
    private readonly DlcService _dlcService;

    public SaveEditorService(
        LogService log,
        MirrorDownloadService downloader,
        SaveBackupService backupService,
        DlcService dlcService)
    {
        _log = log;
        _downloader = downloader;
        _backupService = backupService;
        _dlcService = dlcService;
    }

    // =========================================================================
    // 1. REAL FABLE III ITEM CATALOG (COIN GOLF, DLC WEAPONS, OUTFITS & POTIONS)
    // =========================================================================

    public static IReadOnlyList<FableLuaCatalogItem> GetLuaItemCatalog() =>
    [
        // Coin Golf Exclusive Weapons (exact Fable III internal object IDs)
        new() { Category = "Coin Golf", DisplayName = "Hammer of the Whale (Hammer)", ObjectId = "ObjectInventoryLegendaryHammerHammerOfTheWhale", CommandKind = "Weapon" },
        new() { Category = "Coin Golf", DisplayName = "Thundaraga (Sword)", ObjectId = "ObjectInventoryLegendarySwordThundaraga", CommandKind = "Weapon" },
        new() { Category = "Coin Golf", DisplayName = "Donna's Kebab (Sword)", ObjectId = "ObjectInventoryLegendarySwordDonorKebab", CommandKind = "Weapon" },

        // Core DLC & Pre-Order Weapons
        new() { Category = "DLC Weapons", DisplayName = "The Bloodstone Bludgeon (Hammer)", ObjectId = "ObjectInventoryLegendaryHammerBloodstoneBludgeon", CommandKind = "Weapon" },
        new() { Category = "DLC Weapons", DisplayName = "The Champion (Hammer)", ObjectId = "ObjectInventoryLegendaryHammerChampion", CommandKind = "Weapon" },
        new() { Category = "DLC Weapons", DisplayName = "The Absolver (Hammer)", ObjectId = "ObjectInventoryLegendaryHammerAbsolver", CommandKind = "Weapon" },
        new() { Category = "DLC Weapons", DisplayName = "The Full Monty (Pistol)", ObjectId = "ObjectInventoryLegendaryPistolFullMonty", CommandKind = "Weapon" },
        new() { Category = "DLC Weapons", DisplayName = "The Marksman 500 (Rifle)", ObjectId = "ObjectInventoryLegendaryRifleMarksman", CommandKind = "Weapon" },
        new() { Category = "DLC Weapons", DisplayName = "Gusket's Musket (Rifle)", ObjectId = "ObjectInventoryLegendaryRifleGusketsMusket", CommandKind = "Weapon" },
        new() { Category = "DLC Weapons", DisplayName = "Shardborne (Sword)", ObjectId = "ObjectInventoryLegendarySwordShardborne", CommandKind = "Weapon" },
        new() { Category = "DLC Weapons", DisplayName = "The Inquisitor (Sword)", ObjectId = "ObjectInventoryLegendarySwordInquisitor", CommandKind = "Weapon" },
        new() { Category = "DLC Weapons", DisplayName = "The Channeler (Sword)", ObjectId = "ObjectInventoryLegendarySwordChanneler", CommandKind = "Weapon" },

        // DLC Wardrobe / Outfits
        new() { Category = "Wardrobe", DisplayName = "Highlander Men's Suit", ObjectId = "ObjectClothingSetMaleScot", CommandKind = "Inventory" },
        new() { Category = "Wardrobe", DisplayName = "Highlander Women's Suit", ObjectId = "ObjectClothingSetFemaleScot", CommandKind = "Inventory" },
        new() { Category = "Wardrobe", DisplayName = "Industrial Knight (Reaver) Suit", ObjectId = "ObjectClothingSetReaver", CommandKind = "Inventory" },
        new() { Category = "Wardrobe", DisplayName = "Dog Suit", ObjectId = "ObjectClothingSetDogSuit", CommandKind = "Inventory" },
        new() { Category = "Wardrobe", DisplayName = "Yule Costume", ObjectId = "ObjectClothingSetYule", CommandKind = "Inventory" },

        // DLC Dog Breed & Special Potions
        new() { Category = "Dogs & Items", DisplayName = "5-Star Dog Potion", ObjectId = "ObjectInventoryPotionDogFiveStar", CommandKind = "Inventory" },
        new() { Category = "Dogs & Items", DisplayName = "Red Setter Dog Potion", ObjectId = "ObjectInventoryPotionDogSetter", CommandKind = "Inventory" },
        new() { Category = "Dogs & Items", DisplayName = "Alsatian Dog Potion", ObjectId = "ObjectInventoryPotionDogAlsatian", CommandKind = "Inventory" },
        new() { Category = "Dogs & Items", DisplayName = "Clockwork Dog Potion", ObjectId = "ObjectInventoryPotionDogClockwork", CommandKind = "Inventory" },
        new() { Category = "Dogs & Items", DisplayName = "Doberman Dog Potion", ObjectId = "ObjectInventoryPotionDogDoberman", CommandKind = "Inventory" },
        new() { Category = "Dogs & Items", DisplayName = "Pink Poodle Dog Potion", ObjectId = "ObjectInventoryPotionDogPoodlePink", CommandKind = "Inventory" },
        new() { Category = "Dogs & Items", DisplayName = "White Poodle Dog Potion", ObjectId = "ObjectInventoryPotionDogPoodleWhite", CommandKind = "Inventory" },
        new() { Category = "Dogs & Items", DisplayName = "Slow Time Potion", ObjectId = "ObjectInventoryPotionSlowTime", CommandKind = "Inventory" },
        new() { Category = "Dogs & Items", DisplayName = "Summon Creatures Potion", ObjectId = "ObjectInventoryPotionSummon", CommandKind = "Inventory" }
    ];

    private static IReadOnlyList<string> GetExtendedDuplicateWeaponSweepIds() =>
    [
        // Coin Golf + Core DLC Weapons
        "ObjectInventoryLegendaryHammerHammerOfTheWhale",
        "ObjectInventoryLegendarySwordThundaraga",
        "ObjectInventoryLegendarySwordDonorKebab",
        "ObjectInventoryLegendaryHammerBloodstoneBludgeon",
        "ObjectInventoryLegendaryHammerChampion",
        "ObjectInventoryLegendaryHammerAbsolver",
        "ObjectInventoryLegendaryPistolFullMonty",
        "ObjectInventoryLegendaryRifleMarksman",
        "ObjectInventoryLegendaryRifleGusketsMusket",
        "ObjectInventoryLegendaryRifleGusket",
        "ObjectInventoryLegendarySwordShardborne",
        "ObjectInventoryLegendarySwordInquisitor",
        "ObjectInventoryLegendarySwordChanneler",
        // Alternate internal DLC promo identifiers
        "ObjectInventoryHammerPreorder1",
        "ObjectInventorySwordPreorder1",
        "ObjectInventorySwordPreorder2",
        "ObjectInventorySwordDlc01",
        "ObjectInventoryHammerDayOne1",
        "ObjectInventoryRifleDayOne1"
    ];

    // =========================================================================
    // 2. ON-DISK HERO SAVE SLOT INSPECTOR, REPAIR & CLONER
    // =========================================================================

    public Task<List<HeroSaveSlotInfo>> InspectHeroSlotsAsync(DetectedSaveProfile? profile) =>
        Task.Run(() => InspectHeroSlots(profile));

    public List<HeroSaveSlotInfo> InspectHeroSlots(DetectedSaveProfile? profile)
    {
        List<HeroSaveSlotInfo> slots = new();
        if (profile == null || string.IsNullOrWhiteSpace(profile.FullPath) || !Directory.Exists(profile.FullPath))
            return slots;

        try
        {
            List<FileInfo> files = new DirectoryInfo(profile.FullPath)
                .GetFiles("*", SearchOption.TopDirectoryOnly)
                .ToList();

            Dictionary<(int HeroNum, bool IsAuto), List<FileInfo>> grouped = new();

            foreach (FileInfo fi in files)
            {
                Match m = Regex.Match(fi.Name, @"hero(?<num>\d+)(?<auto>_?autosave)?", RegexOptions.IgnoreCase);
                if (!m.Success)
                    m = Regex.Match(fi.Name, @"(?<num>\d+)(?<auto>_?autosave)?", RegexOptions.IgnoreCase);

                if (!m.Success || !int.TryParse(m.Groups["num"].Value, out int num))
                    continue;

                bool isAuto = m.Groups["auto"].Success
                              || fi.Name.Contains("autosave", StringComparison.OrdinalIgnoreCase);

                var key = (num, isAuto);
                if (!grouped.TryGetValue(key, out List<FileInfo>? list))
                {
                    list = new List<FileInfo>();
                    grouped[key] = list;
                }
                list.Add(fi);
            }

            foreach (var kv in grouped.OrderBy(k => k.Key.HeroNum).ThenBy(k => k.Key.IsAuto))
            {
                int num = kv.Key.HeroNum;
                bool isAuto = kv.Key.IsAuto;
                string suffix = isAuto ? "autosave" : string.Empty;
                List<FileInfo> slotFiles = kv.Value;

                bool hasHero = slotFiles.Any(f =>
                    !f.Name.Contains("failquest", StringComparison.OrdinalIgnoreCase)
                    && (f.Name.Contains("herosave", StringComparison.OrdinalIgnoreCase)
                        || f.Name.StartsWith($"hero{num}_", StringComparison.OrdinalIgnoreCase)
                        || f.Name.StartsWith($"hero{num}autosave", StringComparison.OrdinalIgnoreCase)));

                bool hasMain = slotFiles.Any(f =>
                    f.Name.Contains("main", StringComparison.OrdinalIgnoreCase)
                    && !f.Name.Contains("failquest", StringComparison.OrdinalIgnoreCase));

                bool hasChecksum = slotFiles.Any(f =>
                    f.Name.Contains("checksum", StringComparison.OrdinalIgnoreCase)
                    || f.Name.Contains("profile", StringComparison.OrdinalIgnoreCase));

                bool hasFailquest = slotFiles.Any(f =>
                    f.Name.Contains("failquest", StringComparison.OrdinalIgnoreCase));

                FileInfo? probeFile = slotFiles.FirstOrDefault(f =>
                    f.Name.Contains("herosave", StringComparison.OrdinalIgnoreCase)
                    && !f.Name.Contains("failquest", StringComparison.OrdinalIgnoreCase))
                    ?? slotFiles.FirstOrDefault(f =>
                        f.Name.Contains("mainsave", StringComparison.OrdinalIgnoreCase)
                        && !f.Name.Contains("failquest", StringComparison.OrdinalIgnoreCase))
                    ?? slotFiles.FirstOrDefault();

                bool hasZlib = false;
                bool isGfwlEncrypted = false;
                if (probeFile != null)
                    InspectSaveFileHeader(probeFile.FullName, out hasZlib, out isGfwlEncrypted);

                string integrity = hasHero && hasMain
                    ? (hasFailquest ? "Healthy + Failquest Backup Ready" : "Healthy Save Slot")
                    : "Incomplete Slot (Repair or Restore Recommended)";

                slots.Add(new HeroSaveSlotInfo
                {
                    ProfileFolderName = profile.FolderName,
                    ProfileDirectory = profile.FullPath,
                    HeroNumber = num,
                    IsAutosave = isAuto,
                    SlotPrefix = $"hero{num}{suffix}",
                    ComponentFileCount = slotFiles.Count,
                    TotalBytes = slotFiles.Sum(f => f.Length),
                    LastModifiedLocal = slotFiles.Max(f => f.LastWriteTime),
                    HasHeroSave = hasHero,
                    HasMainSave = hasMain,
                    HasChecksumSave = hasChecksum || profile.Kind == SaveProfileKind.XllnLanLocal,
                    HasFailquestRecovery = hasFailquest,
                    HasZlibHeader = hasZlib,
                    IsGfwlEncrypted = isGfwlEncrypted,
                    IntegritySummary = integrity,
                    ComponentFiles = slotFiles.Select(f => f.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList()
                });
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not inspect Hero slots for '{profile.FolderName}': {ex.Message}");
        }

        return slots;
    }

    private static void InspectSaveFileHeader(string filePath, out bool hasZlib, out bool isEncrypted)
    {
        hasZlib = false;
        isEncrypted = false;

        try
        {
            byte[] buf = new byte[16];
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.Read(buf, 0, buf.Length);
            if (read < 4)
                return;

            hasZlib = (buf[0] == 0x78 && (buf[1] == 0x9C || buf[1] == 0xDA || buf[1] == 0x01))
                      || (read >= 6 && buf[4] == 0x78 && (buf[5] == 0x9C || buf[5] == 0xDA || buf[5] == 0x01));

            isEncrypted = !hasZlib;
        }
        catch { }
    }

    public async Task<OperationResult> RepairSlotUsingFailquestAsync(
        DetectedSaveProfile profile,
        HeroSaveSlotInfo slot)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III before repairing save files.");

        if (!slot.HasFailquestRecovery)
            return OperationResult.Fail($"Hero {slot.HeroNumber} ({slot.SlotKindLabel}) has no '_failquest' recovery files in '{profile.FolderName}'.");

        var (bkRes, _) = await _backupService.CreateProfileBackupAsync(profile, "PreFailquestRepair");
        if (!bkRes.Success)
            return OperationResult.Fail($"Aborted repair because automatic safety backup failed: {bkRes.Message}");

        return await Task.Run(() =>
        {
            try
            {
                string dir = profile.FullPath;
                int restored = 0;

                foreach (string fqName in slot.ComponentFiles.Where(n => n.Contains("failquest", StringComparison.OrdinalIgnoreCase)))
                {
                    string src = Path.Combine(dir, fqName);
                    string targetName = Regex.Replace(fqName, @"_?failquest", string.Empty, RegexOptions.IgnoreCase);
                    if (targetName.Equals(fqName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string dst = Path.Combine(dir, targetName);
                    if (File.Exists(dst))
                        File.SetAttributes(dst, FileAttributes.Normal);

                    File.Copy(src, dst, overwrite: true);
                    restored++;
                    _log.Success($"Restored failquest recovery file: {fqName} -> {targetName}");
                }

                if (restored == 0)
                    return OperationResult.Fail("No matching _failquest files could be mapped for this Hero slot.");

                return OperationResult.Ok(
                    $"Repaired Hero {slot.HeroNumber} ({slot.SlotKindLabel}) using Fable III's Failquest recovery snapshot ({restored} file(s))!\n" +
                    "A Pre-Repair safety backup was created automatically on Tab 3.");
            }
            catch (Exception ex)
            {
                _log.Error("Failquest repair failed", ex);
                return OperationResult.Fail($"Save repair failed: {ex.Message}");
            }
        });
    }

    public async Task<OperationResult> CloneHeroSlotAsync(
        DetectedSaveProfile profile,
        HeroSaveSlotInfo sourceSlot,
        int targetHeroNumber,
        bool targetAsAutosave = false)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III before cloning a Hero slot.");

        if (targetHeroNumber is < 1 or > 12)
            return OperationResult.Fail("Target Hero slot number must be between 1 and 12.");

        if (sourceSlot.HeroNumber == targetHeroNumber && sourceSlot.IsAutosave == targetAsAutosave)
            return OperationResult.Fail("Source and target Hero slots are identical.");

        var (bkRes, _) = await _backupService.CreateProfileBackupAsync(profile, "PreSlotClone");
        if (!bkRes.Success)
            return OperationResult.Fail($"Aborted slot clone because automatic safety backup failed: {bkRes.Message}");

        return await Task.Run(() =>
        {
            try
            {
                string dir = profile.FullPath;
                int copied = 0;

                foreach (string srcName in sourceSlot.ComponentFiles)
                {
                    if (srcName.Contains("failquest", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string srcPath = Path.Combine(dir, srcName);
                    string dstName = srcName;

                    if (sourceSlot.IsAutosave && !targetAsAutosave)
                        dstName = Regex.Replace(dstName, @"_?autosave", string.Empty, RegexOptions.IgnoreCase);

                    dstName = Regex.Replace(
                        dstName,
                        $@"(\D){sourceSlot.HeroNumber}(\D|$)",
                        $"${{1}}{targetHeroNumber}${{2}}");

                    if (!sourceSlot.IsAutosave && targetAsAutosave && !dstName.Contains("autosave", StringComparison.OrdinalIgnoreCase))
                    {
                        dstName = Regex.Replace(
                            dstName,
                            $@"^(hero{targetHeroNumber})",
                            $"$1autosave",
                            RegexOptions.IgnoreCase);
                    }

                    if (dstName.Equals(srcName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string dstPath = Path.Combine(dir, dstName);
                    if (File.Exists(dstPath))
                        File.SetAttributes(dstPath, FileAttributes.Normal);

                    File.Copy(srcPath, dstPath, overwrite: true);
                    copied++;
                }

                if (copied == 0)
                    return OperationResult.Fail("No save files matched for cloning.");

                string targetKind = targetAsAutosave ? "Autosave" : "Manual Save";
                _log.Success($"Cloned Hero {sourceSlot.HeroNumber} ({sourceSlot.SlotKindLabel}) -> Hero {targetHeroNumber} ({targetKind}) [{copied} file(s)].");
                return OperationResult.Ok($"Cloned Hero {sourceSlot.HeroNumber} into Hero {targetHeroNumber} ({targetKind}) ({copied} files)!");
            }
            catch (Exception ex)
            {
                _log.Error("Hero slot clone failed", ex);
                return OperationResult.Fail($"Could not clone Hero slot: {ex.Message}");
            }
        });
    }

    // =========================================================================
    // 3. LIVE IN-GAME LUA SCRIPT INJECTOR (EXACT MyMod\MyScript01.lua + XLIVE BNK)
    // =========================================================================

    public Task<ScriptInjectorStatus> InspectScriptInjectorAsync(GameInstallInfo gameInfo) =>
        Task.Run(() => InspectScriptInjector(gameInfo));

    public ScriptInjectorStatus InspectScriptInjector(GameInstallInfo gameInfo)
    {
        ScriptInjectorStatus status = new();
        string contentDir = AppMetadata.GetTargetDlcContentDirectory();
        string xmbPath = Path.Combine(contentDir, "package_collection_info.xmb");

        status.HasScriptInjectorBnkInDlc = File.Exists(Path.Combine(contentDir, "ScriptInjector.bnk"));
        if (File.Exists(xmbPath))
        {
            try
            {
                status.IsScriptInjectorRegisteredInXmb =
                    File.ReadAllText(xmbPath).Contains("ScriptInjector.bnk", StringComparison.OrdinalIgnoreCase);
            }
            catch { }
        }

        if (!gameInfo.IsDetected)
        {
            status.Summary = "Select your Fable III folder on Tab 1 first.";
            return status;
        }

        string scriptsDir = Path.Combine(gameInfo.GameDirectory, "data", "scripts");
        string myModDir = Path.Combine(scriptsDir, "MyMod");
        string manifestPath = Path.Combine(gameInfo.GameDirectory, "data", "dir.manifest");
        string script01 = Path.Combine(myModDir, "MyScript01.lua");
        string script02 = Path.Combine(myModDir, "MyScript02.lua");

        status.DirManifestPath = manifestPath;
        status.Script01Path = script01;
        status.Script02Path = script02;
        status.HasMyModFolder = Directory.Exists(myModDir);
        status.HasScriptFilesInGame = status.HasScriptInjectorBnkInDlc;

        if (File.Exists(script01))
        {
            try
            {
                string preview = File.ReadAllText(script01);
                status.ActiveScript01Preview = preview;
                status.HasActiveScript01 = !string.IsNullOrWhiteSpace(preview)
                                           && !preview.TrimStart().StartsWith("-- FableFixer: Disarmed", StringComparison.OrdinalIgnoreCase);
            }
            catch { }
        }

        status.HasActiveScript02 = File.Exists(script02);

        if (File.Exists(manifestPath))
        {
            try
            {
                string mText = File.ReadAllText(manifestPath);
                status.HasManifestEntries = mText.Contains(DlcService.ManifestLine01, StringComparison.OrdinalIgnoreCase);
            }
            catch { }
        }

        if (!status.HasScriptInjectorBnkInDlc || !status.IsScriptInjectorRegisteredInXmb)
        {
            status.Summary = "ScriptInjector.bnk not yet registered in Xlive DLC — click 'Auto-Setup Script Injector' below!";
        }
        else if (!status.HasManifestEntries || !status.HasMyModFolder)
        {
            status.Summary = "ScriptInjector.bnk ready; click 'Auto-Setup Script Injector' to configure data\\scripts\\MyMod\\MyScript01.lua & dir.manifest.";
        }
        else if (status.HasActiveScript01)
        {
            status.Summary = "ScriptInjector ARMED ✓ — MyScript01.lua will execute automatically when you load your Hero save!";
        }
        else
        {
            status.Summary = "ScriptInjector Ready & Disarmed ✓ — click any cleaner or Hero editor button below to queue an edit!";
        }

        return status;
    }

    /// <summary>
    /// Automatically installs ScriptInjector.bnk + .dat into Xlive content\, registers it in XMB,
    /// creates data\scripts\MyMod\MyScript01.lua & MyScript02.lua, and updates data\dir.manifest cleanly.
    /// </summary>
    public async Task<OperationResult> AutoSetupScriptInjectorAsync(
        GameInstallInfo gameInfo,
        string? manualArchiveOrBnkPath = null,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!gameInfo.IsDetected)
            return OperationResult.Fail("Detect or select your Fable III folder on Tab 1 first.");

        string contentDir = AppMetadata.GetTargetDlcContentDirectory();
        OperationResult deployRes = await _dlcService.EnsureScriptInjectorDeployedAsync(
            contentDir,
            gameInfo.GameDirectory,
            manualArchiveOrBnkPath,
            forceRedownload: false,
            progress,
            cancellationToken,
            allowNetworkDownload: true);

        if (!deployRes.Success)
            return deployRes;

        await Task.Run(() => DlcService.EnsureScriptInjectorMyModAndManifest(gameInfo.GameDirectory, _log), cancellationToken);

        _log.Success("ScriptInjector fully configured (Xlive content\\ + XMB + data\\scripts\\MyMod\\MyScript01.lua + dir.manifest)!");
        return OperationResult.Ok(
            "ScriptInjector is ready!\n" +
            "• Deployed ScriptInjector.bnk + .dat into Xlive content\\ & registered in XMB\n" +
            "• Configured data\\scripts\\MyMod\\MyScript01.lua, MyScript02.lua & data\\dir.manifest\n\n" +
            "You can now arm Duplicate Weapon Cleanup or Live Hero Edits below.");
    }

    public async Task<OperationResult> ArmDuplicateWeaponCleanerScriptAsync(
        GameInstallInfo gameInfo,
        bool cleanCoinGolfDuplicates,
        bool cleanAllDlcWeaponDuplicates)
    {
        if (!gameInfo.IsDetected)
            return OperationResult.Fail("Select your Fable III folder on Tab 1 first.");

        // Auto-verify ScriptInjector is deployed into Xlive content\ + XMB so it actually runs in-game!
        string contentDir = AppMetadata.GetTargetDlcContentDirectory();
        await _dlcService.EnsureScriptInjectorDeployedAsync(
            contentDir, gameInfo.GameDirectory, null, false, null, CancellationToken.None, allowNetworkDownload: false);

        List<string> ids = new();
        if (cleanAllDlcWeaponDuplicates)
        {
            ids.AddRange(GetExtendedDuplicateWeaponSweepIds());
        }
        else if (cleanCoinGolfDuplicates)
        {
            ids.Add("ObjectInventoryLegendaryHammerHammerOfTheWhale");
            ids.Add("ObjectInventoryLegendarySwordThundaraga");
            ids.Add("ObjectInventoryLegendarySwordDonorKebab");
            ids.Add("ObjectInventoryHammerPreorder1");
            ids.Add("ObjectInventorySwordPreorder1");
            ids.Add("ObjectInventorySwordDlc01");
        }

        if (ids.Count == 0)
            return OperationResult.Fail("Check at least one duplicate cleanup option first.");

        StringBuilder lua = new();
        lua.AppendLine("-- FableFixer (TTT) : Duplicate Weapon Cleaner (MyScript01.lua)");
        lua.AppendLine("local hero = nil");
        lua.AppendLine("pcall(function() hero = GetLocalHero() end)");
        lua.AppendLine("if hero == nil then pcall(function() hero = QuestManager.HeroEntity end) end");
        lua.AppendLine("if hero ~= nil and _G.FF_DUP_DONE ~= true then");
        lua.AppendLine("    local targets = {");
        for (int i = 0; i < ids.Count; i++)
        {
            string comma = i < ids.Count - 1 ? "," : string.Empty;
            lua.AppendLine($"        \"{ids[i]}\"{comma}");
        }
        lua.AppendLine("    }");
        lua.AppendLine("    local removed = 0");
        lua.AppendLine("    for _, id in ipairs(targets) do");
        lua.AppendLine("        pcall(function()");
        lua.AppendLine("            local owned = Inventory.GetNumberOfItemsOfType(hero, id)");
        lua.AppendLine("            while owned ~= nil and owned > 1 do");
        lua.AppendLine("                Inventory.RemoveItemOfType(hero, id)");
        lua.AppendLine("                removed = removed + 1");
        lua.AppendLine("                owned = owned - 1");
        lua.AppendLine("            end");
        lua.AppendLine("        end)");
        lua.AppendLine("    end");
        lua.AppendLine("    _G.FF_DUP_DONE = true");
        lua.AppendLine("    if removed > 0 then");
        lua.AppendLine("        pcall(function()");
        lua.AppendLine("            GUI.DisplayMessageBox(\"FableFixer cleaned \" .. tostring(removed) .. \" duplicate weapon(s) from your Hero! Save your game, exit Fable III, and click Disarm in FableFixer.\")");
        lua.AppendLine("        end)");
        lua.AppendLine("    end");
        lua.AppendLine("end");

        return await WriteCustomLuaScriptAsync(
            gameInfo,
            lua.ToString(),
            "Duplicate Weapon Cleaner armed in MyScript01.lua!\n\n" +
            "Next steps:\n" +
            "1. Launch Fable III and load your Hero save (wait 2 seconds — a message box will confirm the duplicates were removed!).\n" +
            "2. Enter Sanctuary / verify your weapon rack now has 1 copy of each weapon, SAVE your game, then close Fable III.\n" +
            "3. Click 'Disarm / Clear Active Script' on Tab 8 so co-op stays clean!");
    }

    public async Task<OperationResult> ArmHeroStatsAndGiftsScriptAsync(
        GameInstallInfo gameInfo,
        int? goldDelta,
        int? guildSealsDelta,
        int? targetMorality,
        bool addMissingDlcGifts,
        FableLuaCatalogItem? singleItemToAdd = null,
        FableLuaCatalogItem? singleItemToRemoveOne = null)
    {
        if (!gameInfo.IsDetected)
            return OperationResult.Fail("Select your Fable III folder on Tab 1 first.");

        string contentDir = AppMetadata.GetTargetDlcContentDirectory();
        await _dlcService.EnsureScriptInjectorDeployedAsync(
            contentDir, gameInfo.GameDirectory, null, false, null, CancellationToken.None, allowNetworkDownload: false);

        StringBuilder lua = new();
        lua.AppendLine("-- FableFixer (TTT) : Live Hero & DLC Editor (MyScript01.lua)");
        lua.AppendLine("local hero = nil");
        lua.AppendLine("pcall(function() hero = GetLocalHero() end)");
        lua.AppendLine("if hero == nil then pcall(function() hero = QuestManager.HeroEntity end) end");
        lua.AppendLine("if hero ~= nil and _G.FF_EDIT_DONE ~= true then");
        lua.AppendLine("    _G.FF_EDIT_DONE = true");

        if (goldDelta.HasValue && goldDelta.Value != 0)
            lua.AppendLine($"    pcall(function() Money.Add(hero, {goldDelta.Value}, 0) end)");

        if (guildSealsDelta.HasValue && guildSealsDelta.Value != 0)
        {
            lua.AppendLine($"    pcall(function() Gameflow.RoadToRule.ADD_NUMBER_OF_GUILD_SEALS_TO_HERO({guildSealsDelta.Value}) end)");
            lua.AppendLine($"    pcall(function() Stats.ModifyGuildSeals(hero, {guildSealsDelta.Value}) end)");
        }

        if (targetMorality.HasValue)
        {
            int clamped = Math.Clamp(targetMorality.Value, -1000, 1000);
            lua.AppendLine($"    pcall(function() Debug.SetHeroMorality({clamped}) end)");
            lua.AppendLine($"    pcall(function() Stats.SetMorality(hero, {clamped}) end)");
        }

        if (addMissingDlcGifts)
        {
            List<FableLuaCatalogItem> gifts = GetLuaItemCatalog().ToList();
            lua.AppendLine("    local allGifts = {");
            for (int i = 0; i < gifts.Count; i++)
            {
                string comma = i < gifts.Count - 1 ? "," : string.Empty;
                lua.AppendLine($"        \"{gifts[i].ObjectId}\"{comma}");
            }
            lua.AppendLine("    }");
            lua.AppendLine("    for _, objId in ipairs(allGifts) do");
            lua.AppendLine("        pcall(function()");
            lua.AppendLine("            local cnt = Inventory.GetNumberOfItemsOfType(hero, objId)");
            lua.AppendLine("            if cnt == nil or cnt < 1 then");
            lua.AppendLine("                Inventory.AddItemOfType(hero, objId)");
            lua.AppendLine("            end");
            lua.AppendLine("        end)");
            lua.AppendLine("    end");
        }

        if (singleItemToAdd != null)
            lua.AppendLine($"    pcall(function() Inventory.AddItemOfType(hero, \"{singleItemToAdd.ObjectId}\") end)");

        if (singleItemToRemoveOne != null)
            lua.AppendLine($"    pcall(function() Inventory.RemoveItemOfType(hero, \"{singleItemToRemoveOne.ObjectId}\") end)");

        lua.AppendLine("    pcall(function()");
        lua.AppendLine("        GUI.DisplayMessageBox(\"FableFixer Hero edits applied! Save your game, close Fable III, and click Disarm in FableFixer.\")");
        lua.AppendLine("    end)");
        lua.AppendLine("end");

        return await WriteCustomLuaScriptAsync(
            gameInfo,
            lua.ToString(),
            "Hero Edit script armed in MyScript01.lua!\nLoad your Hero save in Fable III to apply changes, save your game, then click 'Disarm / Clear Active Script'.");
    }

    public Task<OperationResult> WriteCustomLuaScriptAsync(GameInstallInfo gameInfo, string luaCode, string? customSuccessMessage = null)
    {
        return Task.Run(() =>
        {
            if (!gameInfo.IsDetected)
                return OperationResult.Fail("Select your Fable III folder on Tab 1 first.");

            if (string.IsNullOrWhiteSpace(luaCode))
                return OperationResult.Fail("Lua script editor is empty.");

            try
            {
                DlcService.EnsureScriptInjectorMyModAndManifest(gameInfo.GameDirectory, _log);
                string script01 = Path.Combine(gameInfo.GameDirectory, "data", "scripts", "MyMod", "MyScript01.lua");
                File.WriteAllText(script01, luaCode.TrimEnd() + Environment.NewLine, new UTF8Encoding(false));

                _log.Success($"Wrote live Hero editor script -> {script01}");
                return OperationResult.Ok(
                    customSuccessMessage ?? "Saved MyScript01.lua successfully! Load your Hero save in Fable III to execute it.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed writing MyScript01.lua", ex);
                return OperationResult.Fail($"Could not write MyScript01.lua: {ex.Message}");
            }
        });
    }

    public Task<OperationResult> DisarmActiveScriptsAsync(GameInstallInfo gameInfo)
    {
        return Task.Run(() =>
        {
            if (!gameInfo.IsDetected)
                return OperationResult.Fail("Select your Fable III folder on Tab 1 first.");

            try
            {
                string myModDir = Path.Combine(gameInfo.GameDirectory, "data", "scripts", "MyMod");
                Directory.CreateDirectory(myModDir);

                File.WriteAllText(
                    Path.Combine(myModDir, "MyScript01.lua"),
                    DlcService.DisarmedScript01Content,
                    new UTF8Encoding(false));
                File.WriteAllText(
                    Path.Combine(myModDir, "MyScript02.lua"),
                    DlcService.CoinGolfExactOnceGuardLua,
                    new UTF8Encoding(false));

                _log.Success("Disarmed MyScript01.lua safely (clean for normal gameplay & co-op!).");
                return OperationResult.Ok("Disarmed MyScript01.lua safely. Your saves and co-op state are completely clean!");
            }
            catch (Exception ex)
            {
                _log.Error("Failed disarming scripts", ex);
                return OperationResult.Fail($"Could not disarm scripts: {ex.Message}");
            }
        });
    }

    // =========================================================================
    // 4. EXTERNAL TIMESLIP SAVE EDITOR v0.8 DOWNLOADER & LAUNCHER
    // =========================================================================

    public async Task<OperationResult> DownloadAndLaunchTimeslipSaveEditorAsync(
        string? manualArchiveOrExePath = null,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string toolsDir = Path.Combine(AppMetadata.GetToolsCacheDirectory(), "TimeslipSaveEditor");
        Directory.CreateDirectory(toolsDir);

        string? existingExe = Directory
            .EnumerateFiles(toolsDir, "*.exe", SearchOption.AllDirectories)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(manualArchiveOrExePath) && File.Exists(manualArchiveOrExePath))
        {
            if (manualArchiveOrExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo { FileName = manualArchiveOrExePath, UseShellExecute = true });
                _log.Success($"Launched manual Timeslip Save Editor: {Path.GetFileName(manualArchiveOrExePath)}");
                return OperationResult.Ok("Launched Timeslip Save Editor.");
            }

            if (await ExtractArchiveAsync(manualArchiveOrExePath, toolsDir, cancellationToken))
                existingExe = Directory.EnumerateFiles(toolsDir, "*.exe", SearchOption.AllDirectories).FirstOrDefault();
        }

        if (string.IsNullOrEmpty(existingExe))
        {
            DownloadResult dl = await _downloader.DownloadPackageAsync(
                DownloadCatalog.TimeslipSaveEditor, progress, forceRedownload: false, cancellationToken);

            if (!dl.Success)
            {
                return OperationResult.Fail(
                    "Could not auto-download Timeslip's Fable III Save Editor v0.8 from Wayback/SourceForge mirrors.\n" +
                    "Click 'Timeslip Nexus Page' or import fable3-saveeditor.7z manually.",
                    dl.ErrorMessage);
            }

            if (!await ExtractArchiveAsync(dl.LocalFilePath, toolsDir, cancellationToken))
                return OperationResult.Fail("Downloaded Timeslip archive could not be extracted.");

            existingExe = Directory.EnumerateFiles(toolsDir, "*.exe", SearchOption.AllDirectories).FirstOrDefault();
        }

        if (string.IsNullOrEmpty(existingExe) || !File.Exists(existingExe))
            return OperationResult.Fail("Timeslip Save Editor executable was not found after extraction.");

        Process.Start(new ProcessStartInfo
        {
            FileName = existingExe,
            WorkingDirectory = Path.GetDirectoryName(existingExe) ?? toolsDir,
            UseShellExecute = true
        });

        _log.Success($"Launched Timeslip's Fable III Save Editor ({Path.GetFileName(existingExe)}).");
        return OperationResult.Ok($"Launched {Path.GetFileName(existingExe)}!\n(Note: Timeslip's editor supports unencrypted/XLLN saves; for Official GFWL saves use FableFixer's Live Hero Editor right below!)");
    }

    // =========================================================================
    // 5. ARCHIVE HELPERS
    // =========================================================================

    private async Task<bool> ExtractArchiveAsync(string archivePath, string destinationDir, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationDir);

        if (MirrorDownloadService.ValidateLocalFile(archivePath, ExpectedFileFormat.Zip, 32, 200_000_000, out _))
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(archivePath, destinationDir, overwriteFiles: true), cancellationToken);
            return Directory.EnumerateFiles(destinationDir, "*", SearchOption.AllDirectories).Any();
        }

        string tarExe = Path.Combine(Environment.SystemDirectory, "tar.exe");
        if (!File.Exists(tarExe))
            return false;

        using Process proc = new()
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = tarExe,
                Arguments = $"-xf \"{archivePath}\" -C \"{destinationDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };

        proc.Start();
        await proc.WaitForExitAsync(cancellationToken);
        return proc.ExitCode == 0 && Directory.EnumerateFiles(destinationDir, "*", SearchOption.AllDirectories).Any();
    }
}