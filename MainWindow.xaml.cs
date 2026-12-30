#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using LocalMediaBrowser.Core.Bookmarks;
using LocalMediaBrowser.Core.Configuration;
using LocalMediaBrowser.Core.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace LocalMediaBrowser
{
    public partial class MainWindow : Window
    {
        private const int WM_GETMINMAXINFO = 0x0024;
        private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
        private const uint SWP_NOOWNERZORDER = 0x0200;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private static readonly IntPtr HWND_TOP = IntPtr.Zero;

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Point
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
            public int Width => Right - Left;
            public int Height => Bottom - Top;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public Win32Point ptReserved;
            public Win32Point ptMaxSize;
            public Win32Point ptMaxPosition;
            public Win32Point ptMinTrackSize;
            public Win32Point ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFO
        {
            public int cbSize;
            public Win32Rect rcMonitor;
            public Win32Rect rcWork;
            public uint dwFlags;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(IntPtr hwnd, out Win32Rect lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Win32Point lpPoint);

        private sealed class SavedFullscreenWindowState
        {
            public WindowState WindowState { get; init; }
            public WindowStyle WindowStyle { get; init; }
            public ResizeMode ResizeMode { get; init; }
            public Rect RestoreBoundsDip { get; init; }
            public Win32Rect Win32Bounds { get; init; }
            public bool HasWin32Bounds { get; init; }
            public CornerRadius ChromeCornerRadius { get; init; }
            public Thickness ChromeResizeBorder { get; init; }
            public Thickness ChromeGlassFrame { get; init; }
            public bool WasVerticalSidebarVisible { get; init; }
        }

        private HwndSource? _hwndSource;
        private bool _isHtml5VideoFullscreen;
        private int _fullscreenOwnerTabId = -1;
        private SavedFullscreenWindowState? _savedPreFullscreenState;

        private bool _pendingMaximizedTearOff;
        private Point _tearOffStartDip;

        private readonly bool _isPrivateWindow;

        // ==================== TRẠNG THÁI TRÌNH DUYỆT ====================
        private readonly ObservableCollection<BrowserTabItem> _openTabs = new();
        private readonly ObservableCollection<BrowserTabItem> _recentlyClosedTabs = new();
        private readonly List<string> _browsingHistory = new();
        private int _nextTabId = 1;
        private int _currentTabId = 1;

        private readonly Dictionary<int, ObservableCollection<DetectedMediaItem>> _tabMediaMap = new();
        private readonly Dictionary<int, HashSet<string>> _tabDeduplicationSet = new();

        private bool _adblockEnabled = true;
        private long _adsBlockedCount = 0;

        private static readonly Regex SchemeRegex = new(@"^[a-z][a-z0-9+.\-]*://", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex LocalHostRegex = new(@"^(localhost|\d{1,3}(\.\d{1,3}){3})(:\d+)?([/?#].*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Trạng thái điều hướng / adblock / media / sleeping tabs nằm trong MainWindow.Tabs.cs.
        private readonly DatabaseManager _dbManager;
        private readonly MediaProcessor _mediaProcessor;
        private readonly HlsAndMultiThreadDownloader _downloader;

        private CancellationTokenSource? _activeDownloadCts;
        private DownloadTaskRecord? _activeTask;
        private bool _isDownloadingActive;
        private bool _isPaused;
        private double _currentDownloadPercent;

        public MainWindow() : this(false) { }

        public MainWindow(bool isPrivate)
        {
            _isPrivateWindow = isPrivate;
            InitializeComponent();

            if (_isPrivateWindow) Title = "Aurelius — Riêng tư";

            _dbManager = new DatabaseManager();
            _mediaProcessor = new MediaProcessor();
            _downloader = new HlsAndMultiThreadDownloader(_dbManager, _mediaProcessor);

            HorizontalTabsControl.ItemsSource = _openTabs;
            VerticalTabsControl.ItemsSource = _openTabs;
            LstOpenTabsSearch.ItemsSource = _openTabs;
            LstClosedTabsSearch.ItemsSource = _recentlyClosedTabs;
            WireBookmarksSystemUI();

            AdBlockEngine.Instance.FiltersReloaded += OnAdblockFiltersReloaded;
            ThemeManager.ThemeChanged += OnAppThemeChanged;

            GlassManager.Instance.Attach(this, NewTabXamlRoot, Resources);
            InitializeMotionSystem();
            ApplyThemeToWindowChromeAndControls(ThemeManager.CurrentTheme);
            CreateNewTab(AureliusPaths.NewTabUri, switchToTab: true);

            SourceInitialized += MainWindow_SourceInitialized;
            Loaded += MainWindow_Loaded;
            ContentRendered += MainWindow_ContentRendered;
            Activated += (_, _) => GlassManager.Instance.ActivateWindow(this, ActiveBackdropElement, Resources);
            StateChanged += (_, _) =>
            {
                UpdateWindowChromeForCurrentState();
                HandleWindowMinimizedStateChanged();
            };
            Closed += (_, _) =>
            {
                if (_hwndSource != null)
                {
                    _hwndSource.RemoveHook(WindowProc);
                    _hwndSource = null;
                }
                ThemeManager.ThemeChanged -= OnAppThemeChanged;
                AdBlockEngine.Instance.FiltersReloaded -= OnAdblockFiltersReloaded;
                UnwireBookmarksSystemUI();
                _toastCts?.Cancel();
                _motion.Dispose();
                DisposeAllWebViews();
            };
            SizeChanged += (_, _) => ScheduleActiveTabGeometryUpdate();
            PreviewKeyDown += Window_PreviewKeyDown;
            PreviewMouseDown += Window_PreviewMouseDown;
        }

        private int _postRenderInitStarted;

        private void MainWindow_ContentRendered(object? sender, EventArgs e)
        {
            StartupPerfLogger.MarkMainWindowFirstFrameRendered();
            StartDeferredPostRenderInitialization();
        }

        /// <summary>
        /// Defers all non-essential disk, SQLite, filter-parsing, HLSL shader cache, and background timer
        /// initialization until AFTER <see cref="MainWindow"/>'s first frame has been displayed.
        /// </summary>
        private void StartDeferredPostRenderInitialization()
        {
            if (Interlocked.Exchange(ref _postRenderInitStarted, 1) != 0) return;

            GlassManager.Instance.StartDeferredHardwareProbe();
            AdBlockEngine.Instance.StartBackgroundLoad(_dbManager);
            LocalMediaBrowser.Core.Content.CleanViewService.Instance.StartBackgroundLoad(OnCleanViewDomainsLoaded);

            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                StartBackgroundTabMaintenanceTimer();
                _ = LoadCustomNtpBackgroundAsync();
                _ = InitializeBrowserAndDatabaseAsync();

                string? benchUrl = Environment.GetEnvironmentVariable("AURELIUS_PERF_AUTONAV_URL");
                if (!string.IsNullOrWhiteSpace(benchUrl))
                {
                    CreateNewTab(AureliusPaths.NewTabUri, switchToTab: true);
                    NavigateToTarget(benchUrl);
                }
            }));
        }

        private void OnAdblockFiltersReloaded()
        {
            Dispatcher.BeginInvoke(async () =>
            {
                try { await ApplyCosmeticShieldAsync(); } catch { }
            });
        }


        // Giao tiếp nhẹ qua postMessage (không dùng AddHostObjectToScript):
        // - 'bn-scroll' báo GlassManager lấy mẫu lại độ sáng nền khi cuộn.
        // - '{"type":"bn-click","valid":...}' xác thực cú nhấp chuột có xuất phát từ thẻ <a>/<button> hợp lệ hay vùng clickjack.
        // - '{"type":"bn-activity","busy":...}' báo có upload tệp / kết nối WebRTC để loại trừ khỏi TrySuspendAsync.
        private const string GlassScrollProbe = """
            (() => {
              let pending = false;
              const post = (msg) => { try { window.chrome?.webview?.postMessage(msg); } catch (_) {} };
              const ping = () => {
                if (pending) return;
                pending = true;
                requestAnimationFrame(() => { pending = false; post('bn-scroll'); });
              };
              addEventListener('scroll', ping, { passive: true, capture: true });
              addEventListener('resize', ping, { passive: true });

              const checkValidTrigger = (ev) => {
                try {
                  const path = ev.composedPath ? ev.composedPath() : [];
                  let valid = false;
                  for (let i = 0; i < path.length && i < 14; i++) {
                    const el = path[i];
                    if (!el || !el.tagName) continue;
                    const tag = el.tagName;
                    if (tag === 'A' || tag === 'AREA') {
                      const href = (el.getAttribute && el.getAttribute('href')) || '';
                      if (href && !href.startsWith('javascript:void')) { valid = true; break; }
                    }
                    if (tag === 'BUTTON' || (tag === 'INPUT' && (el.type === 'submit' || el.type === 'button'))) {
                      valid = true; break;
                    }
                    const role = el.getAttribute && el.getAttribute('role');
                    if (role === 'link' || role === 'button') { valid = true; break; }
                  }
                  post(JSON.stringify({ type: 'bn-click', valid }));
                } catch (_) {}
              };
              addEventListener('pointerdown', checkValidTrigger, { capture: true, passive: true });
              addEventListener('auxclick', checkValidTrigger, { capture: true, passive: true });

              let activeUploads = 0, activePeers = 0, hasPendingFile = false, lastBusy = false;
              const syncBusy = () => {
                const busy = activeUploads > 0 || activePeers > 0 || hasPendingFile;
                if (busy !== lastBusy) {
                  lastBusy = busy;
                  post(JSON.stringify({ type: 'bn-activity', busy }));
                }
              };

              addEventListener('change', (ev) => {
                if (ev.target && ev.target.tagName === 'INPUT' && ev.target.type === 'file') {
                  hasPendingFile = !!(ev.target.files && ev.target.files.length > 0);
                  syncBusy();
                }
              }, true);
              addEventListener('submit', () => { hasPendingFile = false; syncBusy(); }, true);

              if (window.XMLHttpRequest) {
                const origSend = XMLHttpRequest.prototype.send;
                XMLHttpRequest.prototype.send = function(body) {
                  const isUpload = body instanceof FormData || body instanceof Blob || body instanceof ArrayBuffer;
                  if (isUpload) {
                    activeUploads++; syncBusy();
                    const done = () => { activeUploads = Math.max(0, activeUploads - 1); syncBusy(); };
                    this.addEventListener('loadend', done, { once: true });
                  }
                  return origSend.apply(this, arguments);
                };
              }

              if (window.RTCPeerConnection) {
                const OrigPC = window.RTCPeerConnection;
                window.RTCPeerConnection = function(...args) {
                  const pc = new OrigPC(...args);
                  const checkPc = () => {
                    const live = pc.connectionState === 'connected' || pc.connectionState === 'connecting';
                    if (live && !pc.__bnCounted) { pc.__bnCounted = true; activePeers++; syncBusy(); }
                    else if (!live && pc.__bnCounted) { pc.__bnCounted = false; activePeers = Math.max(0, activePeers - 1); syncBusy(); }
                  };
                  pc.addEventListener('connectionstatechange', checkPc);
                  return pc;
                };
                window.RTCPeerConnection.prototype = OrigPC.prototype;
              }
            })();
            """;

        // ════════════════════════ KHỞI TẠO CỬA SỔ, WM_GETMINMAXINFO (rcWork) & VIDEO FULLSCREEN (rcMonitor) ════════════════════════

        private void MainWindow_SourceInitialized(object? sender, EventArgs e)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                _hwndSource = HwndSource.FromHwnd(hwnd);
                _hwndSource?.AddHook(WindowProc);
            }
            UpdateWindowChromeForCurrentState();
        }

        private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_GETMINMAXINFO)
            {
                WmGetMinMaxInfo(hwnd, lParam);
                handled = true;
            }
            return IntPtr.Zero;
        }

        /// <summary>
        /// Constrains Window Maximize to <c>rcWork</c> (excluding the Windows 11 Taskbar) on the exact monitor
        /// containing the window, accounting for multi-monitor negative coordinates and per-monitor DPI scaling.
        /// </summary>
        private void WmGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
        {
            if (lParam == IntPtr.Zero) return;

            IntPtr hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (hMonitor == IntPtr.Zero) return;

            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(hMonitor, ref mi)) return;

            MINMAXINFO mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);

            if (_isHtml5VideoFullscreen)
            {
                mmi.ptMaxPosition.X = 0;
                mmi.ptMaxPosition.Y = 0;
                mmi.ptMaxSize.X = mi.rcMonitor.Width;
                mmi.ptMaxSize.Y = mi.rcMonitor.Height;
                mmi.ptMaxTrackSize.X = mi.rcMonitor.Width;
                mmi.ptMaxTrackSize.Y = mi.rcMonitor.Height;
            }
            else
            {
                // Constrain Maximize strictly to rcWork so the Windows 11 Taskbar is never covered
                mmi.ptMaxPosition.X = mi.rcWork.Left - mi.rcMonitor.Left;
                mmi.ptMaxPosition.Y = mi.rcWork.Top - mi.rcMonitor.Top;
                mmi.ptMaxSize.X = mi.rcWork.Width;
                mmi.ptMaxSize.Y = mi.rcWork.Height;
                mmi.ptMaxTrackSize.X = mi.rcWork.Width;
                mmi.ptMaxTrackSize.Y = mi.rcWork.Height;

                var dpi = VisualTreeHelper.GetDpi(this);
                mmi.ptMinTrackSize.X = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
                mmi.ptMinTrackSize.Y = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);
            }

            Marshal.StructureToPtr(mmi, lParam, fDeleteOld: false);
        }

        private void UpdateWindowChromeForCurrentState()
        {
            if (_isHtml5VideoFullscreen || MainWindowChrome == null) return;

            if (WindowState == WindowState.Maximized)
            {
                MainWindowChrome.CornerRadius = new CornerRadius(0);
                MainWindowChrome.ResizeBorderThickness = new Thickness(0);
                MainWindowChrome.GlassFrameThickness = new Thickness(0);
            }
            else if (WindowState == WindowState.Normal)
            {
                MainWindowChrome.CornerRadius = new CornerRadius(14);
                MainWindowChrome.ResizeBorderThickness = new Thickness(6);
                MainWindowChrome.GlassFrameThickness = new Thickness(-1);
            }
        }

        /// <summary>
        /// Enters true HTML5 Video Fullscreen: hides all browser chrome (tabs, omnibox, toolbar, sidebar)
        /// and expands the window across the entire physical monitor (<c>rcMonitor</c>), covering the Taskbar.
        /// </summary>
        private void EnterHtml5VideoFullscreen(int ownerTabId)
        {
            _fullscreenOwnerTabId = ownerTabId;
            if (_isHtml5VideoFullscreen) return;

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            IntPtr hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (hMonitor == IntPtr.Zero || !GetMonitorInfo(hMonitor, ref mi)) return;

            bool hasRect = GetWindowRect(hwnd, out Win32Rect currentWinRect);
            Rect dipBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;

            _savedPreFullscreenState = new SavedFullscreenWindowState
            {
                WindowState = WindowState,
                WindowStyle = WindowStyle,
                ResizeMode = ResizeMode,
                RestoreBoundsDip = dipBounds,
                Win32Bounds = currentWinRect,
                HasWin32Bounds = hasRect,
                ChromeCornerRadius = MainWindowChrome?.CornerRadius ?? new CornerRadius(14),
                ChromeResizeBorder = MainWindowChrome?.ResizeBorderThickness ?? new Thickness(6),
                ChromeGlassFrame = MainWindowChrome?.GlassFrameThickness ?? new Thickness(-1),
                WasVerticalSidebarVisible = VerticalTabSidebar.Visibility == Visibility.Visible
            };

            _isHtml5VideoFullscreen = true;
            _pendingMaximizedTearOff = false;

            CloseAllSheets();
            TopGlassChrome.Visibility = Visibility.Collapsed;
            SidebarEdgeGrip.Visibility = Visibility.Collapsed;
            if (VerticalTabSidebar.Visibility == Visibility.Visible)
                VerticalTabSidebar.Visibility = Visibility.Collapsed;

            if (MainWindowChrome != null)
            {
                MainWindowChrome.CornerRadius = new CornerRadius(0);
                MainWindowChrome.ResizeBorderThickness = new Thickness(0);
                MainWindowChrome.GlassFrameThickness = new Thickness(0);
            }

            // Switch out of Maximized first so WM_GETMINMAXINFO rcWork does not restrict bounds, then span full rcMonitor
            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;

            SetWindowPos(
                hwnd,
                HWND_TOP,
                mi.rcMonitor.Left,
                mi.rcMonitor.Top,
                mi.rcMonitor.Width,
                mi.rcMonitor.Height,
                SWP_FRAMECHANGED | SWP_NOOWNERZORDER | SWP_SHOWWINDOW);
        }

        /// <summary>
        /// Exits HTML5 Video Fullscreen and accurately restores the previous <see cref="WindowState.Maximized"/>
        /// (<c>rcWork</c>, Taskbar visible) or <see cref="WindowState.Normal"/> bounds and browser chrome.
        /// </summary>
        private void ExitHtml5VideoFullscreen()
        {
            if (!_isHtml5VideoFullscreen) return;

            var saved = _savedPreFullscreenState;
            _savedPreFullscreenState = null;
            _isHtml5VideoFullscreen = false;
            _fullscreenOwnerTabId = -1;

            TopGlassChrome.Visibility = Visibility.Visible;
            SidebarEdgeGrip.Visibility = Visibility.Visible;
            if (saved?.WasVerticalSidebarVisible == true && _isSidebarOpen)
                VerticalTabSidebar.Visibility = Visibility.Visible;

            WindowStyle = saved?.WindowStyle ?? WindowStyle.None;
            ResizeMode = saved?.ResizeMode ?? ResizeMode.CanResize;

            IntPtr hwnd = new WindowInteropHelper(this).Handle;

            if (saved?.WindowState == WindowState.Maximized)
            {
                if (MainWindowChrome != null)
                {
                    MainWindowChrome.CornerRadius = new CornerRadius(0);
                    MainWindowChrome.ResizeBorderThickness = new Thickness(0);
                    MainWindowChrome.GlassFrameThickness = new Thickness(0);
                }
                WindowState = WindowState.Maximized;
            }
            else
            {
                if (MainWindowChrome != null)
                {
                    MainWindowChrome.CornerRadius = saved?.ChromeCornerRadius ?? new CornerRadius(14);
                    MainWindowChrome.ResizeBorderThickness = saved?.ChromeResizeBorder ?? new Thickness(6);
                    MainWindowChrome.GlassFrameThickness = saved?.ChromeGlassFrame ?? new Thickness(-1);
                }

                WindowState = WindowState.Normal;

                if (saved != null && saved.HasWin32Bounds && hwnd != IntPtr.Zero &&
                    saved.Win32Bounds.Width > 200 && saved.Win32Bounds.Height > 160)
                {
                    SetWindowPos(
                        hwnd,
                        HWND_TOP,
                        saved.Win32Bounds.Left,
                        saved.Win32Bounds.Top,
                        saved.Win32Bounds.Width,
                        saved.Win32Bounds.Height,
                        SWP_FRAMECHANGED | SWP_NOOWNERZORDER | SWP_SHOWWINDOW);
                }
                else if (saved != null && saved.RestoreBoundsDip.Width > 200 && saved.RestoreBoundsDip.Height > 160)
                {
                    Left = saved.RestoreBoundsDip.Left;
                    Top = saved.RestoreBoundsDip.Top;
                    Width = saved.RestoreBoundsDip.Width;
                    Height = saved.RestoreBoundsDip.Height;
                }
            }

            ScheduleActiveTabGeometryUpdate();
            GlassManager.Instance.Poke();
        }

        private void RequestDocumentExitFullscreenAndRestoreWindow()
        {
            int ownerId = _fullscreenOwnerTabId;
            ExitHtml5VideoFullscreen();

            CoreWebView2? targetCore = ownerId == -2
                ? _splitSession?.Core
                : (_tabHosts.TryGetValue(ownerId, out var h) ? h.Core : ActiveCore);

            if (targetCore != null)
            {
                try
                {
                    if (!targetCore.IsSuspended && targetCore.ContainsFullScreenElement)
                    {
                        _ = targetCore.ExecuteScriptAsync("if (document.fullscreenElement && document.exitFullscreen) { document.exitFullscreen().catch(()=>{}); }");
                    }
                }
                catch { }
            }
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            ApplyDwmWindowAttributes(ThemeManager.CurrentTheme);
            ApplyThemeToWindowChromeAndControls(ThemeManager.CurrentTheme);

            PlayIntro();
            ScheduleActiveTabGeometryUpdate();
        }

        private void ApplyDwmWindowAttributes(AppThemeMode mode)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;

                // DWMWA_USE_IMMERSIVE_DARK_MODE (20): 0 cho LightSunriseOrange, 1 cho DarkLiquidGlass
                int dark = mode == AppThemeMode.LightSunriseOrange ? 0 : 1;
                DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
                int round = 2;
                DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));           // DWMWA_WINDOW_CORNER_PREFERENCE = ROUND
                int backdrop = 3;
                DwmSetWindowAttribute(hwnd, 38, ref backdrop, sizeof(int));        // DWMWA_SYSTEMBACKDROP_TYPE = Acrylic
            }
            catch { }
        }

        private void OnAppThemeChanged(AppThemeMode mode)
        {
            Dispatcher.BeginInvoke(() =>
            {
                ApplyDwmWindowAttributes(mode);
                ApplyThemeToWindowChromeAndControls(mode);
            });
        }

        private void ApplyThemeToWindowChromeAndControls(AppThemeMode mode)
        {
            bool sunrise = mode == AppThemeMode.LightSunriseOrange;

            if (BtnToggleTheme != null)
            {
                BtnToggleTheme.Content = ThemeManager.GetMenuToggleLabel(mode);
            }

            if (PointerSpecularMidStop != null && PointerSpecularLeadStop != null)
            {
                PointerSpecularLeadStop.Color = sunrise
                    ? Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF);
                PointerSpecularMidStop.Color = sunrise
                    ? Color.FromArgb(0x28, 0xFF, 0x7A, 0x2F)
                    : Color.FromArgb(0x16, 0x38, 0xBD, 0xF8);
            }

            if (ActiveTabPillShadow != null)
            {
                ActiveTabPillShadow.Color = sunrise ? Color.FromRgb(0x5A, 0x2E, 0x0E) : Colors.Black;
                ActiveTabPillShadow.Opacity = sunrise ? 0.14 : 0.36;
            }

            if (OmniboxFocusShadow != null)
            {
                OmniboxFocusShadow.Color = sunrise ? Color.FromRgb(0xFF, 0x7A, 0x2F) : Color.FromRgb(0x38, 0xBD, 0xF8);
                OmniboxFocusShadow.Opacity = sunrise ? 0.28 : 0.52;
            }

            if (DynamicIslandShadow != null)
            {
                DynamicIslandShadow.Color = sunrise ? Color.FromRgb(0x5A, 0x2E, 0x0E) : Colors.Black;
                DynamicIslandShadow.Opacity = sunrise ? 0.16 : 0.42;
            }

            SyncAllWebViewsTheme(mode);
            UpdateBookmarkIconState(CurrentBookmarkTargetUrl);
            UpdateSiteControlsUI(CurrentSiteTargetUrl);
            RefreshInspectorFilterUI();
            RefreshDynamicIslandState();
            GlassManager.Instance.Poke();
        }

        private async void BtnToggleTheme_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            AppThemeMode next = ThemeManager.ToggleTheme();
            try { await _dbManager.SaveThemeModeAsync(next); } catch { }

            ShowIslandToast(
                next == AppThemeMode.LightSunriseOrange
                    ? "Theme: Light (White-Orange Gradient Blur)"
                    : "Theme: Dark (Liquid Glass)",
                2400);
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var mods = Keyboard.Modifiers;
            bool ctrl = (mods & ModifierKeys.Control) != 0;
            bool alt = (mods & ModifierKeys.Alt) != 0;
            bool shift = (mods & ModifierKeys.Shift) != 0;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;

            if (ctrl && !shift && key == Key.T)
            {
                CreateNewTab(AureliusPaths.NewTabUri, switchToTab: true);
                e.Handled = true;
            }
            else if (ctrl && shift && key == Key.T)
            {
                if (_recentlyClosedTabs.Count > 0) ReopenClosedTab(_recentlyClosedTabs[0]);
                e.Handled = true;
            }
            else if (ctrl && !shift && !alt && key >= Key.D1 && key <= Key.D9)
            {
                if (_openTabs.Count > 0)
                {
                    int targetIdx = key == Key.D9 ? _openTabs.Count - 1 : Math.Min(key - Key.D1, _openTabs.Count - 1);
                    SwitchToTab(_openTabs[targetIdx]);
                }
                e.Handled = true;
            }
            else if (ctrl && !shift && key == Key.W)
            {
                var tab = _openTabs.FirstOrDefault(t => t.TabId == _currentTabId);
                if (tab != null) CloseTabInternal(tab);
                e.Handled = true;
            }
            else if (ctrl && !shift && key == Key.L)
            {
                TxtUrl.Focus();
                e.Handled = true;
            }
            else if (ctrl && !shift && key == Key.D)
            {
                BtnBookmarkPage_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (ctrl && shift && key == Key.A)
            {
                BtnTabSearch_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (ctrl && key == Key.Tab)
            {
                CycleTab(shift ? -1 : 1);
                e.Handled = true;
            }
            else if (key == Key.F5 || (ctrl && key == Key.R))
            {
                BtnReload_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (alt && key == Key.Left)
            {
                BtnBack_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (alt && key == Key.Right)
            {
                BtnForward_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (key == Key.Escape)
            {
                if (_isHtml5VideoFullscreen)
                {
                    RequestDocumentExitFullscreenAndRestoreWindow();
                    e.Handled = true;
                    return;
                }

                bool anyOpen = AnySheetVisible;
                CloseAllSheets();

                if (!anyOpen && TxtUrl.IsKeyboardFocusWithin)
                {
                    var tab = _openTabs.FirstOrDefault(t => t.TabId == _currentTabId);
                    if (tab != null) TxtUrl.Text = tab.Url;
                    FocusActiveTabSurface();
                }
                e.Handled = true;
            }
        }

        private void FocusActiveTabSurface()
        {
            var tab = ActiveTabItem;
            if (tab != null && IsNewTabUrl(tab.Url))
                TxtNtpSearch.Focus();
            else
                ActiveHost?.View?.Focus();
        }

        private void CycleTab(int step)
        {
            if (_openTabs.Count < 2) return;
            int idx = _openTabs.ToList().FindIndex(t => t.TabId == _currentTabId);
            int next = ((idx + step) % _openTabs.Count + _openTabs.Count) % _openTabs.Count;
            SwitchToTab(_openTabs[next]);
        }

        // ════════════════════════ KHỞI TẠO WEBVIEW2 (DÙNG CHUNG 1 ENVIRONMENT & GIỮ GPU) ════════════════════════

        /// <summary>
        /// Khởi tạo và tái sử dụng DUY NHẤT một CoreWebView2Environment cho toàn bộ các tab, Split View và Cửa sổ Riêng tư,
        /// tránh sinh thêm các tiến trình trình duyệt nền dư thừa.
        /// Lưu ý: TUYỆT ĐỐI KHÔNG thêm cờ --disable-gpu để tận dụng tăng tốc phần cứng GPU cho đồ họa và giải mã video.
        /// </summary>
        /// <summary>
        /// Pre-warms the single shared <see cref="CoreWebView2Environment"/> asynchronously on the WPF STA thread
        /// (preserving COM STA apartment affinity for all <c>WebView2CompositionControl</c> tabs and <c>OAuthPopupWindow</c>)
        /// while <c>msedgewebview2.exe</c> spins up out-of-process without blocking the UI frame.
        /// </summary>
        public static void PrewarmSharedEnvironmentOnSta()
        {
            if (Application.Current?.Dispatcher is { } disp && !disp.CheckAccess())
            {
                _ = disp.BeginInvoke(DispatcherPriority.Background, new Action(() => _ = GetOrCreateSharedEnvironmentAsync()));
                return;
            }

            _ = GetOrCreateSharedEnvironmentAsync();
        }

        private static Task<CoreWebView2Environment?> GetOrCreateSharedEnvironmentAsync()
        {
            lock (s_envSync)
            {
                if (s_sharedEnvTask != null) return s_sharedEnvTask;
                s_sharedEnvTask = CreateSharedEnvironmentCoreAsync();
                return s_sharedEnvTask;
            }
        }

        private static async Task<CoreWebView2Environment?> CreateSharedEnvironmentCoreAsync()
        {
            AureliusPaths.EnsureLegacyUserDataMigratedOnce();
            string userDataFolder = AureliusPaths.BrowserDataDir;

            // Giữ tăng tốc GPU mặc định của Chromium (không dùng --disable-gpu) để giảm tối đa tải CPU khi dựng hình & phát video.
            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = "--disable-background-networking --disable-sync --metrics-recording-only",
                AreBrowserExtensionsEnabled = true
            };

            CoreWebView2Environment? env;
            try
            {
                env = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
            }
            catch
            {
                s_sharedExtensionsAvailable = false;
                options.AreBrowserExtensionsEnabled = false;
                env = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
            }

            StartupPerfLogger.MarkWebViewEnvironmentReady(s_sharedExtensionsAvailable);
            return env;
        }

        private async Task InitializeBrowserAndDatabaseAsync()
        {
            try
            {
                // Run SQLite schema creation + theme verification + multi-folder bookmarks load + shared WebView2 env warmup in parallel off the UI Thread
                Task dbInitTask = Task.Run(async () =>
                {
                    await _dbManager.InitializeAsync().ConfigureAwait(false);
                    await ThemeManager.SyncWithDatabaseInBackgroundAsync(_dbManager).ConfigureAwait(false);
                    await BookmarkManager.Instance.InitializeAsync(_dbManager).ConfigureAwait(false);
                });
                Task<CoreWebView2Environment?> envTask = GetOrCreateSharedEnvironmentAsync();

                await Task.WhenAll(dbInitTask, envTask);
            }
            catch (Exception ex)
            {
                lock (s_envSync) { s_sharedEnvTask = null; }
                BrowserDiagnosticsLogger.LogError("MainWindow.InitializeBrowserAndDatabaseAsync", ex);
                MessageBox.Show(
                    $"Không khởi tạo được WebView2: {ex.Message}\n\nHãy cài đặt/cập nhật Microsoft Edge WebView2 Runtime.",
                    AureliusPaths.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void UpdateNavButtons()
        {
            var tab = ActiveTabItem;
            var core = ActiveCore;
            bool onNtpWithSavedWebHistory = tab != null && IsNewTabUrl(tab.Url) && core != null && hostHasLoadedPage(core);
            BtnBack.Opacity = (onNtpWithSavedWebHistory || core?.CanGoBack == true) ? 1.0 : 0.4;
            BtnForward.Opacity = (!onNtpWithSavedWebHistory && core?.CanGoForward == true) ? 1.0 : 0.4;
        }

        private static bool hostHasLoadedPage(CoreWebView2 core)
        {
            try
            {
                if (core.IsSuspended) return true;
                string src = core.Source ?? string.Empty;
                return !string.IsNullOrEmpty(src) && !string.Equals(src, "about:blank", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
        private static string GetPageKey(string url)
        {
            return Uri.TryCreate(url, UriKind.Absolute, out var uri)
                ? $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}"
                : url;
        }

        // ════════════════════════ CỬA SỔ & THẺ ════════════════════════

        private static bool IsInteractiveSource(DependencyObject? src, DependencyObject stop)
        {
            while (src != null && !ReferenceEquals(src, stop))
            {
                if (src is System.Windows.Controls.Primitives.ButtonBase ||
                    src is System.Windows.Controls.Primitives.TextBoxBase ||
                    src is System.Windows.Controls.Primitives.Selector)
                    return true;

                if (src is FrameworkElement fe &&
                    (fe.DataContext is BrowserTabItem || fe.Name is "OmniboxBorder" or "DynamicIslandBorder"))
                    return true;

                src = (src is Visual || src is System.Windows.Media.Media3D.Visual3D)
                    ? VisualTreeHelper.GetParent(src)
                    : LogicalTreeHelper.GetParent(src);
            }
            return false;
        }

        private void ToggleMaximizeRestore()
        {
            if (_isHtml5VideoFullscreen)
            {
                RequestDocumentExitFullscreenAndRestoreWindow();
                return;
            }

            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void SafeDragMove()
        {
            try
            {
                if (Mouse.LeftButton == MouseButtonState.Pressed)
                    DragMove();
            }
            catch (InvalidOperationException ex)
            {
                BrowserDiagnosticsLogger.LogWarning("MainWindow.SafeDragMove", "Suppressed InvalidOperationException during DragMove", ex);
            }
        }

        private void TopGlassChrome_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_isHtml5VideoFullscreen) return;
            if (e.Handled || IsInteractiveSource(e.OriginalSource as DependencyObject, TopGlassChrome)) return;

            if (e.ClickCount == 2)
            {
                _pendingMaximizedTearOff = false;
                ToggleMaximizeRestore();
                e.Handled = true;
                return;
            }

            if (WindowState == WindowState.Maximized)
            {
                // Arm tear-off drag so double-click can still restore cleanly without jumping on click 1
                _pendingMaximizedTearOff = true;
                _tearOffStartDip = e.GetPosition(this);
                e.Handled = true;
                return;
            }

            _pendingMaximizedTearOff = false;
            SafeDragMove();
        }

        private void TopGlassChrome_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            _pendingMaximizedTearOff = false;
        }

        private void TopGlassChrome_LostMouseCapture(object sender, MouseEventArgs e)
        {
            _pendingMaximizedTearOff = false;
        }

        private void HandleTopBarDragTearOffMove(MouseEventArgs e)
        {
            if (!_pendingMaximizedTearOff) return;

            if (e.LeftButton != MouseButtonState.Pressed || WindowState != WindowState.Maximized || _isHtml5VideoFullscreen)
            {
                _pendingMaximizedTearOff = false;
                return;
            }

            Point currentDip = e.GetPosition(this);
            if (Math.Abs(currentDip.X - _tearOffStartDip.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(currentDip.Y - _tearOffStartDip.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            _pendingMaximizedTearOff = false;

            // Compute proportional horizontal anchor so the restored window stays directly under the cursor across multi-monitor DPIs
            double currentWidthDip = ActualWidth > 100 ? ActualWidth : Width;
            double horizontalRatio = Math.Clamp(currentDip.X / currentWidthDip, 0.08, 0.92);

            Rect restoreRect = RestoreBounds;
            double targetWidthDip = restoreRect.Width >= MinWidth ? restoreRect.Width : 1280;
            double targetHeightDip = restoreRect.Height >= MinHeight ? restoreRect.Height : 780;

            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            double cursorScreenDipX;
            double cursorScreenDipY;
            if (GetCursorPos(out Win32Point ptPhys))
            {
                cursorScreenDipX = ptPhys.X / scaleX;
                cursorScreenDipY = ptPhys.Y / scaleY;
            }
            else
            {
                Point screenPt = PointToScreen(currentDip);
                cursorScreenDipX = screenPt.X / scaleX;
                cursorScreenDipY = screenPt.Y / scaleY;
            }

            double newLeftDip = cursorScreenDipX - (targetWidthDip * horizontalRatio);
            double newTopDip = cursorScreenDipY - Math.Clamp(_tearOffStartDip.Y, 8.0, 36.0);

            WindowState = WindowState.Normal;
            Width = targetWidthDip;
            Height = targetHeightDip;
            Left = newLeftDip;
            Top = newTopDip;

            SafeDragMove();
        }

        private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void BtnMaximize_Click(object sender, RoutedEventArgs e) => ToggleMaximizeRestore();
        private void BtnCloseWindow_Click(object sender, RoutedEventArgs e) => Close();

        // CreateNewTab / SwitchToTab / CloseTabInternal: xem MainWindow.Tabs.cs (mỗi thẻ một WebView2 riêng).

        private void TabItem_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is BrowserTabItem tab) SwitchToTab(tab);
            e.Handled = true;   // không để sự kiện lan lên làm kéo / phóng to cửa sổ
        }

        private void TabItem_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Middle && sender is FrameworkElement fe && fe.DataContext is BrowserTabItem tab)
            {
                CloseTabInternal(tab);
                e.Handled = true;
            }
        }

        private void BtnNewTab_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            CreateNewTab(AureliusPaths.NewTabUri, switchToTab: true);
        }

        private void MenuPinTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi && mi.Tag is BrowserTabItem tab)
            {
                tab.IsPinned = !tab.IsPinned;
                if (tab.IsPinned)
                {
                    int idx = _openTabs.IndexOf(tab);
                    if (idx > 0) _openTabs.Move(idx, 0);
                }
                ScheduleActiveTabGeometryUpdate();
            }
        }

        private void MenuCycleGroup_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi && mi.Tag is BrowserTabItem tab) tab.CycleGroup();
        }

        private void MenuCloseTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi && mi.Tag is BrowserTabItem tab) CloseTabInternal(tab);
        }

        private void BtnCloseTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is BrowserTabItem tab) CloseTabInternal(tab);
            e.Handled = true;
        }

        private void BtnTabSearch_Click(object sender, RoutedEventArgs e)
        {
            TxtSearchTabInput.Text = string.Empty;
            LstOpenTabsSearch.ItemsSource = _openTabs;
            _tabSearchSheet.Toggle();
        }

        private void TxtSearchTabInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            string kw = TxtSearchTabInput.Text.Trim();
            LstOpenTabsSearch.ItemsSource = string.IsNullOrEmpty(kw)
                ? _openTabs
                : _openTabs.Where(t => t.Title.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                                       t.Url.Contains(kw, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        private void LstOpenTabsSearch_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LstOpenTabsSearch.SelectedItem is BrowserTabItem tab)
            {
                _tabSearchSheet.Close();
                SwitchToTab(tab);
                LstOpenTabsSearch.SelectedItem = null;
            }
        }

        private void LstClosedTabsSearch_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LstClosedTabsSearch.SelectedItem is BrowserTabItem closedTab)
            {
                _tabSearchSheet.Close();
                ReopenClosedTab(closedTab);   // tạo lại WebView riêng và tải lại URL cuối cùng của thẻ
            }
        }

        // ════════════════════════ ĐIỀU HƯỚNG & CÔNG CỤ ════════════════════════

        /// <summary>
        /// Điều hướng thẻ đang chọn (thanh địa chỉ, Trang Thẻ Mới XAML, dấu trang...).
        /// Chỉ khởi tạo WebView2 khi người dùng thực sự điều hướng tới một địa chỉ web!
        /// </summary>
        private void NavigateToTarget(string rawInput)
        {
            string raw = rawInput.Trim();
            if (string.IsNullOrEmpty(raw)) return;

            var tab = ActiveTabItem;
            if (tab == null) return;

            if (IsNewTabUrl(raw))
            {
                tab.Url = AureliusPaths.NewTabUri;
                tab.Title = "Thẻ mới";
                tab.IsSleeping = false;
                tab.IsDiscarded = false;

                var existingHost = ActiveHost;
                if (existingHost != null)
                {
                    // Nếu WebView chưa từng có lịch sử quay lại, giải phóng luôn để thu hồi 100% RAM;
                    // ngược lại chỉ ẩn đi để nút Back vẫn quay lại trang vừa xem được.
                    bool hasHistory = existingHost.Core != null && hostHasLoadedPage(existingHost.Core);
                    if (!hasHistory)
                        DestroyTabHost(tab.TabId);
                    else if (existingHost.View != null)
                        existingHost.View.Visibility = Visibility.Hidden;
                }

                ShowNewTabXaml(resetSearchInput: true);
                TxtUrl.Text = AureliusPaths.NewTabUri;
                UpdateBookmarkIconState(AureliusPaths.NewTabUri);
                UpdateSiteControlsUI(AureliusPaths.NewTabUri);
                UpdateNavButtons();
                GlassManager.Instance.SetBackdropSource(NewTabXamlRoot);
                return;
            }

            string normalized = NormalizeUserInput(raw);
            tab.Url = normalized;
            tab.IsDiscarded = false;

            HideNewTabXaml();
            var host = EnsureTabHost(tab, navigateOnReady: false);
            if (host.View != null)
                host.View.Visibility = Visibility.Visible;

            RestoreActiveTabState(host);
            NavigateHost(host, normalized);
            GlassManager.Instance.SetBackdropSource(host.View);
        }

        private static string NormalizeUserInput(string raw)
        {
            raw = raw.Trim();
            if (AureliusPaths.TryNormalizeInternalUri(raw, out string canonicalInternal))
                return canonicalInternal;
            if (SchemeRegex.IsMatch(raw) ||
                raw.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return raw;

            if (LocalHostRegex.IsMatch(raw)) return "http://" + raw;
            if (raw.Contains('.') && !raw.Contains(' ')) return "https://" + raw;
            return "https://www.google.com/search?q=" + Uri.EscapeDataString(raw);
        }

        // Reader / Clean View theo tên miền được quản lý qua Core/Content/CleanViewService.cs & MainWindow.SiteTools.cs.

        private async void BtnSplitView_Click(object sender, RoutedEventArgs e)
        {
            if (!_splitOpen)
                await OpenSplitViewAsync();
            else
                CloseSplitViewAndDispose(animate: true);
        }

        private void TxtSplitUrl_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            NavigateSplitView(TxtSplitUrl.Text);
        }

        private void BtnShieldToggle_Click(object sender, RoutedEventArgs e)
        {
            RefreshShieldSettingsPanelUI();
            _shieldSheet.Toggle();
        }

        private void BtnMainMenu_Click(object sender, RoutedEventArgs e) => _menuSheet.Toggle();

        private void BtnNewPrivateWindow_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            new MainWindow(isPrivate: true).Show();
        }

        private void BtnChangeNtpBg_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            var dlg = new OpenFileDialog { Filter = "Hình ảnh (*.jpg;*.jpeg;*.png;*.webp)|*.jpg;*.jpeg;*.png;*.webp" };
            if (dlg.ShowDialog() == true)
            {
                try
                {
                    SetCustomNtpBackground(dlg.FileName);
                    ShowIslandToast("Đã cập nhật hình nền mới");
                }
                catch (Exception ex)
                {
                    ShowIslandToast($"Không đặt được hình nền: {ex.Message}", 3200);
                }
            }
        }

        private void BtnShowHistory_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            string hist = _browsingHistory.Count == 0 ? "Chưa có lịch sử." : string.Join("\n", _browsingHistory.TakeLast(15));
            MessageBox.Show(hist, "Lịch sử duyệt web", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnOpenDownloadsFolder_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            string downloadsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Process.Start(new ProcessStartInfo { FileName = downloadsFolder, UseShellExecute = true });
        }

        private void BtnOpenDevTools_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            ActiveCore?.OpenDevToolsWindow();
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            _backNudgeX.Impulse(-55.0, SpringParameters.Playful);
            var tab = ActiveTabItem;
            var host = ActiveHost;
            var core = host?.Core;
            if (tab == null || host == null || core == null) return;

            // Nếu người dùng vừa mở "aurelius://newtab" đè lên một trang web đang mở trong cùng thẻ, nút Back đưa thẳng về trang đó.
            if (IsNewTabUrl(tab.Url) && hostHasLoadedPage(core))
            {
                HideNewTabXaml();
                if (host.View != null) host.View.Visibility = Visibility.Visible;
                RestoreActiveTabState(host);
                string prevSrc = core.Source ?? string.Empty;
                tab.Url = prevSrc;
                TxtUrl.Text = prevSrc;
                UpdateTabTitle(host);
                UpdateBookmarkIconState(prevSrc);
                UpdateSiteControlsUI(prevSrc);
                UpdateNavButtons();
                GlassManager.Instance.SetBackdropSource(host.View);
                return;
            }

            if (core.CanGoBack) core.GoBack();
        }

        private void BtnForward_Click(object sender, RoutedEventArgs e)
        {
            _forwardNudgeX.Impulse(55.0, SpringParameters.Playful);
            var core = ActiveCore;
            if (core?.CanGoForward == true) core.GoForward();
        }

        private void BtnReload_Click(object sender, RoutedEventArgs e)
        {
            _reloadAngle.SetTarget(_reloadAngle.Target + 360.0, SpringParameters.Smooth);
            var tab = ActiveTabItem;
            if (tab == null) return;

            if (IsNewTabUrl(tab.Url))
            {
                RefreshNewTabStatsUI();
                UpdateNewTabClockText();
                return;
            }

            var host = EnsureTabHost(tab, navigateOnReady: true);
            if (host.View != null) host.View.Visibility = Visibility.Visible;
            RestoreActiveTabState(host);
            host.Core?.Reload();
        }

        private void TxtUrl_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Lần bấm đầu: focus + chọn hết (bản cũ chọn hết xong thì nhả chuột lại bỏ chọn).
            if (!TxtUrl.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                TxtUrl.Focus();
            }
        }

        private void TxtUrl_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            NavigateToTarget(TxtUrl.Text);
            FocusActiveTabSurface();
        }
    }
}
