using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace FableFixer;

public enum VoiceEngineKind
{
    FableFixerAutoVoice,
    BuiltInGameVoice
}

public sealed record DiscoveredVoicePeer(string IpAddress, string DisplayName);

/// <summary>
/// Dual-Layer, Dual-Engine Fable III Co-op Voice Service (v2.1 Hardened):
/// 1) Layer A — Native GFWL Voice Repair &amp; Diagnostics (Win10/11 Mic Privacy, Xbox Live Firewall,
///    Virtual Audio Mixer detection, direct ms-settings:privacy-microphone &amp; mmsys.cpl launchers).
/// 2) Layer B — Two clean, mutually exclusive voice engines with 100% real Mute &amp; Push-to-Talk:
///    • Engine 1: FableFixer Auto Co-op Voice (pure .NET 8 + WinMM multi-format 48/44.1/16 kHz +
///      independent 20 ms playback thread + direct Radmin/LAN unicast seeding + Passive ETW IPv4 GFWL/Orb
///      watcher + UPnP + self-IP guard). App-only Mute/PTT (never mutes Discord!).
///    • Engine 2: Built-In Game Voice Controller (XLLN / Official GFWL). Uses native Windows Core Audio
///      COM (IAudioEndpointVolume::SetMute + IAudioMeterInformation::GetPeakValue) on the exact active
///      game mic(s) so Mute, Push-to-Talk, Open Mic Noise Gate, Live Meter &amp; Tray controls work live
///      mid-game with zero DLL hooks, and restores original mic mute state on Stop/Dispose.
/// </summary>
public sealed class CoopVoiceService : IDisposable
{
    private const string MicPrivacyRootKey = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    private const string MicPrivacyNonPackagedKey = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone\NonPackaged";
    private const string DirectVoiceFirewallRuleName = "FableFixer - Direct Co-op Voice UDP";
    private const string EtwSessionName = "FableFixer_GFWL_Voice_ETW";

    // Microsoft-Windows-Kernel-Network ETW Provider {7DD42A49-5329-4832-8DFD-43D979153A88}
    // 0x10 = KERNEL_NETWORK_KEYWORD_IPV4 (Event IDs 42 UdpipSendIPV4 & 43 UdpipRecvIPV4; 0x20 is IPv6!)
    private static readonly Guid KernelNetworkProviderGuid = new("7DD42A49-5329-4832-8DFD-43D979153A88");
    private const ulong KernelNetworkIpv4Keyword = 0x10UL;

    // Network wire codec constants: 16 kHz, 16-bit Mono G.711 u-law, 20 ms frames = 320 samples
    private const int NetworkSampleRate = 16000;
    private const int FrameSamples = 320;
    private const int InputBufferCount = 6;
    private const int OutputBufferCount = 8;
    private const int JitterPreBufferFrames = 2; // 40 ms smoothing cushion against VPN jitter

    private static readonly (int Rate, int Channels)[] PreferredAudioFormats =
    [
        (48000, 1),
        (48000, 2),
        (44100, 1),
        (44100, 2),
        (16000, 1),
        (16000, 2)
    ];

    private static readonly byte[] PacketMagic = [0x46, 0x46, 0x56, 0x32]; // "FFV2"
    private const byte PacketTypeBeaconHello = 0x01;
    private const byte PacketTypeAudio = 0x02;
    private const byte PacketTypeBye = 0x03;

    private static readonly string[] VirtualMixerKeywords =
    [
        "Sonar",
        "Sonic Studio",
        "VoiceMeeter",
        "Virtual Audio",
        "VB-Audio",
        "Wave Link",
        "NVIDIA Broadcast",
        "SteelSeries",
        "Nahimic",
        "CABLE Output",
        "CABLE Input"
    ];

    private static readonly short[] MuLawDecodeTable = BuildMuLawDecodeTable();

    private sealed class VoicePeerInfo
    {
        public required IPEndPoint EndPoint { get; set; }
        public string DisplayName { get; set; } = "Albion Hero";
        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
        public ConcurrentQueue<short[]> AudioFrames { get; } = new();
        public bool IsBuffering { get; set; } = true;
    }

    private sealed class CoreAudioMicTarget
    {
        public required string DeviceId { get; init; }
        public required string FriendlyName { get; init; }
        public required IAudioEndpointVolume Volume { get; init; }
        public IAudioMeterInformation? Meter { get; init; }
        public bool OriginalMuted { get; init; }
        public bool LastAppliedMuted { get; set; }
    }

    private readonly LogService _log;
    private readonly object _sessionLock = new();
    private readonly byte[] _sessionNonce = Guid.NewGuid().ToByteArray()[..8];

    private readonly ConcurrentDictionary<string, VoicePeerInfo> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _candidateEndpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<short[]> _micTestLoopbackQueue = new();

    private CancellationTokenSource? _sessionCts;
    private Task? _captureTask;
    private Task? _playbackTask;
    private Task? _builtInControlTask;
    private Task? _receiveTask;
    private Task? _discoveryTask;
    private Task? _etwTask;
    private UdpClient? _udpClient;

    private IntPtr _hWaveIn = IntPtr.Zero;
    private IntPtr _hWaveOut = IntPtr.Zero;
    private AutoResetEvent? _waveInEvent;
    private AutoResetEvent? _waveOutEvent;
    private PinnedWaveBuffer[]? _inBuffers;
    private PinnedWaveBuffer[]? _outBuffers;
    private int _nextOutBufferIndex;

    private List<CoreAudioMicTarget> _coreAudioTargets = new();

    private int _inSampleRate = NetworkSampleRate;
    private int _inChannels = 1;
    private int _outSampleRate = NetworkSampleRate;
    private int _outChannels = 1;
    private string _activeInputName = "Windows Default Microphone";
    private string _activeOutputName = "Windows Default Speakers / Headset";

    private ulong _etwSessionHandle;
    private ulong _etwTraceHandle = ulong.MaxValue;
    private EventRecordCallbackDelegate? _etwCallback;
    private volatile bool _isEtwActive;
    private volatile bool _isUpnpMapped;

    private HashSet<uint> _fable3Pids = new();
    private HashSet<uint> _localIpv4RawSet = new();
    private DateTime _lastPidRefreshUtc = DateTime.MinValue;

    private bool _isActive;
    private bool _isAutoMode;
    private bool _isBuiltInGameVoiceMode;
    private bool _isMicTestMode;
    private int _localPort = 27960;
    private string _localDisplayName = "Albion Hero";
    private long _packetsSent;
    private long _packetsReceived;
    private DateTime _gateHoldUntilUtc = DateTime.MinValue;
    private uint _txSequence;

    private volatile bool _isMuted;
    private volatile bool _isTransmitting;
    private volatile int _transmissionMode = (int)VoiceTransmissionMode.PushToTalk;
    private volatile int _pttKey = (int)VoicePttKey.V;
    private volatile int _noiseGatePercent = 8;
    private volatile int _outputVolumePercent = 100;

    public event Action<int, bool>? MicLevelUpdated;
    public event Action<CoopVoiceSessionState>? SessionStateChanged;
    public event Action<IReadOnlyList<DiscoveredVoicePeer>>? DiscoveredPeersUpdated;

    public bool IsActive => _isActive;
    public bool IsAutoMode => _isAutoMode;
    public bool IsBuiltInGameVoiceMode => _isBuiltInGameVoiceMode;
    public bool IsMicTestMode => _isMicTestMode;

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (_isMuted == value)
                return;

            _isMuted = value;
            if (value)
            {
                // Instant cutoff — zero tail packets leaked!
                _gateHoldUntilUtc = DateTime.MinValue;
                _isTransmitting = false;
                if (_isBuiltInGameVoiceMode)
                    ApplyCoreAudioMuteImmediate(true);
                MicLevelUpdated?.Invoke(0, false);
            }
            else if (_isBuiltInGameVoiceMode && (VoiceTransmissionMode)_transmissionMode == VoiceTransmissionMode.OpenMicNoiseGate)
            {
                ApplyCoreAudioMuteImmediate(_noiseGatePercent > 0);
            }

