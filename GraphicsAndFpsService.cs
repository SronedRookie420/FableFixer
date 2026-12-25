using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace FableFixer;

/// <summary>
/// Native Fable III Graphics, Resolution, V-Sync, High-Hz FPS Limiter, DXVK (D3D9 -> Vulkan),
/// granular DXVK HUD (FPS / Frametime Graph / API), DXVK 16x Anisotropic Filtering &amp; Anti-Flicker,
/// Native Engine Visual Fixes (VideoOptionsConfig.xml — Fresnel outline, Temporal AA flicker, DOF,
/// SaturationMask, Ultra Distant Hills/LOD Boost), Persistent Smart Win32 Borderless Fullscreen
/// (strictly targets the real 'Fable 3' game window, respects minimize state, and ignores XLLN popups),
/// abnormal_shutdown.tmp cleanup, and GPU Control Panel integration service.
/// </summary>
public sealed class GraphicsAndFpsService
{
    public const string VideoOptionsConfigBackupSuffix = ".fablefixer.orig.bak";
    public const string ReShadeDx9MarkerFileName = ".fablefixer_reshade_dx9";

    private const int EnumCurrentSettings = -1;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const int SwRestore = 9;

    private const uint StyleCaption = 0x00C00000;
    private const uint StyleThickFrame = 0x00040000;
    private const uint StyleMinimizeBox = 0x00020000;
    private const uint StyleMaximizeBox = 0x00010000;
    private const uint StyleSysMenu = 0x00080000;
    private const uint ExStyleClientEdge = 0x00000200;
    private const uint ExStyleWindowEdge = 0x00000100;
    private const uint ExStyleDlgModalFrame = 0x00000001;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoActivate = 0x0010;

