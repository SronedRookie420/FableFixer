using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FableFixer;

/// <summary>
/// Resolves Xbox Live Gamertags to 16-character Hex XUIDs via 4 independent no-key public APIs
/// (mcprofile.io -> mc-api.io -> PlayerDB -> GeyserMC), pads/maps Fable III's 13-char save folder
/// names (e.g. 900000D88D9D9 <-> 000900000D88D9D9), scans local GFWL/Fable III profiles,
/// auto-converts Decimal XUIDs to Hex, and keeps BOTH Official GFWL & XLLN/Radmin <HEX_XUID>.LIC
/// licenses synced side-by-side across ALL Fable III Xlive DLC folders.
/// </summary>
public sealed class XuidService
{
    private const ulong MinXboxOnlineDecimalXuid = 2_533_274_790_395_904UL; // 0x0009000000000000
    private const ulong MaxXboxOnlineDecimalXuid = 2_555_000_000_000_000UL; // Safe upper bound for 0x0009...

    private static readonly Regex Hex16Regex = new(@"^[0-9A-F]{16}$", RegexOptions.Compiled);
    private static readonly Regex HexFolderRegex = new(@"^[0-9A-F]{8,16}$", RegexOptions.Compiled);
    private static readonly Regex LooksLikeHexXuidRegex = new(@"^(?:0X)?0009[0-9A-F]{8,20}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly LogService _log;

    public XuidService(LogService log)
    {
        _log = log;
    }

    // =========================================================================
    // 1. VALIDATION, NORMALIZATION & FABLE III SAVE FOLDER <-> HEX XUID MAPPING
    // =========================================================================

    public static bool TryNormalizeHexXuid(
        string? rawInput,
        out string normalizedHex,
        out string note,
        out bool convertedFromDecimal)
    {
        normalizedHex = string.Empty;
        note = string.Empty;
        convertedFromDecimal = false;

        if (string.IsNullOrWhiteSpace(rawInput))
        {
            note = "Please enter your 16-character Xbox Live Hex XUID (typically starts with 00090...).";
            return false;
        }

        string cleaned = rawInput.Trim();

        if (cleaned.EndsWith(".lic", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[..^4];

        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[2..];

        cleaned = cleaned.Replace(" ", string.Empty).Replace("-", string.Empty).ToUpperInvariant();

        // Support pasting a 13-char Fable III save folder name directly (e.g. 900000D88D9D9 -> 000900000D88D9D9)
        if (cleaned.Length == 13 && cleaned.StartsWith("9000", StringComparison.Ordinal) && HexFolderRegex.IsMatch(cleaned))
        {
            cleaned = cleaned.PadLeft(16, '0');
        }

        // Detect if the user pasted a 16-digit Xbox Live Decimal XUID (e.g. 2533274804019807)
        if (cleaned.All(char.IsAsciiDigit)
            && ulong.TryParse(cleaned, out ulong decVal)
            && decVal >= MinXboxOnlineDecimalXuid
            && decVal <= MaxXboxOnlineDecimalXuid)
        {
            normalizedHex = decVal.ToString("X16");
            convertedFromDecimal = true;
            note = $"Auto-converted Decimal XUID ({cleaned}) to Hex XUID ({normalizedHex}).";
            return true;
        }

        if (!Hex16Regex.IsMatch(cleaned))
        {
            note = $"Invalid Hex XUID ('{cleaned}' has {cleaned.Length} characters — must be EXACTLY 16 hexadecimal characters 0–9, A–F, typically starting with 00090).";
            return false;
        }

        if (cleaned.Equals("FFFFFFFFFFFFFFFF", StringComparison.OrdinalIgnoreCase))
        {
            note = "FFFFFFFFFFFFFFFF is the universal license file, not your personal Xbox Live Hex XUID.";
            return false;
        }

        normalizedHex = cleaned;
        if (!cleaned.StartsWith("0009", StringComparison.OrdinalIgnoreCase)
            && !cleaned.StartsWith("E000", StringComparison.OrdinalIgnoreCase))
        {
            note = "Valid 16-character Hex value, though standard online Xbox Live Hex XUIDs usually begin with 00090. Double-check on cxkes.me or mcprofile.io if unsure.";
            return true;
        }

        note = $"Valid Xbox Live Hex XUID: {normalizedHex}";
        return true;
    }

    /// <summary>
    /// Converts a Fable III save folder name (which strips leading zeros, e.g. "900000D88D9D9")
    /// into its canonical 16-character uppercase Hex XUID ("000900000D88D9D9").
    /// </summary>
    public static bool TryNormalizeSaveFolderToHexXuid(string? folderName, out string hex16)
    {
        hex16 = string.Empty;
        if (string.IsNullOrWhiteSpace(folderName))
            return false;

        string upper = folderName.Trim().ToUpperInvariant();
        if (!HexFolderRegex.IsMatch(upper))
            return false;

        string padded = upper.PadLeft(16, '0');
        if (padded.Equals("FFFFFFFFFFFFFFFF", StringComparison.Ordinal) || padded.Equals("0000000000000000", StringComparison.Ordinal))
            return false;

        hex16 = padded;
        return true;
    }

    /// <summary>
    /// Converts a canonical 16-character Hex XUID ("000900000D88D9D9") into Fable III's
    /// exact save folder name ("900000D88D9D9") with leading zeros trimmed.
    /// </summary>
    public static string ToFableSaveFolderName(string hexXuid)
    {
        if (string.IsNullOrWhiteSpace(hexXuid))
            return string.Empty;

        string trimmed = hexXuid.Trim().ToUpperInvariant().TrimStart('0');
        return string.IsNullOrEmpty(trimmed) ? "0" : trimmed;
    }

    public static string DecimalToHexXuid(ulong decimalXuid) => decimalXuid.ToString("X16");

    // =========================================================================
    // 2. AUTOMATIC GAMERTAG -> HEX XUID LOOKUP (4 INDEPENDENT PUBLIC APIS)
    // =========================================================================

    public async Task<XuidLookupResult> LookupByGamertagAsync(
        string gamertag,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gamertag))
        {
            return new XuidLookupResult
            {
                Success = false,
                ErrorMessage = "Enter your Xbox Gamertag first (or use the 1-click cxkes.me / mcprofile.io buttons below to grab your Hex XUID)."
            };
        }

        string cleanTag = gamertag.Trim();

        if (TryNormalizeHexXuid(cleanTag, out string alreadyHex, out _, out _))
        {
            _log.Success($"Detected that you entered a valid Hex/Decimal XUID directly ({alreadyHex}) — saving it automatically!");
            return new XuidLookupResult
            {
                Success = true,
                Gamertag = string.Empty,
                HexXuid = alreadyHex,
                DecimalXuid = ulong.TryParse(alreadyHex, System.Globalization.NumberStyles.HexNumber, null, out ulong dv) ? dv.ToString() : string.Empty,
                Source = "Direct XUID Auto-Detected"
            };
        }

        string compact = cleanTag.Replace(" ", string.Empty).Replace("-", string.Empty);
        if (LooksLikeHexXuidRegex.IsMatch(compact))
        {
            string stripped = compact.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? compact[2..] : compact;
            return new XuidLookupResult
            {
                Success = false,
                Gamertag = cleanTag,
                ErrorMessage =
                    $"It looks like you pasted a Hex XUID ('{stripped}') into the Gamertag box, and it has {stripped.Length} characters instead of 16!\n\n" +
                    "• Step 4A is for your Xbox Gamertag (e.g. HeroOfAlbion).\n" +
                    "• Step 4B below is for your exact 16-character Hex XUID (starts with 00090...).\n\n" +
                    "Double-check your Hex XUID on cxkes.me or mcprofile.io, then paste all 16 characters into Step 4B below and click 'Verify & Save XUID'."
            };
        }

        _log.Info($"Looking up Xbox Live Hex XUID for Gamertag '{cleanTag}' across 4 live APIs...");

        using HttpClient client = new()
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) FableFixer/1.0");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");

