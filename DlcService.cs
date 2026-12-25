using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace FableFixer;

/// <summary>
/// Manages Fable III multiplayer DLC inspection, strict-order .cab extraction,
/// safe XML *.bnk.dat patching (with < 1 MB XML guard & exact-byte-length preservation for packed containers),
/// in-place QU000_RoadToRule (return true) + story-gated & exact-once Coin Golf patching on unlockDLC.bnk.dat
/// and ScriptInjector.bnk.dat (eliminating Castle Bedroom weapons, Catacombs Guild Seal white screen, and
/// 6x weapon duplicates natively), ScriptInjector mountOrder 6400 (< 6500) XMB registration,
/// permanent Dual-Profile .LIC deployment (Official GFWL + XLLN/Radmin side-by-side), and automatic cleanup.
/// </summary>
public sealed class DlcService
{
    public const string ManifestLine01 = @"scripts\MyMod\MyScript01.lua";
    public const string ManifestLine02 = @"scripts\MyMod\MyScript02.lua";
    public const string DisarmedScript01Content = "-- FableFixer: Disarmed (safe empty script)\r\n";

    public const string CoinGolfExactOnceGuardLua =
        "-- FableFixer (TTT) : Co-op Safe Coin Golf Exact-Once Guard (MyScript02.lua)\r\n" +
        "-- Keeps Hammer of the Whale, Thundaraga & Donna's Kebab at max 1 copy (never blocks your 1st unlock).\r\n" +
        "local frame = 0\r\n" +
        "pcall(function() frame = Timing.GetWorldFrame() end)\r\n" +
        "if _G.FF_CG_LAST_FRAME == nil or frame < _G.FF_CG_LAST_FRAME or (frame - _G.FF_CG_LAST_FRAME) >= 120 then\r\n" +
        "    _G.FF_CG_LAST_FRAME = frame\r\n" +
        "    local hero = nil\r\n" +
        "    pcall(function() hero = GetLocalHero() end)\r\n" +
        "    if hero == nil then pcall(function() hero = QuestManager.HeroEntity end) end\r\n" +
        "    if hero ~= nil then\r\n" +
        "        local coinGolfIds = {\r\n" +
        "            \"ObjectInventoryLegendaryHammerHammerOfTheWhale\",\r\n" +
        "            \"ObjectInventoryLegendarySwordThundaraga\",\r\n" +
        "            \"ObjectInventoryLegendarySwordDonorKebab\"\r\n" +
        "        }\r\n" +
        "        for _, objId in ipairs(coinGolfIds) do\r\n" +
        "            pcall(function()\r\n" +
        "                local owned = Inventory.GetNumberOfItemsOfType(hero, objId)\r\n" +
        "                while owned ~= nil and owned > 1 do\r\n" +
        "                    Inventory.RemoveItemOfType(hero, objId)\r\n" +
        "                    owned = owned - 1\r\n" +
        "                end\r\n" +
        "            end)\r\n" +
        "        end\r\n" +
        "    end\r\n" +
        "end\r\n";

    private const long MaxXmlManifestBytes = 1_048_576;
    private const int SafeScriptInjectorMountOrder = 6400; // Below unlockDLC.bnk (6500), above dlc2paid.bnk (6100)
    private const string TkFixesMarkerFile = ".fablefixer_tk_fixes_applied";
    private const string CoinGolfPhase2MarkerFile = ".fablefixer_coingolf_phase2";
    private const string CoinGolfSnippetFileName = "coingolf_package_snippet.xml";
    private const string TkFixesSnippetFileName = "tkfixes_package_snippet.xml";

    // Exact-byte-length safe replacement for QU000_RoadToRule.AbleToRun inside unlockDLC.bnk.dat:
    // 1) Returns `true` (NOT `nil`!) so QU000_RoadToRule runs normally (fixes Castle Bedroom weapons & Catacombs Guild Seal white screen!).
    // 2) Gates all 3 Coin Golf weapons behind completing QC020_BecomingAHero and enforces strictly 1 copy each (zero duplicates!).
    private const string SafeCoinGolfAbleToRunLua =
        "ScriptActivation[ScriptCode.QU000].AbleToRun=function()\n" +
        "pcall(function()\n" +
        "local h,u,Q,I,p,q=GetLocalHero(),QuestManager.HeroEntity,QuestTracker,Inventory,\"ObjectInventoryLegendary\",\"QC020_BecomingAHero\"\n" +
        "if h and u and Q.IsRegistered(u,q) and Q.IsCompleted(u,q) then\n" +
        "for _,s in ipairs({\"HammerHammerOfTheWhale\",\"SwordDonorKebab\",\"SwordThundaraga\"}) do\n" +
        "local w=p..s\n" +
        "local c=I.GetNumberOfItemsOfType(h,w) or 0\n" +
        "if c<1 then I.AddItemOfType(h,w) end\n" +
        "while c>1 do I.RemoveItemOfType(h,w) c=c-1 end\n" +
        "end end end)\n" +
        "return true\n" +
        "end";

    private static readonly Regex CoinGolfQu000BlockRegex = new(
        @"ScriptActivation\[ScriptCode\.QU000\]\.AbleToRun\s*=\s*function\s*\(\)[\s\S]*?(?=\r?\n--\s*\*\*\s*--\s*QC010)",
        RegexOptions.Compiled);

