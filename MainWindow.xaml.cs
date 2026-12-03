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
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace LocalMediaBrowser
{
    public partial class MainWindow : Window
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private readonly bool _isPrivateWindow;

        // ==================== TRẠNG THÁI TRÌNH DUYỆT ====================
        private readonly ObservableCollection<BrowserTabItem> _openTabs = new();
        private readonly ObservableCollection<BrowserTabItem> _recentlyClosedTabs = new();
        private readonly ObservableCollection<BookmarkShortcut> _bookmarks = new();
        private readonly List<string> _browsingHistory = new();
        private int _nextTabId = 1;
        private int _currentTabId = 1;

        private readonly Dictionary<int, ObservableCollection<DetectedMediaItem>> _tabMediaMap = new();
        private readonly Dictionary<int, HashSet<string>> _tabDeduplicationSet = new();

        private bool _adblockEnabled = true;
        private long _adsBlockedCount = 0;

        private static readonly Regex SchemeRegex = new(@"^[a-z][a-z0-9+.\-]*://", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex LocalHostRegex = new(@"^(localhost|\d{1,3}(\.\d{1,3}){3})(:\d+)?([/?#].*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Trạng thái điều hướng / adblock / media theo từng thẻ và Split View nằm trong MainWindow.Tabs.cs.
        private bool _extensionsAvailable = true;

        private CoreWebView2Environment? _webViewEnv;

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

            if (_isPrivateWindow) Title = "BN_Browse — Riêng tư";

            _dbManager = new DatabaseManager();
            _mediaProcessor = new MediaProcessor();
            _downloader = new HlsAndMultiThreadDownloader(_dbManager, _mediaProcessor);

            HorizontalTabsControl.ItemsSource = _openTabs;
            VerticalTabsControl.ItemsSource = _openTabs;
            LstOpenTabsSearch.ItemsSource = _openTabs;
            LstClosedTabsSearch.ItemsSource = _recentlyClosedTabs;
            MenuBookmarksList.ItemsSource = _bookmarks;

            // Nguồn lấy mẫu nền cho kính = lưới chứa mọi WebView của các thẻ: chỉ WebView đang hiện được vẽ,
            // nên GlassSurface luôn khúc xạ đúng thẻ đang chọn mà không cần gắn lại nguồn mỗi lần chuyển thẻ.
            GlassManager.Instance.Attach(this, WebViewsHost, Resources);
            InitializeMotionSystem();
            InitializeDefaultBookmarks();
            LoadCustomNtpBackground();
            CreateNewTab("bn://newtab", switchToTab: true);

            Loaded += MainWindow_Loaded;
            Activated += (_, _) => GlassManager.Instance.ActivateWindow(this, ActiveHost?.View ?? (FrameworkElement)WebViewsHost, Resources);
            Closed += (_, _) => { _toastCts?.Cancel(); _motion.Dispose(); DisposeAllWebViews(); };
            SizeChanged += (_, _) => ScheduleActiveTabGeometryUpdate();
            PreviewKeyDown += Window_PreviewKeyDown;
            PreviewMouseDown += Window_PreviewMouseDown;

            InitializeBrowserAndDatabaseAsync();
        }


        private const string GlassScrollProbe = """
            (() => {
              let pending = false;
              const ping = () => {
                if (pending) return;
                pending = true;
                requestAnimationFrame(() => { pending = false; try { window.chrome.webview.postMessage('bn-scroll'); } catch (e) { } });
              };
              addEventListener('scroll', ping, { passive: true, capture: true });
              addEventListener('resize', ping, { passive: true });
            })();
            """;

        // ════════════════════════ KHỞI TẠO CỬA SỔ ════════════════════════

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                int dark = 1;
                DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));            // DWMWA_USE_IMMERSIVE_DARK_MODE
                int round = 2;
                DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));           // DWMWA_WINDOW_CORNER_PREFERENCE = ROUND
                int backdrop = 3;
                DwmSetWindowAttribute(hwnd, 38, ref backdrop, sizeof(int));        // DWMWA_SYSTEMBACKDROP_TYPE = Acrylic
            }
            catch { }

            PlayIntro();
            ScheduleActiveTabGeometryUpdate();
        }

        private void InitializeDefaultBookmarks()
        {
            _bookmarks.Add(new BookmarkShortcut { Name = "Trang chủ BN_Browse", Url = "bn://newtab" });
            _bookmarks.Add(new BookmarkShortcut { Name = "Google", Url = "https://www.google.com" });
            _bookmarks.Add(new BookmarkShortcut { Name = "Stream Test (HLS)", Url = "https://bitmovin.com/demos/stream-test" });
            _bookmarks.Add(new BookmarkShortcut { Name = "PikPak Cloud", Url = "https://mypikpak.com" });
            _bookmarks.Add(new BookmarkShortcut { Name = "YouTube", Url = "https://www.youtube.com" });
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
                CreateNewTab("bn://newtab", switchToTab: true);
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
                bool anyOpen = AnySheetVisible;
                CloseAllSheets();

                if (!anyOpen && TxtUrl.IsKeyboardFocusWithin)
                {
                    var tab = _openTabs.FirstOrDefault(t => t.TabId == _currentTabId);
                    if (tab != null) TxtUrl.Text = tab.Url;
                    ActiveHost?.View.Focus();
                }
                e.Handled = true;
            }
        }

        private void CycleTab(int step)
        {
            if (_openTabs.Count < 2) return;
            int idx = _openTabs.ToList().FindIndex(t => t.TabId == _currentTabId);
            int next = ((idx + step) % _openTabs.Count + _openTabs.Count) % _openTabs.Count;
            SwitchToTab(_openTabs[next]);
        }

        // ════════════════════════ KHỞI TẠO WEBVIEW2 ════════════════════════

        private async void InitializeBrowserAndDatabaseAsync()
        {
            CoreWebView2Environment? env = null;
            try
            {
                await _dbManager.InitializeAsync();

                string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BN_Browse");
                string userDataFolder = Path.Combine(appDataDir, "BrowserData");

                var options = new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = "--disable-background-networking --disable-sync --metrics-recording-only",
                    AreBrowserExtensionsEnabled = true
                };

                try
                {
                    env = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
                }
                catch
                {
                    _extensionsAvailable = false;
                    options.AreBrowserExtensionsEnabled = false;
                    env = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
                }
            }
            catch (Exception ex)
            {
                env = null;
                MessageBox.Show(
                    $"Không khởi tạo được WebView2: {ex.Message}\n\nHãy cài đặt/cập nhật Microsoft Edge WebView2 Runtime.",
                    "BN_Browse", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                // Mọi thẻ (kể cả thẻ tạo trước khi môi trường sẵn sàng) đều chờ tín hiệu này rồi mới khởi tạo WebView riêng.
                _webViewEnv = env;
                _envReady.TrySetResult(env);
            }
        }

        private void UpdateNavButtons()
        {
            var core = ActiveCore;
            BtnBack.Opacity = core?.CanGoBack == true ? 1.0 : 0.4;
            BtnForward.Opacity = core?.CanGoForward == true ? 1.0 : 0.4;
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

        private void TopGlassChrome_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Trước đây mọi Border/Grid đều kích hoạt kéo cửa sổ (kể cả bấm lên thẻ hay omnibox).
            if (e.Handled || IsInteractiveSource(e.OriginalSource as DependencyObject, TopGlassChrome)) return;

            if (e.ClickCount == 2)
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            else
                DragMove();
        }

        private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void BtnMaximize_Click(object sender, RoutedEventArgs e) =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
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
            CreateNewTab("bn://newtab", switchToTab: true);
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

        /// <summary>Điều hướng thẻ đang chọn (thanh địa chỉ, dấu trang...).</summary>
        private void NavigateToTarget(string rawInput)
        {
            var host = ActiveHost;
            if (host != null) NavigateHost(host, rawInput);
        }

        private static string NormalizeUserInput(string raw)
        {
            raw = raw.Trim();
            if (SchemeRegex.IsMatch(raw) ||
                raw.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return raw;

            if (LocalHostRegex.IsMatch(raw)) return "http://" + raw;
            if (raw.Contains('.') && !raw.Contains(' ')) return "https://" + raw;
            return "https://www.google.com/search?q=" + Uri.EscapeDataString(raw);
        }

        // Dựng DOM bằng textContent (bản cũ chèn thẳng tiêu đề + nội dung vào innerHTML nên ký tự '<' làm vỡ/chèn mã vào trang).
        private const string SpeedreaderScript = """
            (() => {
              const article = document.querySelector('article') || document.querySelector('main') || document.body;
              const title = document.title;
              const text = article.innerText;
              document.body.replaceChildren();
              const card = document.createElement('div');
              Object.assign(card.style, {
                maxWidth: '740px', margin: '40px auto', padding: '36px', background: 'rgba(255,255,255,0.07)',
                backdropFilter: 'blur(28px)', color: '#F8FAFC', borderRadius: '24px',
                fontFamily: '-apple-system, Segoe UI, sans-serif', lineHeight: '1.85', fontSize: '18px',
                border: '1px solid rgba(255,255,255,0.22)'
              });
              const h1 = document.createElement('h1');
              h1.textContent = title;
              Object.assign(h1.style, { fontSize: '26px', marginBottom: '18px' });
              const body = document.createElement('div');
              body.style.whiteSpace = 'pre-line';
              body.textContent = text;
              card.append(h1, body);
              document.body.append(card);
              document.body.style.background = '#0A0E17';
            })();
            """;

        private async void BtnSpeedreader_Click(object sender, RoutedEventArgs e)
        {
            var core = ActiveCore;
            if (core == null) return;
            await core.ExecuteScriptAsync(SpeedreaderScript);
            ShowIslandToast("Đã bật Chế độ đọc nhanh");
        }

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

        private void BtnBookmarkPage_Click(object sender, RoutedEventArgs e)
        {
            string url = TxtUrl.Text.Trim();
            string title = ActiveCore?.DocumentTitle ?? "Trang đã lưu";
            if (string.IsNullOrEmpty(title)) title = "Trang đã lưu";

            var existing = _bookmarks.FirstOrDefault(b => b.Url.Equals(url, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                _bookmarks.Add(new BookmarkShortcut { Name = title, Url = url });
                UpdateBookmarkIconState(url, animate: true);
                ShowIslandToast("Đã lưu vào Dấu trang");
            }
            else
            {
                _bookmarks.Remove(existing);
                UpdateBookmarkIconState(url);
                _bookmarkScale.Impulse(-3.0, SpringParameters.Playful);
                ShowIslandToast("Đã gỡ khỏi Dấu trang");
            }
        }

        private void BookmarkItem_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            if (sender is Button btn && btn.Tag is string url) NavigateToTarget(url);
        }

        private async void BtnShieldToggle_Click(object sender, RoutedEventArgs e)
        {
            _adblockEnabled = !_adblockEnabled;
            BtnShieldToggle.Opacity = _adblockEnabled ? 1.0 : 0.42;
            _shieldScale.Impulse(_adblockEnabled ? 4.2 : -3.0, SpringParameters.Playful);
            ShowIslandToast(_adblockEnabled ? "Khiên quảng cáo: Đang bật" : "Khiên quảng cáo: Đã tạm tắt");
            try { await ApplyCosmeticShieldAsync(); } catch { }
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
                    // Cập nhật mọi thẻ đang ở trang thẻ mới (mỗi thẻ có WebView riêng).
                    foreach (var h in _tabHosts.Values.Where(h => h.Tab.Url == "bn://newtab").ToList())
                        RenderNewTabPage(h);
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
            var core = ActiveCore;
            if (core?.CanGoBack == true) core.GoBack();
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
            var host = ActiveHost;
            if (host?.Core == null) return;
            if (host.Tab.Url == "bn://newtab") RenderNewTabPage(host);   // dựng lại để cập nhật số liệu chặn quảng cáo
            else host.Core.Reload();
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
            ActiveHost?.View.Focus();
        }
    }
}
