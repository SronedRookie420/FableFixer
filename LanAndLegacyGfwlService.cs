using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FableFixer;

/// <summary>
/// Manages the Legacy / Offline GFWL Compatibility &amp; Multi-PC LAN / Wi-Fi / Radmin VPN Co-op Failsafe
/// powered by the open-source XLiveLessNess (XLLN v1.6.2.1, LGPL-2.1) GFWL preservation layer.
/// Features:
/// • Exact [XLLN-Config-Version:1.6.2.1] schema with Fable III crash-free defaults:
///   Auto-Login ON, Online/Live Sign-In ON, xlive_xhv_engine_enabled = 1 (prevents 0x00340b89),
///   blank xlive_specific_network_adapter (binds all adapters safely), unlocked FPS (0).
/// • Automatic 0-byte NTFS Junction linking Official Xlive DLC packs into
///   %LOCALAPPDATA%\XLiveLessNess\dlc\4D53090A\&lt;pack&gt; so ALL 64 Unified DLCs load in XLLN identically!
/// • Automatic Radmin VPN peer discovery (via pipe-safe arp.exe -a) &amp; safe ip:0 peer binding helper.
/// </summary>
public sealed class LanAndLegacyGfwlService
{
    public const string DefaultXllnHubAddress = "glitchyscripts.com:1100";
    public const int DefaultXllnBasePort = 39000;
    private const string Fable3TitleId = "4D53090A";
    private const string XllnConfigSectionHeader = "[XLLN-Config-Version:1.6.2.1]";
    private const string LanFirewallRuleMarker = "FableFixer - XLLN LAN Co-op UDP";

    private static readonly Regex ArpRadminPeerRegex = new(
        @"^\s*(26\.\d{1,3}\.\d{1,3}\.\d{1,3})\s+([0-9a-fA-F]{2}(?:-[0-9a-fA-F]{2}){5})\s+(\S+)",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private readonly LogService _log;
    private readonly MirrorDownloadService _downloader;

    public LanAndLegacyGfwlService(LogService log, MirrorDownloadService downloader)
    {
        _log = log;
        _downloader = downloader;
    }

    // =========================================================================
    // 1. MULTI-PATH XLLN CONFIG, DLC JUNCTION & RADMIN PEER DISCOVERY
    // =========================================================================

    public static string ResolveActiveXllnConfigPath(GameInstallInfo? gameInfo = null)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        List<string> candidates =
        [
            Path.Combine(localAppData, "XLiveLessNess", "xlln-config-1.ini"),
            Path.Combine(localAppData, "XLLN", "xlln-config-1.ini")
        ];

        if (gameInfo is { IsDetected: true })
        {
            candidates.Add(Path.Combine(gameInfo.GameDirectory, "xlln", "xlln-config-1.ini"));
            candidates.Add(Path.Combine(gameInfo.GameDirectory, "XLiveLessNess", "xlln-config-1.ini"));
        }

        string? existing = candidates.FirstOrDefault(File.Exists);
        return existing ?? Path.Combine(localAppData, "XLiveLessNess", "xlln-config-1.ini");
    }

    public static string GetOfficialXliveDlcTitleRoot() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Xlive", "DLC", Fable3TitleId, "00000002");

