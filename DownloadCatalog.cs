using System.IO;
using System.Text.Json;

namespace FableFixer;

/// <summary>
/// Centralized, multi-mirror download catalog for GFWL v3.5.95.0, Fable III DLC .cab packages,
/// verified Traitor's Keep license archives, Coin Golf Exclusive Weapons Unlocker,
/// Traitor's Keep Crash Fixes, ScriptInjector MOD, DXVK, ReShade (v6.9.1 Latest) + Standard/SweetFX Shaders,
/// open-source XLiveLessNess (XLLN), Timeslip's Fable III Save Editor v0.8, and 4 live XUID APIs.
/// </summary>
public static class DownloadCatalog
{
    public const string IdGfwlBundleZip = "gfwl_bundle_zip";
    public const string IdGfwlRedistMsi = "gfwl_redist_msi";
    public const string IdGfwlClientMsi = "gfwl_client_msi";
    public const string IdDlcInquisitor = "dlc_inquisitor";
    public const string IdDlcUnderstone = "dlc_understone";
    public const string IdDlcTraitorsKeep = "dlc_traitors_keep";
    public const string IdDlcTraitorsKeepLics = "dlc_tk_licenses";
    public const string IdDlcCoinGolf = "dlc_coin_golf";
    public const string IdDlcTraitorsKeepFixes = "dlc_tk_fixes";
    public const string IdScriptInjectorMod = "script_injector_mod";
    public const string IdDxvkTarGz = "dxvk_targz";
    public const string IdReShadeSetup = "reshade_setup";
    public const string IdReShadeStandardShaders = "reshade_standard_shaders";
    public const string IdReShadeSweetFx = "reshade_sweetfx";
    public const string IdXllnReleaseZip = "xlln_release_zip";
    public const string IdTimeslipSaveEditor7z = "timeslip_save_editor";

    public static readonly string[] XuidApiTemplates =
    [
        "https://mcprofile.io/api/v1/bedrock/gamertag/{0}",
        "https://mc-api.io/uuid/{0}/BEDROCK",
        "https://playerdb.co/api/player/xbox/{0}",
        "https://api.geysermc.org/v2/xbox/xuid/{0}"
    ];