        XuidLookupResult? r1 = await TryMcProfileAsync(client, cleanTag, cancellationToken);
        if (r1 is { Success: true })
        {
            _log.Success($"Found Hex XUID {r1.HexXuid} for '{r1.Gamertag}' via {r1.Source}.");
            return r1;
        }

        XuidLookupResult? r2 = await TryMcApiIoAsync(client, cleanTag, cancellationToken);
        if (r2 is { Success: true })
        {
            _log.Success($"Found Hex XUID {r2.HexXuid} for '{r2.Gamertag}' via {r2.Source}.");
            return r2;
        }

        XuidLookupResult? r3 = await TryPlayerDbAsync(client, cleanTag, cancellationToken);
        if (r3 is { Success: true })
        {
            _log.Success($"Found Hex XUID {r3.HexXuid} for '{r3.Gamertag}' via {r3.Source}.");
            return r3;
        }

        XuidLookupResult? r4 = await TryGeyserMcAsync(client, cleanTag, cancellationToken);
        if (r4 is { Success: true })
        {
            _log.Success($"Found Hex XUID {r4.HexXuid} for '{r4.Gamertag}' via {r4.Source}.");
            return r4;
        }

        string combinedErr =
            $"Automatic lookup could not fetch the XUID for Gamertag '{cleanTag}' right now.\n" +
            "(Public Xbox APIs frequently require human/CAPTCHA verification or rate-limit automatic requests.)\n\n" +
            "EASY 10-SECOND MANUAL METHOD:\n" +
            "  1. Click '1. Open cxkes.me/xbox/xuid' or '2. Open mcprofile.io XUID Finder' right below.\n" +
            "  2. Type your Xbox Gamertag there and copy your 16-character Hex XUID (starts with 00090...).\n" +
            "  3. Paste it into the Step 4B box below (Decimal XUIDs also auto-convert to Hex!) and click 'Verify & Save XUID'.";