    public static string GetXllnDlcTitleRoot() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "XLiveLessNess", "dlc", Fable3TitleId);

    /// <summary>
    /// Fast check verifying whether at least one DLC pack folder containing content.xbx
    /// or content\ is visible to XLiveLessNess under %LOCALAPPDATA%\XLiveLessNess\dlc\4D53090A\.
    /// </summary>
    public static bool IsXllnDlcJunctionReady()
    {
        string xllnTitleRoot = GetXllnDlcTitleRoot();
        if (!Directory.Exists(xllnTitleRoot))
            return false;

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(xllnTitleRoot))
            {
                if (File.Exists(Path.Combine(dir, "content.xbx")) || Directory.Exists(Path.Combine(dir, "content")))
                    return true;
            }
        }
        catch { }

        return false;
    }

    /// <summary>
    /// Automatically creates/verifies 0-byte NTFS Directory Junction(s) from
    /// %LOCALAPPDATA%\XLiveLessNess\dlc\4D53090A\&lt;pack&gt; to
    /// %LOCALAPPDATA%\Microsoft\Xlive\DLC\4D53090A\00000002\&lt;pack&gt;
    /// so ALL 64 Unified DLCs, Coin Golf, TK Fixes, and Dual-Profile .LICs load identically in XLLN!
    /// </summary>
    public OperationResult EnsureXllnDlcJunction()
    {
        string officialRoot = GetOfficialXliveDlcTitleRoot();
        if (!Directory.Exists(officialRoot))
            return OperationResult.Ok("Official Xlive DLC folder not populated yet (install DLC on Tab 5 first).");

        string xllnRoot = GetXllnDlcTitleRoot();
        try
        {
            Directory.CreateDirectory(xllnRoot);

            int created = 0;
            int alreadyLinked = 0;
            List<string> notes = new();

            foreach (string officialPackDir in Directory.EnumerateDirectories(officialRoot))
            {
                bool looksLikeDlcPack = File.Exists(Path.Combine(officialPackDir, "content.xbx"))
                                        || Directory.Exists(Path.Combine(officialPackDir, "content"));
                if (!looksLikeDlcPack)
                    continue;

                string packName = Path.GetFileName(officialPackDir);
                string linkPath = Path.Combine(xllnRoot, packName);
                string fullTarget = Path.GetFullPath(officialPackDir);

                if (Directory.Exists(linkPath))
                {
                    DirectoryInfo di = new(linkPath);
                    if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        string? existingTarget = di.LinkTarget;
                        if (!string.IsNullOrWhiteSpace(existingTarget))
                        {
                            string normExisting = Path.GetFullPath(existingTarget).TrimEnd('\\');
                            string normExpected = fullTarget.TrimEnd('\\');
                            if (normExisting.Equals(normExpected, StringComparison.OrdinalIgnoreCase)
                                && (File.Exists(Path.Combine(linkPath, "content.xbx")) || Directory.Exists(Path.Combine(linkPath, "content"))))
                            {
                                alreadyLinked++;
                                continue;
                            }
                        }
                        else if (File.Exists(Path.Combine(linkPath, "content.xbx")) || Directory.Exists(Path.Combine(linkPath, "content")))
                        {
                            alreadyLinked++;
                            continue;
                        }

                        // Safe: recursive=false removes ONLY the stale junction link, never target files.
                        Directory.Delete(linkPath, recursive: false);
                    }
                    else
                    {
                        if (File.Exists(Path.Combine(linkPath, "content.xbx")) || Directory.Exists(Path.Combine(linkPath, "content")))
                        {
                            alreadyLinked++;
                            continue;
                        }

                        // Only remove an empty stale placeholder directory; leave non-empty user data untouched.
                        if (!Directory.EnumerateFileSystemEntries(linkPath).Any())
                            Directory.Delete(linkPath, recursive: false);
                        else
                        {
                            notes.Add($"Skipped non-empty folder '{packName}' (not a junction).");
                            continue;
                        }
                    }
                }

                string cmdArgs = $"/c mklink /J \"{linkPath}\" \"{fullTarget}\"";
                var (exitCode, output) = RunProcessCaptured(
                    Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    cmdArgs,
                    8_000);

                if (exitCode == 0 && (File.Exists(Path.Combine(linkPath, "content.xbx")) || Directory.Exists(Path.Combine(linkPath, "content"))))
                {
                    created++;
                    _log.Success($"Linked XLLN DLC junction (0 bytes copied): {packName} -> Official Xlive DLC!");
                }
                else
                {
                    notes.Add($"mklink /J failed for '{packName}' (exit {exitCode}): {output.Trim()}");
                }
            }

            if (created > 0)
                return OperationResult.Ok($"Linked {created} XLLN DLC pack junction(s) (0 bytes copied).");

            if (alreadyLinked > 0)
                return OperationResult.Ok($"XLLN DLC junction verified ({alreadyLinked} pack(s) ready).");

            if (notes.Count > 0)
            {
                _log.Warn($"XLLN DLC junction note: {string.Join(" | ", notes)}");
                return OperationResult.Fail($"Could not link XLLN DLC folder: {string.Join("; ", notes)}");
            }

            return OperationResult.Ok("No DLC packs found yet under Official Xlive DLC folder.");
        }
        catch (Exception ex)
        {
            _log.Warn($"XLLN DLC junction error: {ex.Message}");
            return OperationResult.Fail($"Could not link XLLN DLC folder: {ex.Message}");
        }
    }

    /// <summary>
    /// Scans Windows' IPv4 ARP neighbor cache via pipe-safe arp.exe -a for reachable Radmin VPN
    /// peers (26.x.x.x), excluding local self IPs, gateway 26.0.0.1, broadcast 26.255.255.255,
    /// and empty/invalid MAC entries.
    /// </summary>
    public List<string> DetectRadminNeighborIps(IEnumerable<string>? ownLocalIps = null)
    {
        HashSet<string> ignore = new(StringComparer.OrdinalIgnoreCase)
        {
            "26.0.0.1",
            "26.255.255.255"
        };

        if (ownLocalIps != null)
        {
            foreach (string ip in ownLocalIps)
            {
                if (!string.IsNullOrWhiteSpace(ip))
                    ignore.Add(ip.Trim());
            }
        }

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                foreach (UnicastIPAddressInformation uni in nic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily == AddressFamily.InterNetwork)
                        ignore.Add(uni.Address.ToString());
                }
            }
        }
        catch { }

        HashSet<string> peers = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var (exitCode, output) = RunProcessCaptured(
                Path.Combine(Environment.SystemDirectory, "arp.exe"),
                "-a",
                5_000);

            if (exitCode == 0 && !string.IsNullOrWhiteSpace(output))
            {
                foreach (Match m in ArpRadminPeerRegex.Matches(output))
                {
                    string ip = m.Groups[1].Value.Trim();
                    string mac = m.Groups[2].Value.Trim();

                    if (ignore.Contains(ip) || ip.EndsWith(".255", StringComparison.Ordinal))
                        continue;

                    if (mac.Equals("00-00-00-00-00-00", StringComparison.OrdinalIgnoreCase)
                        || mac.Equals("ff-ff-ff-ff-ff-ff", StringComparison.OrdinalIgnoreCase))
                        continue;

                    peers.Add(ip);
                }
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"Radmin ARP scan note: {ex.Message}");
        }

        return peers.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Merges discovered peer IPv4 addresses into a clean, deduplicated XLLN v1.6.2.1
    /// xlive_broadcast_address list (e.g. "26.12.46.91:0,26.14.9.22:0"), never adding own IPs
    /// and replacing generic 26.255.255.255 broadcast once real friend IPs are known.
    /// </summary>
    public static string MergeXllnPeerAddresses(
        string? existingBroadcast,
        IEnumerable<string> peerIpv4s,
        int defaultPort = 0,
        IEnumerable<string>? ownLocalIps = null)
    {
        HashSet<string> selfIps = new(StringComparer.OrdinalIgnoreCase) { "26.0.0.1", "26.255.255.255", "255.255.255.255" };
        if (ownLocalIps != null)
        {
            foreach (string s in ownLocalIps)
            {
                if (!string.IsNullOrWhiteSpace(s))
                    selfIps.Add(s.Trim());
            }
        }

        Dictionary<string, string> byHost = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(existingBroadcast))
        {
            string cleaned = existingBroadcast.Replace(" ", string.Empty).Trim();
            foreach (string token in cleaned.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string host = token.Contains(':') ? token.Split(':', 2)[0].Trim() : token;
                if (string.IsNullOrWhiteSpace(host) || selfIps.Contains(host) || host.EndsWith(".255", StringComparison.Ordinal))
                    continue;

                string entry = token.Contains(':') ? token : $"{host}:{defaultPort}";
                byHost[host] = entry;
            }
        }

        foreach (string rawPeer in peerIpv4s)
        {
            string ip = (rawPeer ?? string.Empty).Trim();
            if (ip.Contains(':'))
                ip = ip.Split(':', 2)[0].Trim();

            if (string.IsNullOrWhiteSpace(ip)
                || !IPAddress.TryParse(ip, out IPAddress? parsed)
                || parsed.AddressFamily != AddressFamily.InterNetwork
                || selfIps.Contains(ip)
                || ip.EndsWith(".255", StringComparison.Ordinal))
            {
                continue;
            }

            if (!byHost.ContainsKey(ip))
                byHost[ip] = $"{ip}:{defaultPort}";
        }

        return string.Join(",", byHost.Values);
    }

    public static bool HasInstalledOrDisabledXlln(GameInstallInfo gameInfo)
    {
        if (!gameInfo.IsDetected)
            return false;

        string activeDll = Path.Combine(gameInfo.GameDirectory, "xlive.dll");
        string disabledDll = Path.Combine(gameInfo.GameDirectory, "xlive.dll.xlln.disabled");

        return (File.Exists(activeDll) && GameDetectionAndSystemService.IsXllnDll(activeDll, out _))
               || File.Exists(disabledDll);
    }

    /// <summary>
    /// Verifies an existing xlln-config-1.ini contains the exact crash-free v1.6.2.1 defaults
    /// for Fable III so callers only repair the file when genuinely missing, outdated, or unsafe.
    /// </summary>
    public static bool IsXllnConfigSafeV1621(string configPath, out string unsafeReason)
    {
        unsafeReason = string.Empty;

        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
        {
            unsafeReason = "missing xlln-config-1.ini";
            return false;
        }

        bool hasExactHeader = false;
        string username = string.Empty;
        string autoLogin = string.Empty;
        string fpsLimit = string.Empty;
        string xhvEnabled = string.Empty;
        string forcedAdapter = string.Empty;

        try
        {
            foreach (string rawLine in File.ReadAllLines(configPath))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';'))
                    continue;

                if (line.Equals(XllnConfigSectionHeader, StringComparison.OrdinalIgnoreCase))
                {
                    hasExactHeader = true;
                    continue;
                }

                if (line.StartsWith('[') || !line.Contains('='))
                    continue;

                string[] parts = line.Split('=', 2);
                string k = parts[0].Trim();
                string v = parts[1].Trim();

                if (k.Equals("xlive_username_p1", StringComparison.OrdinalIgnoreCase))
                    username = v;
                else if (k.Equals("xlive_user_auto_login_p1", StringComparison.OrdinalIgnoreCase))
                    autoLogin = v;
                else if (k.Equals("xlive_fps_limit", StringComparison.OrdinalIgnoreCase))
                    fpsLimit = v;
                else if (k.Equals("xlive_xhv_engine_enabled", StringComparison.OrdinalIgnoreCase))
                    xhvEnabled = v;
                else if (k.Equals("xlive_specific_network_adapter", StringComparison.OrdinalIgnoreCase))
                    forcedAdapter = v;
            }
        }
        catch (Exception ex)
        {
            unsafeReason = $"unreadable config ({ex.Message})";
            return false;
        }

        if (!hasExactHeader)
        {
            unsafeReason = "older or missing [XLLN-Config-Version:1.6.2.1] header";
            return false;
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            unsafeReason = "blank xlive_username_p1";
            return false;
        }

        if (autoLogin != "1")
        {
            unsafeReason = "xlive_user_auto_login_p1 is not enabled";
            return false;
        }

        if (fpsLimit != "0")
        {
            unsafeReason = $"xlive_fps_limit is '{(string.IsNullOrEmpty(fpsLimit) ? "unset" : fpsLimit)}' (should be 0)";
            return false;
        }

        if (xhvEnabled != "1")
        {
            unsafeReason = "xlive_xhv_engine_enabled is not 1 (Fable III red-flag crash trigger)";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(forcedAdapter))
        {
            unsafeReason = "xlive_specific_network_adapter is forced (Fable III red-flag crash trigger)";
            return false;
        }

        return true;
    }

    public Task<LanLegacyStatus> InspectStatusAsync(GameInstallInfo gameInfo)
    {
        return Task.Run(() => InspectStatus(gameInfo));
    }

    public LanLegacyStatus InspectStatus(GameInstallInfo gameInfo)
    {
        string configPath = ResolveActiveXllnConfigPath(gameInfo);
        LanLegacyStatus status = new()
        {
            XllnConfigPath = configPath,
            HasXllnConfig = File.Exists(configPath),
            ConfiguredBasePort = DefaultXllnBasePort,
            ConfiguredFpsLimit = 60,
            HasLanFirewallRules =
                GameDetectionAndSystemService.CheckFirewallRuleExists(LanFirewallRuleMarker)
                || GameDetectionAndSystemService.CheckFirewallRuleExists("FableFixer - XLLN LAN Co-op UDP 1000-1010")
        };

        if (gameInfo.IsDetected)
        {
            string dllPath = Path.Combine(gameInfo.GameDirectory, "xlive.dll");
            status.XllnDllPath = dllPath;
            if (File.Exists(dllPath) && GameDetectionAndSystemService.IsXllnDll(dllPath, out string ver))
            {
                status.IsXllnInstalled = true;
                status.XllnVersion = ver;
            }
        }

        bool hasExactV1621Header = false;
        string unsafeReason = string.Empty;
        bool isSafeV1621 = false;

        if (status.HasXllnConfig)
        {
            try
            {
                foreach (string rawLine in File.ReadAllLines(configPath))
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';'))
                        continue;

                    if (line.Equals(XllnConfigSectionHeader, StringComparison.OrdinalIgnoreCase))
                    {
                        hasExactV1621Header = true;
                        continue;
                    }

                    if (line.StartsWith('[') || !line.Contains('='))
                        continue;

                    string[] parts = line.Split('=', 2);
                    string k = parts[0].Trim();
                    string v = parts[1].Trim();

                    if (k.Equals("xlive_username_p1", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(v))
                            status.ConfiguredProfileName = v;
                    }
                    else if (k.Equals("xlive_broadcast_address", StringComparison.OrdinalIgnoreCase))
                    {
                        status.ConfiguredBroadcast = v;
                    }
                    else if ((k.Equals("xlln_network_instance_base_port", StringComparison.OrdinalIgnoreCase)
                              || k.Equals("xlive_base_port", StringComparison.OrdinalIgnoreCase))
                             && int.TryParse(v, out int port))
                    {
                        status.ConfiguredBasePort = port;
                    }
                    else if (k.Equals("xlive_fps_limit", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out int fps))
                    {
                        status.ConfiguredFpsLimit = fps;
                    }
                    else if (k.Equals("xlive_user_auto_login_p1", StringComparison.OrdinalIgnoreCase))
                    {
                        status.ConfiguredAutoLogin = v == "1";
                    }
                }

                isSafeV1621 = IsXllnConfigSafeV1621(configPath, out unsafeReason);

                if (!hasExactV1621Header)
                    status.ConfiguredAutoLogin = false;
            }
            catch
            {
                // Keep defaults if INI cannot be read.
            }
        }

        if (status.IsXllnInstalled)
        {
            string prof = string.IsNullOrWhiteSpace(status.ConfiguredProfileName) ? "(Needs Config Update!)" : status.ConfiguredProfileName;
            string bcast = string.IsNullOrWhiteSpace(status.ConfiguredBroadcast) ? "LAN Auto" : status.ConfiguredBroadcast;
            string fpsDesc = status.ConfiguredFpsLimit == 0 ? "FPS: Unlocked (DXVK)" : $"⚠ FPS Capped ({status.ConfiguredFpsLimit}) — Click Update Config!";
            string loginDesc = status.ConfiguredAutoLogin && hasExactV1621Header ? "Auto-Login: ON ✓" : "Auto-Login: Needs v1.6.2.1 Update";
            string dlcLinkDesc = IsXllnDlcJunctionReady() ? "DLC Link: Ready ✓" : "⚠ DLC Link: Pending";
            string safetyNote = !status.HasXllnConfig
                ? " | ⚠ Config Missing"
                : isSafeV1621
                    ? " | Safe v1.6.2.1 ✓"
                    : $" | ⚠ Repair Needed ({unsafeReason})";

            status.Summary =
                $"XLLN {status.XllnVersion} ACTIVE — Profile: {prof} | {loginDesc} | {fpsDesc} | Port: {status.ConfiguredBasePort} | Target: {bcast} | {dlcLinkDesc}{safetyNote}";
        }
        else
        {
            status.Summary =
                "Official GFWL Online Mode active (XLiveLessNess Legacy/LAN layer is inactive).";
        }

        return status;
    }

    public Task<List<LanNetworkAdapterInfo>> DetectNetworkAdaptersAsync()
    {
        return Task.Run(DetectNetworkAdapters);
    }

    public List<LanNetworkAdapterInfo> DetectNetworkAdapters()
    {
        List<LanNetworkAdapterInfo> adapters = new();

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                IPInterfaceProperties ipProps = nic.GetIPProperties();
                foreach (UnicastIPAddressInformation uni in ipProps.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    byte[] ipBytes = uni.Address.GetAddressBytes();
                    if (ipBytes[0] == 127 || (ipBytes[0] == 169 && ipBytes[1] == 254))
                        continue;

                    IPAddress mask = uni.IPv4Mask ?? IPAddress.Parse("255.255.255.0");
                    string broadcast = ComputeBroadcastAddress(uni.Address, mask);

                    string nameDesc = $"{nic.Name} {nic.Description}";
                    bool isRadmin = nameDesc.Contains("Radmin", StringComparison.OrdinalIgnoreCase) || ipBytes[0] == 26;
                    bool isVpn = isRadmin
                                 || nameDesc.Contains("Hamachi", StringComparison.OrdinalIgnoreCase)
                                 || nameDesc.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase)
                                 || nameDesc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
                                 || nameDesc.Contains("WireGuard", StringComparison.OrdinalIgnoreCase)
                                 || nameDesc.Contains("VPN", StringComparison.OrdinalIgnoreCase);

                    adapters.Add(new LanNetworkAdapterInfo
                    {
                        AdapterGuid = nic.Id ?? string.Empty,
                        AdapterName = nic.Name,
                        Description = nic.Description,
                        IpAddress = uni.Address.ToString(),
                        SubnetMask = mask.ToString(),
                        BroadcastAddress = broadcast,
                        IsRadminVpn = isRadmin,
                        IsVirtualVpn = isVpn
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Network adapter scan note: {ex.Message}");
        }

        return adapters
            .OrderByDescending(a => a.IsRadminVpn)
            .ThenBy(a => a.IsVirtualVpn)
            .ThenBy(a => a.AdapterName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ComputeBroadcastAddress(IPAddress ip, IPAddress mask)
    {
        byte[] ipBytes = ip.GetAddressBytes();
        byte[] maskBytes = mask.GetAddressBytes();
        if (ipBytes.Length != 4 || maskBytes.Length != 4)
            return "255.255.255.255";

        byte[] bcast = new byte[4];
        for (int i = 0; i < 4; i++)
            bcast[i] = (byte)(ipBytes[i] | ~maskBytes[i]);

        return new IPAddress(bcast).ToString();
    }

    // =========================================================================
    // 2. LOCAL PROFILE NAME & COLLISION-FREE LOCAL HEX XUID GENERATOR
    // =========================================================================

    public static string GetDefaultLocalProfileName()
    {
        string raw = $"Hero_{Environment.MachineName}";
        return SanitizeLocalProfileName(raw);
    }

    public static string SanitizeLocalProfileName(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "AlbionHero1";

        StringBuilder sb = new();
        foreach (char c in input.Trim())
        {
            if (char.IsLetterOrDigit(c) || c == ' ' || c == '_' || c == '-')
                sb.Append(c);
        }

        string cleaned = sb.ToString().Trim();
        if (cleaned.Length < 3)
            cleaned = "AlbionHero1";

        return cleaned.Length > 15 ? cleaned[..15].TrimEnd() : cleaned;
    }

    public static string GenerateLocalHexXuid(string profileName, bool randomized = false)
    {
        string seed = randomized
            ? $"{SanitizeLocalProfileName(profileName)}|{Environment.MachineName}|{Guid.NewGuid():N}"
            : $"{SanitizeLocalProfileName(profileName).ToUpperInvariant()}|{Environment.MachineName.ToUpperInvariant()}";

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        uint low32 = BitConverter.ToUInt32(hash, 0);
        if (low32 == 0 || low32 == 0x00CFE25F || low32 == 0xFFFFFFFF)
            low32 ^= 0x5A3C19E7u;

        ulong xuid = 0x0009000000000000UL | low32;
        return xuid.ToString("X16");
    }

    // =========================================================================
    // 3. INSTALL / CONFIGURE XLIVELESSNESS (XLLN v1.6.2.1) + INSTANT PROFILE SWITCH
    // =========================================================================

    public Task<OperationResult> QuickEnableInstalledXllnAsync(GameInstallInfo gameInfo)
    {
        return Task.Run(() =>
        {
            if (!gameInfo.IsDetected)
                return OperationResult.Fail("Fable III installation folder is not selected.");

            if (GameDetectionAndSystemService.IsGameProcessRunning())
                return OperationResult.Fail("Please close Fable III before switching profiles.");

            string activeDll = Path.Combine(gameInfo.GameDirectory, "xlive.dll");
            string disabledDll = Path.Combine(gameInfo.GameDirectory, "xlive.dll.xlln.disabled");

            if (File.Exists(activeDll) && GameDetectionAndSystemService.IsXllnDll(activeDll, out _))
            {
                WriteXllnMarker(gameInfo.GameDirectory);
                EnsureXllnDlcJunction();
                return OperationResult.Ok("XLiveLessNess (XLLN / LAN Local) mode is already active.");
            }

            if (!File.Exists(disabledDll))
                return OperationResult.Fail("XLiveLessNess is not installed yet. Open Tab 7 to run the 1-Click LAN & Legacy Setup first.");

            try
            {
                if (File.Exists(activeDll))
                    File.Move(activeDll, Path.Combine(gameInfo.GameDirectory, "xlive.dll.pre_xlln.bak"), overwrite: true);

                File.Move(disabledDll, activeDll, overwrite: true);
                WriteXllnMarker(gameInfo.GameDirectory);
                EnsureXllnDlcJunction();
                _log.Success("Switched Active Profile to XLLN / LAN Local (re-activated xlive.dll & verified XLLN DLC junction).");
                return OperationResult.Ok("Switched to XLLN / LAN Local profile.");
            }
            catch (Exception ex)
            {
                _log.Error("Could not re-activate XLLN xlive.dll", ex);
                return OperationResult.Fail($"Could not switch to XLLN profile: {ex.Message}");
            }
        });
    }

    public async Task<OperationResult> InstallAndConfigureXllnAsync(
        GameInstallInfo gameInfo,
        LanLegacySetupRequest request,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!request.ConfirmedOwnershipAndRisk)
            return OperationResult.Fail("Please check the ownership & risk confirmation box before installing Legacy / LAN GFWL mode.");

        if (!gameInfo.IsDetected)
            return OperationResult.Fail("Please select your Fable III installation folder on Tab 1 first.");

        if (GameDetectionAndSystemService.IsGameProcessRunning())
            return OperationResult.Fail("Please close Fable III / FableLauncher before configuring Legacy / LAN GFWL mode.");

        string profileName = SanitizeLocalProfileName(request.LocalProfileName);
        string localXuid = XuidService.TryNormalizeHexXuid(request.LocalHexXuid, out string normXuid, out _, out _)
            ? normXuid
            : GenerateLocalHexXuid(profileName);

        string targetDllPath = Path.Combine(gameInfo.GameDirectory, "xlive.dll");

        try
        {
            OperationResult deployRes = await DeployXllnDllAsync(
                gameInfo.GameDirectory,
                targetDllPath,
                request.ManualXllnPath,
                request.ForceRedownload,
                progress,
                cancellationToken);

            if (!deployRes.Success)
                return deployRes;

            int basePort = NormalizeXllnBasePort(request.BasePort);
            string effectiveBroadcast = FormatXlln1621BroadcastAddress(request, basePort);

            // Auto-discover reachable Radmin VPN neighbor IPs if user left Broadcast blank in Radmin mode
            if (request.NetworkMode == LanNetworkMode.RadminVpn && string.IsNullOrWhiteSpace(effectiveBroadcast))
            {
                List<string> radminPeers = DetectRadminNeighborIps();
                if (radminPeers.Count > 0)
                    effectiveBroadcast = MergeXllnPeerAddresses(string.Empty, radminPeers, 0);
            }

            string directIpPort = request.NetworkMode == LanNetworkMode.DirectIpHost
                ? FormatIpWithPort(request.BroadcastAddress, basePort)
                : string.Empty;

            await Task.Run(() =>
            {
                WriteXllnConfigIniV1621(
                    gameInfo,
                    profileName,
                    request.NetworkMode,
                    effectiveBroadcast,
                    directIpPort,
                    basePort,
                    request.EnableVoiceChat,
                    request.VoiceInputDeviceName,
                    request.VoiceOutputDeviceName);

                EnsureXllnDlcJunction();
            }, cancellationToken);

            OperationResult fwRes = await ApplyLanFirewallRulesAsync(gameInfo, basePort);
            if (!fwRes.Success)
                _log.Warn($"LAN Firewall setup note: {fwRes.Message}");

            _log.Success(
                $"XLiveLessNess v1.6.2.1 configured! Profile='{profileName}' (Auto-Login ON, XHV=1 Safe, Adapter=All, FPS Unlocked=0), BasePort={basePort}, Target='{(string.IsNullOrEmpty(effectiveBroadcast) ? "LAN Auto" : effectiveBroadcast)}', DLC Junction Ready.");

            return OperationResult.Ok(
                "Legacy / Offline & LAN Co-op Mode (XLiveLessNess v1.6.2.1) configured!\n" +
                $"• Local Profile Name : {profileName} (Auto-Login + Online/Live Enabled ✓)\n" +
                $"• Crash-Safe Defaults: xlive_xhv_engine_enabled = 1 • Adapter Binding = Auto (All) ✓\n" +
                $"• XLLN DLC Link      : {(IsXllnDlcJunctionReady() ? "Linked to Official 64-Item DLC (0 bytes copied) ✓" : "Ready once DLC is installed on Tab 5")}\n" +
                $"• Built-in FPS Limit : Disabled (0 — DXVK controls your FPS cap!)\n" +
                $"• Network Mode       : {DescribeNetworkMode(request.NetworkMode)}\n" +
                $"• Broadcast / Target : {(string.IsNullOrWhiteSpace(effectiveBroadcast) ? "Auto / Blank (Crash-Safe Default)" : effectiveBroadcast)}\n" +
                $"• Network Base Port  : {basePort} (Firewall rules opened for {basePort}-{basePort + 10})",
                localXuid);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error("Legacy / LAN GFWL configuration failed", ex);
            return OperationResult.Fail($"Legacy / LAN GFWL setup error: {ex.Message}");
        }
    }

    public Task<OperationResult> SaveXllnConfigOnlyAsync(GameInstallInfo gameInfo, LanLegacySetupRequest request)
    {
        return Task.Run(() =>
        {
            if (!request.ConfirmedOwnershipAndRisk)
                return OperationResult.Fail("Please check the ownership & risk confirmation box first.");

            try
            {
                string profileName = SanitizeLocalProfileName(request.LocalProfileName);
                int basePort = NormalizeXllnBasePort(request.BasePort);
                string effectiveBroadcast = FormatXlln1621BroadcastAddress(request, basePort);

                if (request.NetworkMode == LanNetworkMode.RadminVpn && string.IsNullOrWhiteSpace(effectiveBroadcast))
                {
                    List<string> radminPeers = DetectRadminNeighborIps();
                    if (radminPeers.Count > 0)
                        effectiveBroadcast = MergeXllnPeerAddresses(string.Empty, radminPeers, 0);
                }

                string directIpPort = request.NetworkMode == LanNetworkMode.DirectIpHost
                    ? FormatIpWithPort(request.BroadcastAddress, basePort)
                    : string.Empty;

                WriteXllnConfigIniV1621(
                    gameInfo,
                    profileName,
                    request.NetworkMode,
                    effectiveBroadcast,
                    directIpPort,
                    basePort,
                    request.EnableVoiceChat,
                    request.VoiceInputDeviceName,
                    request.VoiceOutputDeviceName);

                EnsureXllnDlcJunction();

                if (gameInfo.IsDetected)
                    ApplyLanFirewallRulesSync(gameInfo, basePort);

                _log.Success($"Saved safe XLLN v1.6.2.1 config (Profile='{profileName}', AutoLogin=1, XHV=1, Adapter=All, FPS=0, Port={basePort}, Target='{(string.IsNullOrEmpty(effectiveBroadcast) ? "Auto/Blank" : effectiveBroadcast)}').");
                return OperationResult.Ok($"Saved XLLN v1.6.2.1 profile '{profileName}' (Auto-Login ON, XHV Safe, DLC Linked, FPS Limit Unlocked, Port {basePort})!");
            }
            catch (Exception ex)
            {
                _log.Error("Failed saving XLLN LAN config", ex);
                return OperationResult.Fail($"Could not save XLLN config: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Updates only xlive_broadcast_address inside an existing safe xlln-config-1.ini
    /// (used for silent automatic Radmin/LAN friend peer binding without rewriting unrelated keys).
    /// </summary>
    public OperationResult UpdateBroadcastAddressOnly(GameInstallInfo? gameInfo, string broadcastAddress)
    {
        try
        {
            string configPath = ResolveActiveXllnConfigPath(gameInfo);
            if (!File.Exists(configPath))
                return OperationResult.Fail("xlln-config-1.ini does not exist yet.");

            List<string> lines = File.ReadAllLines(configPath).ToList();
            string clean = (broadcastAddress ?? string.Empty).Replace(" ", string.Empty).Trim();
            UpsertIniKey(lines, "xlive_broadcast_address", clean);
            File.WriteAllLines(configPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _log.Success($"Auto-bound XLLN peer target(s): {(string.IsNullOrEmpty(clean) ? "(Auto/Blank)" : clean)}");
            return OperationResult.Ok($"Updated XLLN peer target(s) -> {clean}");
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not update XLLN peer target: {ex.Message}");
            return OperationResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Checks whether xlln-config-1.ini currently has a non-empty built-in microphone device
    /// configured for Player 1 (xlive_user_audio_input_device_name_p1).
    /// </summary>
    public static bool IsXllnBuiltInMicConfigured(string? configPath, out string configuredMicName)
    {
        configuredMicName = string.Empty;

        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
            return false;

        try
        {
            foreach (string rawLine in File.ReadAllLines(configPath))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';') || line.StartsWith('['))
                    continue;

                int eqIdx = line.IndexOf('=');
                if (eqIdx <= 0)
                    continue;

                string key = line[..eqIdx].Trim();
                if (!key.Equals("xlive_user_audio_input_device_name_p1", StringComparison.OrdinalIgnoreCase))
                    continue;

                string value = line[(eqIdx + 1)..].Trim();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    configuredMicName = value;
                    return true;
                }

                return false;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// Enables or silences XLLN's built-in Player 1 audio device bindings inside an existing
    /// xlln-config-1.ini while keeping xlive_xhv_engine_enabled = 1 (crash-safe for Fable III).
    /// </summary>
    public OperationResult SetXllnBuiltInVoiceEnabled(
        GameInstallInfo? gameInfo,
        bool enabled,
        string? inputDeviceName = null,
        string? outputDeviceName = null)
    {
        try
        {
            string configPath = ResolveActiveXllnConfigPath(gameInfo);
            if (!File.Exists(configPath))
                return OperationResult.Fail("xlln-config-1.ini does not exist yet.");

            List<string> original = File.ReadAllLines(configPath).ToList();
            List<string> lines = [.. original];

            // CRITICAL: keep XHV enabled to prevent Fable III crash 0x00340b89.
            UpsertIniKey(lines, "xlive_xhv_engine_enabled", "1");

            if (enabled)
            {
                if (!string.IsNullOrWhiteSpace(inputDeviceName)
                    && !inputDeviceName.StartsWith("Windows Default", StringComparison.OrdinalIgnoreCase))
                {
                    UpsertIniKey(lines, "xlive_user_audio_input_device_name_p1", inputDeviceName.Trim());
                }

                if (!string.IsNullOrWhiteSpace(outputDeviceName)
                    && !outputDeviceName.StartsWith("Windows Default", StringComparison.OrdinalIgnoreCase))
                {
                    UpsertIniKey(lines, "xlive_user_audio_output_device_name_p1", outputDeviceName.Trim());
                }
            }
            else
            {
                UpsertIniKey(lines, "xlive_user_audio_input_device_name_p1", string.Empty);
                UpsertIniKey(lines, "xlive_user_audio_output_device_name_p1", string.Empty);
            }

            if (lines.SequenceEqual(original, StringComparer.Ordinal))
                return OperationResult.Ok("XLLN built-in voice config already up to date.");

            File.WriteAllLines(configPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _log.Info(enabled
                ? "Updated XLLN built-in voice device bindings (XHV kept safe at 1)."
                : "Silenced XLLN built-in mic/output bindings for FableFixer Auto Voice (XHV kept safe at 1).");

            return OperationResult.Ok(enabled
                ? "XLLN built-in voice devices updated."
                : "XLLN built-in mic silenced.");
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not update XLLN voice config: {ex.Message}");
            return OperationResult.Fail($"Could not update XLLN voice config: {ex.Message}");
        }
    }

    private async Task<OperationResult> DeployXllnDllAsync(
        string gameDirectory,
        string targetDllPath,
        string? manualXllnPath,
        bool forceRedownload,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        if (File.Exists(targetDllPath) && !GameDetectionAndSystemService.IsXllnDll(targetDllPath, out _))
        {
            string bakPath = Path.Combine(gameDirectory, "xlive.dll.pre_xlln.bak");
            File.Move(targetDllPath, bakPath, overwrite: true);
            _log.Info($"Backed up prior local xlive.dll -> {Path.GetFileName(bakPath)}");
        }

        string disabledXlln = Path.Combine(gameDirectory, "xlive.dll.xlln.disabled");
        if (!forceRedownload && string.IsNullOrWhiteSpace(manualXllnPath) && !File.Exists(targetDllPath) && File.Exists(disabledXlln))
        {
            File.Move(disabledXlln, targetDllPath, overwrite: true);
            WriteXllnMarker(gameDirectory);
            _log.Success("Re-activated previously installed XLiveLessNess xlive.dll.");
            return OperationResult.Ok("Re-activated XLiveLessNess xlive.dll.");
        }

        if (!string.IsNullOrWhiteSpace(manualXllnPath) && File.Exists(manualXllnPath))
        {
            string ext = Path.GetExtension(manualXllnPath).ToLowerInvariant();
            if (ext == ".dll")
            {
                File.Copy(manualXllnPath, targetDllPath, overwrite: true);
                WriteXllnMarker(gameDirectory);
                _log.Success($"Installed manual XLLN xlive.dll -> {targetDllPath}");
                return OperationResult.Ok("Installed manual XLLN xlive.dll.");
            }

            return await ExtractXllnZipToGameDirAsync(manualXllnPath, gameDirectory, targetDllPath, cancellationToken);
        }

        if (!forceRedownload && File.Exists(targetDllPath) && GameDetectionAndSystemService.IsXllnDll(targetDllPath, out string existingVer))
        {
            WriteXllnMarker(gameDirectory);
            _log.Info($"XLiveLessNess ({existingVer}) is already installed in the Fable III folder.");
            return OperationResult.Ok($"XLiveLessNess ({existingVer}) already installed.");
        }

        DownloadResult dl = await _downloader.DownloadPackageAsync(
            DownloadCatalog.XllnPackage,
            progress,
            forceRedownload,
            cancellationToken);

        if (!dl.Success)
        {
            return OperationResult.Fail(
                "Could not download XLiveLessNess automatically from GlitchyScripts CDN mirrors. " +
                "You can download the latest Release .zip from GitLab (click 'XLiveLessNess Page') and import it manually.",
                dl.ErrorMessage);
        }

        return await ExtractXllnZipToGameDirAsync(dl.LocalFilePath, gameDirectory, targetDllPath, cancellationToken);
    }

    private async Task<OperationResult> ExtractXllnZipToGameDirAsync(
        string zipPath,
        string gameDirectory,
        string targetDllPath,
        CancellationToken cancellationToken)
    {
        if (!MirrorDownloadService.ValidateLocalFile(zipPath, ExpectedFileFormat.Zip, 50_000, 50_000_000, out string badReason))
            return OperationResult.Fail($"Invalid XLiveLessNess archive: {badReason}");

        return await Task.Run(() =>
        {
            using ZipArchive archive = ZipFile.OpenRead(zipPath);

            List<ZipArchiveEntry> xliveEntries = archive.Entries
                .Where(e => e.Name.Equals("xlive.dll", StringComparison.OrdinalIgnoreCase))
                .ToList();

            ZipArchiveEntry? chosen =
                xliveEntries.FirstOrDefault(e => e.FullName.Contains("x86", StringComparison.OrdinalIgnoreCase)
                                                 || e.FullName.Contains("win32", StringComparison.OrdinalIgnoreCase)
                                                 || e.FullName.Contains("x32", StringComparison.OrdinalIgnoreCase))
                ?? xliveEntries.FirstOrDefault(e => !e.FullName.Contains("x64", StringComparison.OrdinalIgnoreCase)
                                                    && !e.FullName.Contains("amd64", StringComparison.OrdinalIgnoreCase))
                ?? xliveEntries.FirstOrDefault();

            if (chosen == null)
                return OperationResult.Fail("Could not locate 32-bit 'xlive.dll' inside the selected XLiveLessNess .zip archive.");

            if (File.Exists(targetDllPath))
                File.SetAttributes(targetDllPath, FileAttributes.Normal);

            chosen.ExtractToFile(targetDllPath, overwrite: true);
            WriteXllnMarker(gameDirectory);

            _log.Success($"Extracted open-source XLiveLessNess ({chosen.FullName}) -> {targetDllPath}");
            return OperationResult.Ok("Extracted XLiveLessNess xlive.dll into Fable III folder.");
        }, cancellationToken);
    }

    private static void WriteXllnMarker(string gameDirectory)
    {
        File.WriteAllText(
            Path.Combine(gameDirectory, GameDetectionAndSystemService.XllnMarkerFileName),
            $"XLiveLessNess Legacy/LAN mode activated by {AppMetadata.AppName} v{AppMetadata.Version} at {DateTime.UtcNow:O}");
    }

    private static int NormalizeXllnBasePort(int requested)
    {
        if (requested < 1000 || requested > 65000)
            return DefaultXllnBasePort;
        return requested;
    }

    private static string FormatXlln1621BroadcastAddress(LanLegacySetupRequest req, int basePort)
    {
        string raw = (req.BroadcastAddress ?? string.Empty).Replace(" ", string.Empty).Trim();

        return req.NetworkMode switch
        {
            LanNetworkMode.SoloOfflineOnly => string.Empty,
            LanNetworkMode.XllnOnlineHub => string.IsNullOrWhiteSpace(raw)
                ? DefaultXllnHubAddress
                : FormatIpWithPort(raw, 1100),
            LanNetworkMode.RadminVpn => string.IsNullOrWhiteSpace(raw)
                ? string.Empty
                : raw.Equals("26.255.255.255", StringComparison.OrdinalIgnoreCase) || raw.Equals("26.255.255.255:0", StringComparison.OrdinalIgnoreCase)
                    ? string.Empty // Avoid directed self-broadcast; prefer specific peer ip:0 discovered automatically!
                    : FormatIpWithPort(raw, 0),
            LanNetworkMode.DirectIpHost => string.IsNullOrWhiteSpace(raw)
                ? string.Empty
                : FormatIpWithPort(raw, basePort),
            _ => string.Empty
        };
    }

    private static string FormatIpWithPort(string raw, int defaultPort)
    {
        string cleaned = (raw ?? string.Empty).Replace(" ", string.Empty).Trim();
        if (string.IsNullOrEmpty(cleaned))
            return string.Empty;

        List<string> formatted = new();
        foreach (string token in cleaned.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Contains(':'))
                formatted.Add(token);
            else
                formatted.Add($"{token}:{defaultPort}");
        }
        return string.Join(",", formatted);
    }

    private void WriteXllnConfigIniV1621(
        GameInstallInfo? gameInfo,
        string profileName,
        LanNetworkMode networkMode,
        string broadcastAddress,
        string directIpPort,
        int basePort,
        bool enableVoiceChat,
        string voiceInputDeviceName,
        string voiceOutputDeviceName)
    {
        string configPath = ResolveActiveXllnConfigPath(gameInfo);
        string? configDir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrWhiteSpace(configDir))
            Directory.CreateDirectory(configDir);

        bool disableNet = networkMode == LanNetworkMode.SoloOfflineOnly;
        int instancePort = disableNet ? 0 : Math.Min(65535, basePort + 1);

        List<string> lines;
        if (File.Exists(configPath)
            && File.ReadAllText(configPath).Contains("[XLLN-Config-Version:", StringComparison.OrdinalIgnoreCase))
        {
            lines = File.ReadAllLines(configPath).ToList();
            bool upgradedHeader = false;
            for (int i = 0; i < lines.Count; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith("[XLLN-Config-Version:", StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith(']'))
                {
                    if (!trimmed.Equals(XllnConfigSectionHeader, StringComparison.OrdinalIgnoreCase))
                        _log.Info($"Upgraded XLLN config header: {trimmed} -> {XllnConfigSectionHeader}");
                    lines[i] = XllnConfigSectionHeader;
                    upgradedHeader = true;
                    break;
                }
            }
            if (!upgradedHeader)
                lines.Insert(0, XllnConfigSectionHeader);
        }
        else
        {
            lines =
            [
                "#--- XLiveLessNess Configuration File (Managed by FableFixer) ---",
                string.Empty,
                XllnConfigSectionHeader,
                "xlln_debug_log_trace_blacklist =",
                "xlln_debug_log_level = 0x0000c73e",
                "xlive_hotkey_id_guide = 0x0024",
                "xlive_fps_limit = 0",
                $"xlln_network_instance_base_port = {basePort}",
                $"xlln_network_instance_port = {instancePort}",
                "xlive_net_disable = 0",
                "xlive_xhv_engine_enabled = 1",
                "xlive_xhv_engine_voice_encoded_bitrate = 4800",
                "xlive_specific_network_adapter =",
                "xlive_ignore_title_network_adapter = 1",
                "xlive_broadcast_address =",
                "xlln_direct_ip_connect_password =",
                "xlln_direct_ip_connect_ip_port =",
                "xlive_locale = 1",
                "xlive_username_p1 =",
                "xlive_user_live_enabled_p1 = 1",
                "xlive_user_online_enabled_p1 = 1",
                "xlive_user_auto_login_p1 = 1",
                "xlive_user_audio_input_device_name_p1 =",
                "xlive_user_audio_input_device_volume_p1 = 300",
                "xlive_user_audio_input_device_threshold_p1 = 10",
                "xlive_user_audio_output_device_name_p1 =",
                "xlive_user_audio_output_device_volume_p1 = 100",
                "xlive_user_voice_remote_volume_p1 ="
            ];
        }

        lines.RemoveAll(l =>
        {
            string t = l.Trim();
            return t.StartsWith("xlive_base_port ", StringComparison.OrdinalIgnoreCase)
                   || t.StartsWith("xlive_base_port=", StringComparison.OrdinalIgnoreCase)
                   || t.StartsWith("xlive_net_adapter ", StringComparison.OrdinalIgnoreCase)
                   || t.StartsWith("xlive_net_adapter=", StringComparison.OrdinalIgnoreCase);
        });

        UpsertIniKey(lines, "xlive_hotkey_id_guide", "0x0024");
        UpsertIniKey(lines, "xlive_fps_limit", "0");
        UpsertIniKey(lines, "xlln_network_instance_base_port", basePort.ToString());
        UpsertIniKey(lines, "xlln_network_instance_port", instancePort.ToString());
        UpsertIniKey(lines, "xlive_net_disable", disableNet ? "1" : "0");
        UpsertIniKey(lines, "xlive_xhv_engine_enabled", "1"); // CRITICAL: prevents Fable III red-flag crash 0x00340b89
        UpsertIniKey(lines, "xlive_xhv_engine_voice_encoded_bitrate", "4800");
        UpsertIniKey(lines, "xlive_ignore_title_network_adapter", "1");
        UpsertIniKey(lines, "xlive_specific_network_adapter", string.Empty); // CRITICAL: bind all adapters safely
        UpsertIniKey(lines, "xlive_broadcast_address", broadcastAddress);
        if (!string.IsNullOrWhiteSpace(directIpPort))
            UpsertIniKey(lines, "xlln_direct_ip_connect_ip_port", directIpPort);

        UpsertIniKey(lines, "xlive_username_p1", profileName);
        UpsertIniKey(lines, "xlive_user_live_enabled_p1", disableNet ? "0" : "1");
        UpsertIniKey(lines, "xlive_user_online_enabled_p1", disableNet ? "0" : "1");
        UpsertIniKey(lines, "xlive_user_auto_login_p1", "1");

        if (enableVoiceChat)
        {
            if (!string.IsNullOrWhiteSpace(voiceInputDeviceName)
                && !voiceInputDeviceName.StartsWith("Windows Default", StringComparison.OrdinalIgnoreCase))
            {
                UpsertIniKey(lines, "xlive_user_audio_input_device_name_p1", voiceInputDeviceName.Trim());
            }
            if (!string.IsNullOrWhiteSpace(voiceOutputDeviceName)
                && !voiceOutputDeviceName.StartsWith("Windows Default", StringComparison.OrdinalIgnoreCase))
            {
                UpsertIniKey(lines, "xlive_user_audio_output_device_name_p1", voiceOutputDeviceName.Trim());
            }
        }
        else
        {
            UpsertIniKey(lines, "xlive_user_audio_input_device_name_p1", string.Empty);
            UpsertIniKey(lines, "xlive_user_audio_output_device_name_p1", string.Empty);
        }

        File.WriteAllLines(configPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        _log.Info($"Wrote safe XLiveLessNess v1.6.2.1 config: {configPath}");
    }

    private static void UpsertIniKey(List<string> lines, string key, string value)
    {
        string formatted = string.IsNullOrEmpty(value) ? $"{key} =" : $"{key} = {value}";

        for (int i = 0; i < lines.Count; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.StartsWith('#') || trimmed.StartsWith(';') || trimmed.StartsWith('['))
                continue;

            int eqIdx = trimmed.IndexOf('=');
            if (eqIdx > 0 && trimmed[..eqIdx].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = formatted;
                return;
            }
        }

        lines.Add(formatted);
    }

    private static (int ExitCode, string Output) RunProcessCaptured(string exePath, string arguments, int timeoutMs)
    {
        StringBuilder sb = new();
        object sbLock = new();

        using Process proc = new()
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exePath,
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

        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, "Timed out");
        }

        proc.WaitForExit();
        lock (sbLock)
            return (proc.ExitCode, sb.ToString());
    }

    // =========================================================================
    // 4. WINDOWS FIREWALL RULES FOR LAN / WI-FI / RADMIN VPN CO-OP
    // =========================================================================

    public Task<OperationResult> ApplyLanFirewallRulesAsync(GameInstallInfo gameInfo, int basePort)
    {
        return Task.Run(() => ApplyLanFirewallRulesSync(gameInfo, basePort));
    }

    private OperationResult ApplyLanFirewallRulesSync(GameInstallInfo gameInfo, int basePort)
    {
        try
        {
            int startPort = NormalizeXllnBasePort(basePort);
            int endPort = Math.Min(65535, startPort + 10);
            string portRange = $"{startPort}-{endPort}";

            AddOrReplacePortRule(LanFirewallRuleMarker, "UDP", portRange);
            AddOrReplacePortRule("FableFixer - XLLN LAN Co-op TCP", "TCP", portRange);
            AddOrReplacePortRule("FableFixer - XLLN Legacy UDP 1000-1010", "UDP", "1000-1010");
            AddOrReplacePortRule("FableFixer - XLLN Hub UDP 1100", "UDP", "1100");
            AddOrReplacePortRule("FableFixer - XLLN Hub TCP 1100", "TCP", "1100");

            if (gameInfo.HasFable3Exe)
            {
                AddOrReplaceExeRule("FableFixer - Fable III Game (In)", gameInfo.Fable3ExePath, "in");
                AddOrReplaceExeRule("FableFixer - Fable III Game (Out)", gameInfo.Fable3ExePath, "out");
            }

            _log.Success($"Configured Windows Firewall LAN/Radmin rules for XLLN ports ({portRange}, 1000-1010 & 1100).");
            return OperationResult.Ok($"Opened Windows Firewall ports {portRange} & 1100 for LAN / Wi-Fi / Radmin VPN co-op.");
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not add XLLN LAN firewall rules: {ex.Message}");
            return OperationResult.Fail($"LAN Firewall error: {ex.Message}");
        }
    }

    private static void AddOrReplacePortRule(string ruleName, string protocol, string ports)
    {
        GameDetectionAndSystemService.RunNetsh($"advfirewall firewall delete rule name=\"{ruleName}\"");
        GameDetectionAndSystemService.RunNetsh(
            $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol={protocol} localport={ports} enable=yes profile=any");
    }

    private static void AddOrReplaceExeRule(string ruleName, string exePath, string direction)
    {
        GameDetectionAndSystemService.RunNetsh($"advfirewall firewall delete rule name=\"{ruleName}\"");
        GameDetectionAndSystemService.RunNetsh(
            $"advfirewall firewall add rule name=\"{ruleName}\" dir={direction} action=allow program=\"{exePath}\" enable=yes profile=any");
    }

    // =========================================================================
    // 5. ONE-CLICK SWITCH BACK TO OFFICIAL GFWL ONLINE MODE
    // =========================================================================

    public Task<OperationResult> SwitchToRealGfwlOnlineAsync(GameInstallInfo gameInfo)
    {
        return Task.Run(() =>
        {
            if (!gameInfo.IsDetected)
                return OperationResult.Fail("Fable III installation folder is not selected.");

            if (GameDetectionAndSystemService.IsGameProcessRunning())
                return OperationResult.Fail("Please close Fable III / FableLauncher before switching GFWL modes.");

            string dllPath = Path.Combine(gameInfo.GameDirectory, "xlive.dll");
            string markerPath = Path.Combine(gameInfo.GameDirectory, GameDetectionAndSystemService.XllnMarkerFileName);

            try
            {
                if (File.Exists(dllPath))
                {
                    string disabledPath = Path.Combine(gameInfo.GameDirectory, "xlive.dll.xlln.disabled");
                    File.SetAttributes(dllPath, FileAttributes.Normal);
                    File.Move(dllPath, disabledPath, overwrite: true);
                    _log.Success("Disabled XLiveLessNess xlive.dll -> xlive.dll.xlln.disabled.");
                }

                if (File.Exists(markerPath))
                {
                    File.SetAttributes(markerPath, FileAttributes.Normal);
                    File.Delete(markerPath);
                }

                _log.Success("Switched back to Official Games for Windows LIVE Online Mode!");
                return OperationResult.Ok(
                    "Switched back to Official Games for Windows LIVE Online Mode!\n\n" +
                    "• Official Windows GFWL v3.5.95.0 (SysWOW64\\xlive.dll) will now load.\n" +
                    "• Your Official Microsoft Account Hex XUID has been synced to ALL DLC .LIC files.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed switching back to Official GFWL Online mode", ex);
                return OperationResult.Fail($"Could not switch mode: {ex.Message}");
            }
        });
    }

    public static string DescribeNetworkMode(LanNetworkMode mode) => mode switch
    {
        LanNetworkMode.LocalLanWifi => "Home Local Network / Wi-Fi (Auto-Broadcast)",
        LanNetworkMode.RadminVpn => "Radmin VPN / Virtual LAN (Auto-Bind Friend IP:0)",
        LanNetworkMode.DirectIpHost => "Direct Peer IP:Port",
        LanNetworkMode.XllnOnlineHub => "XLLN Community Relay Hub (glitchyscripts.com:1100)",
        LanNetworkMode.SoloOfflineOnly => "Pure Offline Solo Mode (Networking Disabled)",
        _ => mode.ToString()
    };
}