    public static DownloadPackageSpec GfwlBundleZip => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdGfwlBundleZip,
        DisplayName = "Games for Windows LIVE v3.5.95.0 (Full Archive)",
        FileName = "GFWL_3.5.95.0.zip",
        ExpectedFormat = ExpectedFileFormat.Zip,
        MinBytes = 20_000_000,
        MaxBytes = 250_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "PCGamingWiki Official Mirror",
                Url = AppMetadata.PcGamingWikiGfwlUrl,
                Referer = AppMetadata.PcGamingWikiGfwlUrl,
                IsPcGamingWikiPage = true
            },
            new DownloadMirror
            {
                Name = "Internet Archive (GFWL 3.5.95.0 Zip)",
                Url = "https://archive.org/download/bulletstormalldlcdjxaviero/Games%20For%20Windows%20LIVE%20%28Version%203.5.95.0%29.zip"
            },
            new DownloadMirror
            {
                Name = "Internet Archive Backup (gfwlivesetup.zip)",
                Url = "https://archive.org/download/gfwlivesetup_202104/gfwlivesetup.zip"
            }
        ]
    });

    public static DownloadPackageSpec GfwlRedistMsi => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdGfwlRedistMsi,
        DisplayName = "GFWL Redistributable (xliveredist.msi)",
        FileName = "xliveredist.msi",
        ExpectedFormat = ExpectedFileFormat.Msi,
        MinBytes = 5_000_000,
        MaxBytes = 100_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "GitHub CDN Primary (main)",
                Url = "https://raw.githubusercontent.com/LexBoosT/LexBoosT-s-Tweaks/main/xLiveRedist.msi"
            },
            new DownloadMirror
            {
                Name = "GitHub CDN Fallback (HEAD)",
                Url = "https://github.com/LexBoosT/LexBoosT-s-Tweaks/raw/HEAD/xLiveRedist.msi"
            },
            new DownloadMirror
            {
                Name = "GitHub CDN Fallback (master)",
                Url = "https://raw.githubusercontent.com/LexBoosT/LexBoosT-s-Tweaks/master/xLiveRedist.msi"
            }
        ]
    });

    public static DownloadPackageSpec GfwlClientMsi => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdGfwlClientMsi,
        DisplayName = "GFWL Marketplace Client (gfwlclient.msi)",
        FileName = "gfwlclient.msi",
        ExpectedFormat = ExpectedFileFormat.Msi,
        MinBytes = 2_000_000,
        MaxBytes = 100_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "GitHub CDN Primary (main)",
                Url = "https://raw.githubusercontent.com/LexBoosT/LexBoosT-s-Tweaks/main/GFWLClient.msi"
            },
            new DownloadMirror
            {
                Name = "GitHub CDN Fallback (HEAD)",
                Url = "https://github.com/LexBoosT/LexBoosT-s-Tweaks/raw/HEAD/GFWLClient.msi"
            },
            new DownloadMirror
            {
                Name = "GitHub CDN Fallback (master)",
                Url = "https://raw.githubusercontent.com/LexBoosT/LexBoosT-s-Tweaks/master/GFWLClient.msi"
            }
        ]
    });

    public static DownloadPackageSpec XllnPackage => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdXllnReleaseZip,
        DisplayName = "XLiveLessNess (XLLN v1.6.2.1 — Legacy & LAN Co-op Layer)",
        FileName = "XLiveLessNess-v1.6.2.1-Release.zip",
        ExpectedFormat = ExpectedFileFormat.Zip,
        MinBytes = 200_000,
        MaxBytes = 40_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "GlitchyScripts Official CDN (v1.6.2.1)",
                Url = "https://dl.glitchyscripts.com/xlivelessness/XLiveLessNess-v1.6.2.1-Release.zip"
            },
            new DownloadMirror
            {
                Name = "GlitchyScripts Alternate CDN (v1.6.2.1)",
                Url = "https://dl.glitchyscripts.com/xlln/XLiveLessNess-v1.6.2.1-Release.zip"
            },
            new DownloadMirror
            {
                Name = "GlitchyScripts Official CDN (v1.6.1.1 Fallback)",
                Url = "https://dl.glitchyscripts.com/xlivelessness/XLiveLessNess-v1.6.1.1-Release.zip"
            },
            new DownloadMirror
            {
                Name = "GlitchyScripts Official CDN (v1.6.0.1 Fallback)",
                Url = "https://dl.glitchyscripts.com/xlivelessness/XLiveLessNess-v1.6.0.1-Release.zip"
            },
            new DownloadMirror
            {
                Name = "GlitchyScripts Official CDN (v1.5.1.1 Fallback)",
                Url = "https://dl.glitchyscripts.com/xlivelessness/XLiveLessNess-v1.5.1.1-Release.zip"
            }
        ]
    });

    public static DownloadPackageSpec ScriptInjectorMod => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdScriptInjectorMod,
        DisplayName = "Fable III ScriptInjector MOD (Live Hero & Duplicate Cleaner)",
        FileName = "ScriptInjector.zip",
        ExpectedFormat = ExpectedFileFormat.Any,
        MinBytes = 5_000,
        MaxBytes = 25_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "RandomGamers.org Official Mirror",
                Url = AppMetadata.RandomGamersFable3Url,
                Referer = AppMetadata.RandomGamersFable3Url,
                IsRandomGamersPage = true
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (RandomGamers ScriptInjector)",
                Url = "https://web.archive.org/web/0id_/https://randomgamers.org/?page_id=46",
                IsRandomGamersPage = true
            }
        ]
    });

    public static DownloadPackageSpec TimeslipSaveEditor => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdTimeslipSaveEditor7z,
        DisplayName = "Timeslip's Fable III Save Editor v0.8",
        FileName = "fable3-saveeditor.7z",
        ExpectedFormat = ExpectedFileFormat.Any,
        MinBytes = 10_000,
        MaxBytes = 30_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (Timeslip Official)",
                Url = "https://web.archive.org/web/20220820031540id_/http://timeslip.users.sourceforge.net/current/fable3-saveeditor.7z"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Latest (Timeslip SourceForge)",
                Url = "https://web.archive.org/web/0id_/http://timeslip.users.sourceforge.net/current/fable3-saveeditor.7z"
            },
            new DownloadMirror
            {
                Name = "Timeslip Direct SourceForge",
                Url = "http://timeslip.users.sourceforge.net/current/fable3-saveeditor.7z"
            }
        ]
    });

    public static DownloadPackageSpec DlcInquisitor => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdDlcInquisitor,
        DisplayName = "DLC 1/3: Inquisitor's Pack",
        FileName = "4d53090a0ecf0010.cab",
        ExpectedFormat = ExpectedFileFormat.Cab,
        MinBytes = 1_000_000,
        MaxBytes = 600_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "Microsoft Xbox CDN (HTTP)",
                Url = "http://download.xbox.com/content/4d53090a/4d53090a0ecf0010.cab"
            },
            new DownloadMirror
            {
                Name = "Microsoft Xbox CDN (HTTPS)",
                Url = "https://download.xbox.com/content/4d53090a/4d53090a0ecf0010.cab"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (Latest HTTP)",
                Url = "https://web.archive.org/web/0id_/http://download.xbox.com/content/4d53090a/4d53090a0ecf0010.cab"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (2023 Snapshot)",
                Url = "https://web.archive.org/web/2023id_/http://download.xbox.com/content/4d53090a/4d53090a0ecf0010.cab"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (HTTPS Snapshot)",
                Url = "https://web.archive.org/web/0id_/https://download.xbox.com/content/4d53090a/4d53090a0ecf0010.cab"
            }
        ]
    });

    public static DownloadPackageSpec DlcUnderstone => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdDlcUnderstone,
        DisplayName = "DLC 2/3: Understone Quest Pack",
        FileName = "4d53090a0ecf0000.cab",
        ExpectedFormat = ExpectedFileFormat.Cab,
        MinBytes = 10_000_000,
        MaxBytes = 1_200_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "Microsoft Xbox CDN (HTTP)",
                Url = "http://download.xbox.com/content/4d53090a/4d53090a0ecf0000.cab"
            },
            new DownloadMirror
            {
                Name = "Microsoft Xbox CDN (HTTPS)",
                Url = "https://download.xbox.com/content/4d53090a/4d53090a0ecf0000.cab"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (Latest HTTP)",
                Url = "https://web.archive.org/web/0id_/http://download.xbox.com/content/4d53090a/4d53090a0ecf0000.cab"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (2023 Snapshot)",
                Url = "https://web.archive.org/web/2023id_/http://download.xbox.com/content/4d53090a/4d53090a0ecf0000.cab"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (HTTPS Snapshot)",
                Url = "https://web.archive.org/web/0id_/https://download.xbox.com/content/4d53090a/4d53090a0ecf0000.cab"
            }
        ]
    });

    public static DownloadPackageSpec DlcTraitorsKeep => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdDlcTraitorsKeep,
        DisplayName = "DLC 3/3: Traitor's Keep",
        FileName = "4d53090a0ecf000e.cab",
        ExpectedFormat = ExpectedFileFormat.Cab,
        MinBytes = 10_000_000,
        MaxBytes = 1_500_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "Microsoft Xbox CDN (HTTP)",
                Url = "http://download.xbox.com/content/4d53090a/4d53090a0ecf000e.cab"
            },
            new DownloadMirror
            {
                Name = "Microsoft Xbox CDN (HTTPS)",
                Url = "https://download.xbox.com/content/4d53090a/4d53090a0ecf000e.cab"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (Latest HTTP)",
                Url = "https://web.archive.org/web/0id_/http://download.xbox.com/content/4d53090a/4d53090a0ecf000e.cab"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (2023 Snapshot)",
                Url = "https://web.archive.org/web/2023id_/http://download.xbox.com/content/4d53090a/4d53090a0ecf000e.cab"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (HTTPS Snapshot)",
                Url = "https://web.archive.org/web/0id_/https://download.xbox.com/content/4d53090a/4d53090a0ecf000e.cab"
            }
        ]
    });

    public static DownloadPackageSpec DlcTraitorsKeepLicenses => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdDlcTraitorsKeepLics,
        DisplayName = "Traitor's Keep License Files (.LIC Archive)",
        FileName = "Fable 3 TK DLC lics.zip",
        ExpectedFormat = ExpectedFileFormat.Any,
        MinBytes = 200,
        MaxBytes = 25_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "Google Drive Direct CDN (Verified Steam DLC Guide)",
                Url = "https://drive.usercontent.google.com/download?id=1sBm-8EsFIDrGZ1QfQnfz6OP-nXyytjkn&export=download&confirm=t",
                IsGoogleDrive = true
            },
            new DownloadMirror
            {
                Name = "Google Drive Classic Endpoint (Verified Steam DLC Guide)",
                Url = "https://drive.google.com/uc?export=download&id=1sBm-8EsFIDrGZ1QfQnfz6OP-nXyytjkn&confirm=t",
                IsGoogleDrive = true
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Mirror (TK Licenses)",
                Url = "https://web.archive.org/web/0id_/https://drive.google.com/uc?export=download&id=1sBm-8EsFIDrGZ1QfQnfz6OP-nXyytjkn"
            }
        ]
    });

    public static DownloadPackageSpec DlcCoinGolfWeapons => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdDlcCoinGolf,
        DisplayName = "Unified Extra: Fable Coin Golf Exclusive Weapons Unlocker",
        FileName = "Fable3_CoinGolf_Weapons.zip",
        ExpectedFormat = ExpectedFileFormat.Any,
        MinBytes = 200,
        MaxBytes = 50_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "Google Drive Direct CDN (Coin Golf Weapons)",
                Url = "https://drive.usercontent.google.com/download?id=1nNFin3_W-2s4tiGN_FMUp52D0SAeWArS&export=download&confirm=t",
                IsGoogleDrive = true
            },
            new DownloadMirror
            {
                Name = "Google Drive Classic Endpoint (Coin Golf Weapons)",
                Url = "https://drive.google.com/uc?export=download&id=1nNFin3_W-2s4tiGN_FMUp52D0SAeWArS&confirm=t",
                IsGoogleDrive = true
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Mirror (Coin Golf Weapons)",
                Url = "https://web.archive.org/web/0id_/https://drive.google.com/uc?export=download&id=1nNFin3_W-2s4tiGN_FMUp52D0SAeWArS"
            }
        ]
    });

    public static DownloadPackageSpec DlcTraitorsKeepFixes => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdDlcTraitorsKeepFixes,
        DisplayName = "Unified Extra: Traitor's Keep Crash Fixes",
        FileName = "Fable3_TraitorsKeep_Fixes.zip",
        ExpectedFormat = ExpectedFileFormat.Any,
        MinBytes = 200,
        MaxBytes = 100_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "Google Drive Direct CDN (Traitor's Keep Fixes)",
                Url = "https://drive.usercontent.google.com/download?id=1FV6LsMFQTI6DvANUH66em_vFhxt3M-km&export=download&confirm=t",
                IsGoogleDrive = true
            },
            new DownloadMirror
            {
                Name = "Google Drive Classic Endpoint (Traitor's Keep Fixes)",
                Url = "https://drive.google.com/uc?export=download&id=1FV6LsMFQTI6DvANUH66em_vFhxt3M-km&confirm=t",
                IsGoogleDrive = true
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Mirror (Traitor's Keep Fixes)",
                Url = "https://web.archive.org/web/0id_/https://drive.google.com/uc?export=download&id=1FV6LsMFQTI6DvANUH66em_vFhxt3M-km"
            }
        ]
    });

    public static DownloadPackageSpec DxvkPackage => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdDxvkTarGz,
        DisplayName = "DXVK Vulkan D3D9 Wrapper (v3.2.1 Latest)",
        FileName = "dxvk-3.2.1.tar.gz",
        ExpectedFormat = ExpectedFileFormat.Gzip,
        MinBytes = 2_000_000,
        MaxBytes = 100_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "GitHub Official Release (DXVK v3.2.1)",
                Url = "https://github.com/doitsujin/dxvk/releases/download/v3.2.1/dxvk-3.2.1.tar.gz"
            },
            new DownloadMirror
            {
                Name = "GitHub Official Release (DXVK v3.1)",
                Url = "https://github.com/doitsujin/dxvk/releases/download/v3.1/dxvk-3.1.tar.gz"
            },
            new DownloadMirror
            {
                Name = "GitHub Official Release (DXVK v2.7.1)",
                Url = "https://github.com/doitsujin/dxvk/releases/download/v2.7.1/dxvk-2.7.1.tar.gz"
            },
            new DownloadMirror
            {
                Name = "GitHub Official Release (DXVK v2.6.1)",
                Url = "https://github.com/doitsujin/dxvk/releases/download/v2.6.1/dxvk-2.6.1.tar.gz"
            }
        ]
    });

    /// <summary>
    /// Standard Online-Safe ReShade (v6.9.1 Latest, non-addon build) — live auto-resolved from reshade.me with direct CDN backups.
    /// </summary>
    public static DownloadPackageSpec ReShadeSetupPackage => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdReShadeSetup,
        DisplayName = "ReShade Visual Filter Engine (v6.9.1 Latest Online-Safe)",
        FileName = "ReShade_Setup_6.9.1.exe",
        ExpectedFormat = ExpectedFileFormat.Exe,
        MinBytes = 500_000,
        MaxBytes = 40_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "ReShade.me Official Latest Auto-Resolver",
                Url = AppMetadata.ReShadeHomeUrl,
                Referer = AppMetadata.ReShadeHomeUrl,
                IsReShadePage = true
            },
            new DownloadMirror
            {
                Name = "ReShade.me Direct CDN (v6.9.1)",
                Url = "https://reshade.me/downloads/ReShade_Setup_6.9.1.exe",
                Referer = AppMetadata.ReShadeHomeUrl
            },
            new DownloadMirror
            {
                Name = "Static ReShade CDN (v6.9.1)",
                Url = "https://static.reshade.me/downloads/ReShade_Setup_6.9.1.exe",
                Referer = AppMetadata.ReShadeHomeUrl
            },
            new DownloadMirror
            {
                Name = "ReShade.me Direct CDN (v6.7.3 Fallback)",
                Url = "https://reshade.me/downloads/ReShade_Setup_6.7.3.exe",
                Referer = AppMetadata.ReShadeHomeUrl
            },
            new DownloadMirror
            {
                Name = "Static ReShade CDN (v6.7.3 Fallback)",
                Url = "https://static.reshade.me/downloads/ReShade_Setup_6.7.3.exe",
                Referer = AppMetadata.ReShadeHomeUrl
            },
            new DownloadMirror
            {
                Name = "ReShade.me Direct CDN (v6.6.2 Fallback)",
                Url = "https://reshade.me/downloads/ReShade_Setup_6.6.2.exe",
                Referer = AppMetadata.ReShadeHomeUrl
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (ReShade)",
                Url = "https://web.archive.org/web/0id_/https://reshade.me/downloads/ReShade_Setup_6.6.2.exe"
            }
        ]
    });

    public static DownloadPackageSpec ReShadeStandardShadersPackage => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdReShadeStandardShaders,
        DisplayName = "ReShade Standard Effects Pack (crosire/reshade-shaders)",
        FileName = "reshade-shaders-slim.zip",
        ExpectedFormat = ExpectedFileFormat.Zip,
        MinBytes = 40_000,
        MaxBytes = 60_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "GitHub Official (crosire/reshade-shaders slim)",
                Url = "https://github.com/crosire/reshade-shaders/archive/refs/heads/slim.zip"
            },
            new DownloadMirror
            {
                Name = "GitHub Codeload CDN (crosire/reshade-shaders slim)",
                Url = "https://codeload.github.com/crosire/reshade-shaders/zip/refs/heads/slim"
            },
            new DownloadMirror
            {
                Name = "GitHub Official (crosire/reshade-shaders legacy)",
                Url = "https://github.com/crosire/reshade-shaders/archive/refs/heads/legacy.zip"
            },
            new DownloadMirror
            {
                Name = "GitHub Codeload CDN (crosire/reshade-shaders legacy)",
                Url = "https://codeload.github.com/crosire/reshade-shaders/zip/refs/heads/legacy"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (reshade-shaders slim)",
                Url = "https://web.archive.org/web/0id_/https://github.com/crosire/reshade-shaders/archive/refs/heads/slim.zip"
            }
        ]
    });

    public static DownloadPackageSpec ReShadeSweetFxPackage => WithCustomMirrors(new DownloadPackageSpec
    {
        Id = IdReShadeSweetFx,
        DisplayName = "SweetFX Visual Enhancement Shaders (CeeJayDK/SweetFX)",
        FileName = "SweetFX-master.zip",
        ExpectedFormat = ExpectedFileFormat.Zip,
        MinBytes = 40_000,
        MaxBytes = 60_000_000,
        Mirrors =
        [
            new DownloadMirror
            {
                Name = "GitHub Official (CeeJayDK/SweetFX master)",
                Url = "https://github.com/CeeJayDK/SweetFX/archive/refs/heads/master.zip"
            },
            new DownloadMirror
            {
                Name = "GitHub Codeload CDN (CeeJayDK/SweetFX master)",
                Url = "https://codeload.github.com/CeeJayDK/SweetFX/zip/refs/heads/master"
            },
            new DownloadMirror
            {
                Name = "Wayback Machine Archive (CeeJayDK/SweetFX)",
                Url = "https://web.archive.org/web/0id_/https://github.com/CeeJayDK/SweetFX/archive/refs/heads/master.zip"
            }
        ]
    });

    private static DownloadPackageSpec WithCustomMirrors(DownloadPackageSpec spec)
    {
        try
        {
            Dictionary<string, List<string>>? overrides = LoadCustomMirrorOverrides();
            if (overrides == null || !overrides.TryGetValue(spec.Id, out List<string>? urls) || urls.Count == 0)
                return spec;

            List<DownloadMirror> combined = new();
            int idx = 1;
            foreach (string url in urls)
            {
                if (!AppMetadata.IsConfiguredUrl(url))
                    continue;

                combined.Add(new DownloadMirror
                {
                    Name = $"Custom Mirror #{idx++}",
                    Url = url.Trim(),
                    IsGoogleDrive = url.Contains("drive.google.com", StringComparison.OrdinalIgnoreCase)
                                    || url.Contains("drive.usercontent.google.com", StringComparison.OrdinalIgnoreCase)
                });
            }

            combined.AddRange(spec.Mirrors);
            return new DownloadPackageSpec
            {
                Id = spec.Id,
                DisplayName = spec.DisplayName,
                FileName = spec.FileName,
                ExpectedFormat = spec.ExpectedFormat,
                MinBytes = spec.MinBytes,
                MaxBytes = spec.MaxBytes,
                Mirrors = combined
            };
        }
        catch
        {
            return spec;
        }
    }

    private static Dictionary<string, List<string>>? LoadCustomMirrorOverrides()
    {
        string[] candidatePaths =
        [
            Path.Combine(AppContext.BaseDirectory, "mirrors.json"),
            Path.Combine(AppMetadata.GetAppDataDirectory(), "mirrors.json")
        ];

        foreach (string path in candidatePaths)
        {
            if (!File.Exists(path))
                continue;

            try
            {
                string json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<Dictionary<string, List<string>>>(
                    json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch
            {
                // Ignore malformed optional override files so built-in mirrors still work.
            }
        }

        return null;
    }
}