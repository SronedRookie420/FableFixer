using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace FableFixer;

/// <summary>
/// Isolated Win32 System Tray (Shell_NotifyIconW) controller paired with a dark-slate &amp; guild-gold
/// WPF Tray Menu Window. Uses its OWN dedicated hidden message-only HwndSource so MainWindow's HWND
/// and WPF message pump are NEVER hooked or disturbed!
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private const uint TrayIconId = 0xFA81;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmContextMenu = 0x007B;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NiifInfo = 0x00000001;
    private const uint MsgfltAllow = 1;
    private const int SwRestore = 9;
    private const int SwShow = 5;

    private readonly Window _ownerWindow;
    private HwndSource? _trayMessageSource;
    private Window? _activeMenuWindow;
    private IntPtr _trayHwnd = IntPtr.Zero;
    private IntPtr _hIcon = IntPtr.Zero;
    private bool _ownsIcon;
    private bool _isAdded;
    private uint _trayCallbackMsg;
    private uint _taskbarCreatedMsg;
    private string _currentTooltip = $"{AppMetadata.AppName} v{AppMetadata.Version}";

    public Func<(bool VoiceActive, bool IsMuted, bool IsPushToTalk, string ModeLabel, int PeerCount)>? QueryTrayMenuState { get; set; }
    public event Action? OpenRequested;
    public event Action? LaunchGameRequested;
    public event Action? ReapplyBorderlessRequested;
    public event Action? ToggleAutoVoiceRequested;
    public event Action? ToggleMuteRequested;
    public event Action? ToggleVoiceModeRequested;
    public event Action? QuitRequested;

    public SystemTrayService(Window ownerWindow)
    {
        _ownerWindow = ownerWindow;
    }

    /// <summary>
    /// Creates an isolated hidden message-only HwndSource strictly for tray notifications —
    /// MainWindow's own HWND is never hooked or passed to Shell_NotifyIconW.
    /// </summary>
    public void Initialize()
    {
        if (_isAdded)
            return;

        _trayCallbackMsg = RegisterWindowMessageW("FableFixer_TrayIcon_Callback_v21");
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        HwndSourceParameters parms = new("FableFixer_TrayMessageSink")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };

        _trayMessageSource = new HwndSource(parms);
        _trayHwnd = _trayMessageSource.Handle;
        _trayMessageSource.AddHook(TrayWndProc);

        // Allow non-elevated Explorer taskbar tray callbacks to reach elevated FableFixer cleanly (UIPI)
        try
        {
            if (_trayCallbackMsg != 0)
                ChangeWindowMessageFilterEx(_trayHwnd, _trayCallbackMsg, MsgfltAllow, IntPtr.Zero);
            if (_taskbarCreatedMsg != 0)
                ChangeWindowMessageFilterEx(_trayHwnd, _taskbarCreatedMsg, MsgfltAllow, IntPtr.Zero);
        }
        catch { }

        LoadTrayIconSafe();
        AddTrayIcon();
    }

    public void BringOwnerWindowToForeground()
    {
        try
        {
            IntPtr ownerHwnd = new WindowInteropHelper(_ownerWindow).Handle;
            if (ownerHwnd != IntPtr.Zero)
            {
                ShowWindow(ownerHwnd, IsIconic(ownerHwnd) ? SwRestore : SwShow);
                SetForegroundWindow(ownerHwnd);
            }
        }
        catch { }
    }

    public void UpdateTooltip(string tooltip)
    {
        if (string.IsNullOrWhiteSpace(tooltip))
            tooltip = $"{AppMetadata.AppName} v{AppMetadata.Version}";

        _currentTooltip = tooltip.Length > 126 ? tooltip[..126] : tooltip;

        if (!_isAdded || _trayHwnd == IntPtr.Zero)
            return;

        NOTIFYICONDATAW nid = CreateBaseData(NifTip);
        nid.szTip = _currentTooltip;
        Shell_NotifyIconW(NimModify, ref nid);
    }

    public void ShowBalloon(string title, string message)
    {
        if (!_isAdded || _trayHwnd == IntPtr.Zero)
            return;

        NOTIFYICONDATAW nid = CreateBaseData(NifInfo);
        nid.szInfoTitle = title.Length > 62 ? title[..62] : title;
        nid.szInfo = message.Length > 250 ? message[..250] : message;
        nid.dwInfoFlags = NiifInfo;
        Shell_NotifyIconW(NimModify, ref nid);
    }

    private void LoadTrayIconSafe()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                IntPtr extracted = ExtractIconW(IntPtr.Zero, exePath, 0);
                if (extracted != IntPtr.Zero && extracted != new IntPtr(1))
                {
                    _hIcon = extracted;
                    _ownsIcon = true;
                    return;
                }
            }
        }
        catch { }

        _hIcon = LoadIconW(IntPtr.Zero, new IntPtr(32512));
        _ownsIcon = false;
    }

    private void AddTrayIcon()
    {
        if (_trayHwnd == IntPtr.Zero || _trayCallbackMsg == 0)
            return;

        NOTIFYICONDATAW nid = CreateBaseData(NifMessage | NifIcon | NifTip);
        nid.uCallbackMessage = _trayCallbackMsg;
        nid.hIcon = _hIcon;
        nid.szTip = _currentTooltip;

        if (Shell_NotifyIconW(NimAdd, ref nid))
            _isAdded = true;
    }

    private NOTIFYICONDATAW CreateBaseData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _trayHwnd,
        uID = TrayIconId,
        uFlags = flags,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private IntPtr TrayWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        uint uMsg = unchecked((uint)msg);

        if (_taskbarCreatedMsg != 0 && uMsg == _taskbarCreatedMsg)
        {
            _isAdded = false;
            AddTrayIcon();
            return IntPtr.Zero;
        }

        if (_trayCallbackMsg != 0 && uMsg == _trayCallbackMsg)
        {
            uint mouseEvent = unchecked((uint)lParam.ToInt64()) & 0xFFFF;
            if (mouseEvent == WmLButtonUp || mouseEvent == WmLButtonDblClk)
            {
                _ownerWindow.Dispatcher.BeginInvoke(() =>
                {
                    CloseActiveMenu();
                    OpenRequested?.Invoke();
                });
                handled = true;
            }
            else if (mouseEvent == WmRButtonUp || mouseEvent == WmContextMenu)
            {
                GetCursorPos(out POINT pt);
                _ownerWindow.Dispatcher.BeginInvoke(() => ShowDarkWpfTrayMenu(pt.X, pt.Y));
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowDarkWpfTrayMenu(int cursorPxX, int cursorPxY)
    {
        CloseActiveMenu();

        var state = QueryTrayMenuState?.Invoke() ?? (false, false, true, "Official GFWL", 0);

        Window menuWin = new()
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Topmost = true,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual
        };

        Border outer = new()
        {
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x18, 0x23)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x8C, 0x6D, 0x2E)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6),
            MinWidth = 272
        };

        StackPanel stack = new();

        string voiceBadge = state.VoiceActive
            ? (state.IsMuted ? "Voice: MUTED" : state.PeerCount > 0 ? $"Voice: {state.PeerCount} Connected" : "Voice: Auto-Ready")
            : "Voice: Standby";

        Border header = new()
        {
            Background = new SolidColorBrush(Color.FromRgb(0x18, 0x21, 0x31)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 5)
        };
        StackPanel hdrStack = new();
        hdrStack.Children.Add(new TextBlock
        {
            Text = $"{AppMetadata.AppName} v{AppMetadata.Version}  •  {state.ModeLabel}",
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xB8, 0x4F))
        });
        hdrStack.Children.Add(new TextBlock
        {
            Text = voiceBadge,
            FontSize = 11,
            Foreground = state.VoiceActive
                ? (state.IsMuted
                    ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
                    : new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)))
                : new SolidColorBrush(Color.FromRgb(0x9F, 0xB0, 0xC7)),
            Margin = new Thickness(0, 1, 0, 0)
        });
        header.Child = hdrStack;
        stack.Children.Add(header);

        void RunAndClose(Action? act)
        {
            CloseActiveMenu();
            act?.Invoke();
        }

        stack.Children.Add(BuildMenuItem($"Open {AppMetadata.AppName}", isPrimary: true, isEnabled: true, () => RunAndClose(OpenRequested)));
        stack.Children.Add(BuildMenuItem("Launch Fable III", isPrimary: false, isEnabled: true, () => RunAndClose(LaunchGameRequested)));
        stack.Children.Add(BuildMenuItem("Re-Apply Borderless Fullscreen Now", isPrimary: false, isEnabled: true, () => RunAndClose(ReapplyBorderlessRequested)));
        stack.Children.Add(BuildDivider());

        string voiceLabel = state.VoiceActive ? "● Auto Co-op Voice: ON  (Click to Stop)" : "○ Auto Co-op Voice: OFF  (Click to Start)";
        stack.Children.Add(BuildMenuItem(voiceLabel, isPrimary: false, isEnabled: true, () => RunAndClose(ToggleAutoVoiceRequested)));

        string muteLabel = state.IsMuted ? "Microphone: MUTED  (Click to Unmute)" : "Mute Microphone";
        stack.Children.Add(BuildMenuItem(muteLabel, isPrimary: false, isEnabled: state.VoiceActive, () => RunAndClose(ToggleMuteRequested)));

        string modeLabel = state.IsPushToTalk ? "Voice Mode: Push-to-Talk  (Switch to Open Mic)" : "Voice Mode: Open Mic  (Switch to Push-to-Talk)";
        stack.Children.Add(BuildMenuItem(modeLabel, isPrimary: false, isEnabled: true, () => RunAndClose(ToggleVoiceModeRequested)));
        stack.Children.Add(BuildDivider());

        stack.Children.Add(BuildMenuItem($"Quit {AppMetadata.AppName}", isPrimary: false, isEnabled: true, () => RunAndClose(QuitRequested), isDanger: true));

        outer.Child = stack;
        menuWin.Content = outer;

        menuWin.Deactivated += (_, _) => CloseActiveMenu();
        menuWin.KeyDown += (_, ke) =>
        {
            if (ke.Key == System.Windows.Input.Key.Escape)
                CloseActiveMenu();
        };

        menuWin.Loaded += (_, _) =>
        {
            double dpiX = 1.0, dpiY = 1.0;
            PresentationSource? src = PresentationSource.FromVisual(menuWin);
            if (src?.CompositionTarget != null)
            {
                dpiX = src.CompositionTarget.TransformToDevice.M11;
                dpiY = src.CompositionTarget.TransformToDevice.M22;
            }

            double dipX = cursorPxX / dpiX;
            double dipY = cursorPxY / dpiY;
            Rect workArea = SystemParameters.WorkArea;

            double left = dipX - menuWin.ActualWidth + 16;
            double top = dipY - menuWin.ActualHeight - 8;

            if (left < workArea.Left + 6) left = workArea.Left + 6;
            if (left + menuWin.ActualWidth > workArea.Right - 6) left = workArea.Right - menuWin.ActualWidth - 6;
            if (top < workArea.Top + 6) top = dipY + 8;
            if (top + menuWin.ActualHeight > workArea.Bottom - 6) top = workArea.Bottom - menuWin.ActualHeight - 6;

            menuWin.Left = left;
            menuWin.Top = top;

            try
            {
                IntPtr menuHwnd = new WindowInteropHelper(menuWin).Handle;
                if (menuHwnd != IntPtr.Zero)
                    SetForegroundWindow(menuHwnd);
            }
            catch { }

            menuWin.Activate();
            menuWin.Focus();
        };

        _activeMenuWindow = menuWin;
        menuWin.Show();
    }

    private static Button BuildMenuItem(string text, bool isPrimary, bool isEnabled, Action onClick, bool isDanger = false)
    {
        SolidColorBrush normalBg = Brushes.Transparent;
        SolidColorBrush hoverBg = isDanger
            ? new SolidColorBrush(Color.FromRgb(0x45, 0x1A, 0x22))
            : new SolidColorBrush(Color.FromRgb(0x23, 0x2E, 0x42));
        SolidColorBrush textBrush = !isEnabled
            ? new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B))
            : isDanger
                ? new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5))
                : isPrimary
                    ? new SolidColorBrush(Color.FromRgb(0xF4, 0xCE, 0x72))
                    : new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));

        Border innerBd = new()
        {
            Background = normalBg,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 7, 10, 7),
            Child = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 12,
                FontWeight = isPrimary ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = textBrush
            }
        };

        Button btn = new()
        {
            Content = innerBd,
            IsEnabled = isEnabled,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Cursor = isEnabled ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow,
            Template = CreateFlatButtonTemplate()
        };

        if (isEnabled)
        {
            btn.MouseEnter += (_, _) => innerBd.Background = hoverBg;
            btn.MouseLeave += (_, _) => innerBd.Background = normalBg;
            btn.Click += (_, _) => onClick();
        }

        return btn;
    }

    private static ControlTemplate CreateFlatButtonTemplate()
    {
        ControlTemplate tpl = new(typeof(Button));
        FrameworkElementFactory cp = new(typeof(ContentPresenter));
        tpl.VisualTree = cp;
        return tpl;
    }

    private static Border BuildDivider() => new()
    {
        Height = 1,
        Background = new SolidColorBrush(Color.FromRgb(0x26, 0x31, 0x44)),
        Margin = new Thickness(6, 4, 6, 4)
    };

    private void CloseActiveMenu()
    {
        if (_activeMenuWindow != null)
        {
            Window w = _activeMenuWindow;
            _activeMenuWindow = null;
            try { w.Close(); } catch { }
        }
    }

    public void Dispose()
    {
        CloseActiveMenu();

        if (_isAdded && _trayHwnd != IntPtr.Zero)
        {
            NOTIFYICONDATAW nid = CreateBaseData(0);
            Shell_NotifyIconW(NimDelete, ref nid);
            _isAdded = false;
        }

        if (_trayMessageSource != null)
        {
            try { _trayMessageSource.RemoveHook(TrayWndProc); } catch { }
            try { _trayMessageSource.Dispose(); } catch { }
            _trayMessageSource = null;
            _trayHwnd = IntPtr.Zero;
        }

        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            try { DestroyIcon(_hIcon); } catch { }
            _hIcon = IntPtr.Zero;
            _ownsIcon = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr hInst, string lpszExeFileName, int nIconIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, IntPtr pChangeFilterStruct);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}