            RaiseStateChanged();
        }
    }

    public VoiceTransmissionMode TransmissionMode
    {
        get => (VoiceTransmissionMode)_transmissionMode;
        set
        {
            int next = (int)value;
            if (_transmissionMode == next)
                return;

            _transmissionMode = next;
            _gateHoldUntilUtc = DateTime.MinValue;
            _isTransmitting = false;

            if (_isActive && _isBuiltInGameVoiceMode)
            {
                bool shouldBeMuted = _isMuted || next == (int)VoiceTransmissionMode.PushToTalk || _noiseGatePercent > 0;
                ApplyCoreAudioMuteImmediate(shouldBeMuted);
            }

            if (_isActive)
            {
                MicLevelUpdated?.Invoke(0, false);
                RaiseStateChanged();
            }
        }
    }

    public VoicePttKey PttKey
    {
        get => (VoicePttKey)_pttKey;
        set => _pttKey = (int)value;
    }

    public int NoiseGatePercent
    {
        get => _noiseGatePercent;
        set => _noiseGatePercent = Math.Clamp(value, 0, 80);
    }

    public int OutputVolumePercent
    {
        get => _outputVolumePercent;
        set => _outputVolumePercent = Math.Clamp(value, 0, 200);
    }

    public CoopVoiceService(LogService log)
    {
        _log = log;
    }

    public void ApplyPreferences(
        VoiceTransmissionMode mode,
        VoicePttKey pttKey,
        int noiseGatePercent,
        int outputVolumePercent)
    {
        _transmissionMode = (int)mode;
        _pttKey = (int)pttKey;
        _noiseGatePercent = Math.Clamp(noiseGatePercent, 0, 80);
        _outputVolumePercent = Math.Clamp(outputVolumePercent, 0, 200);
    }

    /// <summary>
    /// Seeds known Radmin/LAN friend IPv4 addresses directly into the unicast discovery pool
    /// so Auto Co-op Voice connects reliably even if a VPN adapter drops subnet broadcasts.
    /// </summary>
    public void SeedDiscoveryTargets(IEnumerable<string> ipv4Addresses)
    {
        if (!_isActive || _isMicTestMode || _isBuiltInGameVoiceMode)
            return;

        RefreshLocalIpsAndFablePids();
        DateTime now = DateTime.UtcNow;

        foreach (string raw in ipv4Addresses)
        {
            string clean = (raw ?? string.Empty).Trim();
            if (clean.Contains(':'))
                clean = clean.Split(':', 2)[0].Trim();

            if (!IPAddress.TryParse(clean, out IPAddress? ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                continue;

            if (IsLocalSelfAddress(ip) || clean.EndsWith(".255", StringComparison.Ordinal) || clean.Equals("26.0.0.1", StringComparison.Ordinal))
                continue;

            string epKey = $"{ip}:{_localPort}";
            _candidateEndpoints[epKey] = now;
            if (!_peers.ContainsKey(ip.ToString()))
                SendBeaconOrHello(new IPEndPoint(ip, _localPort));
        }
    }

    public IReadOnlyList<DiscoveredVoicePeer> GetDiscoveredPeers()
    {
        DateTime cutoff = DateTime.UtcNow.AddSeconds(-14);
        return _peers.Values
            .Where(p => p.LastSeenUtc >= cutoff)
            .Select(p => new DiscoveredVoicePeer(p.EndPoint.Address.ToString(), p.DisplayName))
            .GroupBy(p => p.IpAddress, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // =========================================================================
    // 1. LAYER A — NATIVE GFWL VOICE DIAGNOSTICS & REPAIR
    // =========================================================================

    public Task<NativeVoiceDiagnosticStatus> InspectNativeVoiceStatusAsync() =>
        Task.Run(InspectNativeVoiceStatus);

    public NativeVoiceDiagnosticStatus InspectNativeVoiceStatus()
    {
        NativeVoiceDiagnosticStatus status = new()
        {
            MicPrivacyGlobalAllowed = CheckMicPrivacyKey(MicPrivacyRootKey),
            MicPrivacyDesktopAppsAllowed = CheckMicPrivacyKey(MicPrivacyNonPackagedKey),
            HasXboxLiveFirewallRules = GameDetectionAndSystemService.CheckFirewallRuleExists("FableFixer - Xbox Live GFWL UDP 3074"),
            InputDevices = EnumerateInputDevices(),
            OutputDevices = EnumerateOutputDevices()
        };

        status.InputDeviceCount = status.InputDevices.Count(d => d.DeviceIndex >= 0);
        status.OutputDeviceCount = status.OutputDevices.Count(d => d.DeviceIndex >= 0);

        status.DetectedVirtualMixers = status.InputDevices
            .Concat(status.OutputDevices)
            .Where(d => d.IsVirtualMixer)
            .Select(d => d.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<string> notes = new();
        notes.Add(status.MicPrivacyGlobalAllowed && status.MicPrivacyDesktopAppsAllowed
            ? "Win11 Mic Privacy: Allowed ✓"
            : "Win11 Mic Privacy: BLOCKED ✗");
        notes.Add(status.HasXboxLiveFirewallRules
            ? "Xbox Live UDP 3074: Open ✓"
            : "Xbox Live Firewall: Not Set ⚠");
        notes.Add($"Audio: {status.InputDeviceCount} Mic(s), {status.OutputDeviceCount} Output(s)");

        if (status.DetectedVirtualMixers.Count > 0)
            notes.Add($"Virtual Mixer ({string.Join(", ", status.DetectedVirtualMixers.Take(2))}) detected — both Voice Engines supported below!");

        status.Summary = string.Join("  •  ", notes);
        return status;
    }

    public Task<OperationResult> RepairNativeVoicePermissionsAsync(GameInstallInfo gameInfo)
    {
        return Task.Run(() =>
        {
            try
            {
                List<string> fixes = new();
                using (RegistryKey key1 = Registry.CurrentUser.CreateSubKey(MicPrivacyRootKey, writable: true))
                    key1.SetValue("Value", "Allow", RegistryValueKind.String);
                using (RegistryKey key2 = Registry.CurrentUser.CreateSubKey(MicPrivacyNonPackagedKey, writable: true))
                    key2.SetValue("Value", "Allow", RegistryValueKind.String);
                fixes.Add("Enabled Windows 10/11 Microphone Privacy & Win32 Desktop App Mic Access");

                if (gameInfo.IsDetected && gameInfo.HasFable3Exe)
                {
                    GameDetectionAndSystemService sys = new(_log);
                    if (sys.ApplyFirewallRulesAsync(gameInfo).GetAwaiter().GetResult().Success)
                        fixes.Add("Verified Xbox Live GFWL Firewall ports (UDP 88, TCP/UDP 3074)");
                }

                NativeVoiceDiagnosticStatus diag = InspectNativeVoiceStatus();
                string mixerTip = diag.DetectedVirtualMixers.Count > 0
                    ? $"\n\nVirtual Audio Mixer Tip ({string.Join(", ", diag.DetectedVirtualMixers.Take(2))}):\n" +
                      "Open 'Recording Devices (mmsys.cpl)' and set your physical headset mic as 'Default Communications Device' (16-bit 44.1/48 kHz, Exclusive Mode OFF), or choose 'FableFixer Auto Co-op Voice' below!"
                    : "\n\nNext Step: Verify your mic is 'Default Communications Device' in mmsys.cpl and Xbox Voice Privacy is set to 'Everybody'.";

                _log.Success("Applied Native GFWL Voice Permission & Firewall fixes.");
                return OperationResult.Ok("Native GFWL Voice Repairs Applied:\n" + string.Join("\n", fixes.Select(f => $"  ✓ {f}")) + mixerTip);
            }
            catch (Exception ex)
            {
                _log.Error("Native GFWL voice repair failed", ex);
                return OperationResult.Fail($"Could not apply voice permissions: {ex.Message}");
            }
        });
    }

    public void OpenWindowsRecordingDevices()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "rundll32.exe", Arguments = "shell32.dll,Control_RunDLL mmsys.cpl,,1", UseShellExecute = true });
            _log.Info("Opened Windows Sound Control Panel (Recording tab).");
        }
        catch (Exception ex) { _log.Warn($"Could not open mmsys.cpl Recording tab: {ex.Message}"); }
    }

    public void OpenWindowsMicPrivacySettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "ms-settings:privacy-microphone", UseShellExecute = true });
            _log.Info("Opened Windows 11 Microphone Privacy Settings.");
        }
        catch (Exception ex) { _log.Warn($"Could not open Windows Microphone Settings: {ex.Message}"); }
    }

    private static bool CheckMicPrivacyKey(string subKey)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(subKey, writable: false);
            string? val = key?.GetValue("Value")?.ToString();
            return string.IsNullOrWhiteSpace(val) || val.Equals("Allow", StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }
    }

    public static List<AudioDeviceInfo> EnumerateInputDevices()
    {
        List<AudioDeviceInfo> list = [new AudioDeviceInfo { DeviceIndex = -1, Name = "Windows Default Microphone" }];
        try
        {
            uint count = waveInGetNumDevs();
            uint capsSize = (uint)Marshal.SizeOf<WAVEINCAPSW>();
            for (uint i = 0; i < count; i++)
            {
                if (waveInGetDevCapsW(new IntPtr(i), out WAVEINCAPSW caps, capsSize) == 0)
                {
                    string name = caps.szPname?.Trim() ?? $"Microphone #{i + 1}";
                    list.Add(new AudioDeviceInfo { DeviceIndex = (int)i, Name = name, IsVirtualMixer = IsVirtualMixerName(name) });
                }
            }
        }
        catch { }
        return list;
    }

    public static List<AudioDeviceInfo> EnumerateOutputDevices()
    {
        List<AudioDeviceInfo> list = [new AudioDeviceInfo { DeviceIndex = -1, Name = "Windows Default Speakers / Headset" }];
        try
        {
            uint count = waveOutGetNumDevs();
            uint capsSize = (uint)Marshal.SizeOf<WAVEOUTCAPSW>();
            for (uint i = 0; i < count; i++)
            {
                if (waveOutGetDevCapsW(new IntPtr(i), out WAVEOUTCAPSW caps, capsSize) == 0)
                {
                    string name = caps.szPname?.Trim() ?? $"Output #{i + 1}";
                    list.Add(new AudioDeviceInfo { DeviceIndex = (int)i, Name = name, IsVirtualMixer = IsVirtualMixerName(name) });
                }
            }
        }
        catch { }
        return list;
    }

    private static bool IsVirtualMixerName(string name) =>
        VirtualMixerKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));

    private static (int Index, string Name) ResolveDeviceByName(List<AudioDeviceInfo> liveDevices, int fallbackIndex, string? preferredName)
    {
        if (!string.IsNullOrWhiteSpace(preferredName)
            && !preferredName.StartsWith("Windows Default", StringComparison.OrdinalIgnoreCase))
        {
            AudioDeviceInfo? exact = liveDevices.FirstOrDefault(d =>
                d.DeviceIndex >= 0 && d.Name.Equals(preferredName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return (exact.DeviceIndex, exact.Name);

            AudioDeviceInfo? prefix = liveDevices.FirstOrDefault(d =>
                d.DeviceIndex >= 0
                && (d.Name.StartsWith(preferredName.Trim(), StringComparison.OrdinalIgnoreCase)
                    || preferredName.Trim().StartsWith(d.Name, StringComparison.OrdinalIgnoreCase)));
            if (prefix != null)
                return (prefix.DeviceIndex, prefix.Name);
        }

        AudioDeviceInfo? byIndex = liveDevices.FirstOrDefault(d => d.DeviceIndex == fallbackIndex);
        if (byIndex != null)
            return (byIndex.DeviceIndex, byIndex.Name);

        return (-1, liveDevices.FirstOrDefault()?.Name ?? "Windows Default");
    }

    // =========================================================================
    // 2. ENGINE 1 (FABLEFIXER AUTO VOICE), ENGINE 2 (BUILT-IN GAME VOICE) & MIC TEST
    // =========================================================================

    public Task<OperationResult> StartAutoCoopVoiceAsync(
        int port,
        int inputDeviceIndex,
        int outputDeviceIndex,
        string? localDisplayName = null) =>
        StartAutoCoopVoiceAsync(port, inputDeviceIndex, outputDeviceIndex, localDisplayName, null, null, null);

    public Task<OperationResult> StartAutoCoopVoiceAsync(
        int port,
        int inputDeviceIndex,
        int outputDeviceIndex,
        string? localDisplayName,
        string? preferredInputName,
        string? preferredOutputName,
        IEnumerable<string>? seedPeerIps = null)
    {
        return Task.Run(() => StartSessionInternal(
            autoMode: true,
            isBuiltInGameVoice: false,
            isMicTest: false,
            port: Math.Clamp(port, 1024, 65000),
            inputDeviceIndex: inputDeviceIndex,
            outputDeviceIndex: outputDeviceIndex,
            localDisplayName: localDisplayName,
            preferredInputName: preferredInputName,
            preferredOutputName: preferredOutputName,
            secondaryMicName: null,
            seedPeerIps: seedPeerIps));
    }

    /// <summary>
    /// Starts live Core Audio Push-to-Talk, Mute, Open Mic Noise Gate, and Mic Level Meter control
    /// directly on the microphone(s) used by XLLN / Official GFWL built-in voice (zero DLL hooks).
    /// Always restores the original microphone mute state on Stop or App Exit.
    /// </summary>
    public Task<OperationResult> StartBuiltInGameVoiceControlAsync(
        string? preferredInputName,
        string? secondaryMicName = null)
    {
        return Task.Run(() => StartSessionInternal(
            autoMode: false,
            isBuiltInGameVoice: true,
            isMicTest: false,
            port: 0,
            inputDeviceIndex: -1,
            outputDeviceIndex: -1,
            localDisplayName: "Game Voice",
            preferredInputName: preferredInputName,
            preferredOutputName: null,
            secondaryMicName: secondaryMicName,
            seedPeerIps: null));
    }

    public Task<OperationResult> StartMicTestAsync(int inputDeviceIndex, int outputDeviceIndex) =>
        StartMicTestAsync(inputDeviceIndex, outputDeviceIndex, null, null);

    public Task<OperationResult> StartMicTestAsync(
        int inputDeviceIndex,
        int outputDeviceIndex,
        string? preferredInputName,
        string? preferredOutputName)
    {
        return Task.Run(() => StartSessionInternal(
            autoMode: false,
            isBuiltInGameVoice: false,
            isMicTest: true,
            port: 0,
            inputDeviceIndex: inputDeviceIndex,
            outputDeviceIndex: outputDeviceIndex,
            localDisplayName: "Mic Test",
            preferredInputName: preferredInputName,
            preferredOutputName: preferredOutputName,
            secondaryMicName: null,
            seedPeerIps: null));
    }

    public OperationResult AddManualPeer(string hostOrIp, int defaultPort)
    {
        if (!_isActive || _isMicTestMode || _isBuiltInGameVoiceMode)
            return OperationResult.Fail("Switch to 'FableFixer Auto Co-op Voice' and click Start first before adding a direct peer IP.");

        if (string.IsNullOrWhiteSpace(hostOrIp))
            return OperationResult.Fail("Enter your friend's IPv4 address first.");

        try
        {
            string clean = hostOrIp.Trim();
            int port = defaultPort;
            if (clean.Contains(':'))
            {
                string[] parts = clean.Split(':', 2);
                clean = parts[0].Trim();
                if (int.TryParse(parts[1].Trim(), out int p)) port = Math.Clamp(p, 1024, 65000);
            }

            if (!IPAddress.TryParse(clean, out IPAddress? ip))
                ip = Dns.GetHostAddresses(clean).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);

            if (ip == null)
                return OperationResult.Fail($"Could not resolve IPv4 '{hostOrIp}'.");

            if (IsLocalSelfAddress(ip) && port == _localPort)
                return OperationResult.Fail("That IP and port point to this PC — enter your co-op partner's IPv4 address instead.");

            string epKey = $"{ip}:{port}";
            _candidateEndpoints[epKey] = DateTime.UtcNow;
            SendBeaconOrHello(new IPEndPoint(ip, port));
            _log.Success($"Added direct Co-op Voice peer target: {epKey} (sending automatic handshake...)");
            return OperationResult.Ok($"Connecting automatically to {epKey}...");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"Invalid peer address: {ex.Message}");
        }
    }

    private OperationResult StartSessionInternal(
        bool autoMode,
        bool isBuiltInGameVoice,
        bool isMicTest,
        int port,
        int inputDeviceIndex,
        int outputDeviceIndex,
        string? localDisplayName,
        string? preferredInputName,
        string? preferredOutputName,
        string? secondaryMicName,
        IEnumerable<string>? seedPeerIps)
    {
        StopSession();

        lock (_sessionLock)
        {
            try
            {
                _peers.Clear();
                _candidateEndpoints.Clear();
                while (_micTestLoopbackQueue.TryDequeue(out _)) { }
                _isEtwActive = false;
                _isUpnpMapped = false;
                _isMuted = false;
                _isTransmitting = false;
                _gateHoldUntilUtc = DateTime.MinValue;

                _localDisplayName = string.IsNullOrWhiteSpace(localDisplayName) ? Environment.MachineName : localDisplayName.Trim();
                if (_localDisplayName.Length > 24) _localDisplayName = _localDisplayName[..24];

                // ENGINE 2: BUILT-IN GAME VOICE (XLLN / GFWL) — Live Core Audio Mute / PTT / Noise Gate / Meter
                if (isBuiltInGameVoice)
                {
                    _coreAudioTargets = AcquireCoreAudioMicTargets(preferredInputName, secondaryMicName);
                    if (_coreAudioTargets.Count == 0)
                    {
                        return OperationResult.Fail(
                            "Could not find an active Windows capture microphone to control.\n" +
                            "Check Tab 2 → Recording Devices (mmsys.cpl) and make sure your microphone is enabled.");
                    }

                    _activeInputName = string.Join(" + ", _coreAudioTargets.Select(t => t.FriendlyName).Distinct(StringComparer.OrdinalIgnoreCase));
                    _activeOutputName = "Handled by Game / XLLN";

                    bool startMuted = (VoiceTransmissionMode)_transmissionMode == VoiceTransmissionMode.PushToTalk || _noiseGatePercent > 0;
                    ApplyCoreAudioMuteImmediate(startMuted);

                    _isActive = true;
                    _isAutoMode = false;
                    _isBuiltInGameVoiceMode = true;
                    _isMicTestMode = false;
                    _sessionCts = new CancellationTokenSource();

                    CancellationToken bCt = _sessionCts.Token;
                    _builtInControlTask = Task.Run(() => BuiltInGameVoiceControlLoop(bCt), bCt);

                    RaiseStateChanged();
                    _log.Success($"Built-In Game Voice Controls ACTIVE on: {_activeInputName} (Real Mute, PTT '{PttKey}' & Noise Gate live — auto-restores mic on Stop/Exit!).");
                    return OperationResult.Ok(
                        $"Built-In Game Voice Controls are LIVE!\n" +
                        $"• Controlled Mic : {_activeInputName}\n" +
                        $"• Mode           : {((VoiceTransmissionMode)_transmissionMode == VoiceTransmissionMode.PushToTalk ? $"Push-to-Talk ({PttKey})" : $"Open Mic (Gate {_noiseGatePercent}%)")}\n\n" +
                        "Note: Because Built-In Voice runs inside Fable3.exe, Mute & PTT control that Windows mic endpoint directly (automatically restored when stopped or closed).");
                }

                // ENGINE 1 OR MIC TEST (WinMM multi-format capture + decoupled playback)
                if (!isMicTest)
                {
                    EnsureVoiceFirewallRule(port);
                    RefreshLocalIpsAndFablePids(force: true);

                    _udpClient = new UdpClient();
                    _udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    _udpClient.EnableBroadcast = true;
                    _udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, port));

                    try
                    {
                        const int sioUdpConnReset = -1744830452;
                        _udpClient.Client.IOControl((IOControlCode)sioUdpConnReset, [0, 0, 0, 0], null);
                    }
                    catch { }

                    _localPort = port;
                }

                var (resolvedInIdx, resolvedInName) = ResolveDeviceByName(EnumerateInputDevices(), inputDeviceIndex, preferredInputName);
                var (resolvedOutIdx, resolvedOutName) = ResolveDeviceByName(EnumerateOutputDevices(), outputDeviceIndex, preferredOutputName);
                _activeInputName = resolvedInName;
                _activeOutputName = resolvedOutName;

                OpenAudioDevices(resolvedInIdx, resolvedOutIdx);

                _isActive = true;
                _isAutoMode = autoMode;
                _isBuiltInGameVoiceMode = false;
                _isMicTestMode = isMicTest;
                _packetsSent = 0;
                _packetsReceived = 0;
                _txSequence = 0;
                _sessionCts = new CancellationTokenSource();

                if (!isMicTest && seedPeerIps != null)
                {
                    SeedDiscoveryTargets(seedPeerIps);
                }

                CancellationToken ct = _sessionCts.Token;
                _captureTask = Task.Run(() => CaptureLoop(ct), ct);
                _playbackTask = Task.Run(() => PlaybackLoop(ct), ct);

                if (!isMicTest)
                {
                    _receiveTask = Task.Run(() => ReceiveLoop(ct), ct);
                    _discoveryTask = Task.Run(() => AutoDiscoveryLoop(ct), ct);
                    _etwTask = Task.Run(() => RunPassiveGfwlEtwWatcher(ct), ct);
                    _ = Task.Run(() => TryMapUpnpPortAsync(port, ct), ct);
                }

                RaiseStateChanged();
                RaisePeersUpdated();

                if (isMicTest)
                {
                    _log.Info($"Mic Self-Test ACTIVE — Mic: '{_activeInputName}' ({_inSampleRate}Hz/{_inChannels}ch) -> Out: '{_activeOutputName}' ({_outSampleRate}Hz/{_outChannels}ch).");
                    return OperationResult.Ok($"Mic Self-Test active!\n• Mic: {_activeInputName} ({_inSampleRate} Hz, {_inChannels} ch)\n• Out: {_activeOutputName} ({_outSampleRate} Hz, {_outChannels} ch)\n\nSpeak (or hold {PttKey} in Push-to-Talk mode) to hear yourself.");
                }

                _log.Success($"Automatic Multi-Peer Co-op Voice ACTIVE on UDP {port} — Mic: '{_activeInputName}' ({_inSampleRate}Hz/{_inChannels}ch) | Out: '{_activeOutputName}' ({_outSampleRate}Hz/{_outChannels}ch).");
                return OperationResult.Ok($"Automatic Co-op Voice is now LIVE (UDP {port})!\nAny other FableFixer player on your LAN, Radmin VPN, or Official GFWL Co-op/Orb session will auto-connect automatically.");
            }
            catch (Exception ex)
            {
                CleanupSessionResources();
                _log.Error("Failed starting Co-op Voice", ex);
                return OperationResult.Fail($"Could not start Co-op Voice: {ex.Message}");
            }
        }
    }

    public void StopSession()
    {
        lock (_sessionLock)
        {
            if (!_isActive && _udpClient == null && _hWaveIn == IntPtr.Zero && _hWaveOut == IntPtr.Zero && _coreAudioTargets.Count == 0)
                return;

            try
            {
                if (_udpClient != null)
                {
                    byte[] bye = BuildByePacket();
                    foreach (VoicePeerInfo peer in _peers.Values)
                    {
                        try { _udpClient.Send(bye, bye.Length, peer.EndPoint); } catch { }
                    }
                }
            }
            catch { }

            try { _sessionCts?.Cancel(); } catch { }
            StopEtwSessionSafe();
            try { _udpClient?.Close(); } catch { }
            try { _waveInEvent?.Set(); } catch { }
            try { _waveOutEvent?.Set(); } catch { }

            try { _captureTask?.Wait(600); } catch { }
            try { _playbackTask?.Wait(500); } catch { }
            try { _builtInControlTask?.Wait(500); } catch { }
            try { _receiveTask?.Wait(500); } catch { }
            try { _discoveryTask?.Wait(400); } catch { }
            try { _etwTask?.Wait(400); } catch { }

            CleanupSessionResources();
            _log.Info("Stopped Co-op Voice / Mic Control session.");
            RaiseStateChanged();
            RaisePeersUpdated();
            MicLevelUpdated?.Invoke(0, false);
        }
    }

    public CoopVoiceSessionState GetCurrentState()
    {
        DateTime cutoff = DateTime.UtcNow.AddSeconds(-8);
        List<VoicePeerInfo> activePeers = _peers.Values.Where(p => p.LastSeenUtc >= cutoff).ToList();
        string peerList = activePeers.Count > 0
            ? string.Join(", ", activePeers.Select(p => p.DisplayName).Distinct(StringComparer.OrdinalIgnoreCase).Take(4))
            : string.Empty;

        string status;
        if (!_isActive)
            status = "Standby — Choose your Voice Engine above and click Start!";
        else if (_isMicTestMode)
            status = _isMuted
                ? $"Mic Self-Test (Muted) • {_activeInputName}"
                : $"Mic Self-Test Active ({_activeInputName} {_inSampleRate / 1000.0:0.#}kHz → {_activeOutputName})";
        else if (_isBuiltInGameVoiceMode)
        {
            string modeDesc = (VoiceTransmissionMode)_transmissionMode == VoiceTransmissionMode.PushToTalk
                ? $"PTT: {PttKey}"
                : (_noiseGatePercent > 0 ? $"Open Mic (Gate {_noiseGatePercent}%)" : "Open Mic (Live)");
            status = _isMuted
                ? $"GAME VOICE MUTED ({modeDesc})  •  Controlling: {_activeInputName}"
                : $"GAME VOICE LIVE ({modeDesc})  •  Controlling: {_activeInputName}";
        }
        else if (activePeers.Count > 0)
            status = $"CONNECTED ({activePeers.Count} Player{(activePeers.Count == 1 ? string.Empty : "s")}: {peerList})  •  UDP {_localPort}";
        else
        {
            string features = (_isEtwActive ? "GFWL P2P Auto-Detect ✓" : "LAN/Radmin Auto-Detect ✓")
                              + (_isUpnpMapped ? " + UPnP ✓" : string.Empty);
            status = $"AUTO-VOICE READY ({features}) — Waiting for friend on UDP {_localPort} (ensure both PCs run Auto Voice!)";
        }

        return new CoopVoiceSessionState
        {
            IsActive = _isActive,
            IsAutoMode = _isAutoMode,
            IsMicTestMode = _isMicTestMode,
            LocalPort = _localPort,
            ConnectedPeerCount = activePeers.Count,
            PeerSummary = peerList,
            IsGfwlEtwWatcherActive = _isEtwActive,
            IsUpnpMapped = _isUpnpMapped,
            IsMuted = _isMuted,
            IsTransmitting = _isTransmitting,
            PacketsSent = _packetsSent,
            PacketsReceived = _packetsReceived,
            StatusText = status
        };
    }

    // =========================================================================
    // 3. ENGINE 2: CORE AUDIO LIVE MIC MUTE, PTT & NOISE GATE CONTROLLER
    // =========================================================================

    private void BuiltInGameVoiceControlLoop(CancellationToken ct)
    {
        DateTime lastStateEmitUtc = DateTime.MinValue;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                DateTime now = DateTime.UtcNow;

                if (_isMuted)
                {
                    _isTransmitting = false;
                    _gateHoldUntilUtc = DateTime.MinValue;
                    ApplyCoreAudioMuteImmediate(true);
                    MicLevelUpdated?.Invoke(0, false);
                }
                else
                {
                    float peak = ReadMaxCoreAudioPeak();
                    int levelPercent = Math.Clamp((int)(peak * 115.0f), 0, 100);
                    bool shouldOpen = EvaluateShouldTransmit(levelPercent, now, pttTailMs: 65, gateTailMs: 320);
                    _isTransmitting = shouldOpen;
                    ApplyCoreAudioMuteImmediate(!shouldOpen);
                    MicLevelUpdated?.Invoke(levelPercent, shouldOpen);
                }

                if ((now - lastStateEmitUtc).TotalMilliseconds >= 1000)
                {
                    lastStateEmitUtc = now;
                    RaiseStateChanged();
                }

                Thread.Sleep(25);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private void ApplyCoreAudioMuteImmediate(bool muted)
    {
        List<CoreAudioMicTarget> targets = _coreAudioTargets;
        if (targets.Count == 0)
            return;

        Guid ctx = Guid.Empty;
        foreach (CoreAudioMicTarget t in targets)
        {
            if (t.LastAppliedMuted == muted)
                continue;

            try
            {
                t.Volume.SetMute(muted, ref ctx);
                t.LastAppliedMuted = muted;
            }
            catch { }
        }
    }

    private float ReadMaxCoreAudioPeak()
    {
        float maxPeak = 0f;
        foreach (CoreAudioMicTarget t in _coreAudioTargets)
        {
            if (t.Meter == null)
                continue;

            try
            {
                if (t.Meter.GetPeakValue(out float peak) == 0 && peak > maxPeak)
                    maxPeak = peak;
            }
            catch { }
        }
        return maxPeak;
    }

    private List<CoreAudioMicTarget> AcquireCoreAudioMicTargets(string? preferredInputName, string? secondaryMicName)
    {
        List<CoreAudioMicTarget> targets = new();
        HashSet<string> addedIds = new(StringComparer.OrdinalIgnoreCase);

        object? enumObj = null;
        IMMDeviceEnumerator? enumerator = null;

        try
        {
            enumObj = new MMDeviceEnumeratorComObject();
            enumerator = (IMMDeviceEnumerator)enumObj;

            List<string> wantedNames = new();
            if (!string.IsNullOrWhiteSpace(preferredInputName)
                && !preferredInputName.StartsWith("Windows Default", StringComparison.OrdinalIgnoreCase))
            {
                wantedNames.Add(preferredInputName.Trim());
            }
            if (!string.IsNullOrWhiteSpace(secondaryMicName)
                && !secondaryMicName.StartsWith("Windows Default", StringComparison.OrdinalIgnoreCase)
                && !wantedNames.Contains(secondaryMicName.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                wantedNames.Add(secondaryMicName.Trim());
            }

            // If user picked Windows Default (or nothing matched explicitly), grab BOTH Default Console & Default Communications capture endpoints
            bool wantsDefault = string.IsNullOrWhiteSpace(preferredInputName)
                                || preferredInputName.StartsWith("Windows Default", StringComparison.OrdinalIgnoreCase);

            if (wantsDefault)
            {
                TryAddDefaultCaptureEndpoint(enumerator, ERole.eConsole, targets, addedIds);
                TryAddDefaultCaptureEndpoint(enumerator, ERole.eCommunications, targets, addedIds);
            }

            if (wantedNames.Count > 0)
            {
                IMMDeviceCollection? collection = null;
                try
                {
                    if (enumerator.EnumAudioEndpoints(EDataFlow.eCapture, DeviceStateActive, out collection) == 0 && collection != null)
                    {
                        collection.GetCount(out uint count);
                        for (uint i = 0; i < count; i++)
                        {
                            IMMDevice? dev = null;
                            try
                            {
                                if (collection.Item(i, out dev) != 0 || dev == null)
                                    continue;

                                string friendly = ReadDeviceFriendlyName(dev);
                                bool matched = wantedNames.Any(w =>
                                    friendly.Equals(w, StringComparison.OrdinalIgnoreCase)
                                    || friendly.StartsWith(w, StringComparison.OrdinalIgnoreCase)
                                    || w.StartsWith(friendly, StringComparison.OrdinalIgnoreCase));

                                if (matched)
                                    TryAddCoreAudioTarget(dev, friendly, targets, addedIds);
                            }
                            finally
                            {
                                if (dev != null) Marshal.ReleaseComObject(dev);
                            }
                        }
                    }
                }
                finally
                {
                    if (collection != null) Marshal.ReleaseComObject(collection);
                }
            }

            // Safe fallback if a named device wasn't matched (e.g. unplugged)
            if (targets.Count == 0)
            {
                TryAddDefaultCaptureEndpoint(enumerator, ERole.eConsole, targets, addedIds);
                TryAddDefaultCaptureEndpoint(enumerator, ERole.eCommunications, targets, addedIds);
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Core Audio mic controller note: {ex.Message}");
        }
        finally
        {
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            else if (enumObj != null) Marshal.ReleaseComObject(enumObj);
        }

        return targets;
    }

    private static void TryAddDefaultCaptureEndpoint(
        IMMDeviceEnumerator enumerator,
        ERole role,
        List<CoreAudioMicTarget> targets,
        HashSet<string> addedIds)
    {
        IMMDevice? dev = null;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eCapture, role, out dev) == 0 && dev != null)
            {
                string friendly = ReadDeviceFriendlyName(dev);
                TryAddCoreAudioTarget(dev, friendly, targets, addedIds);
            }
        }
        catch { }
        finally
        {
            if (dev != null) Marshal.ReleaseComObject(dev);
        }
    }

    private static void TryAddCoreAudioTarget(
        IMMDevice dev,
        string friendlyName,
        List<CoreAudioMicTarget> targets,
        HashSet<string> addedIds)
    {
        try
        {
            dev.GetId(out string id);
            if (string.IsNullOrWhiteSpace(id) || !addedIds.Add(id))
                return;

            Guid volIid = typeof(IAudioEndpointVolume).GUID;
            if (dev.Activate(ref volIid, ClsCtxAll, IntPtr.Zero, out object volObj) != 0 || volObj is not IAudioEndpointVolume vol)
                return;

            bool origMuted = false;
            try { vol.GetMute(out origMuted); } catch { }

            IAudioMeterInformation? meter = null;
            try
            {
                Guid meterIid = typeof(IAudioMeterInformation).GUID;
                if (dev.Activate(ref meterIid, ClsCtxAll, IntPtr.Zero, out object meterObj) == 0 && meterObj is IAudioMeterInformation m)
                    meter = m;
            }
            catch { }

            targets.Add(new CoreAudioMicTarget
            {
                DeviceId = id,
                FriendlyName = string.IsNullOrWhiteSpace(friendlyName) ? "Microphone" : friendlyName,
                Volume = vol,
                Meter = meter,
                OriginalMuted = origMuted,
                LastAppliedMuted = origMuted
            });
        }
        catch { }
    }

    private static string ReadDeviceFriendlyName(IMMDevice dev)
    {
        IPropertyStore? store = null;
        try
        {
            if (dev.OpenPropertyStore(StgmRead, out store) != 0 || store == null)
                return string.Empty;

            PropertyKey key = PkeyDeviceFriendlyName;
            if (store.GetValue(ref key, out PropVariant pv) != 0)
                return string.Empty;

            try
            {
                if (pv.vt == 31 && pv.ptr != IntPtr.Zero) // VT_LPWSTR
                    return Marshal.PtrToStringUni(pv.ptr)?.Trim() ?? string.Empty;
            }
            finally
            {
                PropVariantClear(ref pv);
            }
        }
        catch { }
        finally
        {
            if (store != null) Marshal.ReleaseComObject(store);
        }
        return string.Empty;
    }

    private void ReleaseAndRestoreCoreAudioTargets()
    {
        List<CoreAudioMicTarget> targets = _coreAudioTargets;
        _coreAudioTargets = new List<CoreAudioMicTarget>();

        if (targets.Count == 0)
            return;

        Guid ctx = Guid.Empty;
        foreach (CoreAudioMicTarget t in targets)
        {
            try { t.Volume.SetMute(t.OriginalMuted, ref ctx); } catch { }
            try { if (t.Meter != null) Marshal.ReleaseComObject(t.Meter); } catch { }
            try { Marshal.ReleaseComObject(t.Volume); } catch { }
        }
    }

    // =========================================================================
    // 4. ENGINE 1: MULTI-FORMAT WINMM NEGOTIATION, CAPTURE & DECOUPLED PLAYBACK
    // =========================================================================

    private static WAVEFORMATEX BuildPcmFormat(int sampleRate, int channels) => new()
    {
        wFormatTag = 1,
        nChannels = (ushort)channels,
        nSamplesPerSec = (uint)sampleRate,
        wBitsPerSample = 16,
        nBlockAlign = (ushort)(channels * 2),
        nAvgBytesPerSec = (uint)(sampleRate * channels * 2),
        cbSize = 0
    };

    private void OpenAudioDevices(int inputDeviceIndex, int outputDeviceIndex)
    {
        _waveInEvent = new AutoResetEvent(false);
        _waveOutEvent = new AutoResetEvent(false);

        uint inDevId = inputDeviceIndex < 0 ? 0xFFFFFFFFu : (uint)inputDeviceIndex;
        uint outDevId = outputDeviceIndex < 0 ? 0xFFFFFFFFu : (uint)outputDeviceIndex;

        if (!TryOpenWaveInWithFallback(inDevId, out _hWaveIn, out _inSampleRate, out _inChannels, out uint lastInErr))
        {
            if (inDevId != 0xFFFFFFFFu
                && TryOpenWaveInWithFallback(0xFFFFFFFFu, out _hWaveIn, out _inSampleRate, out _inChannels, out lastInErr))
            {
                _log.Warn($"Selected mic '{_activeInputName}' refused WinMM open — fell back cleanly to Windows Default Microphone ({_inSampleRate}Hz/{_inChannels}ch).");
                _activeInputName = "Windows Default Microphone (Fallback)";
            }
            else
            {
                throw new InvalidOperationException($"Could not open Microphone '{_activeInputName}' (WinMM error {lastInErr}). Verify Windows Mic Privacy and unplug/replug if busy.");
            }
        }

        if (!TryOpenWaveOutWithFallback(outDevId, out _hWaveOut, out _outSampleRate, out _outChannels, out uint lastOutErr))
        {
            if (outDevId != 0xFFFFFFFFu
                && TryOpenWaveOutWithFallback(0xFFFFFFFFu, out _hWaveOut, out _outSampleRate, out _outChannels, out lastOutErr))
            {
                _log.Warn($"Selected output '{_activeOutputName}' refused WinMM open — fell back cleanly to Windows Default Speakers ({_outSampleRate}Hz/{_outChannels}ch).");
                _activeOutputName = "Windows Default Speakers (Fallback)";
            }
            else
            {
                throw new InvalidOperationException($"Could not open Output '{_activeOutputName}' (WinMM error {lastOutErr}).");
            }
        }

        uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
        int inFrameBytes = (_inSampleRate / 50) * _inChannels * 2;
        int outFrameBytes = (_outSampleRate / 50) * _outChannels * 2;

        _inBuffers = new PinnedWaveBuffer[InputBufferCount];
        for (int i = 0; i < InputBufferCount; i++)
        {
            _inBuffers[i] = new PinnedWaveBuffer(inFrameBytes);
            uint prepErr = waveInPrepareHeader(_hWaveIn, _inBuffers[i].HeaderPtr, hdrSize);
            if (prepErr != 0)
                throw new InvalidOperationException($"waveInPrepareHeader failed (WinMM error {prepErr}).");

            uint addErr = waveInAddBuffer(_hWaveIn, _inBuffers[i].HeaderPtr, hdrSize);
            if (addErr != 0)
                throw new InvalidOperationException($"waveInAddBuffer failed (WinMM error {addErr}).");
        }

        _outBuffers = new PinnedWaveBuffer[OutputBufferCount];
        for (int i = 0; i < OutputBufferCount; i++)
        {
            _outBuffers[i] = new PinnedWaveBuffer(outFrameBytes);
            uint prepErr = waveOutPrepareHeader(_hWaveOut, _outBuffers[i].HeaderPtr, hdrSize);
            if (prepErr != 0)
                throw new InvalidOperationException($"waveOutPrepareHeader failed (WinMM error {prepErr}).");
        }

        _nextOutBufferIndex = 0;
        uint startErr = waveInStart(_hWaveIn);
        if (startErr != 0)
            throw new InvalidOperationException($"Could not start Microphone capture on '{_activeInputName}' (WinMM error {startErr}).");
    }

    private bool TryOpenWaveInWithFallback(uint devId, out IntPtr handle, out int rate, out int channels, out uint lastErr)
    {
        handle = IntPtr.Zero;
        rate = NetworkSampleRate;
        channels = 1;
        lastErr = 0;

        foreach (var fmtChoice in PreferredAudioFormats)
        {
            WAVEFORMATEX fmt = BuildPcmFormat(fmtChoice.Rate, fmtChoice.Channels);
            uint err = waveInOpen(out handle, devId, ref fmt, _waveInEvent!.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEventFlag);
            if (err == 0 && handle != IntPtr.Zero)
            {
                rate = fmtChoice.Rate;
                channels = fmtChoice.Channels;
                return true;
            }
            lastErr = err;
        }
        return false;
    }

    private bool TryOpenWaveOutWithFallback(uint devId, out IntPtr handle, out int rate, out int channels, out uint lastErr)
    {
        handle = IntPtr.Zero;
        rate = NetworkSampleRate;
        channels = 1;
        lastErr = 0;

        foreach (var fmtChoice in PreferredAudioFormats)
        {
            WAVEFORMATEX fmt = BuildPcmFormat(fmtChoice.Rate, fmtChoice.Channels);
            uint err = waveOutOpen(out handle, devId, ref fmt, _waveOutEvent!.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEventFlag);
            if (err == 0 && handle != IntPtr.Zero)
            {
                rate = fmtChoice.Rate;
                channels = fmtChoice.Channels;
                return true;
            }
            lastErr = err;
        }
        return false;
    }

    private void CaptureLoop(CancellationToken ct)
    {
        uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
        byte[] audioPacket = new byte[17 + FrameSamples];
        Buffer.BlockCopy(PacketMagic, 0, audioPacket, 0, 4);
        audioPacket[4] = PacketTypeAudio;
        Buffer.BlockCopy(_sessionNonce, 0, audioPacket, 5, 8);

        short[] pcm16k = new short[FrameSamples];
        DateTime startedUtc = DateTime.UtcNow;
        DateTime lastValidBufferUtc = startedUtc;
        DateTime lastStateEmitUtc = DateTime.MinValue;
        bool loggedStallWarning = false;
        bool loggedAddErr = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                _waveInEvent?.WaitOne(35);
                if (ct.IsCancellationRequested || _inBuffers == null)
                    break;

                DateTime now = DateTime.UtcNow;

                foreach (PinnedWaveBuffer buf in _inBuffers)
                {
                    if (ct.IsCancellationRequested) break;

                    WAVEHDR hdr = Marshal.PtrToStructure<WAVEHDR>(buf.HeaderPtr);
                    if ((hdr.dwFlags & WhdrDoneFlag) == 0)
                        continue;

                    int recorded = (int)Math.Min(hdr.dwBytesRecorded, (uint)buf.Data.Length) & ~1;
                    if (recorded >= 2)
                    {
                        lastValidBufferUtc = now;

                        if (_isMuted)
                        {
                            // Hard mute: zero meter, zero encode, zero network send, zero loopback
                            _isTransmitting = false;
                            _gateHoldUntilUtc = DateTime.MinValue;
                            MicLevelUpdated?.Invoke(0, false);
                        }
                        else
                        {
                            int convertedSamples = ConvertCapturedPcmTo16kMono(buf.Data, recorded, _inSampleRate, _inChannels, pcm16k);
                            int levelPercent = ComputeLevelPercent(pcm16k, convertedSamples);
                            bool shouldTransmit = EvaluateShouldTransmit(levelPercent, now, pttTailMs: 65, gateTailMs: 280);
                            _isTransmitting = shouldTransmit;
                            MicLevelUpdated?.Invoke(levelPercent, shouldTransmit);

                            if (shouldTransmit && convertedSamples > 0)
                            {
                                EncodeMuLaw(pcm16k, convertedSamples, audioPacket, 17);

                                if (_isMicTestMode)
                                {
                                    short[] decoded = DecodeMuLawFrame(audioPacket, 17, convertedSamples);
                                    EnqueueCapped(_micTestLoopbackQueue, decoded, 8);
                                }
                                else if (_udpClient != null)
                                {
                                    uint seq = ++_txSequence;
                                    audioPacket[13] = (byte)(seq & 0xFF);
                                    audioPacket[14] = (byte)((seq >> 8) & 0xFF);
                                    audioPacket[15] = (byte)((seq >> 16) & 0xFF);
                                    audioPacket[16] = (byte)((seq >> 24) & 0xFF);

                                    DateTime activeCutoff = now.AddSeconds(-8);
                                    foreach (VoicePeerInfo peer in _peers.Values)
                                    {
                                        if (peer.LastSeenUtc < activeCutoff) continue;
                                        try
                                        {
                                            _udpClient.Send(audioPacket, 17 + convertedSamples, peer.EndPoint);
                                            Interlocked.Increment(ref _packetsSent);
                                        }
                                        catch { }
                                    }
                                }
                            }
                        }
                    }

                    hdr.dwFlags &= ~WhdrDoneFlag;
                    hdr.dwBytesRecorded = 0;
                    Marshal.StructureToPtr(hdr, buf.HeaderPtr, fDeleteOld: false);
                    uint reAddErr = waveInAddBuffer(_hWaveIn, buf.HeaderPtr, hdrSize);
                    if (reAddErr != 0 && !loggedAddErr)
                    {
                        loggedAddErr = true;
                        _log.Warn($"Voice input buffer re-queue error on '{_activeInputName}' (WinMM {reAddErr}). Playback from friends remains active.");
                    }
                }

                if (!loggedStallWarning && (now - lastValidBufferUtc).TotalMilliseconds >= 2200)
                {
                    loggedStallWarning = true;
                    _log.Warn($"Microphone '{_activeInputName}' returned no audio data for 2s — check physical mute switch / Sonar routing or pick another mic! (Friends' voices still play normally.)");
                }

                if ((now - lastStateEmitUtc).TotalMilliseconds >= 1000)
                {
                    lastStateEmitUtc = now;
                    PruneStalePeers(now);
                    RaiseStateChanged();
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private void PlaybackLoop(CancellationToken ct)
    {
        int[] mixScratch = new int[FrameSamples];
        Stopwatch clock = Stopwatch.StartNew();
        long nextTickMs = 0;
        bool loggedWriteErr = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                long elapsedMs = clock.ElapsedMilliseconds;
                long waitMs = nextTickMs - elapsedMs;
                if (waitMs > 1)
                {
                    Thread.Sleep((int)Math.Min(waitMs, 20));
                    continue;
                }

                nextTickMs = elapsedMs + 20;
                if (ct.IsCancellationRequested)
                    break;

                MixAndOutputFrame(mixScratch, ref loggedWriteErr);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private void MixAndOutputFrame(int[] mixScratch, ref bool loggedWriteErr)
    {
        Array.Clear(mixScratch, 0, FrameSamples);
        int sourcesMixed = 0;

        if (_isMicTestMode)
        {
            if (_micTestLoopbackQueue.TryDequeue(out short[]? frame))
            {
                int len = Math.Min(FrameSamples, frame.Length);
                for (int i = 0; i < len; i++) mixScratch[i] += frame[i];
                sourcesMixed++;
            }
        }
        else
        {
            foreach (VoicePeerInfo peer in _peers.Values)
            {
                if (peer.IsBuffering)
                {
                    if (peer.AudioFrames.Count < JitterPreBufferFrames)
                        continue;
                    peer.IsBuffering = false;
                }

                if (peer.AudioFrames.TryDequeue(out short[]? frame))
                {
                    int len = Math.Min(FrameSamples, frame.Length);
                    for (int i = 0; i < len; i++) mixScratch[i] += frame[i];
                    sourcesMixed++;
                }
                else
                {
                    peer.IsBuffering = true;
                }
            }
        }

        if (sourcesMixed == 0 || _hWaveOut == IntPtr.Zero || _outBuffers == null)
            return;

        PinnedWaveBuffer? chosen = null;
        for (int attempt = 0; attempt < _outBuffers.Length; attempt++)
        {
            int idx = (_nextOutBufferIndex + attempt) % _outBuffers.Length;
            WAVEHDR hdr = Marshal.PtrToStructure<WAVEHDR>(_outBuffers[idx].HeaderPtr);
            if ((hdr.dwFlags & WhdrInQueueFlag) == 0)
            {
                chosen = _outBuffers[idx];
                _nextOutBufferIndex = (idx + 1) % _outBuffers.Length;
                break;
            }
        }

        if (chosen == null)
            return;

        double gain = _outputVolumePercent / 100.0;
        int bytesWritten = Convert16kMonoToOutputPcm(mixScratch, chosen.Data, _outSampleRate, _outChannels, gain);

        WAVEHDR outHdr = Marshal.PtrToStructure<WAVEHDR>(chosen.HeaderPtr);
        outHdr.dwBufferLength = (uint)bytesWritten;
        outHdr.dwFlags &= ~WhdrDoneFlag;
        Marshal.StructureToPtr(outHdr, chosen.HeaderPtr, fDeleteOld: false);

        uint err = waveOutWrite(_hWaveOut, chosen.HeaderPtr, (uint)Marshal.SizeOf<WAVEHDR>());
        if (err != 0 && !loggedWriteErr)
        {
            loggedWriteErr = true;
            _log.Warn($"Voice output playback error on '{_activeOutputName}' (WinMM {err}).");
        }
    }

    private static int ConvertCapturedPcmTo16kMono(byte[] srcBytes, int byteLength, int inRate, int inChannels, short[] dst16k)
    {
        int totalFrames = byteLength / (2 * inChannels);
        if (totalFrames <= 0)
            return 0;

        int dstLen = dst16k.Length;

        if (inRate == NetworkSampleRate && inChannels == 1)
        {
            int count = Math.Min(totalFrames, dstLen);
            for (int i = 0; i < count; i++)
                dst16k[i] = (short)(srcBytes[i * 2] | (srcBytes[i * 2 + 1] << 8));
            return count;
        }

        double ratio = (double)totalFrames / dstLen;
        for (int i = 0; i < dstLen; i++)
        {
            int s0 = (int)(i * ratio);
            int s1 = Math.Min(totalFrames, Math.Max(s0 + 1, (int)((i + 1) * ratio)));
            long sum = 0;
            int cnt = 0;

            for (int f = s0; f < s1; f++)
            {
                int baseOffset = f * inChannels * 2;
                int mono;
                if (inChannels >= 2)
                {
                    short l = (short)(srcBytes[baseOffset] | (srcBytes[baseOffset + 1] << 8));
                    short r = (short)(srcBytes[baseOffset + 2] | (srcBytes[baseOffset + 3] << 8));
                    mono = (l + r) / 2;
                }
                else
                {
                    mono = (short)(srcBytes[baseOffset] | (srcBytes[baseOffset + 1] << 8));
                }
                sum += mono;
                cnt++;
            }

            dst16k[i] = cnt > 0 ? (short)Math.Clamp(sum / cnt, short.MinValue, short.MaxValue) : (short)0;
        }

        return dstLen;
    }

    private static int Convert16kMonoToOutputPcm(int[] mix16k, byte[] dstBytes, int outRate, int outChannels, double gain)
    {
        int outFrames = Math.Min(dstBytes.Length / (2 * outChannels), outRate / 50);
        int srcLen = mix16k.Length;

        for (int i = 0; i < outFrames; i++)
        {
            double rawSample;
            if (outRate == NetworkSampleRate)
            {
                rawSample = mix16k[Math.Min(i, srcLen - 1)];
            }
            else
            {
                double pos = Math.Min(srcLen - 1, i * (double)srcLen / outFrames);
                int idx0 = (int)pos;
                int idx1 = Math.Min(srcLen - 1, idx0 + 1);
                double frac = pos - idx0;
                rawSample = mix16k[idx0] * (1.0 - frac) + mix16k[idx1] * frac;
            }

            short s = SoftLimitSample(rawSample * gain);
            byte lo = (byte)(s & 0xFF);
            byte hi = (byte)((s >> 8) & 0xFF);
            int offset = i * outChannels * 2;
            dstBytes[offset] = lo;
            dstBytes[offset + 1] = hi;
            if (outChannels >= 2)
            {
                dstBytes[offset + 2] = lo;
                dstBytes[offset + 3] = hi;
            }
        }

        return outFrames * outChannels * 2;
    }

    private static short SoftLimitSample(double value)
    {
        if (value > 28000.0)
            value = 28000.0 + (value - 28000.0) / (1.0 + (value - 28000.0) / 4767.0);
        else if (value < -28000.0)
            value = -28000.0 + (value + 28000.0) / (1.0 - (value + 28000.0) / 4767.0);
        return (short)Math.Clamp((int)value, short.MinValue, short.MaxValue);
    }

    // =========================================================================
    // 5. AUTOMATIC MULTI-PEER RECEIVE & LAN / RADMIN / GFWL DISCOVERY LOOPS
    // =========================================================================

    private void ReceiveLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_udpClient == null) break;

                IPEndPoint remote = new(IPAddress.Any, 0);
                byte[] data = _udpClient.Receive(ref remote);

                if (data.Length < 13
                    || data[0] != PacketMagic[0]
                    || data[1] != PacketMagic[1]
                    || data[2] != PacketMagic[2]
                    || data[3] != PacketMagic[3])
                {
                    continue;
                }

                if (IsOwnSessionNonce(data, 5) || IsLocalSelfAddress(remote.Address))
                    continue;

                byte pType = data[4];
                string peerKey = remote.Address.ToString();

                if (pType == PacketTypeBye)
                {
                    if (_peers.TryRemove(peerKey, out VoicePeerInfo? departed))
                    {
                        _log.Info($"Auto Co-op Voice: '{departed.DisplayName}' ({remote.Address}) disconnected.");
                        RaiseStateChanged();
                        RaisePeersUpdated();
                    }
                    continue;
                }

                if (pType == PacketTypeBeaconHello)
                {
                    string peerName = ParseNameFromHello(data, remote.Address.ToString());
                    bool isNew = false;

                    _peers.AddOrUpdate(
                        peerKey,
                        _ =>
                        {
                            isNew = true;
                            return new VoicePeerInfo { EndPoint = remote, DisplayName = peerName, LastSeenUtc = DateTime.UtcNow };
                        },
                        (_, existing) =>
                        {
                            existing.EndPoint = remote;
                            existing.DisplayName = peerName;
                            existing.LastSeenUtc = DateTime.UtcNow;
                            return existing;
                        });

                    if (isNew)
                    {
                        _log.Success($"Auto Co-op Voice CONNECTED with '{peerName}' ({remote})!");
                        SendBeaconOrHello(remote);
                        RaiseStateChanged();
                        RaisePeersUpdated();
                    }
                    continue;
                }

                if (pType == PacketTypeAudio && data.Length > 17)
                {
                    Interlocked.Increment(ref _packetsReceived);
                    VoicePeerInfo peer = _peers.GetOrAdd(
                        peerKey,
                        _ => new VoicePeerInfo { EndPoint = remote, DisplayName = remote.Address.ToString(), LastSeenUtc = DateTime.UtcNow });

                    peer.EndPoint = remote;
                    peer.LastSeenUtc = DateTime.UtcNow;

                    int sampleCount = Math.Min(FrameSamples, data.Length - 17);
                    short[] decoded = DecodeMuLawFrame(data, 17, sampleCount);
                    EnqueueCapped(peer.AudioFrames, decoded, 8);
                }
            }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    private async Task AutoDiscoveryLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                RefreshLocalIpsAndFablePids();
                byte[] beacon = BuildBeaconHelloPacket();

                if (_udpClient != null)
                {
                    foreach (IPAddress bcastIp in GetActiveSubnetBroadcastAddresses())
                    {
                        try { _udpClient.Send(beacon, beacon.Length, new IPEndPoint(bcastIp, _localPort)); } catch { }
                    }

                    foreach (VoicePeerInfo peer in _peers.Values)
                    {
                        try { _udpClient.Send(beacon, beacon.Length, peer.EndPoint); } catch { }
                    }

                    DateTime candidateCutoff = DateTime.UtcNow.AddSeconds(-90);
                    foreach (var kv in _candidateEndpoints)
                    {
                        if (kv.Value < candidateCutoff)
                        {
                            _candidateEndpoints.TryRemove(kv.Key, out _);
                            continue;
                        }

                        if (TryParseIpEndPoint(kv.Key, _localPort, out IPEndPoint? ep) && ep != null)
                        {
                            try { _udpClient.Send(beacon, beacon.Length, ep); } catch { }
                        }
                    }
                }

                await Task.Delay(2000, ct);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    // =========================================================================
    // 6. PASSIVE ADMIN ETW KERNEL-NETWORK WATCHER (OFFICIAL GFWL & ORB P2P)
    // =========================================================================

    private void RunPassiveGfwlEtwWatcher(CancellationToken ct)
    {
        if (!LogService.IsRunningAsAdministrator())
            return;

        IntPtr propsPtr = IntPtr.Zero;
        IntPtr sessionNamePtr = IntPtr.Zero;

        try
        {
            StopEtwSessionSafe();

            int propsStructSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
            int totalSize = propsStructSize + 512;
            propsPtr = Marshal.AllocHGlobal(totalSize);
            ZeroMemory(propsPtr, totalSize);

            EVENT_TRACE_PROPERTIES props = new();
            props.Wnode.BufferSize = (uint)totalSize;
            props.Wnode.Flags = WnodeFlagTracedGuid;
            props.Wnode.ClientContext = 1;
            props.LogFileMode = EventTraceRealTimeMode;
            props.LoggerNameOffset = (uint)propsStructSize;
            props.BufferSize = 64;
            props.MinimumBuffers = 2;
            props.MaximumBuffers = 8;
            props.FlushTimer = 1;
            Marshal.StructureToPtr(props, propsPtr, fDeleteOld: false);

            uint startStatus = StartTraceW(out _etwSessionHandle, EtwSessionName, propsPtr);
            if (startStatus != 0)
            {
                _log.Debug($"Passive GFWL ETW watcher note: StartTraceW returned {startStatus} (LAN/Radmin auto-discovery remains fully active).");
                return;
            }

            Guid provider = KernelNetworkProviderGuid;
            uint enableStatus = EnableTraceEx2(
                _etwSessionHandle,
                ref provider,
                EventControlCodeEnableProvider,
                TraceLevelInformation,
                KernelNetworkIpv4Keyword,
                0,
                0,
                IntPtr.Zero);

            if (enableStatus != 0)
            {
                _log.Debug($"Passive GFWL ETW watcher note: EnableTraceEx2 returned {enableStatus}.");
                StopEtwSessionSafe();
                return;
            }

            _etwCallback = OnEtwEventRecord;
            sessionNamePtr = Marshal.StringToHGlobalUni(EtwSessionName);

            EVENT_TRACE_LOGFILEW logfile = new()
            {
                LoggerName = sessionNamePtr,
                ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord,
                EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_etwCallback)
            };

            _etwTraceHandle = OpenTraceW(ref logfile);
            if (_etwTraceHandle == ulong.MaxValue)
            {
                StopEtwSessionSafe();
                return;
            }

            _isEtwActive = true;
            _log.Info("Passive Official GFWL / Orb P2P IPv4 UDP watcher active (zero DLL hooks — auto-connects FableFixer co-op players!).");
            RaiseStateChanged();

            ulong[] handles = [_etwTraceHandle];
            ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            _log.Debug($"Passive GFWL ETW watcher stopped: {ex.Message}");
        }
        finally
        {
            _isEtwActive = false;
            if (_etwTraceHandle != ulong.MaxValue)
            {
                try { CloseTrace(_etwTraceHandle); } catch { }
                _etwTraceHandle = ulong.MaxValue;
            }
            StopEtwSessionSafe();
            if (sessionNamePtr != IntPtr.Zero) Marshal.FreeHGlobal(sessionNamePtr);
            if (propsPtr != IntPtr.Zero) Marshal.FreeHGlobal(propsPtr);
            if (_isActive) RaiseStateChanged();
        }
    }

    private void OnEtwEventRecord(IntPtr eventRecordPtr)
    {
        if (eventRecordPtr == IntPtr.Zero || !_isActive)
            return;

        HashSet<uint> pids = _fable3Pids;
        if (pids.Count == 0)
            return;

        try
        {
            ushort eventId = unchecked((ushort)Marshal.ReadInt16(eventRecordPtr, 40));
            if (eventId != 42 && eventId != 43)
                return;

            ushort userDataLen = unchecked((ushort)Marshal.ReadInt16(eventRecordPtr, 86));
            IntPtr userDataPtr = Marshal.ReadIntPtr(eventRecordPtr, 96);
            if (userDataLen < 20 || userDataPtr == IntPtr.Zero)
                return;

            uint headerPid = unchecked((uint)Marshal.ReadInt32(eventRecordPtr, 12));
            uint payloadPid = unchecked((uint)Marshal.ReadInt32(userDataPtr, 0));

            if (!pids.Contains(headerPid) && !pids.Contains(payloadPid))
                return;

            uint daddr = unchecked((uint)Marshal.ReadInt32(userDataPtr, 8));
            uint saddr = unchecked((uint)Marshal.ReadInt32(userDataPtr, 12));

            TryRegisterCandidateIpv4(daddr);
            TryRegisterCandidateIpv4(saddr);
        }
        catch { }
    }

    private void TryRegisterCandidateIpv4(uint rawAddr)
    {
        if (rawAddr == 0 || rawAddr == 0xFFFFFFFFu) return;
        if (_localIpv4RawSet.Contains(rawAddr)) return;

        byte b0 = (byte)(rawAddr & 0xFF);
        byte b1 = (byte)((rawAddr >> 8) & 0xFF);
        byte b3 = (byte)((rawAddr >> 24) & 0xFF);

        if (b0 == 0 || b0 == 127 || b0 >= 224 || b3 == 255 || (b0 == 169 && b1 == 254))
            return;

        if (_candidateEndpoints.Count >= 24)
            return;

        string ipStr = new IPAddress(rawAddr).ToString();
        string epKey = $"{ipStr}:{_localPort}";
        bool isNew = !_candidateEndpoints.ContainsKey(epKey);
        _candidateEndpoints[epKey] = DateTime.UtcNow;

        if (isNew && !_peers.ContainsKey(ipStr))
            SendBeaconOrHello(new IPEndPoint(new IPAddress(rawAddr), _localPort));
    }

    private void StopEtwSessionSafe()
    {
        IntPtr propsPtr = IntPtr.Zero;
        try
        {
            int propsStructSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
            int totalSize = propsStructSize + 512;
            propsPtr = Marshal.AllocHGlobal(totalSize);
            ZeroMemory(propsPtr, totalSize);

            EVENT_TRACE_PROPERTIES props = new();
            props.Wnode.BufferSize = (uint)totalSize;
            props.LoggerNameOffset = (uint)propsStructSize;
            Marshal.StructureToPtr(props, propsPtr, fDeleteOld: false);

            ControlTraceW(_etwSessionHandle, EtwSessionName, propsPtr, EventTraceControlStop);
            _etwSessionHandle = 0;
        }
        catch { }
        finally
        {
            if (propsPtr != IntPtr.Zero) Marshal.FreeHGlobal(propsPtr);
        }
    }

    // =========================================================================
    // 7. AUTOMATIC UPNP IGD ROUTER PORT FORWARDING (UDP 27960 FOR ONLINE GFWL)
    // =========================================================================

    private async Task TryMapUpnpPortAsync(int port, CancellationToken ct)
    {
        try
        {
            string? localLanIp = GetPrimaryLanIpv4();
            if (string.IsNullOrEmpty(localLanIp))
                return;

            using UdpClient ssdp = new();
            ssdp.Client.ReceiveTimeout = 2000;
            byte[] req = Encoding.ASCII.GetBytes(
                "M-SEARCH * HTTP/1.1\r\n" +
                "HOST: 239.255.255.250:1900\r\n" +
                "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n" +
                "MAN: \"ssdp:discover\"\r\n" +
                "MX: 2\r\n\r\n");

            await ssdp.SendAsync(req, req.Length, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));

            using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(2500);
            UdpReceiveResult resp = await ssdp.ReceiveAsync(waitCts.Token);
            string respText = Encoding.ASCII.GetString(resp.Buffer);

            string? location = respText
                .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase))
                ?["LOCATION:".Length..].Trim();

            if (string.IsNullOrWhiteSpace(location) || !Uri.TryCreate(location, UriKind.Absolute, out Uri? descUri))
                return;

            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(4) };
            string xml = await http.GetStringAsync(descUri, ct);
            XDocument doc = XDocument.Parse(xml);

            string? serviceType = null;
            string? controlUrl = null;
            foreach (XElement svc in doc.Descendants().Where(e => e.Name.LocalName == "service"))
            {
                string st = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value?.Trim() ?? string.Empty;
                if (st.Contains("WANIPConnection", StringComparison.OrdinalIgnoreCase)
                    || st.Contains("WANPPPConnection", StringComparison.OrdinalIgnoreCase))
                {
                    serviceType = st;
                    controlUrl = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value?.Trim();
                    break;
                }
            }

            if (string.IsNullOrEmpty(serviceType) || string.IsNullOrEmpty(controlUrl))
                return;

            Uri fullControlUri = new(descUri, controlUrl);
            string soapBody =
                "<?xml version=\"1.0\"?>" +
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                "<s:Body>" +
                $"<u:AddPortMapping xmlns:u=\"{serviceType}\">" +
                "<NewRemoteHost></NewRemoteHost>" +
                $"<NewExternalPort>{port}</NewExternalPort>" +
                "<NewProtocol>UDP</NewProtocol>" +
                $"<NewInternalPort>{port}</NewInternalPort>" +
                $"<NewInternalClient>{localLanIp}</NewInternalClient>" +
                "<NewEnabled>1</NewEnabled>" +
                "<NewPortMappingDescription>FableFixer Auto Co-op Voice</NewPortMappingDescription>" +
                "<NewLeaseDuration>7200</NewLeaseDuration>" +
                "</u:AddPortMapping>" +
                "</s:Body></s:Envelope>";

            using HttpRequestMessage soapReq = new(HttpMethod.Post, fullControlUri)
            {
                Content = new StringContent(soapBody, Encoding.UTF8, "text/xml")
            };
            soapReq.Headers.TryAddWithoutValidation("SOAPAction", $"\"{serviceType}#AddPortMapping\"");

            using HttpResponseMessage soapResp = await http.SendAsync(soapReq, ct);
            if (soapResp.IsSuccessStatusCode)
            {
                _isUpnpMapped = true;
                _log.Success($"Auto UPnP mapped router UDP port {port} -> {localLanIp} for public GFWL Co-op Voice!");
                RaiseStateChanged();
            }
        }
        catch { }
    }

    // =========================================================================
    // 8. PACKET, NETWORK & AUDIO HELPERS
    // =========================================================================

    private byte[] BuildBeaconHelloPacket()
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(_localDisplayName);
        int nameLen = Math.Min(32, nameBytes.Length);
        byte[] buf = new byte[4 + 1 + 8 + 1 + nameLen];
        Buffer.BlockCopy(PacketMagic, 0, buf, 0, 4);
        buf[4] = PacketTypeBeaconHello;
        Buffer.BlockCopy(_sessionNonce, 0, buf, 5, 8);
        buf[13] = (byte)nameLen;
        Buffer.BlockCopy(nameBytes, 0, buf, 14, nameLen);
        return buf;
    }

    private byte[] BuildByePacket()
    {
        byte[] buf = new byte[13];
        Buffer.BlockCopy(PacketMagic, 0, buf, 0, 4);
        buf[4] = PacketTypeBye;
        Buffer.BlockCopy(_sessionNonce, 0, buf, 5, 8);
        return buf;
    }

    private void SendBeaconOrHello(IPEndPoint target)
    {
        try
        {
            if (_udpClient == null) return;
            byte[] pkt = BuildBeaconHelloPacket();
            _udpClient.Send(pkt, pkt.Length, target);
        }
        catch { }
    }

    private bool IsOwnSessionNonce(byte[] packet, int offset)
    {
        for (int i = 0; i < 8; i++)
        {
            if (packet[offset + i] != _sessionNonce[i])
                return false;
        }
        return true;
    }

    private bool IsLocalSelfAddress(IPAddress address)
    {
        IPAddress normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (IPAddress.IsLoopback(normalized))
            return true;

        if (normalized.AddressFamily == AddressFamily.InterNetwork)
        {
            uint raw = BitConverter.ToUInt32(normalized.GetAddressBytes(), 0);
            if (_localIpv4RawSet.Contains(raw))
                return true;
        }

        return false;
    }

    private static string ParseNameFromHello(byte[] packet, string fallback)
    {
        if (packet.Length < 15) return fallback;
        int len = Math.Min(packet[13], packet.Length - 14);
        if (len <= 0) return fallback;
        string parsed = Encoding.UTF8.GetString(packet, 14, len).Trim();
        return string.IsNullOrWhiteSpace(parsed) ? fallback : parsed;
    }

    private static void EnqueueCapped(ConcurrentQueue<short[]> queue, short[] frame, int maxFrames)
    {
        queue.Enqueue(frame);
        while (queue.Count > maxFrames && queue.TryDequeue(out _)) { }
    }

    private void PruneStalePeers(DateTime nowUtc)
    {
        DateTime expiry = nowUtc.AddSeconds(-14);
        bool changed = false;
        foreach (var kv in _peers)
        {
            if (kv.Value.LastSeenUtc < expiry)
            {
                if (_peers.TryRemove(kv.Key, out _))
                    changed = true;
            }
        }
        if (changed)
        {
            RaiseStateChanged();
            RaisePeersUpdated();
        }
    }

    private void RefreshLocalIpsAndFablePids(bool force = false)
    {
        DateTime now = DateTime.UtcNow;
        if (!force && (now - _lastPidRefreshUtc).TotalSeconds < 2.0)
            return;
        _lastPidRefreshUtc = now;

        try
        {
            HashSet<uint> pids = new();
            Process[] procs = Process.GetProcessesByName("Fable3");
            foreach (Process p in procs)
            {
                using (p)
                {
                    pids.Add(unchecked((uint)p.Id));
                }
            }
            _fable3Pids = pids;
        }
        catch { }

        try
        {
            HashSet<uint> ips = new();
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (UnicastIPAddressInformation uni in nic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily == AddressFamily.InterNetwork)
                        ips.Add(BitConverter.ToUInt32(uni.Address.GetAddressBytes(), 0));
                }
            }
            _localIpv4RawSet = ips;
        }
        catch { }
    }

    private static List<IPAddress> GetActiveSubnetBroadcastAddresses()
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<IPAddress> result = new();

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                foreach (UnicastIPAddressInformation uni in nic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] ip = uni.Address.GetAddressBytes();
                    if (ip[0] == 127 || (ip[0] == 169 && ip[1] == 254)) continue;

                    byte[] mask = (uni.IPv4Mask ?? IPAddress.Parse("255.255.255.0")).GetAddressBytes();
                    byte[] bcast = [(byte)(ip[0] | ~mask[0]), (byte)(ip[1] | ~mask[1]), (byte)(ip[2] | ~mask[2]), (byte)(ip[3] | ~mask[3])];
                    IPAddress addr = new(bcast);
                    if (seen.Add(addr.ToString())) result.Add(addr);
                }
            }
        }
        catch { }

        if (seen.Add("255.255.255.255")) result.Add(IPAddress.Broadcast);
        return result;
    }

    private static string? GetPrimaryLanIpv4()
    {
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                if (nic.Name.Contains("Radmin", StringComparison.OrdinalIgnoreCase) || nic.Description.Contains("VPN", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (UnicastIPAddressInformation uni in nic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] b = uni.Address.GetAddressBytes();
                    if ((b[0] == 192 && b[1] == 168) || b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31))
                        return uni.Address.ToString();
                }
            }
        }
        catch { }
        return null;
    }

    private static bool TryParseIpEndPoint(string text, int defaultPort, out IPEndPoint? ep)
    {
        ep = null;
        string[] parts = text.Split(':', 2);
        if (!IPAddress.TryParse(parts[0], out IPAddress? ip)) return false;
        int port = parts.Length == 2 && int.TryParse(parts[1], out int p) ? p : defaultPort;
        ep = new IPEndPoint(ip, port);
        return true;
    }

    private bool EvaluateShouldTransmit(int levelPercent, DateTime nowUtc, int pttTailMs, int gateTailMs)
    {
        if (_isMuted)
            return false;

        if ((VoiceTransmissionMode)_transmissionMode == VoiceTransmissionMode.PushToTalk)
        {
            int vk = GetVirtualKeyCode((VoicePttKey)_pttKey);
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
            {
                _gateHoldUntilUtc = nowUtc.AddMilliseconds(pttTailMs);
                return true;
            }
            return nowUtc < _gateHoldUntilUtc;
        }

        if (_noiseGatePercent <= 0 || levelPercent >= _noiseGatePercent)
        {
            _gateHoldUntilUtc = nowUtc.AddMilliseconds(gateTailMs);
            return true;
        }
        return nowUtc < _gateHoldUntilUtc;
    }

    private static int GetVirtualKeyCode(VoicePttKey key) => key switch
    {
        VoicePttKey.CapsLock => 0x14,
        VoicePttKey.LeftAlt => 0xA4,
        VoicePttKey.MouseXButton1 => 0x05,
        VoicePttKey.MouseXButton2 => 0x06,
        _ => 0x56
    };

    private static int ComputeLevelPercent(short[] pcm16k, int sampleCount)
    {
        if (sampleCount <= 0) return 0;

        double sumSq = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            double norm = pcm16k[i] / 32768.0;
            sumSq += norm * norm;
        }

        return Math.Clamp((int)(Math.Sqrt(sumSq / sampleCount) * 480.0), 0, 100);
    }

    private static void EnsureVoiceFirewallRule(int port)
    {
        try
        {
            GameDetectionAndSystemService.RunNetsh($"advfirewall firewall delete rule name=\"{DirectVoiceFirewallRuleName}\"");
            GameDetectionAndSystemService.RunNetsh(
                $"advfirewall firewall add rule name=\"{DirectVoiceFirewallRuleName}\" dir=in action=allow protocol=UDP localport={port} enable=yes profile=any");
        }
        catch { }
    }

    private void CleanupSessionResources()
    {
        uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();

        if (_hWaveIn != IntPtr.Zero)
        {
            try { waveInStop(_hWaveIn); } catch { }
            try { waveInReset(_hWaveIn); } catch { }
            if (_inBuffers != null)
            {
                foreach (PinnedWaveBuffer b in _inBuffers)
                {
                    try { waveInUnprepareHeader(_hWaveIn, b.HeaderPtr, hdrSize); } catch { }
                    b.Dispose();
                }
            }
            try { waveInClose(_hWaveIn); } catch { }
            _hWaveIn = IntPtr.Zero;
        }
        _inBuffers = null;

        if (_hWaveOut != IntPtr.Zero)
        {
            try { waveOutReset(_hWaveOut); } catch { }
            if (_outBuffers != null)
            {
                foreach (PinnedWaveBuffer b in _outBuffers)
                {
                    try { waveOutUnprepareHeader(_hWaveOut, b.HeaderPtr, hdrSize); } catch { }
                    b.Dispose();
                }
            }
            try { waveOutClose(_hWaveOut); } catch { }
            _hWaveOut = IntPtr.Zero;
        }
        _outBuffers = null;

        ReleaseAndRestoreCoreAudioTargets();

        try { _udpClient?.Dispose(); } catch { }
        _udpClient = null;
        _peers.Clear();
        _candidateEndpoints.Clear();

        try { _waveInEvent?.Dispose(); } catch { }
        _waveInEvent = null;
        try { _waveOutEvent?.Dispose(); } catch { }
        _waveOutEvent = null;
        try { _sessionCts?.Dispose(); } catch { }
        _sessionCts = null;

        _captureTask = null;
        _playbackTask = null;
        _builtInControlTask = null;
        _receiveTask = null;
        _discoveryTask = null;
        _etwTask = null;

        _isActive = false;
        _isAutoMode = false;
        _isBuiltInGameVoiceMode = false;
        _isMicTestMode = false;
        _isMuted = false;
        _isTransmitting = false;
        _isEtwActive = false;
        _isUpnpMapped = false;
        _gateHoldUntilUtc = DateTime.MinValue;
    }

    private void RaiseStateChanged() => SessionStateChanged?.Invoke(GetCurrentState());
    private void RaisePeersUpdated() => DiscoveredPeersUpdated?.Invoke(GetDiscoveredPeers());
    public void Dispose() => StopSession();

    // =========================================================================
    // 9. ITU-T G.711 MU-LAW CODEC
    // =========================================================================

    private static void EncodeMuLaw(short[] pcm16k, int sampleCount, byte[] dest, int destOffset)
    {
        for (int i = 0; i < sampleCount; i++)
            dest[destOffset + i] = LinearToMuLaw(pcm16k[i]);
    }

    private static short[] DecodeMuLawFrame(byte[] src, int offset, int sampleCount)
    {
        short[] pcm = new short[sampleCount];
        for (int i = 0; i < sampleCount; i++)
            pcm[i] = MuLawDecodeTable[src[offset + i]];
        return pcm;
    }

    private static byte LinearToMuLaw(short sample)
    {
        const int bias = 0x84;
        const int clip = 32635;
        int sign = (sample >> 8) & 0x80;
        int mag = sign != 0 ? -sample : sample;
        if (mag > clip) mag = clip;
        mag += bias;

        int exponent = 7;
        for (int expMask = 0x4000; (mag & expMask) == 0 && exponent > 0; exponent--, expMask >>= 1) { }
        int mantissa = (mag >> (exponent + 3)) & 0x0F;
        return (byte)~(sign | (exponent << 4) | mantissa);
    }

    private static short[] BuildMuLawDecodeTable()
    {
        short[] table = new short[256];
        for (int i = 0; i < 256; i++)
        {
            int mu = ~i & 0xFF;
            int sign = mu & 0x80;
            int exponent = (mu >> 4) & 0x07;
            int mantissa = mu & 0x0F;
            int t = ((mantissa << 3) + 0x84) << exponent;
            t -= 0x84;
            table[i] = (short)(sign != 0 ? -t : t);
        }
        return table;
    }

    private static void ZeroMemory(IntPtr ptr, int length)
    {
        byte[] zeros = new byte[length];
        Marshal.Copy(zeros, 0, ptr, length);
    }

    // =========================================================================
    // 10. WINDOWS CORE AUDIO COM INTEROP (EXACT VTABLE ORDER FOR X64)
    // =========================================================================

    private const uint DeviceStateActive = 0x00000001;
    private const uint ClsCtxAll = 0x00000017;
    private const uint StgmRead = 0x00000000;

    private static readonly PropertyKey PkeyDeviceFriendlyName = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14
    };

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptr;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float pfPeak);
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    // =========================================================================
    // 11. PINNED WINMM WAVEHDR & WIN32 / ETW INTEROP (EXACT X64 LAYOUTS)
    // =========================================================================

    private sealed class PinnedWaveBuffer : IDisposable
    {
        public byte[] Data { get; }
        public IntPtr HeaderPtr { get; private set; }
        private GCHandle _dataHandle;

        public PinnedWaveBuffer(int sizeBytes)
        {
            Data = new byte[sizeBytes];
            _dataHandle = GCHandle.Alloc(Data, GCHandleType.Pinned);
            HeaderPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEHDR>());

            WAVEHDR hdr = new()
            {
                lpData = _dataHandle.AddrOfPinnedObject(),
                dwBufferLength = (uint)sizeBytes
            };
            Marshal.StructureToPtr(hdr, HeaderPtr, fDeleteOld: false);
        }

        public void Dispose()
        {
            if (HeaderPtr != IntPtr.Zero) { Marshal.FreeHGlobal(HeaderPtr); HeaderPtr = IntPtr.Zero; }
            if (_dataHandle.IsAllocated) _dataHandle.Free();
        }
    }

    private const uint CallbackEventFlag = 0x00050000;
    private const uint WhdrDoneFlag = 0x00000001;
    private const uint WhdrInQueueFlag = 0x00000010;

    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint EventTraceControlStop = 1;
    private const uint EventControlCodeEnableProvider = 1;
    private const byte TraceLevelInformation = 4;
    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeEventRecord = 0x10000000;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallbackDelegate(IntPtr eventRecord);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    private struct EVENT_TRACE_LOGFILEW
    {
        [FieldOffset(0)] public IntPtr LogFileName;
        [FieldOffset(8)] public IntPtr LoggerName;
        [FieldOffset(28)] public uint ProcessTraceMode;
        [FieldOffset(424)] public IntPtr EventRecordCallback;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct WAVEINCAPSW
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct WAVEOUTCAPSW
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
        public uint dwSupport;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);

    [DllImport("winmm.dll")]
    private static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint waveInGetDevCapsW(IntPtr uDeviceID, out WAVEINCAPSW pwic, uint cbwic);

    [DllImport("winmm.dll")]
    private static extern uint waveOutGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint waveOutGetDevCapsW(IntPtr uDeviceID, out WAVEOUTCAPSW pwoc, uint cbwoc);

    [DllImport("winmm.dll")]
    private static extern uint waveInOpen(out IntPtr phwi, uint uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInStart(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInStop(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInReset(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInClose(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern uint waveOutClose(IntPtr hwo);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}