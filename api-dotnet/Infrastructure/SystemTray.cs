using System.Runtime.InteropServices;
using System.Text;

namespace CombatTelemetry.Infrastructure;

/// <summary>
/// Cross-platform system tray / menu bar icon (Windows Win32 Shell_NotifyIcon, Linux Ayatana/AppIndicator/GTK3,
/// macOS AppKit NSStatusBar). Gracefully turns into a no-op on headless environments or when --no-tray is passed.
/// </summary>
public static class SystemTray
{
    public sealed record Actions(Action OpenDashboard, Action OpenDataFolder, Action Quit);

    /// <summary>Starts the tray icon on a background thread (Windows and Linux). Returns null when unavailable.</summary>
    public static IDisposable? StartBackground(AppOptions options, Actions actions, ILogger logger)
    {
        if (!options.EnableTray)
        {
            return null;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WindowsTray.Start(actions, logger);
            }

            if (OperatingSystem.IsLinux())
            {
                return LinuxTray.Start(options.DataDir, actions, logger);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("System tray unavailable ({Message}); use the web UI to stop the app.", ex.Message);
        }

        return null;
    }

    /// <summary>
    /// Runs the macOS menu bar status item on thread 0 (required by AppKit). Returns true if the AppKit loop ran
    /// until shutdown; returns false on headless macOS or if AppKit could not initialize, so the caller can wait on
    /// the host shutdown token normally.
    /// </summary>
    public static bool TryRunMacOsMainLoop(AppOptions options, Actions actions, CancellationToken stoppingToken, ILogger logger)
    {
        if (!OperatingSystem.IsMacOS() || !options.EnableTray)
        {
            return false;
        }

        try
        {
            return MacOsTray.Run(actions, stoppingToken, logger);
        }
        catch (Exception ex)
        {
            logger.LogWarning("macOS menu bar icon unavailable ({Message}); use the web UI to stop the app.", ex.Message);
            return false;
        }
    }

    // ------------------------------------------------------------------ Windows (Win32 Shell_NotifyIconW)

    private sealed class WindowsTray : IDisposable
    {
        private const int WmApp = 0x8000;
        private const int WmTrayIcon = WmApp + 1;
        private const int WmClose = 0x0010;
        private const int WmDestroy = 0x0002;
        private const int WmNull = 0x0000;
        private const int WmLButtonUp = 0x0202;
        private const int WmLButtonDblClk = 0x0203;
        private const int WmRButtonUp = 0x0205;
        private const int WmContextMenu = 0x007B;

        private const uint NimAdd = 0x00000000;
        private const uint NimDelete = 0x00000002;
        private const uint NifMessage = 0x00000001;
        private const uint NifIcon = 0x00000002;
        private const uint NifTip = 0x00000004;

        private const uint MfString = 0x00000000;
        private const uint MfSeparator = 0x00000800;
        private const uint TpmReturnCmd = 0x0100;
        private const uint TpmRightButton = 0x0002;

        private const int CmdOpenDashboard = 1001;
        private const int CmdOpenDataDir = 1002;
        private const int CmdQuit = 1003;

        private readonly Actions _actions;
        private readonly ILogger _logger;
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly WndProcDelegate _wndProc;
        private IntPtr _hwnd;
        private IntPtr _hIcon;
        private uint _taskbarCreatedMsg;
        private bool _disposed;

        private WindowsTray(Actions actions, ILogger logger)
        {
            _actions = actions;
            _logger = logger;
            _wndProc = WndProc;
        }

        public static WindowsTray? Start(Actions actions, ILogger logger)
        {
            var tray = new WindowsTray(actions, logger);
            var thread = new Thread(tray.MessageLoop)
            {
                IsBackground = true,
                Name = "CombatTelemetry.WindowsTray",
            };
            if (OperatingSystem.IsWindows())
            {
                thread.SetApartmentState(ApartmentState.STA);
            }

            thread.Start();
            tray._ready.Wait(TimeSpan.FromSeconds(3));
            return tray._hwnd != IntPtr.Zero ? tray : null;
        }