        _log.Warn($"Automatic lookup blocked/rate-limited for '{cleanTag}'. Click '1. Open cxkes.me/xbox/xuid' or '2. Open mcprofile.io XUID Finder' and paste your Hex XUID into Step 4B.");
        return new XuidLookupResult
        {
            Success = false,
            Gamertag = cleanTag,
            ErrorMessage = combinedErr
        };
    }

    private async Task<XuidLookupResult?> TryMcProfileAsync(
        HttpClient client,
        string gamertag,
        CancellationToken cancellationToken)
    {
        try
        {
            string url = string.Format(DownloadCatalog.XuidApiTemplates[0], Uri.EscapeDataString(gamertag));
            using HttpResponseMessage resp = await client.GetAsync(url, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                _log.Debug($"mcprofile.io returned HTTP {(int)resp.StatusCode} for '{gamertag}'.");
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (TryExtractXuidFromProperty(root, "xuid", out ulong decXuid))
            {
                string resolvedTag = root.TryGetProperty("gamertag", out JsonElement tagEl)
                    ? tagEl.GetString() ?? gamertag
                    : gamertag;

                return new XuidLookupResult
                {
                    Success = true,
                    Gamertag = resolvedTag,
                    DecimalXuid = decXuid.ToString(),
                    HexXuid = DecimalToHexXuid(decXuid),
                    Source = "mcprofile.io Xbox API"
                };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Debug($"mcprofile.io lookup error: {ex.Message}");
        }

        return null;
    }

    private async Task<XuidLookupResult?> TryMcApiIoAsync(
        HttpClient client,
        string gamertag,
        CancellationToken cancellationToken)
    {
        try
        {
            string url = string.Format(DownloadCatalog.XuidApiTemplates[1], Uri.EscapeDataString(gamertag));
            using HttpResponseMessage resp = await client.GetAsync(url, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                _log.Debug($"mc-api.io returned HTTP {(int)resp.StatusCode} for '{gamertag}'.");
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (TryExtractXuidFromProperty(root, "xuid", out ulong decXuid))
            {
                string resolvedTag = root.TryGetProperty("name", out JsonElement nameEl)
                    ? nameEl.GetString() ?? gamertag
                    : root.TryGetProperty("gamertag", out JsonElement gtEl)
                        ? gtEl.GetString() ?? gamertag
                        : gamertag;

                return new XuidLookupResult
                {
                    Success = true,
                    Gamertag = resolvedTag,
                    DecimalXuid = decXuid.ToString(),
                    HexXuid = DecimalToHexXuid(decXuid),
                    Source = "mc-api.io Xbox API"
                };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Debug($"mc-api.io lookup error: {ex.Message}");
        }

        return null;
    }

    private async Task<XuidLookupResult?> TryPlayerDbAsync(
        HttpClient client,
        string gamertag,
        CancellationToken cancellationToken)
    {
        try
        {
            string url = string.Format(DownloadCatalog.XuidApiTemplates[2], Uri.EscapeDataString(gamertag));
            using HttpResponseMessage resp = await client.GetAsync(url, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                _log.Debug($"PlayerDB returned HTTP {(int)resp.StatusCode} for '{gamertag}'.");
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("success", out JsonElement successProp)
                && successProp.ValueKind == JsonValueKind.False)
            {
                return null;
            }

            if (root.TryGetProperty("data", out JsonElement dataElem)
                && dataElem.TryGetProperty("player", out JsonElement playerElem)
                && TryExtractXuidFromProperty(playerElem, "id", out ulong decXuid))
            {
                string resolvedTag = playerElem.TryGetProperty("username", out JsonElement nameElem)
                    ? nameElem.GetString() ?? gamertag
                    : gamertag;

                return new XuidLookupResult
                {
                    Success = true,
                    Gamertag = resolvedTag,
                    DecimalXuid = decXuid.ToString(),
                    HexXuid = DecimalToHexXuid(decXuid),
                    Source = "PlayerDB Xbox API"
                };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Debug($"PlayerDB lookup error: {ex.Message}");
        }

        return null;
    }

    private async Task<XuidLookupResult?> TryGeyserMcAsync(
        HttpClient client,
        string gamertag,
        CancellationToken cancellationToken)
    {
        try
        {
            string url = string.Format(DownloadCatalog.XuidApiTemplates[3], Uri.EscapeDataString(gamertag));
            using HttpResponseMessage resp = await client.GetAsync(url, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                _log.Debug($"GeyserMC API returned HTTP {(int)resp.StatusCode} for '{gamertag}'.");
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (TryExtractXuidFromProperty(root, "xuid", out ulong decXuid))
            {
                return new XuidLookupResult
                {
                    Success = true,
                    Gamertag = gamertag,
                    DecimalXuid = decXuid.ToString(),
                    HexXuid = DecimalToHexXuid(decXuid),
                    Source = "GeyserMC Xbox API"
                };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Debug($"GeyserMC lookup error: {ex.Message}");
        }

        return null;
    }

    private static bool TryExtractXuidFromProperty(JsonElement obj, string propName, out ulong decXuid)
    {
        decXuid = 0;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propName, out JsonElement elem))
            return false;

        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetUInt64(out ulong numVal) && numVal > 0)
        {
            decXuid = numVal;
            return true;
        }

        if (elem.ValueKind == JsonValueKind.String)
        {
            string raw = elem.GetString()?.Trim() ?? string.Empty;
            if (ulong.TryParse(raw, out ulong parsedDec) && parsedDec > 0)
            {
                decXuid = parsedDec;
                return true;
            }

            string hexCandidate = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw;
            if (Hex16Regex.IsMatch(hexCandidate.ToUpperInvariant())
                && ulong.TryParse(hexCandidate, System.Globalization.NumberStyles.HexNumber, null, out ulong parsedHex)
                && parsedHex > 0)
            {
                decXuid = parsedHex;
                return true;
            }
        }

        return false;
    }

    // =========================================================================
    // 3. LOCAL PROFILE XUID AUTO-DETECTOR (HANDLES 13-CHAR FABLE SAVE FOLDERS!)
    // =========================================================================

    public List<string> DetectLocalHexXuids()
    {
        HashSet<string> found = new(StringComparer.OrdinalIgnoreCase);

        string[] scanRoots =
        [
            AppMetadata.GetSavesDirectory(),
            AppMetadata.GetXliveContentRootDirectory()
        ];

        string templateXuid = Path.GetFileNameWithoutExtension(AppMetadata.DefaultTemplateLicFileName);

        foreach (string root in scanRoots)
        {
            if (!Directory.Exists(root))
                continue;

            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(root))
                {
                    string folderName = Path.GetFileName(subDir).Trim();
                    if (TryNormalizeSaveFolderToHexXuid(folderName, out string hex16)
                        && hex16.StartsWith("0009", StringComparison.OrdinalIgnoreCase)
                        && !hex16.Equals(templateXuid, StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add(hex16);
                    }
                }
            }
            catch
            {
                // Ignore inaccessible profile directories.
            }
        }

        return found.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // =========================================================================
    // 4. DUAL-PROFILE RECURSIVE MULTI-DLC .LIC SYNC & SCANNING
    // =========================================================================

    public static (int TotalLicFolders, int MatchedFolders, List<string> DetectedNonUniversalLics) ScanAllDlcLicenseFolders(
        string? configuredHexXuid) =>
        ScanAllDlcLicenseFolders(string.IsNullOrWhiteSpace(configuredHexXuid) ? Array.Empty<string?>() : new[] { configuredHexXuid });

    public static (int TotalLicFolders, int MatchedFolders, List<string> DetectedNonUniversalLics) ScanAllDlcLicenseFolders(
        IEnumerable<string?> configuredHexXuids)
    {
        string titleDlcRoot = AppMetadata.GetXliveTitleDlcRootDirectory();
        if (!Directory.Exists(titleDlcRoot))
            return (0, 0, new List<string>());

        List<string> requiredXuids = NormalizeUniqueHexXuids(configuredHexXuids);
        string templateName = AppMetadata.DefaultTemplateLicFileName;

        HashSet<string> licDirs = new(StringComparer.OrdinalIgnoreCase);
        List<string> nonUniversalNames = new();

        try
        {
            foreach (string licFile in Directory.EnumerateFiles(titleDlcRoot, "*.LIC", SearchOption.AllDirectories))
            {
                string? dir = Path.GetDirectoryName(licFile);
                if (!string.IsNullOrWhiteSpace(dir))
                    licDirs.Add(dir);
            }
        }
        catch
        {
            return (0, 0, new List<string>());
        }

        int matchedFolders = 0;
        foreach (string dir in licDirs)
        {
            List<string> nonUniversal = Directory
                .GetFiles(dir, "*.LIC", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n)
                            && !n.Equals(AppMetadata.UniversalLicFileName, StringComparison.OrdinalIgnoreCase))
                .Cast<string>()
                .ToList();

            nonUniversalNames.AddRange(nonUniversal);

            bool folderOk = requiredXuids.Count > 0
                ? requiredXuids.All(xuid => nonUniversal.Any(n => n.Equals($"{xuid}.LIC", StringComparison.OrdinalIgnoreCase)))
                : nonUniversal.Any(n => !n.Equals(templateName, StringComparison.OrdinalIgnoreCase));

            if (folderOk)
                matchedFolders++;
        }

        return (licDirs.Count, matchedFolders, nonUniversalNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    public static List<string> NormalizeUniqueHexXuids(IEnumerable<string?> rawHexXuids)
    {
        List<string> results = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (rawHexXuids == null)
            return results;

        foreach (string? raw in rawHexXuids)
        {
            if (TryNormalizeHexXuid(raw, out string norm, out _, out _) && seen.Add(norm))
                results.Add(norm);
        }

        return results;
    }

    /// <summary>
    /// Ensures the primary Hex XUID (plus any additional configured profile XUIDs such as Official GFWL + XLLN/Radmin)
    /// all have active <XUID>.LIC files side-by-side inside every Fable III DLC folder.
    /// </summary>
    public Task<OperationResult> ReapplyXuidToLicenseAsync(
        string rawHexXuid,
        IEnumerable<string?>? additionalHexXuids = null)
    {
        List<string?> combined = [rawHexXuid];
        if (additionalHexXuids != null)
            combined.AddRange(additionalHexXuids);

        if (!TryNormalizeHexXuid(rawHexXuid, out _, out string note, out _))
            return Task.FromResult(OperationResult.Fail(note));

        return SyncProfileLicensesAsync(combined);
    }

    /// <summary>
    /// Dual-profile permanent license manager: deploys/verifies <XUID>.LIC for EVERY configured profile
    /// (e.g. Official GFWL Online AND XLLN/Radmin Local simultaneously) alongside FFFFFFFFFFFFFFFF.LIC,
    /// removing only obsolete/template .LIC files so both profiles always work without switching licenses.
    /// </summary>
    public Task<OperationResult> SyncProfileLicensesAsync(IEnumerable<string?> rawHexXuids)
    {
        return Task.Run(() =>
        {
            List<string> desiredXuids = NormalizeUniqueHexXuids(rawHexXuids);
            if (desiredXuids.Count == 0)
            {
                return OperationResult.Fail(
                    "Please configure at least one valid 16-character Xbox Live or Local Hex XUID first.");
            }

            string titleDlcRoot = AppMetadata.GetXliveTitleDlcRootDirectory();
            string primaryTargetDir = AppMetadata.GetTargetDlcDirectory();

            if (!Directory.Exists(titleDlcRoot))
            {
                return OperationResult.Fail(
                    "Fable III Xlive DLC root folder does not exist yet. Run the DLC Installer first so the license files are extracted.");
            }

            try
            {
                HashSet<string> licenseFolders = new(StringComparer.OrdinalIgnoreCase);
                foreach (string licPath in Directory.EnumerateFiles(titleDlcRoot, "*.LIC", SearchOption.AllDirectories))
                {
                    string? parent = Path.GetDirectoryName(licPath);
                    if (!string.IsNullOrWhiteSpace(parent))
                        licenseFolders.Add(parent);
                }

                if (Directory.Exists(primaryTargetDir) && Directory.GetFiles(primaryTargetDir, "*.LIC").Length > 0)
                {
                    licenseFolders.Add(primaryTargetDir);
                }

                if (licenseFolders.Count == 0)
                {
                    return OperationResult.Fail(
                        "No DLC .LIC files (e.g. 0009000000CFE25F.LIC) were found anywhere under your Fable III Xlive DLC folder. " +
                        "Run 'Install / Repair All 64 DLCs' on Tab 5 first.");
                }

                HashSet<string> desiredFileNames = desiredXuids
                    .Select(x => $"{x}.LIC")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                int createdOrUpdated = 0;
                int verifiedCount = 0;
                int foldersProcessed = 0;
                List<string> details = new();

                foreach (string dir in licenseFolders.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string relDir = Path.GetRelativePath(titleDlcRoot, dir);

                    List<string> userLicCandidates = Directory
                        .GetFiles(dir, "*.LIC", SearchOption.TopDirectoryOnly)
                        .Where(f => !Path.GetFileName(f).Equals(AppMetadata.UniversalLicFileName, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    if (userLicCandidates.Count == 0)
                    {
                        _log.Debug($"[{relDir}] Contains only universal {AppMetadata.UniversalLicFileName} (kept untouched).");
                        continue;
                    }

                    // Pick a valid personal license byte source to clone from
                    string templateSource =
                        userLicCandidates.FirstOrDefault(f => desiredFileNames.Contains(Path.GetFileName(f)))
                        ?? userLicCandidates.FirstOrDefault(f => Path.GetFileName(f).Equals(AppMetadata.DefaultTemplateLicFileName, StringComparison.OrdinalIgnoreCase))
                        ?? userLicCandidates.FirstOrDefault(f => Path.GetFileName(f).StartsWith("0009", StringComparison.OrdinalIgnoreCase))
                        ?? userLicCandidates[0];

                    byte[] licenseBytes = File.ReadAllBytes(templateSource);
                    foldersProcessed++;

                    foreach (string xuid in desiredXuids)
                    {
                        string desiredFile = $"{xuid}.LIC";
                        string desiredPath = Path.Combine(dir, desiredFile);

                        string? existingCaseVariant = userLicCandidates.FirstOrDefault(f =>
                            Path.GetFileName(f).Equals(desiredFile, StringComparison.OrdinalIgnoreCase));

                        if (existingCaseVariant != null)
                        {
                            if (!Path.GetFileName(existingCaseVariant).Equals(desiredFile, StringComparison.Ordinal))
                            {
                                string tempMove = existingCaseVariant + ".renaming";
                                File.SetAttributes(existingCaseVariant, FileAttributes.Normal);
                                File.Move(existingCaseVariant, tempMove, overwrite: true);
                                File.Move(tempMove, desiredPath, overwrite: true);
                            }

                            verifiedCount++;
                            details.Add($"• {relDir}\\{desiredFile} (Verified)");
                        }
                        else
                        {
                            if (File.Exists(desiredPath))
                                File.SetAttributes(desiredPath, FileAttributes.Normal);

                            File.WriteAllBytes(desiredPath, licenseBytes);
                            createdOrUpdated++;
                            details.Add($"• {relDir}\\{desiredFile} (Synced)");
                        }
                    }

                    // Remove ONLY template/stale personal .LIC files not in our active configured profile list
                    foreach (string other in userLicCandidates)
                    {
                        string otherName = Path.GetFileName(other);
                        if (desiredFileNames.Contains(otherName))
                            continue;

                        try
                        {
                            File.SetAttributes(other, FileAttributes.Normal);
                            File.Delete(other);
                            _log.Info($"[{relDir}] Removed replaced/template license: {otherName}");
                        }
                        catch { }
                    }

                    _log.Success(
                        $"[{relDir}] Active DLC licenses synced side-by-side: {string.Join(" + ", desiredXuids.Select(x => $"{x}.LIC"))} ({AppMetadata.UniversalLicFileName} preserved).");
                }

                if (foldersProcessed == 0)
                {
                    return OperationResult.Fail(
                        "Found only universal FFFFFFFFFFFFFFFF.LIC files — no personal user .LIC file (0009000000CFE25F.LIC) was found to clone. " +
                        "Click 'Install / Repair All 64 DLCs' on Tab 5 to deploy the Traitor's Keep licenses first.");
                }

                string xuidListStr = string.Join(" + ", desiredXuids);
                return OperationResult.Ok(
                    $"Synced DLC licenses for {xuidListStr} across {foldersProcessed} DLC folder(s) ({createdOrUpdated} added, {verifiedCount} verified).",
                    string.Join("\n", details));
            }
            catch (Exception ex)
            {
                _log.Error("Failed to sync profile Hex XUIDs to .LIC files", ex);
                return OperationResult.Fail($"Could not update .LIC files: {ex.Message}");
            }
        });
    }
}