    // Exact vanilla VideoOptionsConfig.xml <IntSettings> thresholds (verified from retail/Steam PC build)
    private static readonly Dictionary<string, int> VanillaIntSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FresnelMinimumShaderDetail"] = 1,
        ["TemporalAAMinimumEffectsDetail"] = 1,
        ["DepthOfFieldMinimumEffectsDetail"] = 2,
        ["SaturationMaskMinimumEffectsDetail"] = 2,
        ["MotionBlurMinimumEffectsDetail"] = 1,
        ["RadialBlurMinimumEffectsDetail"] = 2,
        ["BloomMinimumEffectsDetail"] = 2,
        ["SSAAMinimumEffectDetail"] = 2
    };

    // Exact vanilla vs. Ultra Distant Hills & LOD Boost values for VideoOptionsConfig.xml <DetailSettings>
    private static readonly Dictionary<string, (string Vanilla, string Boosted)> DistantHillsDetailPairs =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["HeightFieldLodFactor"] = ("0.5, 0.7, 1.0, 1.3, 1.5", "0.5, 0.7, 1.0, 1.3, 3.0"),
            ["HeightFieldFadeFactor"] = ("0.5, 1.0, 2.0, 3.0, 4.0", "0.5, 1.0, 2.0, 3.0, 8.0"),
            ["TreeLODDistanceMultiplier"] = ("0.6, 1.0, 1.3, 1.6, 2.0", "0.6, 1.0, 1.3, 1.6, 3.5"),
            ["TreeDrawDistanceMultiplier"] = ("0.9, 1.0, 1.2, 1.4, 1.6", "0.9, 1.0, 1.2, 1.4, 2.5"),
            ["StaticEntityDrawDistanceMultiplier"] = ("1.0, 2.0, 3.0, 4.0, 6.0", "1.0, 2.0, 3.0, 4.0, 9.0"),
            ["AnimatedEntityDrawDistanceMultiplier"] = ("1.0, 2.0, 3.0, 4.0, 6.0", "1.0, 2.0, 3.0, 4.0, 8.5"),
            ["VillagerDrawDistanceMultiplier"] = ("1.0, 1.5, 2.0, 3.0, 4.0", "1.0, 1.5, 2.0, 3.0, 6.0"),
            ["StaticMultipleMeshDrawDistanceMultiplier"] = ("1.0, 1.5, 2.0, 2.5, 3.0", "1.0, 1.5, 2.0, 2.5, 5.0"),
            ["RepeatedMeshDrawDistanceMultiplier"] = ("0.0, 1.0, 2.0, 3.0, 4.0", "0.0, 1.0, 2.0, 3.0, 6.5"),
            ["LodScreenFractionMultiplier"] = ("1.0, 2.0, 3.0, 4.0, 5.0", "1.0, 2.0, 3.0, 4.0, 10.0"),
            ["InnerShadowRangeMultiplier"] = ("1.0, 1.0, 1.2, 1.4, 1.6", "1.0, 1.0, 1.2, 1.4, 2.2"),
            ["OuterShadowRangeMultiplier"] = ("1.0, 1.0, 1.5, 2.0, 2.5", "1.0, 1.0, 1.5, 2.0, 3.5"),
            ["ReflectionOceanWaterResolution"] = ("0, 0, 0, 64, 256", "0, 0, 0, 64, 512")
        };

    private static readonly HashSet<string> CoreHandledKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ScreenResolutionX",
        "ScreenResolutionY",
        "Fullscreen",
        "FullScreen",
        "VSync",
        "Vsync"
    };

    private static readonly HashSet<string> InternalMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Version",
        "AdapterOrdinal",
        "Adapter",
        "Calibrated",
        "FirstRun",
        "Monitor",
        "DisplayAdapter",
        "DeviceId",
        "VendorId"
    };

    private static readonly Dictionary<string, (string Label, int Min, int Max, string Tip)> KnownOptionMeta =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["TextureDetail"] = ("Texture Quality", 0, 4, "0 = Very Low, 4 = Very High / Ultra texture clarity."),
            ["Textures"] = ("Texture Quality", 0, 4, "Higher values improve world and character texture sharpness."),
            ["ModelDetail"] = ("Model / Character Detail", 0, 4, "Controls Hero, NPC, and creature mesh detail (0–4)."),
            ["WaterDetail"] = ("Water Quality", 0, 4, "Controls water reflections, refraction, and ripples (0–4)."),
            ["Water"] = ("Water Quality", 0, 4, "Controls water reflections and ripples (0–4)."),
            ["ShadowDetail"] = ("Shadow Quality", 0, 4, "Controls dynamic shadow resolution and filtering (0–4)."),
            ["Shadows"] = ("Shadow Quality", 0, 4, "Controls dynamic shadow resolution and filtering (0–4)."),
            ["EffectsDetail"] = ("Effects Quality", 0, 4, "Controls spells, particles, and combat effects (0–4)."),
            ["EffectDetail"] = ("Effects Quality", 0, 4, "Controls spells, particles, and combat effects (0–4)."),
            ["Effects"] = ("Effects Quality", 0, 4, "Controls spells, particles, and combat effects (0–4)."),
            ["EnvironmentDetail"] = ("Environment Detail", 0, 4, "Controls terrain, props, and world geometry richness (0–4)."),
            ["WorldDetail"] = ("World / Level Detail", 0, 4, "Controls environmental geometry detail (0–4)."),
            ["Detail"] = ("World Detail", 0, 4, "Controls world detail (0–4)."),
            ["TreeDetail"] = ("Tree & Foliage Detail", 0, 4, "Controls forest, trees, and foliage richness (0–4)."),
            ["FoliageDetail"] = ("Foliage / Grass Detail", 0, 4, "Controls grass and tree density (0–4)."),
            ["DrawDistance"] = ("Draw Distance", 0, 4, "Controls how far objects and landscapes render (0–4)."),
            ["LightingDetail"] = ("Lighting Quality", 0, 4, "Controls dynamic lighting and specular highlights (0–4)."),
            ["LightingQuality"] = ("Lighting Quality", 0, 4, "Controls dynamic lighting quality (0–4)."),
            ["AntiAliasing"] = ("Anti-Aliasing", 0, 4, "Smooths jagged edges (0–4)."),
            ["AnisotropicFiltering"] = ("Anisotropic Filtering", 0, 16, "Improves angled ground and wall texture clarity."),
            ["MotionBlur"] = ("Motion Blur", 0, 1, "Turn Off for sharpest motion clarity on 120Hz–240Hz monitors."),
            ["DepthOfField"] = ("Depth of Field", 0, 1, "Toggles background blur during cutscenes and combat."),
            ["Bloom"] = ("Bloom / Glow", 0, 1, "Controls bright light bloom effects."),
            ["DynamicShadows"] = ("Dynamic Shadows", 0, 1, "Toggles real-time character and environment shadows."),
            ["HighQualityShaders"] = ("High-Quality Shaders", 0, 1, "Enables full shader precision.")
        };

    private readonly LogService _log;
    private readonly MirrorDownloadService _downloader;
    private readonly object _borderlessLock = new();
    private CancellationTokenSource? _borderlessCts;

    public GraphicsAndFpsService(LogService log, MirrorDownloadService downloader)
    {
        _log = log;
        _downloader = downloader;
    }

    // =========================================================================
    // 1. MONITOR, REFRESH RATE & GPU AUTO-DETECTION
    // =========================================================================

    public Task<MonitorAndGpuInfo> DetectMonitorAndGpuAsync()
    {
        return Task.Run(DetectMonitorAndGpu);
    }

    public MonitorAndGpuInfo DetectMonitorAndGpu()
    {
        MonitorAndGpuInfo info = new();

        try
        {
            var (gpuName, vendor) = DetectPrimaryGpuFromRegistry();
            info.GpuName = gpuName;
            info.GpuVendor = vendor;

            NativeDisplayMode current = CreateDisplayModeStruct();
            if (EnumDisplaySettingsW(null, EnumCurrentSettings, ref current))
            {
                info.CurrentWidth = current.PelsWidth;
                info.CurrentHeight = current.PelsHeight;
                info.CurrentRefreshHz = Math.Max(30, current.DisplayFrequency);
                info.MaxRefreshHz = info.CurrentRefreshHz;
            }

            Dictionary<(int W, int H), int> modeMap = new();
            NativeDisplayMode probe = CreateDisplayModeStruct();
            for (int modeIndex = 0; EnumDisplaySettingsW(null, modeIndex, ref probe); modeIndex++)
            {
                if (probe.BitsPerPel < 32 || probe.PelsWidth < 800 || probe.PelsHeight < 600)
                    continue;

                int hz = Math.Max(30, probe.DisplayFrequency);
                var key = (probe.PelsWidth, probe.PelsHeight);
                if (!modeMap.TryGetValue(key, out int existingHz) || hz > existingHz)
                    modeMap[key] = hz;

                if (hz > info.MaxRefreshHz)
                    info.MaxRefreshHz = hz;
            }

            if (info.CurrentWidth >= 800 && info.CurrentHeight >= 600)
            {
                var curKey = (info.CurrentWidth, info.CurrentHeight);
                if (!modeMap.TryGetValue(curKey, out int curHz) || info.CurrentRefreshHz > curHz)
                    modeMap[curKey] = info.CurrentRefreshHz;
            }

            info.SupportedResolutions = modeMap
                .OrderByDescending(kv => kv.Key.W)
                .ThenByDescending(kv => kv.Key.H)
                .Select(kv => new DisplayResolutionOption
                {
                    Width = kv.Key.W,
                    Height = kv.Key.H,
                    MaxRefreshHz = kv.Value
                })
                .ToList();
        }
        catch (Exception ex)
        {
            _log.Warn($"Display detection note: {ex.Message}");
        }

        if (info.SupportedResolutions.Count == 0)
        {
            info.SupportedResolutions.Add(new DisplayResolutionOption { Width = 3840, Height = 2160, MaxRefreshHz = 60 });
            info.SupportedResolutions.Add(new DisplayResolutionOption { Width = 2560, Height = 1440, MaxRefreshHz = 60 });
            info.SupportedResolutions.Add(new DisplayResolutionOption { Width = 1920, Height = 1080, MaxRefreshHz = 60 });
        }

        return info;
    }

    private static (string GpuName, string Vendor) DetectPrimaryGpuFromRegistry()
    {
        const string displayClassPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        List<string> adapters = new();

        try
        {
            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(displayClassPath);
            if (root != null)
            {
                foreach (string sub in root.GetSubKeyNames())
                {
                    if (!sub.StartsWith("00", StringComparison.Ordinal))
                        continue;

                    using RegistryKey? dev = root.OpenSubKey(sub);
                    string? desc = dev?.GetValue("DriverDesc")?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(desc)
                        && !desc.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)
                        && !desc.Contains("Remote", StringComparison.OrdinalIgnoreCase)
                        && !desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                    {
                        adapters.Add(desc);
                    }
                }
            }
        }
        catch { }

        string chosen = adapters.FirstOrDefault(a => a.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                        ?? adapters.FirstOrDefault(a => a.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                                                        || a.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
                        ?? adapters.FirstOrDefault()
                        ?? "Detected Windows Display Adapter";

        string vendor = chosen.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? "NVIDIA"
            : (chosen.Contains("AMD", StringComparison.OrdinalIgnoreCase)
               || chosen.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) ? "AMD"
            : chosen.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel"
            : "Other";

        return (chosen, vendor);
    }

    // =========================================================================
    // 2. VIDEOOPTIONS.XML READER, PRESETS, WRITER & ABNORMAL_SHUTDOWN CLEANUP
    // =========================================================================

    /// <summary>
    /// Removes %APPDATA%\Lionhead Studios\Fable 3\abnormal_shutdown.tmp so Fable III
    /// never shows the "Improper shutdown detected" warning popup on launch.
    /// </summary>
    public bool ClearAbnormalShutdownMarker()
    {
        try
        {
            string marker = Path.Combine(AppMetadata.GetVideoOptionsDirectory(), "abnormal_shutdown.tmp");
            if (File.Exists(marker))
            {
                File.SetAttributes(marker, FileAttributes.Normal);
                File.Delete(marker);
                _log.Info("Cleared stale abnormal_shutdown.tmp marker (prevents 'Improper shutdown detected' popup).");
                return true;
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"abnormal_shutdown.tmp note: {ex.Message}");
        }
        return false;
    }

    public Task<VideoOptionsConfig> LoadVideoOptionsAsync(MonitorAndGpuInfo? monitorHint = null)
    {
        return Task.Run(() => LoadVideoOptions(monitorHint));
    }

    public VideoOptionsConfig LoadVideoOptions(MonitorAndGpuInfo? monitorHint = null)
    {
        string xmlPath = AppMetadata.GetVideoOptionsXmlPath();
        VideoOptionsConfig config = new()
        {
            FilePath = xmlPath,
            FileExists = File.Exists(xmlPath),
            Width = monitorHint?.CurrentWidth ?? 1920,
            Height = monitorHint?.CurrentHeight ?? 1080,
            Fullscreen = false,
            VSync = false
        };

        if (config.FileExists)
        {
            try
            {
                config.IsReadOnly = File.GetAttributes(xmlPath).HasFlag(FileAttributes.ReadOnly);
                XDocument doc = XDocument.Load(xmlPath);
                XElement? root = doc.Root;

                if (root != null)
                {
                    foreach (XElement el in root.Elements())
                    {
                        string key = el.Name.LocalName;
                        string raw = el.Value.Trim();
                        string typeAttr = el.Attribute("type")?.Value?.Trim() ?? InferValueType(raw);

                        if (key.Equals("ScreenResolutionX", StringComparison.OrdinalIgnoreCase) && int.TryParse(raw, out int rx))
                        {
                            config.Width = rx;
                            continue;
                        }

                        if (key.Equals("ScreenResolutionY", StringComparison.OrdinalIgnoreCase) && int.TryParse(raw, out int ry))
                        {
                            config.Height = ry;
                            continue;
                        }

                        if (key.Equals("Fullscreen", StringComparison.OrdinalIgnoreCase) && bool.TryParse(raw, out bool fs))
                        {
                            config.Fullscreen = fs;
                            continue;
                        }

                        if (key.Equals("VSync", StringComparison.OrdinalIgnoreCase) && bool.TryParse(raw, out bool vs))
                        {
                            config.VSync = vs;
                            continue;
                        }

                        if (InternalMetadataKeys.Contains(key))
                        {
                            config.PreservedMetadata[key] = (typeAttr, raw);
                            continue;
                        }

                        config.DynamicSettings.Add(CreateSettingItem(key, typeAttr, raw));
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Could not parse existing VideoOptions.xml ({ex.Message}); loaded safe defaults.");
            }
        }

        if (config.DynamicSettings.Count == 0)
            config.DynamicSettings = CreateDefaultDynamicSettings();

        return config;
    }

    public void ApplyPresetToConfig(VideoOptionsConfig config, GraphicsPreset preset)
    {
        foreach (VideoOptionSettingItem item in config.DynamicSettings)
        {
            if (InternalMetadataKeys.Contains(item.XmlKey))
                continue;

            bool isBlurOrDof =
                item.XmlKey.Contains("Blur", StringComparison.OrdinalIgnoreCase)
                || item.XmlKey.Contains("DepthOfField", StringComparison.OrdinalIgnoreCase)
                || item.XmlKey.Contains("DOF", StringComparison.OrdinalIgnoreCase);

            bool isLowToggle =
                item.XmlKey.Contains("Low", StringComparison.OrdinalIgnoreCase)
                || item.XmlKey.Contains("Disable", StringComparison.OrdinalIgnoreCase);

            switch (preset)
            {
                case GraphicsPreset.MaximumUltra:
                    if (item.IsBool) item.BoolValue = !isLowToggle;
                    else if (item.IsInt) item.IntValue = isLowToggle ? item.MinInt : item.MaxInt;
                    break;
                case GraphicsPreset.HighCrispNoBlur:
                    if (item.IsBool) item.BoolValue = !isLowToggle && !isBlurOrDof;
                    else if (item.IsInt) item.IntValue = (isLowToggle || isBlurOrDof) ? item.MinInt : item.MaxInt;
                    break;
                case GraphicsPreset.MinimumSafe:
                    if (item.IsBool) item.BoolValue = isLowToggle;
                    else if (item.IsInt) item.IntValue = isLowToggle ? item.MaxInt : item.MinInt;
                    break;
            }
        }
    }

    public Task<OperationResult> SaveVideoOptionsAsync(VideoOptionsConfig config, bool lockReadOnly)
    {
        return Task.Run(() =>
        {
            try
            {
                string dir = AppMetadata.GetVideoOptionsDirectory();
                Directory.CreateDirectory(dir);
                string xmlPath = config.FilePath;

                if (File.Exists(xmlPath))
                {
                    FileAttributes attrs = File.GetAttributes(xmlPath);
                    if (attrs.HasFlag(FileAttributes.ReadOnly))
                        File.SetAttributes(xmlPath, attrs & ~FileAttributes.ReadOnly);

                    string origBak = xmlPath + ".orig.bak";
                    if (!File.Exists(origBak))
                        File.Copy(xmlPath, origBak, overwrite: false);
                }

                XDocument doc;
                if (File.Exists(xmlPath))
                {
                    try { doc = XDocument.Load(xmlPath); if (doc.Root == null) doc = new XDocument(new XElement("VideoOptions")); }
                    catch { doc = new XDocument(new XElement("VideoOptions")); }
                }
                else
                {
                    doc = new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement("VideoOptions"));
                }

                XElement root = doc.Root!;

                foreach (var kv in config.PreservedMetadata)
                    UpsertElement(root, kv.Key, kv.Value.TypeAttr, kv.Value.RawValue);

                UpsertElement(root, "ScreenResolutionX", "int", Math.Clamp(config.Width, 800, 15360).ToString(CultureInfo.InvariantCulture));
                UpsertElement(root, "ScreenResolutionY", "int", Math.Clamp(config.Height, 600, 8640).ToString(CultureInfo.InvariantCulture));
                UpsertElement(root, "Fullscreen", "bool", config.Fullscreen ? "True" : "False");
                UpsertElement(root, "VSync", "bool", config.VSync ? "True" : "False");

                foreach (VideoOptionSettingItem item in config.DynamicSettings)
                {
                    if (CoreHandledKeys.Contains(item.XmlKey) || InternalMetadataKeys.Contains(item.XmlKey))
                        continue;

                    string valStr = item.IsBool
                        ? (item.BoolValue ? "True" : "False")
                        : item.IsInt
                            ? item.IntValue.ToString(CultureInfo.InvariantCulture)
                            : item.RawValue.Trim();

                    UpsertElement(root, item.XmlKey, item.ValueType, valStr);
                }

                doc.Save(xmlPath);

                if (lockReadOnly)
                    File.SetAttributes(xmlPath, File.GetAttributes(xmlPath) | FileAttributes.ReadOnly);

                config.FileExists = true;
                config.IsReadOnly = lockReadOnly;

                _log.Success(
                    $"Saved VideoOptions.xml ({config.Width}x{config.Height}, Fullscreen={config.Fullscreen}, VSync={config.VSync}, ReadOnly={lockReadOnly}).");

                return OperationResult.Ok(
                    $"VideoOptions.xml updated!\nResolution: {config.Width} × {config.Height} | Fullscreen: {config.Fullscreen} | In-Game V-Sync: {config.VSync}" +
                    (lockReadOnly ? " | Locked Read-Only (Audio & Golden Trail settings still save normally)" : string.Empty));
            }
            catch (Exception ex)
            {
                _log.Error("Failed saving VideoOptions.xml", ex);
                return OperationResult.Fail($"Could not save VideoOptions.xml: {ex.Message}");
            }
        });
    }

    // =========================================================================
    // 3. NATIVE ENGINE VISUAL FIXES (VideoOptionsConfig.xml — 100% ONLINE SAFE)
    // =========================================================================

    public Task<EngineVisualFixesConfig> InspectEngineVisualFixesAsync(GameInstallInfo gameInfo) =>
        Task.Run(() => InspectEngineVisualFixes(gameInfo));

    public EngineVisualFixesConfig InspectEngineVisualFixes(GameInstallInfo gameInfo)
    {
        EngineVisualFixesConfig cfg = new();
        if (!gameInfo.IsDetected)
        {
            cfg.Summary = "Select your Fable III folder on Tab 1 first to configure native engine visual fixes.";
            return cfg;
        }

        string xmlPath = Path.Combine(gameInfo.GameDirectory, "VideoOptionsConfig.xml");
        string bakPath = xmlPath + VideoOptionsConfigBackupSuffix;

        cfg.FilePath = xmlPath;
        cfg.FileExists = File.Exists(xmlPath);
        cfg.HasOriginalBackup = File.Exists(bakPath);

        if (!cfg.FileExists)
        {
            cfg.Summary = "VideoOptionsConfig.xml was not found in your Fable III root folder.";
            return cfg;
        }

        try
        {
            XDocument doc = XDocument.Load(xmlPath);
            XElement? intSettings = doc.Root?.Element("IntSettings");
            XElement? detailSettings = doc.Root?.Element("DetailSettings");

            if (intSettings != null)
            {
                cfg.RemoveFresnelOutline = ReadIntSetting(intSettings, "FresnelMinimumShaderDetail") >= 99;
                cfg.DisableTemporalAA = ReadIntSetting(intSettings, "TemporalAAMinimumEffectsDetail") >= 99;
                cfg.DisableDepthOfField = ReadIntSetting(intSettings, "DepthOfFieldMinimumEffectsDetail") >= 99;
                cfg.DisableSaturationMask = ReadIntSetting(intSettings, "SaturationMaskMinimumEffectsDetail") >= 99;
                cfg.DisableMotionBlurPass = ReadIntSetting(intSettings, "MotionBlurMinimumEffectsDetail") >= 99;
                cfg.DisableRadialBlur = ReadIntSetting(intSettings, "RadialBlurMinimumEffectsDetail") >= 99;
                cfg.DisableBloomPass = ReadIntSetting(intSettings, "BloomMinimumEffectsDetail") >= 99;
                cfg.DisableSsaa = ReadIntSetting(intSettings, "SSAAMinimumEffectDetail") >= 99;
            }

            if (detailSettings != null)
            {
                string hfLod = detailSettings.Element("HeightFieldLodFactor")?.Value?.Trim() ?? string.Empty;
                string treeLod = detailSettings.Element("TreeLODDistanceMultiplier")?.Value?.Trim() ?? string.Empty;
                cfg.BoostDistantHillsAndLod = GetLastCsvDouble(hfLod) > 2.0 || GetLastCsvDouble(treeLod) > 2.5;
            }

            List<string> active = new();
            if (cfg.RemoveFresnelOutline) active.Add("No Rim Outline");
            if (cfg.DisableTemporalAA) active.Add("Anti-Flicker TAA Off");
            if (cfg.DisableDepthOfField) active.Add("No Distant DOF Blur");
            if (cfg.DisableSaturationMask) active.Add("Natural Color");
            if (cfg.BoostDistantHillsAndLod) active.Add("Ultra Distant Hills/LOD");
            if (cfg.DisableMotionBlurPass) active.Add("No Motion Blur");
            if (cfg.DisableRadialBlur) active.Add("No Radial Blur");
            if (cfg.DisableBloomPass) active.Add("No Bloom");
            if (cfg.DisableSsaa) active.Add("No Engine SSAA");

            cfg.Summary = active.Count > 0
                ? $"Active Engine Fixes ({active.Count}): {string.Join(" • ", active)} (100% Reversible & Online-Safe)"
                : "Vanilla Lionhead Engine Shaders Active (Check any fix below to customize your look!).";
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not inspect VideoOptionsConfig.xml: {ex.Message}");
            cfg.Summary = $"Could not read VideoOptionsConfig.xml ({ex.Message}).";
        }

        return cfg;
    }

    public Task<OperationResult> ApplyEngineVisualFixesAsync(GameInstallInfo gameInfo, EngineVisualFixesConfig desired)
    {
        return Task.Run(() =>
        {
            if (!gameInfo.IsDetected) return OperationResult.Fail("Please select your Fable III folder on Tab 1 first.");
            if (GameDetectionAndSystemService.IsGameProcessRunning()) return OperationResult.Fail("Please close Fable III before applying VideoOptionsConfig.xml visual fixes.");

            string xmlPath = Path.Combine(gameInfo.GameDirectory, "VideoOptionsConfig.xml");
            if (!File.Exists(xmlPath)) return OperationResult.Fail($"VideoOptionsConfig.xml was not found at:\n{xmlPath}");

            try
            {
                string bakPath = xmlPath + VideoOptionsConfigBackupSuffix;
                if (!File.Exists(bakPath))
                {
                    File.Copy(xmlPath, bakPath, overwrite: false);
                    _log.Info($"Created untouched original backup: {Path.GetFileName(bakPath)}");
                }

                FileAttributes attrs = File.GetAttributes(xmlPath);
                if (attrs.HasFlag(FileAttributes.ReadOnly))
                    File.SetAttributes(xmlPath, attrs & ~FileAttributes.ReadOnly);

                XDocument doc = XDocument.Load(xmlPath, LoadOptions.PreserveWhitespace);
                XElement root = doc.Root ?? throw new InvalidDataException("VideoOptionsConfig.xml has no root element.");
                XElement intSettings = root.Element("IntSettings") ?? throw new InvalidDataException("VideoOptionsConfig.xml is missing <IntSettings>.");

                SetIntThreshold(intSettings, "FresnelMinimumShaderDetail", desired.RemoveFresnelOutline);
                SetIntThreshold(intSettings, "TemporalAAMinimumEffectsDetail", desired.DisableTemporalAA);
                SetIntThreshold(intSettings, "DepthOfFieldMinimumEffectsDetail", desired.DisableDepthOfField);
                SetIntThreshold(intSettings, "SaturationMaskMinimumEffectsDetail", desired.DisableSaturationMask);
                SetIntThreshold(intSettings, "MotionBlurMinimumEffectsDetail", desired.DisableMotionBlurPass);
                SetIntThreshold(intSettings, "RadialBlurMinimumEffectsDetail", desired.DisableRadialBlur);
                SetIntThreshold(intSettings, "BloomMinimumEffectsDetail", desired.DisableBloomPass);
                SetIntThreshold(intSettings, "SSAAMinimumEffectDetail", desired.DisableSsaa);

                XElement? detailSettings = root.Element("DetailSettings");
                if (detailSettings != null)
                {
                    foreach (var kv in DistantHillsDetailPairs)
                    {
                        XElement? el = detailSettings.Element(kv.Key);
                        if (el != null) el.Value = desired.BoostDistantHillsAndLod ? kv.Value.Boosted : kv.Value.Vanilla;
                    }
                }

                using (FileStream fs = new(xmlPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    doc.Save(fs);

                EngineVisualFixesConfig verified = InspectEngineVisualFixes(gameInfo);
                _log.Success($"Updated VideoOptionsConfig.xml — {verified.Summary}");

                return OperationResult.Ok(
                    $"Native Fable III Engine Visual Fixes applied cleanly!\n\n{verified.Summary}\n\n" +
                    "• Original vanilla file is safely backed up as VideoOptionsConfig.xml.fablefixer.orig.bak.\n" +
                    "• 100% Online Co-op Safe.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed patching VideoOptionsConfig.xml", ex);
                return OperationResult.Fail($"Could not update VideoOptionsConfig.xml: {ex.Message}");
            }
        });
    }

    public Task<OperationResult> RestoreVanillaVideoOptionsConfigAsync(GameInstallInfo gameInfo)
    {
        return Task.Run(() =>
        {
            if (!gameInfo.IsDetected) return OperationResult.Fail("Please select your Fable III folder on Tab 1 first.");
            if (GameDetectionAndSystemService.IsGameProcessRunning()) return OperationResult.Fail("Please close Fable III before restoring VideoOptionsConfig.xml.");

            string xmlPath = Path.Combine(gameInfo.GameDirectory, "VideoOptionsConfig.xml");
            string bakPath = xmlPath + VideoOptionsConfigBackupSuffix;

            try
            {
                if (File.Exists(xmlPath))
                {
                    FileAttributes attrs = File.GetAttributes(xmlPath);
                    if (attrs.HasFlag(FileAttributes.ReadOnly))
                        File.SetAttributes(xmlPath, attrs & ~FileAttributes.ReadOnly);
                }

                if (File.Exists(bakPath))
                {
                    File.Copy(bakPath, xmlPath, overwrite: true);
                    _log.Success("Restored untouched vanilla VideoOptionsConfig.xml from backup.");
                    return OperationResult.Ok("Restored original Lionhead vanilla VideoOptionsConfig.xml!");
                }

                return ApplyEngineVisualFixesAsync(gameInfo, new EngineVisualFixesConfig()).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _log.Error("Failed restoring vanilla VideoOptionsConfig.xml", ex);
                return OperationResult.Fail($"Could not restore VideoOptionsConfig.xml: {ex.Message}");
            }
        });
    }

    private static int ReadIntSetting(XElement intSettings, string elementName)
    {
        string? raw = intSettings.Element(elementName)?.Value?.Trim();
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) ? val : 0;
    }

    private static void SetIntThreshold(XElement intSettings, string elementName, bool disablePass)
    {
        int vanillaVal = VanillaIntSettings.TryGetValue(elementName, out int v) ? v : 1;
        string targetVal = disablePass ? "99" : vanillaVal.ToString(CultureInfo.InvariantCulture);

        XElement? el = intSettings.Element(elementName);
        if (el != null) el.Value = targetVal;
        else intSettings.Add(new XElement(elementName, targetVal));
    }

    private static double GetLastCsvDouble(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return 0;
        string last = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "0";
        return double.TryParse(last, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0;
    }

    // =========================================================================
    // 4. DXVK (D3D9 -> VULKAN) INSTALLER, GRANULAR DXVK.CONF GENERATOR & REMOVER
    // =========================================================================

    public static bool IsReShadeDll(string dllPath, out string detectedVersion)
    {
        detectedVersion = string.Empty;
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            return false;

        try
        {
            FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(dllPath);
            string combined = $"{fvi.ProductName} {fvi.FileDescription} {fvi.OriginalFilename} {fvi.InternalName} {fvi.CompanyName}";
            if (combined.Contains("ReShade", StringComparison.OrdinalIgnoreCase))
            {
                detectedVersion = !string.IsNullOrWhiteSpace(fvi.ProductVersion)
                    ? fvi.ProductVersion.Trim()
                    : fvi.FileVersion?.Trim() ?? string.Empty;
                return true;
            }
        }
        catch { }

        return false;
    }

    public Task<DxvkStatus> InspectDxvkStatusAsync(GameInstallInfo gameInfo) => Task.Run(() => InspectDxvkStatus(gameInfo));

    public DxvkStatus InspectDxvkStatus(GameInstallInfo gameInfo)
    {
        DxvkStatus status = new();
        if (!gameInfo.IsDetected)
        {
            status.Summary = "Select your Fable III folder first to inspect DXVK status.";
            return status;
        }

        string dllPath = Path.Combine(gameInfo.GameDirectory, "d3d9.dll");
        string confPath = Path.Combine(gameInfo.GameDirectory, "dxvk.conf");

        status.DllPath = dllPath;
        status.ConfigPath = confPath;
        status.HasConfig = File.Exists(confPath);

        if (File.Exists(dllPath))
        {
            if (IsReShadeDll(dllPath, out _)) { status.IsInstalled = false; status.IsReShadeD3d9Instead = true; }
            else status.IsInstalled = true;
        }

        if (status.HasConfig)
        {
            try
            {
                foreach (string rawLine in File.ReadAllLines(confPath))
                {
                    string line = rawLine.Trim();
                    if (line.StartsWith('#') || !line.Contains('=')) continue;

                    string[] parts = line.Split('=', 2);
                    string k = parts[0].Trim();
                    string v = parts[1].Trim();

                    if (k.Equals("d3d9.maxFrameRate", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out int fps))
                        status.ConfiguredMaxFps = fps;
                    else if (k.Equals("d3d9.presentInterval", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out int pi))
                        status.ConfiguredPresentInterval = pi;
                    else if (k.Equals("d3d9.samplerAnisotropy", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out int af))
                        status.ConfiguredAnisotropy = af;
                    else if (k.Equals("d3d9.samplerLodBias", StringComparison.OrdinalIgnoreCase) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double bias))
                        status.ConfiguredSharpLodBias = bias < 0;
                    else if (k.Equals("dxvk.enableGraphicsPipelineLibrary", StringComparison.OrdinalIgnoreCase))
                        status.ConfiguredAntiFlickerGpl = v.Equals("True", StringComparison.OrdinalIgnoreCase);
                    else if (k.Equals("d3d9.floatEmulation", StringComparison.OrdinalIgnoreCase))
                        status.ConfiguredStrictFloat = v.Equals("Strict", StringComparison.OrdinalIgnoreCase);
                    else if (k.Equals("dxvk.hud", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v) && !v.Equals("0", StringComparison.OrdinalIgnoreCase))
                    {
                        HashSet<string> tokens = v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        bool full = tokens.Contains("full");
                        status.ConfiguredHudFps = full || tokens.Contains("fps") || tokens.Contains("1");
                        status.ConfiguredHudFrametimes = full || tokens.Contains("frametimes");
                        status.ConfiguredHudApi = full || tokens.Contains("api");
                        status.ConfiguredHud = status.ConfiguredHudFps || status.ConfiguredHudFrametimes || status.ConfiguredHudApi;
                    }
                }
            }
            catch { }
        }

        if (status.IsInstalled)
        {
            string fpsDesc = status.ConfiguredMaxFps > 0 ? $"{status.ConfiguredMaxFps} FPS cap" : "Unlimited FPS";
            string syncDesc = status.ConfiguredPresentInterval == 0 ? "V-Sync Off / VRR Ready" : "V-Sync On";
            List<string> extras = new();
            if (status.ConfiguredAnisotropy >= 16) extras.Add("16× AF");
            if (status.ConfiguredSharpLodBias) extras.Add("Sharp Terrain LOD");
            if (status.ConfiguredAntiFlickerGpl) extras.Add("GPL Anti-Flicker");
            if (status.ConfiguredStrictFloat) extras.Add("Strict Float");

            List<string> hudParts = new();
            if (status.ConfiguredHudFps) hudParts.Add("FPS");
            if (status.ConfiguredHudFrametimes) hudParts.Add("Frametime Graph");
            if (status.ConfiguredHudApi) hudParts.Add("API");
            string hudDesc = hudParts.Count > 0 ? $"HUD: {string.Join(" + ", hudParts)}" : "HUD Off";
            string extraStr = extras.Count > 0 ? $" • {string.Join(", ", extras)}" : string.Empty;
            status.Summary = $"DXVK Active (Vulkan) — {fpsDesc}, {syncDesc}{extraStr}, {hudDesc}";
        }
        else if (status.IsReShadeD3d9Instead)
            status.Summary = "Native Windows DirectX 9 active (ReShade DX9 is using d3d9.dll — installing DXVK will automatically move ReShade to Vulkan Layer!).";
        else
            status.Summary = "DXVK not installed (using native Windows DirectX 9). Install DXVK to unlock high-Hz FPS caps, 16× AF & fix D3D9 stutter.";

        return status;
    }

    public async Task<OperationResult> InstallOrUpdateDxvkAsync(
        GameInstallInfo gameInfo,
        SyncModeChoice syncMode,
        int fpsCap,
        bool showHudFps,
        bool showHudFrametimes = false,
        bool showHudApi = false,
        string? manualDxvkPath = null,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken cancellationToken = default,
        DxvkFidelityOptions? fidelity = null)
    {
        if (!gameInfo.IsDetected) return OperationResult.Fail("Please detect or browse for your Fable III folder first.");
        if (GameDetectionAndSystemService.IsGameProcessRunning()) return OperationResult.Fail("Please close Fable III before installing or updating DXVK.");

        DxvkFidelityOptions effectiveFidelity = fidelity ?? new DxvkFidelityOptions();
        string targetDllPath = Path.Combine(gameInfo.GameDirectory, "d3d9.dll");
        string targetConfPath = Path.Combine(gameInfo.GameDirectory, "dxvk.conf");
        string reshadeMarker = Path.Combine(gameInfo.GameDirectory, ReShadeDx9MarkerFileName);
        bool existingIsReShade = File.Exists(targetDllPath) && IsReShadeDll(targetDllPath, out _);

        try
        {
            if (!string.IsNullOrWhiteSpace(manualDxvkPath) && File.Exists(manualDxvkPath))
            {
                if (Path.GetExtension(manualDxvkPath).Equals(".dll", StringComparison.OrdinalIgnoreCase))
                    File.Copy(manualDxvkPath, targetDllPath, overwrite: true);
                else
                {
                    OperationResult extRes = await ExtractX32D3d9FromArchiveAsync(manualDxvkPath, targetDllPath, cancellationToken);
                    if (!extRes.Success) return extRes;
                }
            }
            else if (!File.Exists(targetDllPath) || existingIsReShade)
            {
                DownloadResult dl = await _downloader.DownloadPackageAsync(DownloadCatalog.DxvkPackage, progress, false, cancellationToken);
                if (!dl.Success) return OperationResult.Fail("Could not download DXVK automatically from GitHub mirrors.", dl.ErrorMessage);
                OperationResult extRes = await ExtractX32D3d9FromArchiveAsync(dl.LocalFilePath, targetDllPath, cancellationToken);
                if (!extRes.Success) return extRes;
            }

            if (File.Exists(reshadeMarker)) File.Delete(reshadeMarker);

            string hudValue = WriteDxvkConf(targetConfPath, syncMode, fpsCap, showHudFps, showHudFrametimes, showHudApi, effectiveFidelity);
            string hudLabel = string.IsNullOrEmpty(hudValue) ? "Disabled" : hudValue;
            _log.Success($"Wrote dxvk.conf (FPS Cap: {(fpsCap > 0 ? fpsCap.ToString() : "Unlimited")}, 16xAF={effectiveFidelity.ForceAnisotropy16x}, SharpLOD={effectiveFidelity.SharpTerrainLodBias}, GPL={effectiveFidelity.AntiFlickerPipeline}, HUD: {hudLabel}).");

            return OperationResult.Ok(
                $"DXVK & dxvk.conf configured for Fable III!\n" +
                $"• Engine Wrapper : Vulkan (x32 d3d9.dll)\n" +
                $"• FPS Limit      : {(fpsCap > 0 ? $"{fpsCap} FPS" : "Unlimited")}\n" +
                $"• Sync Profile   : {DescribeSyncMode(syncMode)}\n" +
                $"• Sharpness/VRR  : {(effectiveFidelity.ForceAnisotropy16x ? "16× AF" : "Vanilla AF")}{(effectiveFidelity.SharpTerrainLodBias ? " + Sharp Terrain LOD" : string.Empty)}{(effectiveFidelity.AntiFlickerPipeline ? " + GPL Anti-Flicker" : string.Empty)}\n" +
                $"• In-Game HUD    : {hudLabel}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.Error("DXVK setup failed", ex);
            return OperationResult.Fail($"DXVK setup error: {ex.Message}");
        }
    }

    public Task<OperationResult> UpdateDxvkConfigOnlyAsync(
        GameInstallInfo gameInfo,
        SyncModeChoice syncMode,
        int fpsCap,
        bool showHudFps,
        bool showHudFrametimes = false,
        bool showHudApi = false,
        DxvkFidelityOptions? fidelity = null)
    {
        return Task.Run(() =>
        {
            if (!gameInfo.IsDetected) return OperationResult.Fail("Detect or select your Fable III folder first.");
            try
            {
                string confPath = Path.Combine(gameInfo.GameDirectory, "dxvk.conf");
                WriteDxvkConf(confPath, syncMode, fpsCap, showHudFps, showHudFrametimes, showHudApi, fidelity ?? new DxvkFidelityOptions());
                return OperationResult.Ok("dxvk.conf updated successfully.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed writing dxvk.conf", ex);
                return OperationResult.Fail($"Could not write dxvk.conf: {ex.Message}");
            }
        });
    }

    public Task<OperationResult> RemoveDxvkAsync(GameInstallInfo gameInfo)
    {
        return Task.Run(() =>
        {
            if (!gameInfo.IsDetected) return OperationResult.Fail("Fable III folder is not selected.");
            if (GameDetectionAndSystemService.IsGameProcessRunning()) return OperationResult.Fail("Please close Fable III before removing DXVK.");

            try
            {
                int removed = 0;
                string dllPath = Path.Combine(gameInfo.GameDirectory, "d3d9.dll");
                if (File.Exists(dllPath) && !IsReShadeDll(dllPath, out _))
                {
                    File.SetAttributes(dllPath, FileAttributes.Normal);
                    File.Delete(dllPath);
                    removed++;
                }

                foreach (string name in new[] { "dxvk.conf", "Fable3_d3d9.log", "FableLauncher_d3d9.log", "F3Secu_d3d9.log" })
                {
                    string full = Path.Combine(gameInfo.GameDirectory, name);
                    if (File.Exists(full)) { File.SetAttributes(full, FileAttributes.Normal); File.Delete(full); removed++; }
                }

                _log.Success($"Removed DXVK files ({removed} file(s)) — restored native Windows DirectX 9.");
                return OperationResult.Ok("Removed DXVK cleanly. Fable III now uses native Windows DirectX 9.");
            }
            catch (Exception ex)
            {
                _log.Error("Failed removing DXVK", ex);
                return OperationResult.Fail($"Could not remove DXVK: {ex.Message}");
            }
        });
    }

    private async Task<OperationResult> ExtractX32D3d9FromArchiveAsync(string archivePath, string destinationDllPath, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            if (MirrorDownloadService.ValidateLocalFile(archivePath, ExpectedFileFormat.Gzip, 100_000, 120_000_000, out _))
            {
                using FileStream fs = File.OpenRead(archivePath);
                using GZipStream gz = new(fs, CompressionMode.Decompress);
                using TarReader tar = new(gz);

                TarEntry? entry;
                while ((entry = tar.GetNextEntry()) != null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry.EntryType != TarEntryType.RegularFile || entry.DataStream == null) continue;
                    string normalized = entry.Name.Replace('\\', '/');
                    if (normalized.EndsWith("/x32/d3d9.dll", StringComparison.OrdinalIgnoreCase) || normalized.Equals("x32/d3d9.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(destinationDllPath)) File.SetAttributes(destinationDllPath, FileAttributes.Normal);
                        using FileStream outFs = new(destinationDllPath, FileMode.Create, FileAccess.Write, FileShare.None);
                        entry.DataStream.CopyTo(outFs);
                        _log.Success($"Extracted 32-bit DXVK x32/d3d9.dll -> {destinationDllPath}");
                        return OperationResult.Ok("Extracted x32/d3d9.dll.");
                    }
                }
                return OperationResult.Fail("Could not locate 'x32/d3d9.dll' inside the DXVK .tar.gz archive.");
            }

            if (MirrorDownloadService.ValidateLocalFile(archivePath, ExpectedFileFormat.Zip, 100_000, 120_000_000, out _))
            {
                using ZipArchive zip = ZipFile.OpenRead(archivePath);
                ZipArchiveEntry? dllEntry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').EndsWith("x32/d3d9.dll", StringComparison.OrdinalIgnoreCase))
                    ?? zip.Entries.FirstOrDefault(e => e.Name.Equals("d3d9.dll", StringComparison.OrdinalIgnoreCase));
                if (dllEntry == null) return OperationResult.Fail("Could not locate x32/d3d9.dll inside the selected .zip archive.");
                dllEntry.ExtractToFile(destinationDllPath, overwrite: true);
                return OperationResult.Ok("Extracted d3d9.dll.");
            }

            return OperationResult.Fail("Unsupported DXVK file format. Please provide dxvk-*.tar.gz, .zip, or x32\\d3d9.dll.");
        }, cancellationToken);
    }

    private static string WriteDxvkConf(
        string confPath,
        SyncModeChoice syncMode,
        int fpsCap,
        bool showHudFps,
        bool showHudFrametimes,
        bool showHudApi,
        DxvkFidelityOptions fidelity)
    {
        int clampedFps = Math.Clamp(fpsCap, 0, 500);
        int presentInterval = syncMode == SyncModeChoice.VSyncOnTearFree ? 1 : 0;
        string tearFree = syncMode == SyncModeChoice.VSyncOnTearFree ? "True" : "False";

        List<string> hudTokens = new();
        if (showHudFps) hudTokens.Add("fps");
        if (showHudFrametimes) hudTokens.Add("frametimes");
        if (showHudApi) hudTokens.Add("api");
        string hudValue = string.Join(",", hudTokens);

        StringBuilder sb = new();
        sb.AppendLine($"# Generated by {AppMetadata.AppName} v{AppMetadata.Version} (by {AppMetadata.Author})");
        sb.AppendLine("# Fable III DirectX 9 -> Vulkan Frame Pacing, High-Hz, Sharpness & Anti-Flicker Configuration");
        sb.AppendLine();
        sb.AppendLine($"d3d9.maxFrameRate = {clampedFps}");
        sb.AppendLine($"d3d9.presentInterval = {presentInterval}");
        sb.AppendLine($"dxvk.tearFree = {tearFree}");
        sb.AppendLine();
        sb.AppendLine("d3d9.maxFrameLatency = 1");
        sb.AppendLine("d3d9.deferSurfaceCreation = True");
        if (fidelity.AntiFlickerPipeline) sb.AppendLine("dxvk.enableGraphicsPipelineLibrary = True");
        if (fidelity.StrictFloatEmulation) sb.AppendLine("d3d9.floatEmulation = Strict");
        sb.AppendLine();
        if (fidelity.ForceAnisotropy16x) sb.AppendLine("d3d9.samplerAnisotropy = 16");
        if (fidelity.SharpTerrainLodBias) sb.AppendLine("d3d9.samplerLodBias = -0.35");
        sb.AppendLine();
        if (!string.IsNullOrEmpty(hudValue)) sb.AppendLine($"dxvk.hud = {hudValue}");
        else sb.AppendLine("# dxvk.hud = fps");

        File.WriteAllText(confPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return hudValue;
    }

    public static string DescribeSyncMode(SyncModeChoice mode) => mode switch
    {
        SyncModeChoice.GsyncFreeSyncVrr => "G-Sync / FreeSync (VRR Optimal — In-Game V-Sync Off)",
        SyncModeChoice.VSyncOffLowLatency => "V-Sync Off (Lowest Input Latency)",
        SyncModeChoice.VSyncOnTearFree => "V-Sync On (Tear-Free)",
        _ => mode.ToString()
    };

    // =========================================================================
    // 5. PERSISTENT SMART WIN32 BORDERLESS FULLSCREEN (IGNORES XLLN POPUPS!)
    // =========================================================================

    public Task<OperationResult> ApplyBorderlessToRunningGameAsync(int targetWidth, int targetHeight)
    {
        return Task.Run(() =>
        {
            IntPtr gameHwnd = FindRealFable3GameWindow();
            if (gameHwnd == IntPtr.Zero)
            {
                return OperationResult.Fail(
                    "The real Fable III game window was not found yet. " +
                    "Launch Fable III in Borderless/Windowed mode and try again.");
            }

            if (IsIconic(gameHwnd))
                ShowWindow(gameHwnd, SwRestore);

            if (!StripWindowBordersAndMaximize(gameHwnd, targetWidth, targetHeight))
                return OperationResult.Fail("Could not update the Fable3.exe window style.");

            _log.Success($"Applied Borderless Fullscreen ({targetWidth}x{targetHeight}) to Fable III game window!");
            return OperationResult.Ok($"Fable III switched to Borderless Fullscreen ({targetWidth} × {targetHeight}).");
        });
    }

    /// <summary>
    /// Continuously monitors Fable3.exe for the entire game session, strictly targeting the genuine
    /// 'Fable 3' Direct3D game window (ignoring 'XLLN #1' &amp; message boxes, and respecting when the
    /// player minimizes the game) and automatically re-applying Borderless Fullscreen if borders reappear.
    /// </summary>
    public void StartAutoBorderlessWatcher(int targetWidth, int targetHeight)
    {
        CancellationToken ct;
        lock (_borderlessLock)
        {
            try { _borderlessCts?.Cancel(); _borderlessCts?.Dispose(); } catch { }
            _borderlessCts = new CancellationTokenSource();
            ct = _borderlessCts.Token;
        }

        _ = Task.Run(async () =>
        {
            _log.Info($"Persistent Smart Borderless watcher armed ({targetWidth}x{targetHeight}) — targeting real 'Fable 3' window...");
            DateTime launchDeadline = DateTime.UtcNow.AddSeconds(120);
            bool sawGameRunning = false;
            bool loggedFirstApply = false;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1500, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    HashSet<uint> fablePids = GetFable3ProcessIds();
                    if (fablePids.Count == 0)
                    {
                        if (sawGameRunning)
                        {
                            _log.Info("Fable3.exe exited — stopped Persistent Borderless watcher.");
                            return;
                        }
                        if (DateTime.UtcNow > launchDeadline)
                            return;
                        continue;
                    }

                    sawGameRunning = true;
                    IntPtr gameHwnd = FindRealFable3GameWindow(fablePids);
                    if (gameHwnd == IntPtr.Zero)
                        continue;

                    if (NeedsBorderlessReapply(gameHwnd, targetWidth, targetHeight))
                    {
                        if (StripWindowBordersAndMaximize(gameHwnd, targetWidth, targetHeight))
                        {
                            if (!loggedFirstApply)
                            {
                                loggedFirstApply = true;
                                _log.Success($"Smart Borderless applied cleanly to 'Fable 3' ({targetWidth}x{targetHeight}) — monitoring session!");
                            }
                        }
                    }
                }
                catch { }
            }
        }, ct);
    }

    public void StopBorderlessWatcher()
    {
        lock (_borderlessLock)
        {
            try { _borderlessCts?.Cancel(); _borderlessCts?.Dispose(); } catch { }
            _borderlessCts = null;
        }
    }

    private static HashSet<uint> GetFable3ProcessIds()
    {
        HashSet<uint> pids = new();
        try
        {
            Process[] procs = Process.GetProcessesByName("Fable3");
            foreach (Process p in procs)
            {
                using (p)
                {
                    pids.Add(unchecked((uint)p.Id));
                }
            }
        }
        catch { }
        return pids;
    }

    /// <summary>
    /// Enumerates all visible top-level windows belonging to Fable3.exe and picks the genuine
    /// Direct3D 'Fable 3' window while strictly excluding XLLN dialogs &amp; error message boxes.
    /// </summary>
    private static IntPtr FindRealFable3GameWindow(HashSet<uint>? precomputedPids = null)
    {
        HashSet<uint> fablePids = precomputedPids ?? GetFable3ProcessIds();
        if (fablePids.Count == 0)
            return IntPtr.Zero;

        IntPtr bestHwnd = IntPtr.Zero;
        long bestArea = 0;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (!fablePids.Contains(pid))
                return true;

            StringBuilder titleSb = new(256);
            GetWindowTextW(hwnd, titleSb, titleSb.Capacity);
            string title = titleSb.ToString().Trim();

            // Strictly ignore XLLN overlay dialogs, message boxes, and tiny helper windows!
            if (title.Contains("XLLN", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Message Box", StringComparison.OrdinalIgnoreCase)
                || title.Contains("XLiveLessNess", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!GetWindowRect(hwnd, out RECT rc))
                return true;

            bool isNamedFable = title.Contains("Fable", StringComparison.OrdinalIgnoreCase);

            // Allow minimized 'Fable 3' window to be found for manual restore, but require >= 640x480 when non-iconic
            int w = rc.Right - rc.Left;
            int h = rc.Bottom - rc.Top;
            if (!IsIconic(hwnd) && (w < 640 || h < 480))
                return true;

            long score = (long)Math.Max(1, w) * Math.Max(1, h) + (isNamedFable ? 100_000_000L : 0L);
            if (score > bestArea)
            {
                bestArea = score;
                bestHwnd = hwnd;
            }
            return true;
        }, IntPtr.Zero);

        return bestHwnd;
    }

    private static bool NeedsBorderlessReapply(IntPtr hwnd, int targetWidth, int targetHeight)
    {
        // Never fight the user when Fable III is intentionally minimized (Alt+Tab / Win+D)
        if (IsIconic(hwnd))
            return false;

        uint style = unchecked((uint)GetWindowLongW(hwnd, GwlStyle));
        if ((style & (StyleCaption | StyleThickFrame)) != 0)
            return true;

        if (GetWindowRect(hwnd, out RECT rc))
        {
            int w = rc.Right - rc.Left;
            int h = rc.Bottom - rc.Top;
            if (Math.Abs(rc.Left) > 2 || Math.Abs(rc.Top) > 2 || Math.Abs(w - targetWidth) > 4 || Math.Abs(h - targetHeight) > 4)
                return true;
        }

        return false;
    }

    private static bool StripWindowBordersAndMaximize(IntPtr hwnd, int width, int height)
    {
        if (hwnd == IntPtr.Zero || width < 800 || height < 600)
            return false;

        int style = GetWindowLongW(hwnd, GwlStyle);
        uint cleanStyle = unchecked((uint)style)
                          & ~(StyleCaption | StyleThickFrame | StyleMinimizeBox | StyleMaximizeBox | StyleSysMenu);
        SetWindowLongW(hwnd, GwlStyle, unchecked((int)cleanStyle));

        int exStyle = GetWindowLongW(hwnd, GwlExStyle);
        uint cleanExStyle = unchecked((uint)exStyle)
                            & ~(ExStyleClientEdge | ExStyleWindowEdge | ExStyleDlgModalFrame);
        SetWindowLongW(hwnd, GwlExStyle, unchecked((int)cleanExStyle));

        return SetWindowPos(
            hwnd,
            IntPtr.Zero,
            0,
            0,
            width,
            height,
            SwpFrameChanged | SwpNoOwnerZOrder | SwpShowWindow | SwpNoActivate);
    }

    // =========================================================================
    // 6. GPU CONTROL PANEL LAUNCHERS & NVIDIA PROFILE (.NIP) EXPORTER
    // =========================================================================

    public OperationResult OpenGpuControlPanel(string gpuVendor)
    {
        try
        {
            if (gpuVendor.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase))
            {
                string[] nvidiaTargets =
                [
                    @"shell:AppsFolder\NVIDIACorp.NVIDIAControlPanel_56jybvy8sckqj!NVIDIACorp.NVIDIAControlPanel",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "Control Panel Client", "nvcplui.exe")
                ];

                foreach (string target in nvidiaTargets)
                {
                    try
                    {
                        if (target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || File.Exists(target))
                        {
                            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
                            _log.Success("Opened NVIDIA Control Panel.");
                            return OperationResult.Ok("Opened NVIDIA Control Panel.");
                        }
                    }
                    catch { }
                }
            }
            else if (gpuVendor.Equals("AMD", StringComparison.OrdinalIgnoreCase))
            {
                string amdExe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "AMD", "CNext", "CNext", "RadeonSoftware.exe");

                if (File.Exists(amdExe))
                {
                    Process.Start(new ProcessStartInfo { FileName = amdExe, UseShellExecute = true });
                    return OperationResult.Ok("Opened AMD Software: Adrenalin Edition.");
                }
            }

            Process.Start(new ProcessStartInfo { FileName = "ms-settings:display-advancedgraphics", UseShellExecute = true });
            return OperationResult.Ok("Opened Windows Graphics Settings.");
        }
        catch (Exception ex)
        {
            _log.Error("Could not open GPU Control Panel", ex);
            return OperationResult.Fail($"Could not launch GPU Control Panel: {ex.Message}");
        }
    }

    public Task<OperationResult> ExportNvidiaProfileAsync(string destinationNipPath, SyncModeChoice syncMode, int fpsCap)
    {
        return Task.Run(() =>
        {
            try
            {
                string vsyncHex = syncMode == SyncModeChoice.VSyncOnTearFree ? "1199655232" : "138504007";
                int clampedFps = Math.Clamp(fpsCap, 0, 500);

                XDocument nipDoc = new(
                    new XDeclaration("1.0", "utf-16", null),
                    new XElement("ArrayOfProfile",
                        new XElement("Profile",
                            new XElement("ProfileName", "Fable III (FableFixer)"),
                            new XElement("Executeables",
                                new XElement("string", "fable3.exe"),
                                new XElement("string", "fablelauncher.exe")),
                            new XElement("Settings",
                                new XElement("ProfileSetting",
                                    new XElement("SettingNameInfo", "Preferred refresh rate"),
                                    new XElement("SettingID", "1689600369"),
                                    new XElement("SettingValue", "1"),
                                    new XElement("ValueType", "Dword")),
                                new XElement("ProfileSetting",
                                    new XElement("SettingNameInfo", "Vertical Sync"),
                                    new XElement("SettingID", "11041231"),
                                    new XElement("SettingValue", vsyncHex),
                                    new XElement("ValueType", "Dword")),
                                new XElement("ProfileSetting",
                                    new XElement("SettingNameInfo", "Frame Rate Limiter V3"),
                                    new XElement("SettingID", "277041154"),
                                    new XElement("SettingValue", clampedFps.ToString(CultureInfo.InvariantCulture)),
                                    new XElement("ValueType", "Dword"))))));

                nipDoc.Save(destinationNipPath);
                _log.Success($"Exported NVIDIA Profile Inspector file: {destinationNipPath}");
                return OperationResult.Ok($"Exported Fable III NVIDIA Profile (.nip): {Path.GetFileName(destinationNipPath)}");
            }
            catch (Exception ex)
            {
                _log.Error("Failed exporting NVIDIA .nip profile", ex);
                return OperationResult.Fail($"Could not export .nip profile: {ex.Message}");
            }
        });
    }

    // =========================================================================
    // 7. HELPERS & WIN32 INTEROP
    // =========================================================================

    private static void UpsertElement(XElement root, string name, string typeName, string value)
    {
        XElement? existing = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.Value = value;
            if (existing.Attribute("type") == null && !string.IsNullOrWhiteSpace(typeName))
                existing.SetAttributeValue("type", typeName);
        }
        else
        {
            XElement created = new(name, value);
            if (!string.IsNullOrWhiteSpace(typeName)) created.SetAttributeValue("type", typeName);
            root.Add(created);
        }
    }

    private static VideoOptionSettingItem CreateSettingItem(string key, string typeAttr, string raw)
    {
        KnownOptionMeta.TryGetValue(key, out var meta);
        string displayName = !string.IsNullOrWhiteSpace(meta.Label) ? meta.Label : SplitCamelCase(key);
        int min = meta.Max > 0 ? meta.Min : 0;
        int max = meta.Max > 0 ? meta.Max : 4;
        string tip = !string.IsNullOrWhiteSpace(meta.Tip) ? meta.Tip : $"VideoOptions.xml setting '{key}' ({typeAttr}).";

        VideoOptionSettingItem item = new()
        {
            XmlKey = key,
            DisplayName = displayName,
            ValueType = typeAttr,
            MinInt = min,
            MaxInt = max,
            Description = tip
        };

        if (item.IsBool)
            item.BoolValue = raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw == "1";
        else if (item.IsInt)
        {
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                if (parsed > item.MaxInt || parsed < item.MinInt)
                    item = new VideoOptionSettingItem { XmlKey = key, DisplayName = displayName, ValueType = typeAttr, MinInt = Math.Min(min, parsed), MaxInt = Math.Max(max, parsed), Description = tip };
                item.IntValue = parsed;
            }
            else item.IntValue = min;
        }
        else
        {
            item.RawValue = raw;
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) item.FloatValue = d;
        }

        return item;
    }

    private static List<VideoOptionSettingItem> CreateDefaultDynamicSettings() =>
    [
        CreateSettingItem("TextureDetail", "int", "4"),
        CreateSettingItem("ModelDetail", "int", "4"),
        CreateSettingItem("WaterDetail", "int", "4"),
        CreateSettingItem("ShadowDetail", "int", "4"),
        CreateSettingItem("EffectsDetail", "int", "4"),
        CreateSettingItem("EnvironmentDetail", "int", "4"),
        CreateSettingItem("TreeDetail", "int", "4"),
        CreateSettingItem("DrawDistance", "int", "4"),
        CreateSettingItem("AntiAliasing", "int", "4"),
        CreateSettingItem("MotionBlur", "bool", "False"),
        CreateSettingItem("DepthOfField", "bool", "True"),
        CreateSettingItem("Bloom", "bool", "True")
    ];

    private static string InferValueType(string raw)
    {
        if (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw.Equals("false", StringComparison.OrdinalIgnoreCase)) return "bool";
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return "int";
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return "float";
        return "string";
    }

    private static string SplitCamelCase(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return input;
        StringBuilder sb = new(input.Length + 6);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '_') { sb.Append(' '); continue; }
            if (i > 0 && char.IsUpper(c) && !char.IsUpper(input[i - 1]) && input[i - 1] != ' ') sb.Append(' ');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static NativeDisplayMode CreateDisplayModeStruct() => new() { Size = (ushort)Marshal.SizeOf<NativeDisplayMode>() };

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeDisplayMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public ushort SpecVersion;
        public ushort DriverVersion;
        public ushort Size;
        public ushort DriverExtra;
        public uint Fields;
        public int PositionX;
        public int PositionY;
        public uint DisplayOrientation;
        public uint DisplayFixedOutput;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TTOption;
        public short Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string FormName;
        public ushort LogPixels;
        public int BitsPerPel;
        public int PelsWidth;
        public int PelsHeight;
        public uint DisplayFlags;
        public int DisplayFrequency;
        public uint IcmMethod;
        public uint IcmIntent;
        public uint MediaType;
        public uint DitherType;
        public uint Reserved1;
        public uint Reserved2;
        public uint PanningWidth;
        public uint PanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref NativeDisplayMode mode);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}