        private void MessageLoop()
        {
            try
            {
                var hInstance = GetModuleHandleW(null);
                var className = "CombatTelemetryTrayWindow_" + Environment.ProcessId;
                _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

                var wc = new WndClassExW
                {
                    cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                    hInstance = hInstance,
                    lpszClassName = className,
                };
                if (RegisterClassExW(ref wc) == 0)
                {
                    return;
                }

                _hwnd = CreateWindowExW(0, className, "Combat Telemetry", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
                if (_hwnd == IntPtr.Zero)
                {
                    return;
                }

                var png = TrayIconArt.RenderPng(32);
                _hIcon = CreateIconFromResourceEx(png, (uint)png.Length, true, 0x00030000, 32, 32, 0);
                AddTrayIcon();
                _ready.Set();

                while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Windows tray loop exited: {Message}", ex.Message);
            }
            finally
            {
                RemoveTrayIcon();
                if (_hIcon != IntPtr.Zero)
                {
                    DestroyIcon(_hIcon);
                    _hIcon = IntPtr.Zero;
                }

                _ready.Set();
            }
        }

        private void AddTrayIcon()
        {
            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            var nid = new NotifyIconDataW
            {
                cbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NifMessage | NifIcon | NifTip,
                uCallbackMessage = WmTrayIcon,
                hIcon = _hIcon,
                szTip = "Combat Telemetry",
            };
            Shell_NotifyIconW(NimAdd, ref nid);
        }

        private void RemoveTrayIcon()
        {
            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            var nid = new NotifyIconDataW
            {
                cbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
                hWnd = _hwnd,
                uID = 1,
            };
            Shell_NotifyIconW(NimDelete, ref nid);
        }

        private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
            {
                AddTrayIcon();
                return IntPtr.Zero;
            }

            if (msg == WmTrayIcon)
            {
                var evt = (int)(lParam.ToInt64() & 0xFFFF);
                if (evt is WmLButtonUp or WmLButtonDblClk)
                {
                    _actions.OpenDashboard();
                }
                else if (evt is WmRButtonUp or WmContextMenu)
                {
                    ShowContextMenu(hwnd);
                }

                return IntPtr.Zero;
            }

            if (msg == WmDestroy)
            {
                PostQuitMessage(0);
                return IntPtr.Zero;
            }

            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        private void ShowContextMenu(IntPtr hwnd)
        {
            var menu = CreatePopupMenu();
            if (menu == IntPtr.Zero)
            {
                return;
            }

            try
            {
                AppendMenuW(menu, MfString, CmdOpenDashboard, "Open dashboard");
                AppendMenuW(menu, MfString, CmdOpenDataDir, "Open data folder");
                AppendMenuW(menu, MfSeparator, 0, null);
                AppendMenuW(menu, MfString, CmdQuit, "Quit Combat Telemetry");

                GetCursorPos(out var pt);
                SetForegroundWindow(hwnd);
                var cmd = TrackPopupMenu(menu, TpmReturnCmd | TpmRightButton, pt.X, pt.Y, 0, hwnd, IntPtr.Zero);
                PostMessageW(hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);

                switch (cmd)
                {
                    case CmdOpenDashboard:
                        _actions.OpenDashboard();
                        break;
                    case CmdOpenDataDir:
                        _actions.OpenDataFolder();
                        break;
                    case CmdQuit:
                        _actions.Quit();
                        break;
                }
            }
            finally
            {
                DestroyMenu(menu);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_hwnd != IntPtr.Zero)
            {
                PostMessageW(_hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WndClassExW
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NotifyIconDataW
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

        [StructLayout(LayoutKind.Sequential)]
        private struct Point { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Msg { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public Point pt; }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessageW(string lpString);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int GetMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref Msg lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessageW(ref Msg lpMsg);

        [DllImport("user32.dll")]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

        [DllImport("user32.dll")]
        private static extern bool DestroyMenu(IntPtr hMenu);

        [DllImport("user32.dll")]
        private static extern int TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr CreateIconFromResourceEx(byte[] presbits, uint dwResSize, bool fIcon, uint dwVer, int cxDesired, int cyDesired, uint flags);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconDataW lpData);
    }

    // ------------------------------------------------------------------ Linux (Ayatana/AppIndicator3 or GTK3)

    private sealed class LinuxTray : IDisposable
    {
        private readonly string _dataDir;
        private readonly Actions _actions;
        private readonly ILogger _logger;
        private readonly List<Delegate> _pinnedCallbacks = [];
        private nint _gtkLib;
        private nint _glibLib;
        private nint _gobjectLib;
        private nint _indicatorLib;
        private GIdleAddDelegate? _idleAdd;
        private GtkMainQuitDelegate? _mainQuit;
        private volatile bool _running;
        private bool _disposed;

        private LinuxTray(string dataDir, Actions actions, ILogger logger)
        {
            _dataDir = dataDir;
            _actions = actions;
            _logger = logger;
        }

        public static LinuxTray? Start(string dataDir, Actions actions, ILogger logger)
        {
            // Headless servers / SSH sessions without GUI have neither DISPLAY nor WAYLAND_DISPLAY.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
                && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            {
                return null;
            }

            if (!NativeLibrary.TryLoad("libgtk-3.so.0", out var gtkLib))
            {
                return null;
            }

            if (!NativeLibrary.TryLoad("libglib-2.0.so.0", out var glibLib)
                || !NativeLibrary.TryLoad("libgobject-2.0.so.0", out var gobjectLib))
            {
                return null;
            }

            NativeLibrary.TryLoad("libayatana-appindicator3.so.1", out var indicatorLib);
            if (indicatorLib == 0)
            {
                NativeLibrary.TryLoad("libappindicator3.so.1", out indicatorLib);
            }

            var tray = new LinuxTray(dataDir, actions, logger)
            {
                _gtkLib = gtkLib,
                _glibLib = glibLib,
                _gobjectLib = gobjectLib,
                _indicatorLib = indicatorLib,
            };

            var thread = new Thread(tray.RunLoop)
            {
                IsBackground = true,
                Name = "CombatTelemetry.LinuxTray",
            };
            thread.Start();
            return tray;
        }

        private void RunLoop()
        {
            try
            {
                var gtkInitCheck = GetFn<GtkInitCheckDelegate>(_gtkLib, "gtk_init_check");
                var gtkMain = GetFn<GtkMainDelegate>(_gtkLib, "gtk_main");
                _mainQuit = GetFn<GtkMainQuitDelegate>(_gtkLib, "gtk_main_quit");
                _idleAdd = GetFn<GIdleAddDelegate>(_glibLib, "g_idle_add");

                var argc = 0;
                var argv = IntPtr.Zero;
                if (gtkInitCheck(ref argc, ref argv) == 0)
                {
                    return;
                }

                // Write the tray icon PNG into DataDir so AppIndicator / GTK can load it by path.
                var iconPath = Path.Combine(_dataDir, "combat-telemetry-tray.png");
                File.WriteAllBytes(iconPath, TrayIconArt.RenderPng(32));

                var menu = BuildMenu();
                nint indicator = 0;
                nint statusIcon = 0;

                if (_indicatorLib != 0)
                {
                    var appIndNew = GetFn<AppIndicatorNewDelegate>(_indicatorLib, "app_indicator_new");
                    var appIndSetThemePath = GetFn<AppIndicatorSetStringDelegate>(_indicatorLib, "app_indicator_set_icon_theme_path");
                    var appIndSetIconFull = GetFn<AppIndicatorSetIconFullDelegate>(_indicatorLib, "app_indicator_set_icon_full");
                    var appIndSetStatus = GetFn<AppIndicatorSetStatusDelegate>(_indicatorLib, "app_indicator_set_status");
                    var appIndSetMenu = GetFn<AppIndicatorSetMenuDelegate>(_indicatorLib, "app_indicator_set_menu");
                    var appIndSetTitle = GetFn<AppIndicatorSetStringDelegate>(_indicatorLib, "app_indicator_set_title");

                    // Category 0 = ApplicationStatus, Status 1 = Active.
                    indicator = appIndNew("combat-telemetry", "combat-telemetry-tray", 0);
                    appIndSetThemePath(indicator, _dataDir);
                    appIndSetIconFull(indicator, "combat-telemetry-tray", "Combat Telemetry");
                    appIndSetTitle(indicator, "Combat Telemetry");
                    appIndSetMenu(indicator, menu);
                    appIndSetStatus(indicator, 1);
                }
                else
                {
                    var newFromFile = GetFn<GtkStatusIconNewFromFileDelegate>(_gtkLib, "gtk_status_icon_new_from_file");
                    var setTooltip = GetFn<GtkStatusIconSetTooltipDelegate>(_gtkLib, "gtk_status_icon_set_tooltip_text");
                    var menuPopupAtPointer = GetFn<GtkMenuPopupAtPointerDelegate>(_gtkLib, "gtk_menu_popup_at_pointer");

                    statusIcon = newFromFile(iconPath);
                    setTooltip(statusIcon, "Combat Telemetry");

                    GCallbackDelegate onActivate = (_, _) => _actions.OpenDashboard();
                    GPopupMenuDelegate onPopup = (_, _, _, _) => menuPopupAtPointer(menu, IntPtr.Zero);
                    ConnectSignal(statusIcon, "activate", onActivate);
                    ConnectSignal(statusIcon, "popup-menu", onPopup);
                }

                _running = true;
                gtkMain();
                _running = false;
                GC.KeepAlive(indicator);
                GC.KeepAlive(statusIcon);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Linux system tray stopped: {Message}", ex.Message);
            }
        }

        private nint BuildMenu()
        {
            var menuNew = GetFn<GtkWidgetNewDelegate>(_gtkLib, "gtk_menu_new");
            var itemNew = GetFn<GtkMenuItemNewWithLabelDelegate>(_gtkLib, "gtk_menu_item_new_with_label");
            var sepNew = GetFn<GtkWidgetNewDelegate>(_gtkLib, "gtk_separator_menu_item_new");
            var shellAppend = GetFn<GtkMenuShellAppendDelegate>(_gtkLib, "gtk_menu_shell_append");
            var showAll = GetFn<GtkWidgetVoidDelegate>(_gtkLib, "gtk_widget_show_all");

            var menu = menuNew();

            void AddItem(string label, Action onClick)
            {
                var item = itemNew(label);
                GCallbackDelegate cb = (_, _) => onClick();
                ConnectSignal(item, "activate", cb);
                shellAppend(menu, item);
            }

            AddItem("Open dashboard", _actions.OpenDashboard);
            AddItem("Open data folder", _actions.OpenDataFolder);
            shellAppend(menu, sepNew());
            AddItem("Quit Combat Telemetry", _actions.Quit);
            showAll(menu);
            return menu;
        }

        private void ConnectSignal(nint instance, string signal, Delegate callback)
        {
            _pinnedCallbacks.Add(callback);
            var connectData = GetFn<GSignalConnectDataDelegate>(_gobjectLib, "g_signal_connect_data");
            connectData(instance, signal, Marshal.GetFunctionPointerForDelegate(callback), IntPtr.Zero, IntPtr.Zero, 0);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_running && _idleAdd is not null && _mainQuit is not null)
            {
                GSourceFuncDelegate quit = _ =>
                {
                    _mainQuit();
                    return 0; // G_SOURCE_REMOVE
                };
                _pinnedCallbacks.Add(quit);
                _idleAdd(Marshal.GetFunctionPointerForDelegate(quit), IntPtr.Zero);
            }
        }

        private static T GetFn<T>(nint lib, string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(lib, name));

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int GtkInitCheckDelegate(ref int argc, ref IntPtr argv);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GtkMainDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GtkMainQuitDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint GtkWidgetNewDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint GtkMenuItemNewWithLabelDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string label);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GtkMenuShellAppendDelegate(nint menuShell, nint child);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GtkWidgetVoidDelegate(nint widget);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint GtkStatusIconNewFromFileDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string filename);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GtkStatusIconSetTooltipDelegate(nint statusIcon, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GtkMenuPopupAtPointerDelegate(nint menu, IntPtr triggerEvent);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint AppIndicatorNewDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string id, [MarshalAs(UnmanagedType.LPUTF8Str)] string iconName, int category);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void AppIndicatorSetStringDelegate(nint indicator, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void AppIndicatorSetIconFullDelegate(nint indicator, [MarshalAs(UnmanagedType.LPUTF8Str)] string iconName, [MarshalAs(UnmanagedType.LPUTF8Str)] string iconDesc);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void AppIndicatorSetStatusDelegate(nint indicator, int status);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void AppIndicatorSetMenuDelegate(nint indicator, nint menu);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong GSignalConnectDataDelegate(nint instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string detailedSignal, IntPtr cHandler, IntPtr data, IntPtr destroyData, int connectFlags);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint GIdleAddDelegate(IntPtr function, IntPtr data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GCallbackDelegate(nint instance, IntPtr userData);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GPopupMenuDelegate(nint statusIcon, uint button, uint activateTime, IntPtr userData);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int GSourceFuncDelegate(IntPtr userData);
    }

    // ------------------------------------------------------------------ macOS (AppKit NSStatusBar on main thread)

    private static class MacOsTray
    {
        private static Actions? _actions;
        private static readonly List<Delegate> Pinned = [];

        public static bool Run(Actions actions, CancellationToken stoppingToken, ILogger logger)
        {
            // Ensure AppKit and Objective-C runtime are loadable (fails cleanly in headless/minimal environments).
            if (!NativeLibrary.TryLoad("/System/Library/Frameworks/AppKit.framework/AppKit", out _)
                || !NativeLibrary.TryLoad("/usr/lib/libobjc.A.dylib", out _)
                || !NativeLibrary.TryLoad("/usr/lib/libSystem.B.dylib", out var libSystem))
            {
                return false;
            }

            _actions = actions;

            var nsAppCls = objc_getClass("NSApplication");
            var nsApp = objc_msgSend_IntPtr(nsAppCls, sel_registerName("sharedApplication"));
            if (nsApp == IntPtr.Zero)
            {
                return false;
            }

            // NSApplicationActivationPolicyAccessory (1): menu bar icon without an extra Dock icon.
            objc_msgSend_Void_NInt(nsApp, sel_registerName("setActivationPolicy:"), 1);

            var statusBarCls = objc_getClass("NSStatusBar");
            var statusBar = objc_msgSend_IntPtr(statusBarCls, sel_registerName("systemStatusBar"));
            // NSVariableStatusItemLength = -1.0
            var statusItem = objc_msgSend_IntPtr_Double(statusBar, sel_registerName("statusItemWithLength:"), -1.0);
            if (statusItem == IntPtr.Zero)
            {
                return false;
            }

            var button = objc_msgSend_IntPtr(statusItem, sel_registerName("button"));
            if (button != IntPtr.Zero)
            {
                var png = TrayIconArt.RenderPng(18);
                var dataCls = objc_getClass("NSData");
                var handle = GCHandle.Alloc(png, GCHandleType.Pinned);
                try
                {
                    var nsData = objc_msgSend_IntPtr_IntPtr_NUInt(
                        dataCls,
                        sel_registerName("dataWithBytes:length:"),
                        handle.AddrOfPinnedObject(),
                        (nuint)png.Length);
                    var imgAlloc = objc_msgSend_IntPtr(objc_getClass("NSImage"), sel_registerName("alloc"));
                    var image = objc_msgSend_IntPtr_IntPtr(imgAlloc, sel_registerName("initWithData:"), nsData);
                    objc_msgSend_Void_IntPtr(button, sel_registerName("setImage:"), image);
                }
                finally
                {
                    handle.Free();
                }

                objc_msgSend_Void_IntPtr(button, sel_registerName("setToolTip:"), NsString("Combat Telemetry"));
            }

            var target = CreateMenuTarget();
            var menuAlloc = objc_msgSend_IntPtr(objc_getClass("NSMenu"), sel_registerName("alloc"));
            var menu = objc_msgSend_IntPtr(menuAlloc, sel_registerName("init"));

            AddMenuItem(menu, "Open dashboard", "openDashboard:", target);
            AddMenuItem(menu, "Open data folder", "openDataFolder:", target);
            var sep = objc_msgSend_IntPtr(objc_getClass("NSMenuItem"), sel_registerName("separatorItem"));
            objc_msgSend_Void_IntPtr(menu, sel_registerName("addItem:"), sep);
            AddMenuItem(menu, "Quit Combat Telemetry", "quitApp:", target);

            objc_msgSend_Void_IntPtr(statusItem, sel_registerName("setMenu:"), menu);

            // When ASP.NET Core stops (web UI shutdown or SIGINT/SIGTERM), stop [NSApp run] on the main queue.
            var mainQueue = NativeLibrary.GetExport(libSystem, "_dispatch_main_q");
            DispatchWorkDelegate stopOnMain = _ =>
            {
                objc_msgSend_Void_IntPtr(nsApp, sel_registerName("stop:"), IntPtr.Zero);
                // Post a no-op application-defined event so [NSApp run] wakes up immediately.
                var eventCls = objc_getClass("NSEvent");
                var dummy = objc_msgSend_IntPtr_NSEvent(
                    eventCls,
                    sel_registerName("otherEventWithType:location:modifierFlags:timestamp:windowNumber:context:subtype:data1:data2:"),
                    15, 0, 0, 0, 0, 0, IntPtr.Zero, 0, 0, 0);
                if (dummy != IntPtr.Zero)
                {
                    objc_msgSend_Void_IntPtr_Bool(nsApp, sel_registerName("postEvent:atStart:"), dummy, 1);
                }
            };
            Pinned.Add(stopOnMain);
            var stopFnPtr = Marshal.GetFunctionPointerForDelegate(stopOnMain);

            using var reg = stoppingToken.Register(() => dispatch_async_f(mainQueue, IntPtr.Zero, stopFnPtr));

            logger.LogDebug("macOS menu bar icon active.");
            objc_msgSend_Void(nsApp, sel_registerName("run"));
            return true;
        }

        private static void AddMenuItem(IntPtr menu, string title, string selectorName, IntPtr target)
        {
            var alloc = objc_msgSend_IntPtr(objc_getClass("NSMenuItem"), sel_registerName("alloc"));
            var item = objc_msgSend_IntPtr_3(
                alloc,
                sel_registerName("initWithTitle:action:keyEquivalent:"),
                NsString(title),
                sel_registerName(selectorName),
                NsString(string.Empty));
            objc_msgSend_Void_IntPtr(item, sel_registerName("setTarget:"), target);
            objc_msgSend_Void_IntPtr(menu, sel_registerName("addItem:"), item);
        }

        private static IntPtr CreateMenuTarget()
        {
            var superCls = objc_getClass("NSObject");
            var cls = objc_allocateClassPair(superCls, "CombatTelemetryTrayTarget", 0);

            ObjcActionDelegate openDashboard = (_, _, _) => _actions?.OpenDashboard();
            ObjcActionDelegate openDataFolder = (_, _, _) => _actions?.OpenDataFolder();
            ObjcActionDelegate quitApp = (_, _, _) => _actions?.Quit();
            Pinned.Add(openDashboard);
            Pinned.Add(openDataFolder);
            Pinned.Add(quitApp);

            class_addMethod(cls, sel_registerName("openDashboard:"), Marshal.GetFunctionPointerForDelegate(openDashboard), "v@:@");
            class_addMethod(cls, sel_registerName("openDataFolder:"), Marshal.GetFunctionPointerForDelegate(openDataFolder), "v@:@");
            class_addMethod(cls, sel_registerName("quitApp:"), Marshal.GetFunctionPointerForDelegate(quitApp), "v@:@");
            objc_registerClassPair(cls);

            var alloc = objc_msgSend_IntPtr(cls, sel_registerName("alloc"));
            return objc_msgSend_IntPtr(alloc, sel_registerName("init"));
        }

        private static IntPtr NsString(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value + '\0');
            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                return objc_msgSend_IntPtr_IntPtr(
                    objc_getClass("NSString"),
                    sel_registerName("stringWithUTF8String:"),
                    handle.AddrOfPinnedObject());
            }
            finally
            {
                handle.Free();
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ObjcActionDelegate(IntPtr self, IntPtr cmd, IntPtr sender);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void DispatchWorkDelegate(IntPtr context);

        [DllImport("/usr/lib/libobjc.A.dylib", CharSet = CharSet.Ansi)]
        private static extern IntPtr objc_getClass(string name);

        [DllImport("/usr/lib/libobjc.A.dylib", CharSet = CharSet.Ansi)]
        private static extern IntPtr sel_registerName(string name);

        [DllImport("/usr/lib/libobjc.A.dylib", CharSet = CharSet.Ansi)]
        private static extern IntPtr objc_allocateClassPair(IntPtr superclass, string name, nuint extraBytes);

        [DllImport("/usr/lib/libobjc.A.dylib", CharSet = CharSet.Ansi)]
        private static extern bool class_addMethod(IntPtr cls, IntPtr name, IntPtr imp, string types);

        [DllImport("/usr/lib/libobjc.A.dylib")]
        private static extern void objc_registerClassPair(IntPtr cls);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_IntPtr(IntPtr receiver, IntPtr selector);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern void objc_msgSend_Void(IntPtr receiver, IntPtr selector);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern void objc_msgSend_Void_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern void objc_msgSend_Void_IntPtr_Bool(IntPtr receiver, IntPtr selector, IntPtr arg1, byte arg2);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern void objc_msgSend_Void_NInt(IntPtr receiver, IntPtr selector, nint arg1);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_IntPtr_Double(IntPtr receiver, IntPtr selector, double arg1);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_IntPtr_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_IntPtr_IntPtr_NUInt(IntPtr receiver, IntPtr selector, IntPtr arg1, nuint arg2);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_IntPtr_3(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2, IntPtr arg3);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern IntPtr objc_msgSend_IntPtr_NSEvent(IntPtr receiver, IntPtr selector, nuint type, double x, double y, nuint flags, double timestamp, nint windowNumber, IntPtr context, short subtype, nint data1, nint data2);

        [DllImport("/usr/lib/libSystem.B.dylib")]
        private static extern void dispatch_async_f(IntPtr queue, IntPtr context, IntPtr work);
    }
}