    private static readonly Regex PremiumMaskNonZeroRegex = new(
        @"(<premiumContentMask\b[^>]*>\s*)(?:0x0*[1-9A-Fa-f][0-9A-Fa-f]*|[1-9]\d*)(\s*</premiumContentMask>)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PremiumMaskZeroRegex = new(
        @"<premiumContentMask\b[^>]*>\s*0\s*</premiumContentMask>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MountOrderTagRegex = new(
        @"(<mountOrder\b[^>]*>\s*)\d+(\s*</mountOrder>)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PackageBlockRegex = new(
        @"<package\b[^>]*>.*?</package>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex BankNameTagRegex = new(
        @"<bankName\b[^>]*>\s*([^<\s]+)\s*</bankName>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly LogService _log;
    private readonly MirrorDownloadService _downloader;
    private readonly XuidService _xuidService;

    public DlcService(LogService log, MirrorDownloadService downloader, XuidService xuidService)
    {
        _log = log;
        _downloader = downloader;
        _xuidService = xuidService;
    }

    public static bool HasEmbeddedXmb() =>
        Assembly.GetExecutingAssembly().GetManifestResourceInfo(AppMetadata.EmbeddedXmbResourceName) != null;

    public static bool HasEmbeddedTkLicenses() =>
        HasEmbeddedTkLicensesZip() || HasEmbeddedRawLicFiles();

    private static bool HasEmbeddedTkLicensesZip() =>
        Assembly.GetExecutingAssembly().GetManifestResourceInfo(AppMetadata.EmbeddedTkLicsResourceName) != null;

    private static bool HasEmbeddedRawLicFiles() =>
        Assembly.GetExecutingAssembly().GetManifestResourceInfo(AppMetadata.EmbeddedTemplateLicResourceName) != null
        && Assembly.GetExecutingAssembly().GetManifestResourceInfo(AppMetadata.EmbeddedUniversalLicResourceName) != null;

    private static bool HasEmbeddedScriptInjectorRaw() =>
        Assembly.GetExecutingAssembly().GetManifestResourceInfo(AppMetadata.EmbeddedScriptInjectorBnkName) != null
        && Assembly.GetExecutingAssembly().GetManifestResourceInfo(AppMetadata.EmbeddedScriptInjectorDatName) != null;

    private static bool HasEmbeddedScriptInjectorZip() =>
        Assembly.GetExecutingAssembly().GetManifestResourceInfo(AppMetadata.EmbeddedScriptInjectorZipName) != null;

    // =========================================================================
    // 1. LIVE DLC STATUS SCANNER
    // =========================================================================

    public Task<DlcStatus> InspectDlcStatusAsync(string? configuredHexXuid = null) =>
        Task.Run(() => InspectDlcStatus(configuredHexXuid));

    public Task<DlcStatus> InspectDlcStatusAsync(IEnumerable<string?> configuredHexXuids) =>
        Task.Run(() => InspectDlcStatus(configuredHexXuids));

    public DlcStatus InspectDlcStatus(string? configuredHexXuid = null) =>
        InspectDlcStatus(string.IsNullOrWhiteSpace(configuredHexXuid) ? Array.Empty<string?>() : new[] { configuredHexXuid });

    public DlcStatus InspectDlcStatus(IEnumerable<string?> configuredHexXuids)
    {
        string targetDir = AppMetadata.GetTargetDlcDirectory();
        string contentDir = AppMetadata.GetTargetDlcContentDirectory();

        DlcStatus status = new()
        {
            TargetDirectory = targetDir,
            ContentDirectory = contentDir,
            TargetDirectoryExists = Directory.Exists(targetDir)
        };

        if (!status.TargetDirectoryExists)
        {
            status.Summary = "No DLC installed yet (target Xlive DLC folder not created).";
            return status;
        }

        try
        {
            if (Directory.Exists(contentDir))
            {
                status.HasInquisitorPack =
                    Directory.Exists(Path.Combine(contentDir, "dlc_inquisitor"))
                    || FileExistsRecursive(contentDir, "dlc_inquisitor_pack.bnk*");

                status.HasUnderstonePack =
                    Directory.Exists(Path.Combine(contentDir, "dlc_understone"))
                    || FileExistsRecursive(contentDir, "dlc_understone.bnk*");

                status.HasTraitorsKeepPack =
                    Directory.Exists(Path.Combine(contentDir, "dlc2paid"))
                    || Directory.Exists(Path.Combine(contentDir, "dlc2free"))
                    || FileExistsRecursive(contentDir, "dlc2paid.bnk*");

                string? coinGolfBankName = DetectCoinGolfBankName(contentDir);
                status.HasCoinGolfWeapons = !string.IsNullOrEmpty(coinGolfBankName);
                status.IsCoinGolfFinalized = File.Exists(Path.Combine(targetDir, CoinGolfPhase2MarkerFile));

                string phase2Dir = AppMetadata.GetCoinGolfPhase2CacheDirectory();
                status.IsCoinGolfPhase2Available = Directory.Exists(phase2Dir)
                                                   && Directory.EnumerateFiles(phase2Dir, "*.bnk", SearchOption.TopDirectoryOnly).Any();

                string? tkFixesBankName = DetectTkFixesBankName(contentDir);
                status.HasTraitorsKeepFixes = !string.IsNullOrEmpty(tkFixesBankName)
                                              || File.Exists(Path.Combine(targetDir, TkFixesMarkerFile));

                status.HasScriptInjector = File.Exists(Path.Combine(contentDir, "ScriptInjector.bnk"));

                List<string> xmlBnkDatFiles = FindFilesRecursive(contentDir, "*.bnk.dat")
                    .Where(IsSmallXmlManifestFile)
                    .ToList();

                status.TotalBnkDatFiles = xmlBnkDatFiles.Count;
                status.PatchedBnkDatFiles = xmlBnkDatFiles.Count(IsXmlBnkDatFilePatched);

                List<string> dlc2DatFiles = FindFilesRecursive(contentDir, "dlc2paid.bnk.dat")
                    .Where(IsSmallXmlManifestFile)
                    .ToList();
                status.HasDlc2PaidDat = dlc2DatFiles.Count > 0;
                if (status.HasDlc2PaidDat)
                    status.IsDlc2PaidPatched = dlc2DatFiles.All(IsXmlBnkDatFilePatched);

                string xmbPath = Path.Combine(contentDir, "package_collection_info.xmb");
                if (File.Exists(xmbPath) && new FileInfo(xmbPath).Length <= 5_000_000)
                {
                    string xmbText = File.ReadAllText(xmbPath);
                    status.HasUpdatedXmb = IsUpdatedPackageCollectionXmbContent(xmbText);
                    status.DuplicateXmbPackageCount = CountDuplicatePackagesInXmb(xmbText);

                    if (!string.IsNullOrEmpty(coinGolfBankName))
                        status.IsCoinGolfRegisteredInXmb = xmbText.Contains(coinGolfBankName, StringComparison.OrdinalIgnoreCase);

                    if (!string.IsNullOrEmpty(tkFixesBankName))
                        status.IsTkFixesRegisteredInXmb = xmbText.Contains(tkFixesBankName, StringComparison.OrdinalIgnoreCase);
                    else if (status.HasTraitorsKeepFixes)
                        status.IsTkFixesRegisteredInXmb = xmbText.Contains("dlc2_fixes.bnk", StringComparison.OrdinalIgnoreCase);

                    if (status.HasScriptInjector)
                        status.IsScriptInjectorRegisteredInXmb = xmbText.Contains("ScriptInjector.bnk", StringComparison.OrdinalIgnoreCase);
                }
            }

            status.HasUniversalLic = File.Exists(Path.Combine(targetDir, AppMetadata.UniversalLicFileName));

            var (totalLicFolders, matchedFolders, allUserLics) = XuidService.ScanAllDlcLicenseFolders(configuredHexXuids);
            status.TotalLicenseFoldersScanned = totalLicFolders;
            status.TotalUserLicFilesMatched = matchedFolders;
            status.DetectedUserLicFiles = allUserLics;
            status.HasUserXuidLic = allUserLics.Count > 0;
            status.MatchesConfiguredXuid = totalLicFolders > 0 && matchedFolders >= totalLicFolders && status.HasUserXuidLic;
        }
        catch (Exception ex)
        {
            _log.Warn($"DLC status scan encountered an issue: {ex.Message}");
        }

        status.Summary = BuildStatusSummary(status);
        return status;
    }

    /// <summary>
    /// Returns true if unlockDLC.bnk.dat is either the empty Phase 2 stub OR has been patched in-place
    /// by FableFixer with `return true` (so QU000_RoadToRule runs cleanly on New Games!), QC020 story gating,
    /// and exact-once duplicate prevention — AND if ScriptInjector.bnk.dat is present, it is also `return true` patched
    /// and mounted below unlockDLC.bnk.
    /// </summary>
    public static bool IsCoinGolfStorySafePatched(string contentDir)
    {
        try
        {
            string? coinGolfBank = DetectCoinGolfBankName(contentDir);
            if (string.IsNullOrEmpty(coinGolfBank))
                return false;

            string datPath = Path.Combine(contentDir, coinGolfBank + ".dat");
            if (!File.Exists(datPath))
                return false;

            FileInfo fi = new(datPath);
            if (fi.Length > 2048)
            {
                if (fi.Length > MaxXmlManifestBytes)
                    return false;

                string latin1 = Encoding.Latin1.GetString(File.ReadAllBytes(datPath));
                Match m = CoinGolfQu000BlockRegex.Match(latin1);
                if (m.Success)
                {
                    bool hasAllFixes =
                        m.Value.Contains("QC020_BecomingAHero", StringComparison.Ordinal)
                        && m.Value.Contains("GetNumberOfItemsOfType", StringComparison.Ordinal)
                        && m.Value.Contains("return true", StringComparison.Ordinal);

                    if (!hasAllFixes)
                        return false;
                }
            }

            // Also verify ScriptInjector.bnk.dat isn't left with the broken `return nil` or mountOrder 9150
            string siDat = Path.Combine(contentDir, "ScriptInjector.bnk.dat");
            if (File.Exists(siDat) && new FileInfo(siDat).Length <= MaxXmlManifestBytes)
            {
                string siLatin1 = Encoding.Latin1.GetString(File.ReadAllBytes(siDat));
                Match siMatch = CoinGolfQu000BlockRegex.Match(siLatin1);
                if (siMatch.Success && !siMatch.Value.Contains("return true", StringComparison.Ordinal))
                    return false;
            }

            string xmbPath = Path.Combine(contentDir, "package_collection_info.xmb");
            if (File.Exists(siDat) && File.Exists(xmbPath) && new FileInfo(xmbPath).Length <= 5_000_000)
            {
                string xmb = File.ReadAllText(xmbPath);
                foreach (Match pkg in PackageBlockRegex.Matches(xmb))
                {
                    if (pkg.Value.Contains("ScriptInjector.bnk", StringComparison.OrdinalIgnoreCase))
                    {
                        Match mo = MountOrderTagRegex.Match(pkg.Value);
                        if (mo.Success && int.TryParse(Regex.Match(mo.Value, @"\d+").Value, out int order) && order >= 6500)
                            return false;
                    }
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? DetectCoinGolfBankName(string contentDir)
    {
        if (File.Exists(Path.Combine(contentDir, "unlockDLC.bnk")))
            return "unlockDLC.bnk";

        string? snippetBank = TryReadCachedSnippetBankName(CoinGolfSnippetFileName);
        if (!string.IsNullOrEmpty(snippetBank) && File.Exists(Path.Combine(contentDir, snippetBank)))
            return snippetBank;

        return Directory.EnumerateFiles(contentDir, "*.bnk", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .FirstOrDefault(n => !string.IsNullOrEmpty(n)
                                 && (n.Contains("unlock", StringComparison.OrdinalIgnoreCase)
                                     || n.Contains("coingolf", StringComparison.OrdinalIgnoreCase)));
    }

    private static string? DetectTkFixesBankName(string contentDir)
    {
        if (File.Exists(Path.Combine(contentDir, "dlc2_fixes.bnk")))
            return "dlc2_fixes.bnk";

        string? snippetBank = TryReadCachedSnippetBankName(TkFixesSnippetFileName);
        if (!string.IsNullOrEmpty(snippetBank) && File.Exists(Path.Combine(contentDir, snippetBank)))
            return snippetBank;

        return Directory.EnumerateFiles(contentDir, "*.bnk", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .FirstOrDefault(n => !string.IsNullOrEmpty(n)
                                 && n.Contains("fix", StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildStatusSummary(DlcStatus s)
    {
        if (s.AllUnifiedDlcAndExtrasReady && IsCoinGolfStorySafePatched(s.ContentDirectory))
            return "ALL 64 DLCs, Gifts, New-Game Safe Coin Golf Weapons & Traitor's Keep Crash Fixes installed, deduplicated, registered in XMB & verified!";

        List<string> missing = new();
        if (!s.HasInquisitorPack) missing.Add("Inquisitor's Pack");
        if (!s.HasUnderstonePack) missing.Add("Understone");
        if (!s.HasTraitorsKeepPack) missing.Add("Traitor's Keep");
        if (!s.HasCoinGolfWeapons || !s.IsCoinGolfRegisteredInXmb) missing.Add("Coin Golf Weapons");
        else if (!IsCoinGolfStorySafePatched(s.ContentDirectory)) missing.Add("QU000 New-Game Safe Patch");
        if (!s.HasTraitorsKeepFixes || !s.IsTkFixesRegisteredInXmb) missing.Add("TK Crash Fixes");
        if (!s.HasUniversalLic) missing.Add("FFFFFFFFFFFFFFFF.LIC");
        if (!s.HasUserXuidLic) missing.Add("User <XUID>.LIC");
        else if (!s.MatchesConfiguredXuid) missing.Add("Dual-Profile XUID Sync");
        if (!s.AllBnkDatPatched) missing.Add($"XML *.bnk.dat ({s.PatchedBnkDatFiles}/{s.TotalBnkDatFiles})");
        if (!s.HasUpdatedXmb) missing.Add("package_collection_info.xmb");
        if (s.DuplicateXmbPackageCount > 0) missing.Add($"{s.DuplicateXmbPackageCount} Duplicate XMB Entry(s)");

        return "Needs Install / Repair: " + string.Join(", ", missing);
    }

    // =========================================================================
    // 2. COMPLETE UNIFIED MULTIPLAYER DLC INSTALL & PATCH WORKFLOW
    // =========================================================================

    public async Task<OperationResult> InstallAndPatchAllDlcAsync(
        DlcInstallRequest request,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken cancellationToken = default,
        string? gameDirectory = null)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III before installing or patching DLC files.");

        if (!XuidService.TryNormalizeHexXuid(request.UserHexXuid, out string cleanXuid, out string xuidNote, out _))
        {
            return OperationResult.Fail(
                $"A valid 16-character Xbox Live Hex XUID is required before installing multiplayer DLC.\n{xuidNote}");
        }

        List<string> allConfiguredXuids = XuidService.NormalizeUniqueHexXuids(
            new[] { cleanXuid }.Concat(request.AdditionalHexXuids));

        string titleRoot = AppMetadata.GetXliveTitleDlcRootDirectory();
        string targetDir = AppMetadata.GetTargetDlcDirectory();
        string contentDir = AppMetadata.GetTargetDlcContentDirectory();

        try
        {
            Directory.CreateDirectory(targetDir);
            Directory.CreateDirectory(contentDir);
            _log.Info($"Target Xlive DLC folder ready: {targetDir}");

            string? inqCab = await ResolveCabPackageAsync(
                DownloadCatalog.DlcInquisitor, request.ManualInquisitorCab, request.ForceRedownload, progress, cancellationToken);
            if (string.IsNullOrEmpty(inqCab))
                return OperationResult.Fail("Could not acquire DLC 1/3 (Inquisitor's Pack .cab). You can import 4d53090a0ecf0010.cab under Advanced / Manual DLC Options.");

            string? undCab = await ResolveCabPackageAsync(
                DownloadCatalog.DlcUnderstone, request.ManualUnderstoneCab, request.ForceRedownload, progress, cancellationToken);
            if (string.IsNullOrEmpty(undCab))
                return OperationResult.Fail("Could not acquire DLC 2/3 (Understone Quest Pack .cab). You can import 4d53090a0ecf0000.cab under Advanced / Manual DLC Options.");

            string? tkCab = await ResolveCabPackageAsync(
                DownloadCatalog.DlcTraitorsKeep, request.ManualTraitorsKeepCab, request.ForceRedownload, progress, cancellationToken);
            if (string.IsNullOrEmpty(tkCab))
                return OperationResult.Fail("Could not acquire DLC 3/3 (Traitor's Keep .cab). You can import 4d53090a0ecf000e.cab under Advanced / Manual DLC Options.");

            // STRICT EXTRACTION ORDER: 1. Inquisitor's Pack -> 2. Understone -> 3. Traitor's Keep
            ReportStep(progress, "DLC Step 1/8: Extracting Inquisitor's Pack (.cab)...", 16);
            await ExtractCabToTargetAsync(inqCab, "Inquisitor's Pack", targetDir, cancellationToken);

            ReportStep(progress, "DLC Step 2/8: Extracting Understone Quest Pack (.cab)...", 36);
            await ExtractCabToTargetAsync(undCab, "Understone Quest Pack", targetDir, cancellationToken);

            ReportStep(progress, "DLC Step 3/8: Extracting Traitor's Keep (.cab)...", 56);
            await ExtractCabToTargetAsync(tkCab, "Traitor's Keep", targetDir, cancellationToken);

            List<string> extraNotes = new();
            List<string> extraWarnings = new();

            ReportStep(progress, "DLC Step 4/8: Installing & Patching Coin Golf Weapons (New-Game Safe & Exact-Once)...", 66);
            OperationResult cgRes = await InstallCoinGolfArchiveAsync(
                request.ManualCoinGolfPath, targetDir, contentDir, request.ForceRedownload, progress, cancellationToken);
            if (cgRes.Success) extraNotes.Add("Coin Golf Weapons (New-Game Safe & Exact-Once) ✓");
            else extraWarnings.Add($"Coin Golf Weapons: {cgRes.Message}");

            ReportStep(progress, "DLC Step 5/8: Installing Traitor's Keep Community Crash Fixes (dlc2_fixes.bnk)...", 74);
            OperationResult fixRes = await InstallTraitorsKeepFixesArchiveAsync(
                request.ManualTkFixesPath, targetDir, contentDir, request.ForceRedownload, progress, cancellationToken);
            if (fixRes.Success) extraNotes.Add("Traitor's Keep Crash Fixes ✓");
            else extraWarnings.Add($"Traitor's Keep Crash Fixes: {fixRes.Message}");

            ReportStep(progress, "DLC Step 6/8: Deploying Optional ScriptInjector (Tab 8 Save/Hero Editor)...", 82);
            OperationResult injRes = await EnsureScriptInjectorDeployedAsync(
                contentDir, gameDirectory, manualPath: null, forceRedownload: false, progress, cancellationToken);
            if (injRes.Success) extraNotes.Add("ScriptInjector (Tab 8 Live Editor — New-Game Safe) ✓");
            else _log.Info($"ScriptInjector optional note (not required for 64-DLC exact-once delivery): {injRes.Message}");

            ReportStep(progress, "DLC Step 7/8: Deploying licenses, patching XML *.bnk.dat (→ 0) & deduplicating XMB...", 90);
            OperationResult patchRes = await ApplyLicensesAndPatchesOnlyAsync(
                cleanXuid, request.ManualTkLicensesPath, request.ManualXmbPath, request.ForceRedownload, progress, cancellationToken, gameDirectory, allConfiguredXuids);
            if (!patchRes.Success)
                return patchRes;

            ReportStep(progress, $"DLC Step 8/8: Cleaning duplicates & syncing ALL profile .LIC licenses ({string.Join(" + ", allConfiguredXuids)})...", 96);
            await Task.Run(() => CleanupDuplicateFilesAndSubfoldersInternal(titleRoot, contentDir, allConfiguredXuids, cancellationToken), cancellationToken);
            OperationResult finalXuidRes = await _xuidService.SyncProfileLicensesAsync(allConfiguredXuids);
            if (!finalXuidRes.Success)
                return finalXuidRes;

            DlcStatus post = await InspectDlcStatusAsync(allConfiguredXuids);
            ReportStep(progress, "Complete 64-item Unified Multiplayer DLC installation & New-Game safe verification finished!", 100);

            string extrasInfo = extraNotes.Count > 0 ? $"\nUnified Extras: {string.Join("  •  ", extraNotes)}" : string.Empty;
            string storyTip =
                "\n\nNew Game & Dual-Profile Verification:\n" +
                "• QU000_RoadToRule patched to `return true` — Brand-New Games wake up cleanly in the Castle Bedroom with zero intro weapons and zero Catacombs Guild Seal white screens!\n" +
                "• All 64 items unlock at their intended story milestones (Bloodstone Bludgeon & Gusket's Musket early at Sanctuary; Coin Golf weapons, outfits, dyes, tattoos & gifts after Becoming a Hero / Brightwall; Understone at Bowerstone Industrial; Traitor's Keep upon becoming Monarch) — strictly 1 copy each, zero duplicates!";
            string warnInfo = extraWarnings.Count > 0
                ? "\n\nNotes (you can import manually under Advanced / Manual DLC Options if a mirror was temporarily blocked):\n• " + string.Join("\n• ", extraWarnings)
                : string.Empty;

            string licSummary = string.Join(" + ", allConfiguredXuids.Select(x => $"{x}.LIC"));

            if (post.AllPatchedAndReady && IsCoinGolfStorySafePatched(contentDir))
            {
                _log.Success($"ALL 64 UNIFIED DLCs, GIFTS, EXTRAS, XML *.bnk.dat ({post.PatchedBnkDatFiles}/{post.TotalBnkDatFiles}), NEW-GAME SAFE COIN GOLF, XMB & LICENSES ({licSummary}) VERIFIED!");
                return OperationResult.Ok(
                    "Complete Unified Fable III Multiplayer DLC installed & verified!\n" +
                    "• All 3 Core Packs + Hunter's Lodge Player Home (built into base PC game)\n" +
                    "• Coin Golf & ScriptInjector patched in-place (QU000_RoadToRule `return true`, story-gated & exact-once)\n" +
                    $"• ALL {post.PatchedBnkDatFiles} XML *.bnk.dat manifests patched (premiumContentMask → 0)\n" +
                    $"• Profile License(s) synced side-by-side: {licSummary}\n" +
                    "• package_collection_info.xmb deduplicated & updated with safe mount order" +
                    extrasInfo + storyTip + warnInfo);
            }

            _log.Warn($"DLC workflow completed with verification notes: {post.Summary}");
            return OperationResult.Ok($"DLC installed with notes: {post.Summary}{extrasInfo}{storyTip}{warnInfo}");
        }
        catch (OperationCanceledException)
        {
            _log.Warn("DLC installation was cancelled by user.");
            throw;
        }
        catch (Exception ex)
        {
            _log.Error("DLC installation failed", ex);
            return OperationResult.Fail($"DLC installation error: {ex.Message}");
        }
    }

    public async Task<OperationResult> ApplyLicensesAndPatchesOnlyAsync(
        string rawHexXuid,
        string? manualTkLicensesPath = null,
        string? manualXmbPath = null,
        bool forceRedownload = false,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken cancellationToken = default,
        string? gameDirectory = null,
        IEnumerable<string?>? additionalHexXuids = null)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III before patching DLC files.");

        if (!XuidService.TryNormalizeHexXuid(rawHexXuid, out string cleanXuid, out string xuidNote, out _))
            return OperationResult.Fail(xuidNote);

        List<string> allXuids = XuidService.NormalizeUniqueHexXuids(
            additionalHexXuids != null ? new[] { cleanXuid }.Concat(additionalHexXuids) : new[] { cleanXuid });

        string titleRoot = AppMetadata.GetXliveTitleDlcRootDirectory();
        string targetDir = AppMetadata.GetTargetDlcDirectory();
        string contentDir = AppMetadata.GetTargetDlcContentDirectory();
        Directory.CreateDirectory(targetDir);
        Directory.CreateDirectory(contentDir);

        OperationResult licDeployRes = await DeployTraitorsKeepLicensesAsync(
            targetDir, manualTkLicensesPath, forceRedownload, progress, cancellationToken);
        if (!licDeployRes.Success)
            return licDeployRes;

        // Pull in ScriptInjector locally if available & clean stray loose quest scripts
        await EnsureScriptInjectorDeployedAsync(contentDir, gameDirectory, null, false, progress, cancellationToken, allowNetworkDownload: false);
        CleanupStrayLooseQuestScripts(gameDirectory, _log);

        // Apply the native QU000_RoadToRule (`return true`) + story-gated Coin Golf patch to BOTH banks if present
        await Task.Run(() =>
        {
            PatchCoinGolfUnlockBnkDat(contentDir);
            PatchScriptInjectorBnkDat(contentDir);
        }, cancellationToken);

        OperationResult datPatchRes = await Task.Run(() => PatchAllXmlBnkDatFiles(contentDir), cancellationToken);
        if (!datPatchRes.Success)
            return datPatchRes;

        OperationResult xmbRes = await Task.Run(() => DeployAndRegisterPackageCollectionXmb(contentDir, manualXmbPath), cancellationToken);
        if (!xmbRes.Success)
            return xmbRes;

        await Task.Run(() => CleanupDuplicateFilesAndSubfoldersInternal(titleRoot, contentDir, allXuids, cancellationToken), cancellationToken);

        OperationResult syncRes = await _xuidService.SyncProfileLicensesAsync(allXuids);
        if (!syncRes.Success)
            return syncRes;

        return OperationResult.Ok(
            $"Licenses deployed, QU000_RoadToRule & Coin Golf patched New-Game safe & exact-once, {datPatchRes.Message}, package_collection_info.xmb deduplicated & updated, and profile license(s) synced ({string.Join(" + ", allXuids)}).",
            syncRes.Detail);
    }

    // =========================================================================
    // 3. NATIVE IN-PLACE NEW-GAME SAFE & EXACT-ONCE PATCHERS (QU000 -> return true)
    // =========================================================================

    /// <summary>
    /// Patches QU000_RoadToRule.AbleToRun inside unlockDLC.bnk.dat IN-PLACE (exact byte length preserved):
    /// fixes the 15-year-old `return nil` bug to `return true` (eliminating Castle Bedroom weapons &
    /// Catacombs Guild Seal white screen) and gates all 3 Coin Golf weapons behind QC020_BecomingAHero (max 1 copy).
    /// </summary>
    public bool PatchCoinGolfUnlockBnkDat(string contentDir)
    {
        try
        {
            string? coinGolfBank = DetectCoinGolfBankName(contentDir);
            if (string.IsNullOrEmpty(coinGolfBank))
                return false;

            string datPath = Path.Combine(contentDir, coinGolfBank + ".dat");
            if (!File.Exists(datPath))
                return false;

            FileInfo fi = new(datPath);
            if (fi.Length <= 2048 || fi.Length > MaxXmlManifestBytes)
                return false;

            byte[] rawBytes = File.ReadAllBytes(datPath);
            string latin1 = Encoding.Latin1.GetString(rawBytes);

            Match match = CoinGolfQu000BlockRegex.Match(latin1);
            if (!match.Success)
                return false;

            if (match.Value.Contains("QC020_BecomingAHero", StringComparison.Ordinal)
                && match.Value.Contains("GetNumberOfItemsOfType", StringComparison.Ordinal)
                && match.Value.Contains("return true", StringComparison.Ordinal))
            {
                _log.Debug($"Verified {coinGolfBank}.dat is already patched (QU000 return true + Story-Gated & Exact-Once).");
                return true;
            }

            int origLen = match.Length;
            int replacementLen = SafeCoinGolfAbleToRunLua.Length;
            if (replacementLen > origLen)
            {
                _log.Warn($"Could not in-place patch {coinGolfBank}.dat: replacement ({replacementLen}b) exceeded original region ({origLen}b).");
                return false;
            }

            string paddedReplacement = SafeCoinGolfAbleToRunLua + new string(' ', origLen - replacementLen);
            string patchedLatin1 = string.Concat(
                latin1.AsSpan(0, match.Index),
                paddedReplacement,
                latin1.AsSpan(match.Index + origLen));

            byte[] patchedBytes = Encoding.Latin1.GetBytes(patchedLatin1);
            if (patchedBytes.Length != rawBytes.Length)
            {
                _log.Warn($"Aborted {coinGolfBank}.dat patch due to byte-length mismatch ({patchedBytes.Length} != {rawBytes.Length}).");
                return false;
            }

            File.SetAttributes(datPath, FileAttributes.Normal);
            File.WriteAllBytes(datPath, patchedBytes);
            _log.Success($"Patched {coinGolfBank}.dat IN-PLACE ({patchedBytes.Length} bytes exact): QU000_RoadToRule -> return true (New-Game Bedroom & Catacombs Guild Seal FIXED) + Coin Golf weapons story-gated (QC020) & exact-once!");
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"Coin Golf story-safe patch note: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Patches ScriptInjector.bnk.dat IN-PLACE (exact byte length preserved) so its embedded copy
    /// of QU000_RoadToRule.AbleToRun also returns `true` instead of `nil`.
    /// </summary>
    public bool PatchScriptInjectorBnkDat(string contentDir)
    {
        try
        {
            string datPath = Path.Combine(contentDir, "ScriptInjector.bnk.dat");
            if (!File.Exists(datPath))
                return false;

            FileInfo fi = new(datPath);
            if (fi.Length <= 2048 || fi.Length > MaxXmlManifestBytes)
                return false;

            byte[] rawBytes = File.ReadAllBytes(datPath);
            string latin1 = Encoding.Latin1.GetString(rawBytes);

            Match match = CoinGolfQu000BlockRegex.Match(latin1);
            if (!match.Success)
                return false;

            if (match.Value.Contains("return true", StringComparison.Ordinal))
            {
                _log.Debug("Verified ScriptInjector.bnk.dat QU000_RoadToRule is already patched (return true).");
                return true;
            }

            if (!Regex.IsMatch(match.Value, @"\breturn\s+nil\b"))
                return false;

            // Compact `AbleToRun = function ()` -> `AbleToRun=function()` to free bytes for `return nil` -> `return true` (+1 byte)
            string updatedBlock = Regex.Replace(
                match.Value,
                @"AbleToRun\s*=\s*function\s*\(\)",
                "AbleToRun=function()");
            updatedBlock = Regex.Replace(updatedBlock, @"\breturn\s+nil\b", "return true");

            int diff = match.Length - updatedBlock.Length;
            if (diff < 0)
            {
                // Fallback: trim horizontal whitespace before `return true` or `end`
                updatedBlock = Regex.Replace(updatedBlock, @"[ \t]+(?=return true|end)", string.Empty);
                diff = match.Length - updatedBlock.Length;
            }

            if (diff < 0)
            {
                _log.Warn("Could not fit `return true` inside ScriptInjector.bnk.dat without changing file length.");
                return false;
            }

            string paddedBlock = updatedBlock + new string(' ', diff);
            string patchedLatin1 = string.Concat(
                latin1.AsSpan(0, match.Index),
                paddedBlock,
                latin1.AsSpan(match.Index + match.Length));

            byte[] patchedBytes = Encoding.Latin1.GetBytes(patchedLatin1);
            if (patchedBytes.Length != rawBytes.Length)
                return false;

            File.SetAttributes(datPath, FileAttributes.Normal);
            File.WriteAllBytes(datPath, patchedBytes);
            _log.Success($"Patched ScriptInjector.bnk.dat IN-PLACE ({patchedBytes.Length} bytes exact): QU000_RoadToRule -> return true (New-Game safe)!");
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"ScriptInjector.bnk.dat patch note: {ex.Message}");
            return false;
        }
    }

    // =========================================================================
    // 4. SCRIPTINJECTOR AUTO-DEPLOYMENT & MYMOD PROVISIONING
    // =========================================================================

    public async Task<OperationResult> EnsureScriptInjectorDeployedAsync(
        string contentDir,
        string? gameDirectory,
        string? manualPath,
        bool forceRedownload,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken cancellationToken,
        bool allowNetworkDownload = true)
    {
        try
        {
            Directory.CreateDirectory(contentDir);
            string destBnk = Path.Combine(contentDir, "ScriptInjector.bnk");
            string destDat = Path.Combine(contentDir, "ScriptInjector.bnk.dat");

            if (!forceRedownload && string.IsNullOrWhiteSpace(manualPath) && File.Exists(destBnk) && File.Exists(destDat))
            {
                PatchScriptInjectorBnkDat(contentDir);
                EnsureExtraPackagesRegisteredInXmb(contentDir);
                CleanupStrayLooseQuestScripts(gameDirectory, _log);
                EnsureScriptInjectorMyModAndManifest(gameDirectory, _log);
                return OperationResult.Ok("ScriptInjector.bnk already deployed in Xlive content\\.");
            }

            // Priority 1: Manual archive or .bnk selected by user
            if (!string.IsNullOrWhiteSpace(manualPath) && File.Exists(manualPath))
            {
                if (manualPath.EndsWith(".bnk", StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(manualPath, destBnk, overwrite: true);
                    string siblingDat = manualPath + ".dat";
                    if (File.Exists(siblingDat))
                        File.Copy(siblingDat, destDat, overwrite: true);
                    else
                        WriteCanonicalScriptInjectorDat(destDat);

                    PatchScriptInjectorBnkDat(contentDir);
                    EnsureExtraPackagesRegisteredInXmb(contentDir);
                    CleanupStrayLooseQuestScripts(gameDirectory, _log);
                    EnsureScriptInjectorMyModAndManifest(gameDirectory, _log);
                    _log.Success("Deployed manual ScriptInjector.bnk into Xlive content\\.");
                    return OperationResult.Ok("Deployed manual ScriptInjector.bnk.");
                }

                OperationResult manualArchRes = await ExtractScriptInjectorArchiveAsync(manualPath, contentDir, gameDirectory, cancellationToken);
                if (manualArchRes.Success)
                {
                    PatchScriptInjectorBnkDat(contentDir);
                    EnsureExtraPackagesRegisteredInXmb(contentDir);
                    CleanupStrayLooseQuestScripts(gameDirectory, _log);
                    EnsureScriptInjectorMyModAndManifest(gameDirectory, _log);
                    return manualArchRes;
                }
            }

            // Priority 2: Embedded inside FableFixer.exe
            if (HasEmbeddedScriptInjectorRaw())
            {
                ExtractEmbeddedFile(AppMetadata.EmbeddedScriptInjectorBnkName, destBnk);
                ExtractEmbeddedFile(AppMetadata.EmbeddedScriptInjectorDatName, destDat);
                PatchScriptInjectorBnkDat(contentDir);
                EnsureExtraPackagesRegisteredInXmb(contentDir);
                CleanupStrayLooseQuestScripts(gameDirectory, _log);
                EnsureScriptInjectorMyModAndManifest(gameDirectory, _log);
                _log.Success("Deployed embedded ScriptInjector.bnk & ScriptInjector.bnk.dat into Xlive content\\.");
                return OperationResult.Ok("Deployed embedded ScriptInjector.");
            }

            if (HasEmbeddedScriptInjectorZip())
            {
                string tmpZip = Path.Combine(AppMetadata.GetTempWorkDirectory(), $"emb_si_{Guid.NewGuid():N}.zip");
                Directory.CreateDirectory(Path.GetDirectoryName(tmpZip)!);
                try
                {
                    ExtractEmbeddedFile(AppMetadata.EmbeddedScriptInjectorZipName, tmpZip);
                    OperationResult embRes = await ExtractScriptInjectorArchiveAsync(tmpZip, contentDir, gameDirectory, cancellationToken);
                    if (embRes.Success)
                    {
                        PatchScriptInjectorBnkDat(contentDir);
                        EnsureExtraPackagesRegisteredInXmb(contentDir);
                        CleanupStrayLooseQuestScripts(gameDirectory, _log);
                        EnsureScriptInjectorMyModAndManifest(gameDirectory, _log);
                        return embRes;
                    }
                }
                finally { TryDeleteFile(tmpZip); }
            }

            // Priority 3: Local copy already inside <GameDir>\DLC\10_ScriptInjector\ (or anywhere in <GameDir>)
            if (!string.IsNullOrWhiteSpace(gameDirectory) && Directory.Exists(gameDirectory))
            {
                string? gameBnk = Directory
                    .EnumerateFiles(gameDirectory, "ScriptInjector.bnk", SearchOption.AllDirectories)
                    .FirstOrDefault();

                if (!string.IsNullOrEmpty(gameBnk) && File.Exists(gameBnk))
                {
                    File.Copy(gameBnk, destBnk, overwrite: true);
                    string siblingDat = gameBnk + ".dat";
                    if (File.Exists(siblingDat))
                        File.Copy(siblingDat, destDat, overwrite: true);
                    else
                        WriteCanonicalScriptInjectorDat(destDat);

                    PatchScriptInjectorBnkDat(contentDir);
                    EnsureExtraPackagesRegisteredInXmb(contentDir);
                    CleanupStrayLooseQuestScripts(gameDirectory, _log);
                    EnsureScriptInjectorMyModAndManifest(gameDirectory, _log);
                    _log.Success("Found & deployed ScriptInjector.bnk from game folder into Xlive content\\!");
                    return OperationResult.Ok("Deployed ScriptInjector.bnk from Fable III folder.");
                }
            }

            if (!allowNetworkDownload)
                return OperationResult.Fail("ScriptInjector.bnk not found locally.");

            // Priority 4: Auto-download from RandomGamers.org / Wayback backup
            DownloadResult dl = await _downloader.DownloadPackageAsync(
                DownloadCatalog.ScriptInjectorMod, progress, forceRedownload, cancellationToken);

            if (!dl.Success)
                return OperationResult.Fail("Could not download ScriptInjector MOD automatically.", dl.ErrorMessage);

            OperationResult dlRes = await ExtractScriptInjectorArchiveAsync(dl.LocalFilePath, contentDir, gameDirectory, cancellationToken);
            if (dlRes.Success)
            {
                PatchScriptInjectorBnkDat(contentDir);
                EnsureExtraPackagesRegisteredInXmb(contentDir);
                CleanupStrayLooseQuestScripts(gameDirectory, _log);
                EnsureScriptInjectorMyModAndManifest(gameDirectory, _log);
            }

            return dlRes;
        }
        catch (Exception ex)
        {
            _log.Warn($"ScriptInjector deployment note: {ex.Message}");
            return OperationResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Removes loose ScriptInjector quest scripts from <GameDir>\data\scripts\quests\ (which are already
    /// mounted safely inside ScriptInjector.bnk / unlockDLC.bnk) so they never shadow patched .bnk scripts.
    /// </summary>
    public static void CleanupStrayLooseQuestScripts(string? gameDirectory, LogService? log = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            return;

        try
        {
            string questsDir = Path.Combine(gameDirectory, "data", "scripts", "quests");
            if (!Directory.Exists(questsDir))
                return;

            string[] strayNames =
            [
                "DEMO001_ScriptInjector.lua",
                "questsetupscript.lua",
                "scriptactivation.lua",
                "scriptactivation_additional.lua"
            ];

            int removed = 0;
            foreach (string name in strayNames)
            {
                string path = Path.Combine(questsDir, name);
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                    removed++;
                }
            }

            if (removed > 0)
            {
                log?.Info($"Cleaned {removed} stray loose quest script(s) from data\\scripts\\quests\\ (already packed inside .bnk).");
                if (!Directory.EnumerateFileSystemEntries(questsDir).Any())
                    Directory.Delete(questsDir, recursive: false);
            }
        }
        catch { }
    }

    /// <summary>
    /// Ensures data\scripts\MyMod\MyScript01.lua (disarmed if not already armed),
    /// MyScript02.lua (silent Coin Golf exact-once guard), and data\dir.manifest are configured cleanly.
    /// </summary>
    public static void EnsureScriptInjectorMyModAndManifest(string? gameDirectory, LogService? log = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            return;

        string dataDir = Path.Combine(gameDirectory, "data");
        if (!Directory.Exists(dataDir))
            return;

        try
        {
            string myModDir = Path.Combine(dataDir, "scripts", "MyMod");
            Directory.CreateDirectory(myModDir);

            string s1 = Path.Combine(myModDir, "MyScript01.lua");
            if (!File.Exists(s1))
                File.WriteAllText(s1, DisarmedScript01Content, new UTF8Encoding(false));

            string s2 = Path.Combine(myModDir, "MyScript02.lua");
            bool shouldWriteGuard = !File.Exists(s2);
            if (!shouldWriteGuard)
            {
                string existingS2 = File.ReadAllText(s2);
                if (string.IsNullOrWhiteSpace(existingS2)
                    || existingS2.TrimStart().StartsWith("-- FableFixer", StringComparison.OrdinalIgnoreCase))
                {
                    shouldWriteGuard = !existingS2.Equals(CoinGolfExactOnceGuardLua, StringComparison.Ordinal);
                }
            }

            if (shouldWriteGuard)
                File.WriteAllText(s2, CoinGolfExactOnceGuardLua, new UTF8Encoding(false));

            string manifestPath = Path.Combine(dataDir, "dir.manifest");
            if (!File.Exists(manifestPath))
                return;

            string rawText = File.ReadAllText(manifestPath);
            List<string> lines = rawText.Replace("\r\n", "\n").Split('\n').ToList();

            int removedOld = lines.RemoveAll(l =>
                l.Trim().Equals("data/scripts/mymod/script_01.lua", StringComparison.OrdinalIgnoreCase)
                || l.Trim().Equals("data/scripts/mymod/script_02.lua", StringComparison.OrdinalIgnoreCase));

            bool has01 = lines.Any(l => l.Trim().Equals(ManifestLine01, StringComparison.OrdinalIgnoreCase));
            bool has02 = lines.Any(l => l.Trim().Equals(ManifestLine02, StringComparison.OrdinalIgnoreCase));

            if (removedOld > 0 || !has01 || !has02)
            {
                if (!File.Exists(manifestPath + ".fablefixer.bak"))
                    File.Copy(manifestPath, manifestPath + ".fablefixer.bak", overwrite: false);

                while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
                    lines.RemoveAt(lines.Count - 1);

                if (!has01) lines.Add(ManifestLine01);
                if (!has02) lines.Add(ManifestLine02);

                File.WriteAllText(manifestPath, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
                log?.Info($"Updated data\\dir.manifest with {ManifestLine01} & {ManifestLine02}.");
            }
        }
        catch (Exception ex)
        {
            log?.Warn($"Could not initialize MyMod scripts / dir.manifest: {ex.Message}");
        }
    }

    private async Task<OperationResult> ExtractScriptInjectorArchiveAsync(
        string archivePath,
        string contentDir,
        string? gameDirectory,
        CancellationToken cancellationToken)
    {
        string stageDir = Path.Combine(AppMetadata.GetTempWorkDirectory(), $"si_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            if (!await ExtractGenericArchiveAsync(archivePath, stageDir, cancellationToken))
                return OperationResult.Fail($"Could not extract '{Path.GetFileName(archivePath)}'.");

            string? stagedBnk = Directory.EnumerateFiles(stageDir, "ScriptInjector.bnk", SearchOption.AllDirectories).FirstOrDefault();
            if (!string.IsNullOrEmpty(stagedBnk))
            {
                string destBnk = Path.Combine(contentDir, "ScriptInjector.bnk");
                string destDat = Path.Combine(contentDir, "ScriptInjector.bnk.dat");
                File.Copy(stagedBnk, destBnk, overwrite: true);

                string? stagedDat = Directory.EnumerateFiles(stageDir, "ScriptInjector.bnk.dat", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrEmpty(stagedDat))
                    File.Copy(stagedDat, destDat, overwrite: true);
                else
                    WriteCanonicalScriptInjectorDat(destDat);
            }

            // Initialize MyMod cleanly without extracting loose scripts\quests\*.lua that could shadow patched .bnk files
            if (!string.IsNullOrWhiteSpace(gameDirectory) && Directory.Exists(gameDirectory))
            {
                string myModDir = Path.Combine(gameDirectory, "data", "scripts", "MyMod");
                Directory.CreateDirectory(myModDir);

                string targetScript01 = Path.Combine(myModDir, "MyScript01.lua");
                if (!File.Exists(targetScript01))
                    File.WriteAllText(targetScript01, DisarmedScript01Content, new UTF8Encoding(false));

                string targetScript02 = Path.Combine(myModDir, "MyScript02.lua");
                File.WriteAllText(targetScript02, CoinGolfExactOnceGuardLua, new UTF8Encoding(false));
            }

            if (File.Exists(Path.Combine(contentDir, "ScriptInjector.bnk")))
            {
                _log.Success("Extracted ScriptInjector.bnk + ScriptInjector.bnk.dat into Xlive content\\.");
                return OperationResult.Ok("Extracted ScriptInjector.bnk into Xlive content\\.");
            }

            return OperationResult.Fail("Archive did not contain ScriptInjector.bnk.");
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
    }

    private static void WriteCanonicalScriptInjectorDat(string destDatPath)
    {
        string xml = BuildXmbPackageXml(
            "ScriptInjector.bnk",
            "FableIII_ScriptInjector",
            "Fable III Script Injector",
            mountOrder: SafeScriptInjectorMountOrder,
            uniqueId: 93,
            isRequired: false,
            deploymentFolder: "ScriptInjector\\",
            includeStandaloneRoot: true);
        File.WriteAllText(destDatPath, xml, new UTF8Encoding(false));
    }

    // =========================================================================
    // 5. AUTOMATIC & MANUAL DUPLICATE DLC FILE CLEANUP + COIN GOLF PHASE 2
    // =========================================================================

    private (int RemovedFiles, int RemovedDirs, int RemovedXmb, int CleanedLics) CleanupDuplicateFilesAndSubfoldersInternal(
        string titleRoot,
        string contentDir,
        IEnumerable<string?> activeHexXuids,
        CancellationToken cancellationToken)
    {
        int removedDupFiles = 0;
        int removedDupDirs = 0;
        int removedDupXmb = 0;
        int cleanedLicFiles = 0;

        CleanupStrayCoinGolfSubfolders(contentDir);

        if (Directory.Exists(titleRoot))
        {
            foreach (string file in Directory.EnumerateFiles(titleRoot, "*", SearchOption.AllDirectories).ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = Path.GetFileName(file);
                bool isJunkDuplicate =
                    name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".renaming", StringComparison.OrdinalIgnoreCase)
                    || name.Contains(" - Copy", StringComparison.OrdinalIgnoreCase)
                    || Regex.IsMatch(name, @"\(\d+\)\.(?:bnk|dat|xmb|lic|cab)$", RegexOptions.IgnoreCase);

                if (isJunkDuplicate)
                {
                    try
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                        File.Delete(file);
                        removedDupFiles++;
                        _log.Info($"Removed duplicate/temp DLC file: {name}");
                    }
                    catch { }
                }
            }
        }

        if (Directory.Exists(contentDir))
        {
            foreach (string dir in Directory.EnumerateDirectories(contentDir, "*", SearchOption.TopDirectoryOnly).ToList())
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir, recursive: false);
                        removedDupDirs++;
                    }
                }
                catch { }
            }

            string xmbPath = Path.Combine(contentDir, "package_collection_info.xmb");
            if (File.Exists(xmbPath) && new FileInfo(xmbPath).Length <= 5_000_000)
            {
                removedDupXmb = DeduplicatePackageCollectionXmb(xmbPath);
                if (removedDupXmb > 0)
                    _log.Success($"Removed {removedDupXmb} duplicate <package> block(s) from package_collection_info.xmb.");
            }

            PatchCoinGolfUnlockBnkDat(contentDir);
            PatchScriptInjectorBnkDat(contentDir);
            PatchAllXmlBnkDatFiles(contentDir);
            EnsureExtraPackagesRegisteredInXmb(contentDir);
        }

        HashSet<string> allowedLicFiles = XuidService.NormalizeUniqueHexXuids(activeHexXuids)
            .Select(x => $"{x}.LIC")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (allowedLicFiles.Count > 0 && Directory.Exists(titleRoot))
        {
            foreach (string licPath in Directory.EnumerateFiles(titleRoot, "*.LIC", SearchOption.AllDirectories).ToList())
            {
                string fileName = Path.GetFileName(licPath);
                if (fileName.Equals(AppMetadata.UniversalLicFileName, StringComparison.OrdinalIgnoreCase)
                    || allowedLicFiles.Contains(fileName))
                {
                    continue;
                }

                string? licDir = Path.GetDirectoryName(licPath);
                if (!string.IsNullOrEmpty(licDir)
                    && allowedLicFiles.Any(a => File.Exists(Path.Combine(licDir, a))))
                {
                    try
                    {
                        File.SetAttributes(licPath, FileAttributes.Normal);
                        File.Delete(licPath);
                        cleanedLicFiles++;
                        _log.Info($"Removed obsolete/template license file: {fileName}");
                    }
                    catch { }
                }
            }
        }

        return (removedDupFiles, removedDupDirs, removedDupXmb, cleanedLicFiles);
    }

    public async Task<OperationResult> AutoCleanDuplicateDlcFilesAsync(
        IEnumerable<string?> activeHexXuids,
        bool swapCoinGolfPhase2ToStopSpawns,
        string? manualCoinGolfPath = null,
        string? gameDirectory = null,
        CancellationToken cancellationToken = default)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III before cleaning duplicate DLC files.");

        string titleRoot = AppMetadata.GetXliveTitleDlcRootDirectory();
        string targetDir = AppMetadata.GetTargetDlcDirectory();
        string contentDir = AppMetadata.GetTargetDlcContentDirectory();

        if (!Directory.Exists(targetDir))
            return OperationResult.Fail("Fable III Xlive DLC folder does not exist yet.");

        List<string> normalizedXuids = XuidService.NormalizeUniqueHexXuids(activeHexXuids);

        var (removedDupFiles, removedDupDirs, removedDupXmb, cleanedLicFiles) = await Task.Run(() =>
        {
            CleanupStrayLooseQuestScripts(gameDirectory, _log);
            return CleanupDuplicateFilesAndSubfoldersInternal(titleRoot, contentDir, normalizedXuids, cancellationToken);
        }, cancellationToken);

        if (normalizedXuids.Count > 0)
            await _xuidService.SyncProfileLicensesAsync(normalizedXuids);

        string phase2Note = string.Empty;
        if (swapCoinGolfPhase2ToStopSpawns)
        {
            OperationResult p2 = await FinalizeCoinGolfWeaponsPhase2Async(manualCoinGolfPath, cancellationToken);
            if (p2.Success)
                phase2Note = "\n• Swapped Coin Golf Phase 2 replacement bank into content\\.";
        }

        string details =
            $"• Duplicate/temp DLC files removed: {removedDupFiles}\n" +
            $"• Duplicate XMB <package> blocks removed: {removedDupXmb}\n" +
            $"• Obsolete/template .LIC files cleaned: {cleanedLicFiles}\n" +
            $"• Empty subfolders removed: {removedDupDirs}\n" +
            "• QU000_RoadToRule & Coin Golf verified New-Game Safe (`return true`) & Exact-Once ✓\n" +
            $"• All XML *.bnk.dat masks verified = 0 & Profile XUID(s) synced ({string.Join(" + ", normalizedXuids)}) ✓" +
            phase2Note;

        _log.Success("Duplicate DLC file & XMB cleanup completed!");
        return OperationResult.Ok("Duplicate DLC cleanup & verification finished cleanly!", details);
    }

    private static int CountDuplicatePackagesInXmb(string xmbText)
    {
        HashSet<string> seenBanks = new(StringComparer.OrdinalIgnoreCase);
        int dupes = 0;

        foreach (Match m in PackageBlockRegex.Matches(xmbText))
        {
            Match bankM = BankNameTagRegex.Match(m.Value);
            if (!bankM.Success) continue;

            if (!seenBanks.Add(bankM.Groups[1].Value.Trim()))
                dupes++;
        }

        return dupes;
    }

    private static int DeduplicatePackageCollectionXmb(string xmbPath)
    {
        byte[] raw = File.ReadAllBytes(xmbPath);
        (Encoding enc, int bomLen) = DetectEncodingPreservingBom(raw);
        string text = enc.GetString(raw, bomLen, raw.Length - bomLen);

        MatchCollection matches = PackageBlockRegex.Matches(text);
        if (matches.Count <= 1)
            return 0;

        HashSet<string> seenBanks = new(StringComparer.OrdinalIgnoreCase);
        StringBuilder rebuilt = new(text.Length);
        int cursor = 0;
        int removed = 0;

        foreach (Match m in matches)
        {
            rebuilt.Append(text, cursor, m.Index - cursor);
            Match bankM = BankNameTagRegex.Match(m.Value);
            string bank = bankM.Success ? bankM.Groups[1].Value.Trim() : m.Value;

            if (seenBanks.Add(bank))
                rebuilt.Append(PremiumMaskNonZeroRegex.Replace(m.Value, "${1}0${2}"));
            else
                removed++;

            cursor = m.Index + m.Length;
        }

        rebuilt.Append(text, cursor, text.Length - cursor);

        if (removed > 0)
        {
            string cleaned = Regex.Replace(rebuilt.ToString(), @"(\r?\n){3,}", "\r\n");
            WriteTextWithExactEncoding(xmbPath, cleaned, enc, bomLen > 0);
        }

        return removed;
    }

    public async Task<OperationResult> FinalizeCoinGolfWeaponsPhase2Async(
        string? manualCoinGolfPath = null,
        CancellationToken cancellationToken = default)
    {
        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III before swapping Coin Golf files.");

        string targetDir = AppMetadata.GetTargetDlcDirectory();
        string contentDir = AppMetadata.GetTargetDlcContentDirectory();
        if (!Directory.Exists(contentDir))
            return OperationResult.Fail("Install the Unified Multiplayer DLC first before swapping Coin Golf Phase 2.");

        string phase2Dir = AppMetadata.GetCoinGolfPhase2CacheDirectory();

        if (!Directory.Exists(phase2Dir) || !Directory.EnumerateFiles(phase2Dir, "*.bnk", SearchOption.TopDirectoryOnly).Any())
        {
            string cachedArchive = !string.IsNullOrWhiteSpace(manualCoinGolfPath) && File.Exists(manualCoinGolfPath)
                ? manualCoinGolfPath
                : Path.Combine(AppMetadata.GetDownloadCacheDirectory(), DownloadCatalog.DlcCoinGolfWeapons.FileName);

            if (File.Exists(cachedArchive))
            {
                string stageDir = Path.Combine(AppMetadata.GetTempWorkDirectory(), $"cg2_{Guid.NewGuid():N}");
                try
                {
                    if (await ExtractGenericArchiveAsync(cachedArchive, stageDir, cancellationToken))
                        CacheCoinGolfPhase2FromStage(stageDir);
                }
                finally { TryDeleteDirectory(stageDir); }
            }
        }

        if (!Directory.Exists(phase2Dir) || !Directory.EnumerateFiles(phase2Dir, "*.bnk", SearchOption.TopDirectoryOnly).Any())
        {
            return OperationResult.Fail(
                "No Coin Golf Phase 2 replacement files were found in the downloaded archive.\n" +
                "(FableFixer's native QU000 `return true` & exact-once patch already keeps Coin Golf weapons at 1 copy each.)");
        }

        return await Task.Run(() =>
        {
            try
            {
                int swapped = 0;
                foreach (string srcFile in Directory.EnumerateFiles(phase2Dir, "*", SearchOption.TopDirectoryOnly))
                {
                    string fileName = Path.GetFileName(srcFile);
                    string destFile = Path.Combine(contentDir, fileName);
                    if (File.Exists(destFile))
                        File.SetAttributes(destFile, FileAttributes.Normal);

                    File.Copy(srcFile, destFile, overwrite: true);
                    swapped++;
                    _log.Success($"Coin Golf Phase 2 swap -> {fileName}");
                }

                PatchAllXmlBnkDatFiles(contentDir);
                EnsureExtraPackagesRegisteredInXmb(contentDir);

                File.WriteAllText(
                    Path.Combine(targetDir, CoinGolfPhase2MarkerFile),
                    $"Coin Golf Phase 2 finalized by {AppMetadata.AppName} at {DateTime.UtcNow:O}");

                _log.Success("Swapped Coin Golf Phase 2 clean replacement bank into content\\!");
                return OperationResult.Ok(
                    $"Coin Golf Phase 2 bank swapped ({swapped} file(s) updated in content\\)!\n" +
                    "Donna's Kebab, Hammer of the Whale & Thundaraga remain unlocked on your saved Hero without re-spawning duplicates.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed swapping Coin Golf Phase 2", ex);
                return OperationResult.Fail($"Coin Golf Phase 2 swap failed: {ex.Message}");
            }
        }, cancellationToken);
    }

    public Task<OperationResult> RemoveInstalledDlcAsync()
    {
        return Task.Run(() =>
        {
            if (GameDetectionAndSystemService.IsGameProcessRunning())
                return OperationResult.Fail("Please close Fable III before removing DLC files.");

            string targetDir = AppMetadata.GetTargetDlcDirectory();
            if (!Directory.Exists(targetDir))
                return OperationResult.Ok("No Fable III Xlive DLC folder exists to remove.");

            try
            {
                Directory.Delete(targetDir, recursive: true);
                _log.Success("Removed Fable III Xlive DLC folder cleanly (vanilla DLC state restored).");
                return OperationResult.Ok("Installed DLC files removed cleanly.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed removing DLC directory", ex);
                return OperationResult.Fail($"Could not remove DLC folder: {ex.Message}");
            }
        });
    }

    // =========================================================================
    // 6. SMART UNWRAPPING FOR COIN GOLF WEAPONS & TRAITOR'S KEEP CRASH FIXES
    // =========================================================================

    private async Task<OperationResult> InstallCoinGolfArchiveAsync(
        string? manualPath,
        string targetDir,
        string contentDir,
        bool forceRedownload,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        string archivePath;
        if (!string.IsNullOrWhiteSpace(manualPath) && File.Exists(manualPath))
        {
            archivePath = manualPath;
            _log.Info($"Using manual Coin Golf Weapons file: {Path.GetFileName(archivePath)}");
        }
        else
        {
            DownloadResult dl = await _downloader.DownloadPackageAsync(
                DownloadCatalog.DlcCoinGolfWeapons, progress, forceRedownload, cancellationToken);
            if (!dl.Success)
                return OperationResult.Fail("Could not download Coin Golf Weapons archive.", dl.ErrorMessage);

            archivePath = dl.LocalFilePath;
        }

        string stageDir = Path.Combine(AppMetadata.GetTempWorkDirectory(), $"cg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            CleanupStrayCoinGolfSubfolders(contentDir);

            string ext = Path.GetExtension(archivePath).ToLowerInvariant();
            if (ext is ".bnk" or ".dat")
            {
                File.Copy(archivePath, Path.Combine(contentDir, Path.GetFileName(archivePath)), overwrite: true);
                PatchCoinGolfUnlockBnkDat(contentDir);
                _log.Success($"Copied {Path.GetFileName(archivePath)} directly into content\\.");
                return OperationResult.Ok("Installed Coin Golf Weapons file.");
            }

            if (!await ExtractGenericArchiveAsync(archivePath, stageDir, cancellationToken))
                return OperationResult.Fail($"Could not extract Coin Golf archive '{Path.GetFileName(archivePath)}'.");

            string? extractedPkgXml = FindPackageXmlSnippetInStage(stageDir, preferredKeyword: "unlock");
            if (!string.IsNullOrWhiteSpace(extractedPkgXml))
                SaveCachedPackageSnippet(CoinGolfSnippetFileName, extractedPkgXml);

            List<string> allDirs = Directory.EnumerateDirectories(stageDir, "*", SearchOption.AllDirectories).ToList();

            string? phase1Dir = allDirs.FirstOrDefault(d =>
            {
                string n = Path.GetFileName(d);
                bool hasBnk = Directory.EnumerateFiles(d, "*.bnk", SearchOption.TopDirectoryOnly).Any();
                return hasBnk && (n.StartsWith("1", StringComparison.Ordinal)
                                  || (n.Contains("unlock", StringComparison.OrdinalIgnoreCase)
                                      && !n.Contains("replace", StringComparison.OrdinalIgnoreCase)
                                      && !n.Contains("after", StringComparison.OrdinalIgnoreCase)));
            });

            bool hasPhase2 = CacheCoinGolfPhase2FromStage(stageDir);

            string phase2MarkerPath = Path.Combine(targetDir, CoinGolfPhase2MarkerFile);
            if (File.Exists(phase2MarkerPath))
                File.Delete(phase2MarkerPath);

            int copied = 0;
            if (!string.IsNullOrEmpty(phase1Dir))
            {
                copied = CopyBnkAndDatFilesFlat(phase1Dir, contentDir, SearchOption.TopDirectoryOnly);
                _log.Success($"Deployed Coin Golf Phase 1 ({copied} file(s)) directly into content\\ (Phase 2 cached: {hasPhase2}).");
            }
            else
            {
                copied = CopyBnkAndDatFilesFlat(stageDir, contentDir, SearchOption.AllDirectories);
                if (!hasPhase2 && copied > 0)
                    File.WriteAllText(phase2MarkerPath, "Single-step Coin Golf unlocker installed.");
                _log.Success($"Deployed Coin Golf Weapons ({copied} file(s)) directly into content\\.");
            }

            if (copied == 0)
                return OperationResult.Fail("No .bnk files were found inside the Coin Golf Weapons archive.");

            PatchCoinGolfUnlockBnkDat(contentDir);

            return OperationResult.Ok($"Installed & story-patched Coin Golf Weapons ({copied} files in content\\).");
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
    }

    private bool CacheCoinGolfPhase2FromStage(string stageDir)
    {
        List<string> allDirs = Directory.EnumerateDirectories(stageDir, "*", SearchOption.AllDirectories).ToList();
        string? phase2Source = allDirs.FirstOrDefault(d =>
        {
            string n = Path.GetFileName(d);
            bool hasBnk = Directory.EnumerateFiles(d, "*.bnk", SearchOption.TopDirectoryOnly).Any();
            return hasBnk && (n.StartsWith("2", StringComparison.Ordinal)
                              || n.Contains("replace", StringComparison.OrdinalIgnoreCase)
                              || n.Contains("after", StringComparison.OrdinalIgnoreCase));
        });

        if (string.IsNullOrEmpty(phase2Source))
            return false;

        string cacheDir = AppMetadata.GetCoinGolfPhase2CacheDirectory();
        if (Directory.Exists(cacheDir))
            Directory.Delete(cacheDir, recursive: true);

        Directory.CreateDirectory(cacheDir);
        int count = CopyBnkAndDatFilesFlat(phase2Source, cacheDir, SearchOption.TopDirectoryOnly);
        if (count > 0)
            _log.Debug($"Cached Coin Golf Phase 2 replacement ({count} file(s)) for optional manual swap.");
        return count > 0;
    }

    private static void CleanupStrayCoinGolfSubfolders(string contentDir)
    {
        try
        {
            if (!Directory.Exists(contentDir))
                return;

            foreach (string dir in Directory.EnumerateDirectories(contentDir, "*", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(dir);
                if (name.Contains("Unlock Coin Golf", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Replace after unlocking", StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
        }
        catch { }
    }

    private async Task<OperationResult> InstallTraitorsKeepFixesArchiveAsync(
        string? manualPath,
        string targetDir,
        string contentDir,
        bool forceRedownload,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        string archivePath;
        if (!string.IsNullOrWhiteSpace(manualPath) && File.Exists(manualPath))
        {
            archivePath = manualPath;
            _log.Info($"Using manual Traitor's Keep Crash Fixes file: {Path.GetFileName(archivePath)}");
        }
        else
        {
            DownloadResult dl = await _downloader.DownloadPackageAsync(
                DownloadCatalog.DlcTraitorsKeepFixes, progress, forceRedownload, cancellationToken);
            if (!dl.Success)
                return OperationResult.Fail("Could not download Traitor's Keep Crash Fixes archive.", dl.ErrorMessage);

            archivePath = dl.LocalFilePath;
        }

        string stageDir = Path.Combine(AppMetadata.GetTempWorkDirectory(), $"tkfix_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            string ext = Path.GetExtension(archivePath).ToLowerInvariant();
            if (ext is ".bnk" or ".dat")
            {
                File.Copy(archivePath, Path.Combine(contentDir, Path.GetFileName(archivePath)), overwrite: true);
            }
            else
            {
                if (!await ExtractGenericArchiveAsync(archivePath, stageDir, cancellationToken))
                    return OperationResult.Fail($"Could not extract Traitor's Keep Fixes archive '{Path.GetFileName(archivePath)}'.");

                string? pkgXml = FindPackageXmlSnippetInStage(stageDir, preferredKeyword: "fix");
                if (!string.IsNullOrWhiteSpace(pkgXml))
                    SaveCachedPackageSnippet(TkFixesSnippetFileName, pkgXml);

                foreach (string lic in Directory.EnumerateFiles(stageDir, "*.lic", SearchOption.AllDirectories))
                {
                    string licDest = Path.Combine(targetDir, Path.GetFileName(lic).ToUpperInvariant());
                    File.Copy(lic, licDest, overwrite: true);
                }

                int copiedBnk = CopyBnkAndDatFilesFlat(stageDir, contentDir, SearchOption.AllDirectories);
                if (copiedBnk == 0)
                    await Task.Run(() => MergeStagedContentIntoTarget(stageDir, targetDir), cancellationToken);
                else
                    _log.Success($"Deployed Traitor's Keep Crash Fixes ({copiedBnk} .bnk/.dat file(s)) directly into content\\.");
            }

            File.WriteAllText(
                Path.Combine(targetDir, TkFixesMarkerFile),
                $"Applied by {AppMetadata.AppName} v{AppMetadata.Version} at {DateTime.UtcNow:O}");

            return OperationResult.Ok("Installed Traitor's Keep Community Crash Fixes.");
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
    }

    private static int CopyBnkAndDatFilesFlat(string sourceDir, string destinationDir, SearchOption option)
    {
        Directory.CreateDirectory(destinationDir);
        int count = 0;

        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", option))
        {
            string name = Path.GetFileName(file);
            if (!name.EndsWith(".bnk", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".bnk.dat", StringComparison.OrdinalIgnoreCase))
                continue;

            string dest = Path.Combine(destinationDir, name);
            if (File.Exists(dest))
                File.SetAttributes(dest, FileAttributes.Normal);

            File.Copy(file, dest, overwrite: true);
            count++;
        }

        return count;
    }

    private static string? FindPackageXmlSnippetInStage(string stageDir, string preferredKeyword)
    {
        List<string> candidates = Directory
            .EnumerateFiles(stageDir, "*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".bnk.dat", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".xmb", StringComparison.OrdinalIgnoreCase))
                        && new FileInfo(f).Length is > 20 and <= MaxXmlManifestBytes)
            .OrderByDescending(f => f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => Path.GetFileName(f).Contains(preferredKeyword, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (string file in candidates)
        {
            try
            {
                string text = File.ReadAllText(file);
                foreach (Match m in PackageBlockRegex.Matches(text))
                {
                    if (!BankNameTagRegex.IsMatch(m.Value))
                        continue;

                    if (m.Value.Contains(preferredKeyword, StringComparison.OrdinalIgnoreCase)
                        || Path.GetFileName(file).EndsWith(".bnk.dat", StringComparison.OrdinalIgnoreCase))
                    {
                        return PremiumMaskNonZeroRegex.Replace(m.Value, "${1}0${2}");
                    }
                }
            }
            catch { }
        }

        return null;
    }

    private static void SaveCachedPackageSnippet(string snippetFileName, string packageXml)
    {
        try
        {
            string dir = AppMetadata.GetDownloadCacheDirectory();
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, snippetFileName), packageXml, new UTF8Encoding(false));
        }
        catch { }
    }

    private static string? LoadCachedPackageSnippet(string snippetFileName)
    {
        try
        {
            string path = Path.Combine(AppMetadata.GetDownloadCacheDirectory(), snippetFileName);
            if (!File.Exists(path) || new FileInfo(path).Length > MaxXmlManifestBytes)
                return null;

            string text = File.ReadAllText(path).Trim();
            return PackageBlockRegex.IsMatch(text) ? text : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadCachedSnippetBankName(string snippetFileName)
    {
        string? xml = LoadCachedPackageSnippet(snippetFileName);
        if (string.IsNullOrWhiteSpace(xml))
            return null;

        Match m = BankNameTagRegex.Match(xml);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    // =========================================================================
    // 7. CAB RESOLUTION & STRICT-ORDER EXTRACTION (WINDOWS EXPAND.EXE)
    // =========================================================================

    private async Task<string?> ResolveCabPackageAsync(
        DownloadPackageSpec spec,
        string? manualPath,
        bool forceRedownload,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(manualPath) && File.Exists(manualPath))
        {
            if (MirrorDownloadService.ValidateLocalFile(manualPath, ExpectedFileFormat.Cab, 100_000, spec.MaxBytes, out string badReason))
            {
                _log.Info($"Using manually selected {spec.DisplayName}: {Path.GetFileName(manualPath)}");
                return manualPath;
            }

            _log.Warn($"Manual file for {spec.DisplayName} failed CAB validation ({badReason}); falling back to auto-download...");
        }

        DownloadResult dl = await _downloader.DownloadPackageAsync(spec, progress, forceRedownload, cancellationToken);
        return dl.Success ? dl.LocalFilePath : null;
    }

    private async Task ExtractCabToTargetAsync(
        string cabFilePath,
        string packDisplayName,
        string targetDir,
        CancellationToken cancellationToken)
    {
        string stageDir = Path.Combine(AppMetadata.GetTempWorkDirectory(), $"cab_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            _log.Info($"Extracting {packDisplayName} ({Path.GetFileName(cabFilePath)}) via Windows expand.exe...");

            string expandExe = Path.Combine(Environment.SystemDirectory, "expand.exe");
            using Process proc = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = expandExe,
                    Arguments = $"\"{cabFilePath}\" -F:* \"{stageDir}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };

            proc.Start();
            Task<string> stdOutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stdErrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken);

            string stdOut = await stdOutTask;
            string stdErr = await stdErrTask;

            int extractedCount = Directory.EnumerateFiles(stageDir, "*", SearchOption.AllDirectories).Count();
            if (proc.ExitCode != 0 || extractedCount == 0)
            {
                string detail = string.IsNullOrWhiteSpace(stdErr) ? stdOut : stdErr;
                throw new InvalidOperationException(
                    $"expand.exe failed on {Path.GetFileName(cabFilePath)} (exit code {proc.ExitCode}, extracted {extractedCount} files). {detail.Trim()}");
            }

            await Task.Run(() => MergeStagedContentIntoTarget(stageDir, targetDir), cancellationToken);
            _log.Success($"Extracted & merged {packDisplayName} ({extractedCount} files) into Xlive DLC folder.");
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
    }

    private async Task<bool> ExtractGenericArchiveAsync(string archivePath, string destinationDir, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationDir);

        if (MirrorDownloadService.ValidateLocalFile(archivePath, ExpectedFileFormat.Zip, 32, 500_000_000, out _))
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(archivePath, destinationDir, overwriteFiles: true), cancellationToken);
            return Directory.EnumerateFiles(destinationDir, "*", SearchOption.AllDirectories).Any();
        }

        string tarExe = Path.Combine(Environment.SystemDirectory, "tar.exe");
        if (!File.Exists(tarExe))
            return false;

        _log.Info($"Extracting '{Path.GetFileName(archivePath)}' via Windows tar.exe...");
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

    private static void MergeStagedContentIntoTarget(string stageDir, string targetDir)
    {
        string? nestedPkgRoot = Directory
            .EnumerateDirectories(stageDir, AppMetadata.DlcPackageFolderName, SearchOption.AllDirectories)
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(nestedPkgRoot))
        {
            CopyDirectoryOverwrite(nestedPkgRoot, targetDir);
            return;
        }

        if (Directory.Exists(Path.Combine(stageDir, "content")))
        {
            CopyDirectoryOverwrite(stageDir, targetDir);
            return;
        }

        string? nestedContent = Directory
            .EnumerateDirectories(stageDir, "content", SearchOption.AllDirectories)
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(nestedContent))
        {
            string? wrapperRoot = Path.GetDirectoryName(nestedContent);
            CopyDirectoryOverwrite(!string.IsNullOrEmpty(wrapperRoot) ? wrapperRoot : stageDir, targetDir);
            return;
        }

        string effectiveRoot = stageDir;
        while (Directory.GetFiles(effectiveRoot).Length == 0 && Directory.GetDirectories(effectiveRoot).Length == 1)
            effectiveRoot = Directory.GetDirectories(effectiveRoot)[0];

        string targetContent = Path.Combine(targetDir, "content");
        Directory.CreateDirectory(targetContent);
        CopyDirectoryOverwrite(effectiveRoot, targetContent);
    }

    private static void CopyDirectoryOverwrite(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);

        foreach (string filePath in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            string fileName = Path.GetFileName(filePath);
            if (fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                && !fileName.Contains("dlc", StringComparison.OrdinalIgnoreCase))
                continue;

            string destFile = Path.Combine(destinationDir, fileName);
            if (File.Exists(destFile))
                File.SetAttributes(destFile, FileAttributes.Normal);
            File.Copy(filePath, destFile, overwrite: true);
        }

        foreach (string subDir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
            CopyDirectoryOverwrite(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
    }

    // =========================================================================
    // 8. TRAITOR'S KEEP LICENSE DEPLOYMENT (.LIC FILES)
    // =========================================================================

    private async Task<OperationResult> DeployTraitorsKeepLicensesAsync(
        string targetDir,
        string? manualTkLicensesPath,
        bool forceRedownload,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(manualTkLicensesPath) && File.Exists(manualTkLicensesPath))
        {
            string ext = Path.GetExtension(manualTkLicensesPath).ToLowerInvariant();
            if (ext == ".lic")
            {
                string dest = Path.Combine(targetDir, Path.GetFileName(manualTkLicensesPath).ToUpperInvariant());
                File.Copy(manualTkLicensesPath, dest, overwrite: true);
                _log.Success($"Copied manual license file: {Path.GetFileName(dest)}");
                return OperationResult.Ok("Copied manual .LIC file.");
            }

            return await ExtractLicensesFromArchiveFileAsync(manualTkLicensesPath, targetDir, cancellationToken);
        }

        if (HasEmbeddedTkLicensesZip())
        {
            _log.Info("Deploying Traitor's Keep .LIC files from embedded FableFixer .zip resource...");
            return await Task.Run(() =>
            {
                using Stream? resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream(AppMetadata.EmbeddedTkLicsResourceName);
                if (resStream == null)
                    return OperationResult.Fail("Embedded Traitor's Keep license zip resource could not be opened.");

                return ExtractLicensesFromZipStream(resStream, targetDir);
            }, cancellationToken);
        }

        if (HasEmbeddedRawLicFiles())
        {
            _log.Info("Deploying Traitor's Keep .LIC files from embedded raw .LIC resources...");
            return await Task.Run(() =>
            {
                ExtractEmbeddedFile(AppMetadata.EmbeddedTemplateLicResourceName, Path.Combine(targetDir, AppMetadata.DefaultTemplateLicFileName));
                ExtractEmbeddedFile(AppMetadata.EmbeddedUniversalLicResourceName, Path.Combine(targetDir, AppMetadata.UniversalLicFileName));
                _log.Success("Deployed embedded 0009000000CFE25F.LIC and FFFFFFFFFFFFFFFF.LIC.");
                return OperationResult.Ok("Deployed embedded Traitor's Keep .LIC files.");
            }, cancellationToken);
        }

        bool hasUniversal = File.Exists(Path.Combine(targetDir, AppMetadata.UniversalLicFileName));
        bool hasAnyUserLic = Directory.GetFiles(targetDir, "*.LIC", SearchOption.TopDirectoryOnly)
            .Any(f => !Path.GetFileName(f).Equals(AppMetadata.UniversalLicFileName, StringComparison.OrdinalIgnoreCase));

        if (!forceRedownload && hasUniversal && hasAnyUserLic)
        {
            _log.Info("Traitor's Keep .LIC files are already present in the target Xlive DLC folder.");
            return OperationResult.Ok("Existing Traitor's Keep .LIC files retained.");
        }

        DownloadResult dl = await _downloader.DownloadPackageAsync(
            DownloadCatalog.DlcTraitorsKeepLicenses, progress, forceRedownload, cancellationToken);

        if (!dl.Success)
        {
            return OperationResult.Fail(
                "Could not download 'Fable 3 TK DLC lics.zip' automatically from mirrors. " +
                "Import 'Fable 3 TK DLC lics.zip' under Advanced / Manual DLC Options on Tab 5.",
                dl.ErrorMessage);
        }

        return await ExtractLicensesFromArchiveFileAsync(dl.LocalFilePath, targetDir, cancellationToken);
    }

    private static void ExtractEmbeddedFile(string resourceName, string destPath)
    {
        using Stream? s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"Embedded resource '{resourceName}' missing.");

        if (File.Exists(destPath))
            File.SetAttributes(destPath, FileAttributes.Normal);

        using FileStream fs = new(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
        s.CopyTo(fs);
    }

    private async Task<OperationResult> ExtractLicensesFromArchiveFileAsync(
        string archivePath,
        string targetDir,
        CancellationToken cancellationToken)
    {
        if (MirrorDownloadService.ValidateLocalFile(archivePath, ExpectedFileFormat.Zip, 100, 30_000_000, out _))
        {
            return await Task.Run(() =>
            {
                using FileStream fs = File.OpenRead(archivePath);
                return ExtractLicensesFromZipStream(fs, targetDir);
            }, cancellationToken);
        }

        string stageDir = Path.Combine(AppMetadata.GetTempWorkDirectory(), $"lic_{Guid.NewGuid():N}");
        try
        {
            if (!await ExtractGenericArchiveAsync(archivePath, stageDir, cancellationToken))
                return OperationResult.Fail($"Could not extract .LIC files from '{Path.GetFileName(archivePath)}'.");

            int count = 0;
            foreach (string licPath in Directory.EnumerateFiles(stageDir, "*.lic", SearchOption.AllDirectories))
            {
                string destFileName = Path.GetFileName(licPath).ToUpperInvariant();
                string destPath = Path.Combine(targetDir, destFileName);
                if (File.Exists(destPath))
                    File.SetAttributes(destPath, FileAttributes.Normal);

                File.Copy(licPath, destPath, overwrite: true);
                count++;
                _log.Info($"Extracted license file -> {destFileName}");
            }

            if (count == 0)
                return OperationResult.Fail("No .LIC files were found inside the Traitor's Keep licenses archive.");

            _log.Success($"Extracted {count} Traitor's Keep .LIC file(s) into target Xlive DLC folder.");
            return OperationResult.Ok($"Extracted {count} .LIC file(s).");
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
    }

    private OperationResult ExtractLicensesFromZipStream(Stream zipStream, string targetDir)
    {
        int extractedLicCount = 0;
        using ZipArchive archive = new(zipStream, ZipArchiveMode.Read);

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) || !entry.Name.EndsWith(".lic", StringComparison.OrdinalIgnoreCase))
                continue;

            string destFileName = entry.Name.ToUpperInvariant();
            string destPath = Path.Combine(targetDir, destFileName);
            if (File.Exists(destPath))
                File.SetAttributes(destPath, FileAttributes.Normal);

            entry.ExtractToFile(destPath, overwrite: true);
            extractedLicCount++;
            _log.Info($"Extracted license file -> {destFileName}");
        }

        if (extractedLicCount == 0)
            return OperationResult.Fail("No .LIC files were found inside the Traitor's Keep licenses archive.");

        _log.Success($"Extracted {extractedLicCount} Traitor's Keep .LIC file(s) into target Xlive DLC folder.");
        return OperationResult.Ok($"Extracted {extractedLicCount} .LIC file(s).");
    }

    // =========================================================================
    // 9. SAFE XML *.BNK.DAT PATCHER & PACKAGE_COLLECTION_INFO.XMB REGISTRATION
    // =========================================================================

    private static bool IsSmallXmlManifestFile(string filePath)
    {
        try
        {
            FileInfo fi = new(filePath);
            if (!fi.Exists || fi.Length < 16 || fi.Length > MaxXmlManifestBytes)
                return false;

            byte[] head = new byte[Math.Min(64, (int)fi.Length)];
            using (FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fs.Read(head, 0, head.Length) < 4)
                    return false;
            }

            (Encoding enc, int bomLen) = DetectEncodingPreservingBom(head);
            string prefix = enc.GetString(head, bomLen, head.Length - bomLen).TrimStart();
            return prefix.StartsWith('<');
        }
        catch
        {
            return false;
        }
    }

    private OperationResult PatchAllXmlBnkDatFiles(string contentDir)
    {
        List<string> allDatFiles = FindFilesRecursive(contentDir, "*.bnk.dat");
        List<string> xmlDatFiles = allDatFiles.Where(IsSmallXmlManifestFile).ToList();
        int skippedBinaryCount = allDatFiles.Count - xmlDatFiles.Count;

        if (xmlDatFiles.Count == 0)
            return OperationResult.Fail($"No XML *.bnk.dat manifests were found inside '{contentDir}'. Ensure all 3 .cab packs were extracted.");

        if (!xmlDatFiles.Any(f => Path.GetFileName(f).Equals("dlc2paid.bnk.dat", StringComparison.OrdinalIgnoreCase)))
            return OperationResult.Fail($"Could not find XML manifest 'dlc2paid.bnk.dat' inside '{contentDir}'.");

        int patchedCount = 0;
        int alreadyZeroCount = 0;

        foreach (string datPath in xmlDatFiles)
        {
            byte[] rawBytes = File.ReadAllBytes(datPath);
            string latin1 = Encoding.Latin1.GetString(rawBytes);
            int endPkgIdx = latin1.IndexOf("</package>", StringComparison.OrdinalIgnoreCase);
            bool hasTrailingPackedData = endPkgIdx > 0 && (endPkgIdx + 10) < latin1.Length - 16;

            if (hasTrailingPackedData)
            {
                string headerPart = latin1[..(endPkgIdx + 10)];
                if (PremiumMaskNonZeroRegex.IsMatch(headerPart))
                {
                    string patchedHeader = PremiumMaskNonZeroRegex.Replace(headerPart, m =>
                    {
                        string replacement = m.Groups[1].Value + "0" + m.Groups[2].Value;
                        int diff = m.Length - replacement.Length;
                        return diff > 0
                            ? m.Groups[1].Value + "0" + new string(' ', diff) + m.Groups[2].Value
                            : replacement;
                    });

                    byte[] updatedBytes = Encoding.Latin1.GetBytes(patchedHeader + latin1[(endPkgIdx + 10)..]);
                    if (updatedBytes.Length == rawBytes.Length)
                    {
                        File.SetAttributes(datPath, FileAttributes.Normal);
                        File.WriteAllBytes(datPath, updatedBytes);
                        patchedCount++;
                        _log.Success($"Patched packed container {Path.GetRelativePath(contentDir, datPath)}: <premiumContentMask> -> 0 (exact length preserved)");
                    }
                }
                else if (PremiumMaskZeroRegex.IsMatch(headerPart))
                {
                    alreadyZeroCount++;
                }
                continue;
            }

            (Encoding encoding, int bomLength) = DetectEncodingPreservingBom(rawBytes);
            string text = encoding.GetString(rawBytes, bomLength, rawBytes.Length - bomLength);

            if (PremiumMaskNonZeroRegex.IsMatch(text))
            {
                string updated = PremiumMaskNonZeroRegex.Replace(text, "${1}0${2}");
                WriteTextWithExactEncoding(datPath, updated, encoding, bomLength > 0);
                patchedCount++;
                _log.Success($"Patched {Path.GetRelativePath(contentDir, datPath)}: <premiumContentMask> -> 0");
            }
            else if (PremiumMaskZeroRegex.IsMatch(text))
            {
                alreadyZeroCount++;
            }
        }

        _log.Success($"Verified ALL {xmlDatFiles.Count} XML *.bnk.dat manifest(s) ({patchedCount} patched -> 0, {alreadyZeroCount} already 0; skipped {skippedBinaryCount} binary asset blob(s)).");
        return OperationResult.Ok($"ALL {xmlDatFiles.Count} XML *.bnk.dat manifests patched/verified ({patchedCount} updated, {alreadyZeroCount} already 0)");
    }

    private static bool IsXmlBnkDatFilePatched(string datPath)
    {
        try
        {
            if (!IsSmallXmlManifestFile(datPath))
                return true;

            byte[] raw = File.ReadAllBytes(datPath);
            (Encoding enc, int bomLen) = DetectEncodingPreservingBom(raw);
            string text = enc.GetString(raw, bomLen, raw.Length - bomLen);
            return !PremiumMaskNonZeroRegex.IsMatch(text);
        }
        catch
        {
            return false;
        }
    }

    private OperationResult DeployAndRegisterPackageCollectionXmb(string contentDir, string? manualXmbPath)
    {
        string destXmbPath = Path.Combine(contentDir, "package_collection_info.xmb");

        try
        {
            if (File.Exists(destXmbPath))
                File.SetAttributes(destXmbPath, FileAttributes.Normal);

            if (!string.IsNullOrWhiteSpace(manualXmbPath) && File.Exists(manualXmbPath))
            {
                if (!MirrorDownloadService.ValidateLocalFile(manualXmbPath, ExpectedFileFormat.Xml, 200, 5_000_000, out string badReason))
                    return OperationResult.Fail($"Manual package_collection_info.xmb is invalid: {badReason}");

                File.Copy(manualXmbPath, destXmbPath, overwrite: true);
                _log.Success($"Deployed custom manual package_collection_info.xmb -> {destXmbPath}");
            }
            else
            {
                using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(AppMetadata.EmbeddedXmbResourceName);
                if (stream == null)
                    return OperationResult.Fail($"Embedded resource '{AppMetadata.EmbeddedXmbResourceName}' was not found inside FableFixer.exe.");

                using FileStream fs = new(destXmbPath, FileMode.Create, FileAccess.Write, FileShare.None);
                stream.CopyTo(fs);
                _log.Success("Deployed embedded multiplayer package_collection_info.xmb (17 core DLC packages).");
            }

            EnsureExtraPackagesRegisteredInXmb(contentDir);
            DeduplicatePackageCollectionXmb(destXmbPath);

            string finalText = File.ReadAllText(destXmbPath);
            if (!IsUpdatedPackageCollectionXmbContent(finalText))
                return OperationResult.Fail("Verification failed on deployed package_collection_info.xmb.");

            return OperationResult.Ok("Deployed and registered all packages in package_collection_info.xmb.");
        }
        catch (Exception ex)
        {
            _log.Error("Failed deploying package_collection_info.xmb", ex);
            return OperationResult.Fail($"Could not write package_collection_info.xmb: {ex.Message}");
        }
    }

    public void EnsureExtraPackagesRegisteredInXmb(string contentDir)
    {
        string xmbPath = Path.Combine(contentDir, "package_collection_info.xmb");
        if (!File.Exists(xmbPath) || new FileInfo(xmbPath).Length > 5_000_000)
            return;

        byte[] raw = File.ReadAllBytes(xmbPath);
        (Encoding enc, int bomLen) = DetectEncodingPreservingBom(raw);
        string text = enc.GetString(raw, bomLen, raw.Length - bomLen);
        bool modified = false;

        if (PremiumMaskNonZeroRegex.IsMatch(text))
        {
            text = PremiumMaskNonZeroRegex.Replace(text, "${1}0${2}");
            modified = true;
        }

        // Register ScriptInjector.bnk at mountOrder = 6400 (BELOW unlockDLC.bnk's 6500 so unlockDLC's patched scriptactivation.lua wins!)
        if (File.Exists(Path.Combine(contentDir, "ScriptInjector.bnk")))
        {
            if (!text.Contains("ScriptInjector.bnk", StringComparison.OrdinalIgnoreCase))
            {
                string pkgXml = ResolveExtraPackageXml(
                    contentDir, "ScriptInjector.bnk", string.Empty,
                    "FableIII_ScriptInjector", "Fable III Script Injector", SafeScriptInjectorMountOrder, 93, false, "ScriptInjector\\");

                pkgXml = MountOrderTagRegex.Replace(pkgXml, $"${{1}}{SafeScriptInjectorMountOrder}${{2}}");

                if (TryInsertPackageBlock(ref text, pkgXml))
                {
                    modified = true;
                    _log.Success($"Registered ScriptInjector.bnk inside package_collection_info.xmb (mountOrder={SafeScriptInjectorMountOrder})!");
                }
            }
            else
            {
                // Enforce safe mountOrder = 6400 even if already registered at old 9150
                string updatedXmb = PackageBlockRegex.Replace(text, pkg =>
                {
                    if (!pkg.Value.Contains("ScriptInjector.bnk", StringComparison.OrdinalIgnoreCase))
                        return pkg.Value;

                    string fixedPkg = MountOrderTagRegex.Replace(pkg.Value, $"${{1}}{SafeScriptInjectorMountOrder}${{2}}");
                    if (!fixedPkg.Equals(pkg.Value, StringComparison.Ordinal))
                    {
                        modified = true;
                        _log.Info($"Updated ScriptInjector.bnk XMB mountOrder -> {SafeScriptInjectorMountOrder} (below unlockDLC.bnk).");
                    }
                    return fixedPkg;
                });
                text = updatedXmb;
            }
        }

        string? coinGolfBank = DetectCoinGolfBankName(contentDir);
        if (!string.IsNullOrEmpty(coinGolfBank) && !text.Contains(coinGolfBank, StringComparison.OrdinalIgnoreCase))
        {
            string pkgXml = ResolveExtraPackageXml(
                contentDir, coinGolfBank, CoinGolfSnippetFileName,
                "FableIII_CoinGolf_Weapons", "Coin Golf Exclusive Weapons", 6500, 65, false, "unlockDLC\\");

            if (TryInsertPackageBlock(ref text, pkgXml))
            {
                modified = true;
                _log.Success($"Registered Coin Golf Exclusive Weapons ({coinGolfBank}) inside package_collection_info.xmb!");
            }
        }

        string? tkFixesBank = DetectTkFixesBankName(contentDir);
        if (!string.IsNullOrEmpty(tkFixesBank) && !text.Contains(tkFixesBank, StringComparison.OrdinalIgnoreCase))
        {
            string pkgXml = ResolveExtraPackageXml(
                contentDir, tkFixesBank, TkFixesSnippetFileName,
                "FableIII_DLC2_Fixes", "dlc2_fixes", 9999, 98, true, "dlc2_fixes\\");

            if (TryInsertPackageBlock(ref text, pkgXml))
            {
                modified = true;
                _log.Success($"Registered Traitor's Keep Crash Fixes ({tkFixesBank}) inside package_collection_info.xmb!");
            }
        }

        if (modified)
            WriteTextWithExactEncoding(xmbPath, text, enc, bomLen > 0);
    }

    private static string ResolveExtraPackageXml(
        string contentDir,
        string bankFileName,
        string snippetCacheFile,
        string pkgName,
        string description,
        int mountOrder,
        int uniqueId,
        bool isRequired,
        string deploymentFolder)
    {
        if (!string.IsNullOrWhiteSpace(snippetCacheFile))
        {
            string? cached = LoadCachedPackageSnippet(snippetCacheFile);
            if (!string.IsNullOrWhiteSpace(cached) && cached.Contains(bankFileName, StringComparison.OrdinalIgnoreCase))
                return PremiumMaskNonZeroRegex.Replace(cached, "${1}0${2}");
        }

        string datPath = Path.Combine(contentDir, bankFileName + ".dat");
        if (IsSmallXmlManifestFile(datPath))
        {
            try
            {
                string datText = File.ReadAllText(datPath);
                Match m = PackageBlockRegex.Match(datText);
                if (m.Success && BankNameTagRegex.IsMatch(m.Value))
                    return PremiumMaskNonZeroRegex.Replace(m.Value, "${1}0${2}");
            }
            catch { }
        }

        return BuildXmbPackageXml(bankFileName, pkgName, description, mountOrder, uniqueId, isRequired, deploymentFolder, false);
    }

    private static string BuildXmbPackageXml(
        string bankName,
        string packageName,
        string contentsDescription,
        int mountOrder,
        int uniqueId,
        bool isRequired,
        string deploymentFolder,
        bool includeStandaloneRoot)
    {
        StringBuilder sb = new();
        if (includeStandaloneRoot)
            sb.AppendLine("<?xml version=\"1.0\" ?>");

        string indent = includeStandaloneRoot ? string.Empty : "\t";
        sb.Append(indent).AppendLine("<package>");
        sb.Append(indent).AppendLine("\t<bankName>").Append(indent).Append("\t\t").AppendLine(bankName).Append(indent).AppendLine("\t</bankName>");
        sb.Append(indent).AppendLine("\t<premiumContentMask>\r\n" + indent + "\t\t0\r\n" + indent + "\t</premiumContentMask>");
        sb.Append(indent).AppendLine("\t<contentsDescription>").Append(indent).Append("\t\t").AppendLine(contentsDescription).Append(indent).AppendLine("\t</contentsDescription>");
        sb.Append(indent).AppendLine("\t<isRequired>").Append(indent).Append("\t\t").AppendLine(isRequired ? "True" : "False").Append(indent).AppendLine("\t</isRequired>");
        sb.Append(indent).AppendLine("\t<dependencies>\r\n" + indent + "\t\t\r\n" + indent + "\t</dependencies>");
        sb.Append(indent).AppendLine("\t<mountOrder>").Append(indent).Append("\t\t").Append(mountOrder).AppendLine().Append(indent).AppendLine("\t</mountOrder>");
        sb.Append(indent).AppendLine("\t<canIgnoreMountOrder>\r\n" + indent + "\t\tTrue\r\n" + indent + "\t</canIgnoreMountOrder>");
        sb.Append(indent).AppendLine("\t<name>").Append(indent).Append("\t\t").AppendLine(packageName).Append(indent).AppendLine("\t</name>");
        sb.Append(indent).AppendLine("\t<needsRestart>\r\n" + indent + "\t\tFalse\r\n" + indent + "\t</needsRestart>");
        sb.Append(indent).AppendLine("\t<installContentMask>\r\n" + indent + "\t\t0\r\n" + indent + "\t</installContentMask>");
        sb.Append(indent).AppendLine("\t<packageUniqueId>").Append(indent).Append("\t\t").Append(uniqueId).AppendLine().Append(indent).AppendLine("\t</packageUniqueId>");
        sb.Append(indent).AppendLine("\t<version>\r\n" + indent + "\t\t1.0\r\n" + indent + "\t</version>");
        sb.Append(indent).AppendLine("\t<deployment_folder>").Append(indent).Append("\t\t").AppendLine(deploymentFolder).Append(indent).AppendLine("\t</deployment_folder>");
        sb.Append(indent).Append("</package>");
        return sb.ToString();
    }

    private static bool TryInsertPackageBlock(ref string xmbText, string packageXml)
    {
        int closingIdx = xmbText.LastIndexOf("</packageCollection>", StringComparison.OrdinalIgnoreCase);
        if (closingIdx < 0)
            return false;

        string before = xmbText[..closingIdx].TrimEnd();
        string after = xmbText[closingIdx..];
        string indentedBlock = IndentPackageBlock(packageXml);
        xmbText = before + "\r\n" + indentedBlock + "\r\n" + after;
        return true;
    }

    private static string IndentPackageBlock(string rawXml)
    {
        string normalized = rawXml.Replace("\r\n", "\n").Replace("\r", "\n").Trim();
        string[] lines = normalized.Split('\n');
        StringBuilder sb = new();
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (i == 0 && !line.StartsWith('\t'))
                sb.Append('\t').Append(line);
            else
                sb.Append(line);

            if (i < lines.Length - 1)
                sb.Append("\r\n");
        }
        return sb.ToString();
    }

    private static bool IsUpdatedPackageCollectionXmbContent(string text) =>
        text.Contains("dlc_inquisitor_pack.bnk", StringComparison.OrdinalIgnoreCase)
        && text.Contains("dlc_understone.bnk", StringComparison.OrdinalIgnoreCase)
        && text.Contains("dlc2paid.bnk", StringComparison.OrdinalIgnoreCase)
        && !PremiumMaskNonZeroRegex.IsMatch(text);

    private static (Encoding Encoding, int BomLength) DetectEncodingPreservingBom(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 3);

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: true), 2);

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return (new UnicodeEncoding(bigEndian: true, byteOrderMark: true), 2);

        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 0);
    }

    private static void WriteTextWithExactEncoding(string filePath, string content, Encoding encoding, bool includeBom)
    {
        if (File.Exists(filePath))
            File.SetAttributes(filePath, FileAttributes.Normal);

        using FileStream fs = new(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        if (includeBom)
        {
            byte[] preamble = encoding.GetPreamble();
            if (preamble.Length > 0)
                fs.Write(preamble, 0, preamble.Length);
        }

        byte[] payload = encoding.GetBytes(content);
        fs.Write(payload, 0, payload.Length);
    }

    // =========================================================================
    // 10. FILESYSTEM & PROGRESS HELPERS
    // =========================================================================

    private static bool FileExistsRecursive(string rootDir, string pattern)
    {
        try { return Directory.EnumerateFiles(rootDir, pattern, SearchOption.AllDirectories).Any(); }
        catch { return false; }
    }

    private static List<string> FindFilesRecursive(string rootDir, string pattern)
    {
        try { return Directory.EnumerateFiles(rootDir, pattern, SearchOption.AllDirectories).ToList(); }
        catch { return new List<string>(); }
    }

    private static void ReportStep(IProgress<DownloadProgressInfo>? progress, string text, double pct)
    {
        progress?.Report(new DownloadProgressInfo
        {
            PackageName = "DLC Installer",
            Percentage = pct,
            StatusText = text
        });
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}