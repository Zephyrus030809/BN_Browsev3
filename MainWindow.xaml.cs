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
        private string _lastBasePageUrl = string.Empty;
        private string _lastPageKey = string.Empty;

        private readonly Dictionary<int, ObservableCollection<DetectedMediaItem>> _tabMediaMap = new();
        private readonly Dictionary<int, HashSet<string>> _tabDeduplicationSet = new();

        private bool _adblockEnabled = true;
        private long _adsBlockedCount = 0;

        private static readonly Regex SchemeRegex = new(@"^[a-z][a-z0-9+.\-]*://", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex LocalHostRegex = new(@"^(localhost|\d{1,3}(\.\d{1,3}){3})(:\d+)?([/?#].*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private int _mediaGeneration;
        private string _topLevelNavigationUri = string.Empty;
        private string? _cosmeticScriptId;
        private string? _splitCosmeticScriptId;
        private bool _extensionsAvailable = true;

        private CoreWebView2Environment? _webViewEnv;
        private bool _splitViewInitialized = false;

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

            GlassManager.Instance.Attach(this, WebView, Resources);
            InitializeMotionSystem();
            InitializeDefaultBookmarks();
            LoadCustomNtpBackground();
            CreateNewTab("bn://newtab", switchToTab: true);

            Loaded += MainWindow_Loaded;
            Closed += (_, _) => { _toastCts?.Cancel(); _motion.Dispose(); };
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
                    WebView.Focus();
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
                    _webViewEnv = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
                }
                catch
                {
                    _extensionsAvailable = false;
                    options.AreBrowserExtensionsEnabled = false;
                    _webViewEnv = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
                }

                if (_isPrivateWindow)
                {
                    try
                    {
                        var controllerOptions = _webViewEnv.CreateCoreWebView2ControllerOptions();
                        controllerOptions.IsInPrivateModeEnabled = true;
                        await WebView.EnsureCoreWebView2Async(_webViewEnv, controllerOptions);
                    }
                    catch
                    {
                        await WebView.EnsureCoreWebView2Async(_webViewEnv);
                    }
                }
                else
                {
                    await WebView.EnsureCoreWebView2Async(_webViewEnv);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Không khởi tạo được WebView2: {ex.Message}\n\nHãy cài đặt/cập nhật Microsoft Edge WebView2 Runtime.",
                    "BN_Browse", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var core = WebView.CoreWebView2;

            // Ảnh nền tùy chọn được phục vụ cục bộ qua host ảo (không dùng data: URI vì NavigateToString giới hạn 2MB).
            try
            {
                Directory.CreateDirectory(AssetsDir);
                core.SetVirtualHostNameToFolderMapping("bn.assets", AssetsDir, CoreWebView2HostResourceAccessKind.Allow);
            }
            catch { }

            // Báo cho GlassManager khi trang cuộn/đổi để lấy mẫu lại độ sáng nền (tạm dừng khi rảnh)
            core.WebMessageReceived += (s, e) => GlassManager.Instance.Poke();
            try { await core.AddScriptToExecuteOnDocumentCreatedAsync(GlassScrollProbe); } catch { }

            AttachAdblock(core);
            core.WebResourceResponseReceived += OnWebResourceResponseReceived;
            core.NewWindowRequested += HandleNewWindowRequested;

            try { await ApplyCosmeticShieldAsync(); } catch { }

            core.NavigationStarting += (s, e) =>
            {
                _topLevelNavigationUri = e.Uri;

                if (!e.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    TxtUrl.Text = e.Uri;
                    var activeTab = _openTabs.FirstOrDefault(t => t.TabId == _currentTabId);
                    if (activeTab != null) activeTab.Url = e.Uri;
                    if (!_isPrivateWindow) _browsingHistory.Add($"{DateTime.Now:HH:mm} - {e.Uri}");
                    UpdateBookmarkIconState(e.Uri);
                }

                string newBaseUrl = e.Uri.Split('#')[0];
                if (!string.Equals(_lastBasePageUrl, newBaseUrl, StringComparison.OrdinalIgnoreCase))
                {
                    _lastBasePageUrl = newBaseUrl;
                    ClearCurrentTabMedia();
                }
            };

            core.SourceChanged += (s, e) =>
            {
                if (e.IsNewDocument) return;
                string src = core.Source ?? string.Empty;
                if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;

                TxtUrl.Text = src;
                var activeTab = _openTabs.FirstOrDefault(t => t.TabId == _currentTabId);
                if (activeTab != null) activeTab.Url = src;
                UpdateBookmarkIconState(src);

                string pageKey = GetPageKey(src);
                if (!string.Equals(_lastPageKey, pageKey, StringComparison.OrdinalIgnoreCase))
                {
                    _lastPageKey = pageKey;
                    ClearCurrentTabMedia();
                }
            };

            core.DocumentTitleChanged += (s, e) => UpdateActiveTabTitle(core);

            core.NavigationCompleted += (s, e) =>
            {
                GlassManager.Instance.Poke();
                UpdateActiveTabTitle(core);
                _lastPageKey = GetPageKey(core.Source ?? string.Empty);
                ScheduleActiveTabGeometryUpdate();
            };

            core.HistoryChanged += (s, e) => UpdateNavButtons();

            NavigateToTarget("bn://newtab");
        }

        private void UpdateActiveTabTitle(CoreWebView2 core)
        {
            var activeTab = _openTabs.FirstOrDefault(t => t.TabId == _currentTabId);
            if (activeTab == null) return;

            if (activeTab.Url == "bn://newtab") { activeTab.Title = "Thẻ mới"; return; }
            if (!string.IsNullOrWhiteSpace(core.DocumentTitle)) activeTab.Title = core.DocumentTitle;
        }

        private void UpdateNavButtons()
        {
            BtnBack.Opacity = WebView.CanGoBack ? 1.0 : 0.4;
            BtnForward.Opacity = WebView.CanGoForward ? 1.0 : 0.4;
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

        private void CreateNewTab(string initialUrl, bool switchToTab)
        {
            int newId = _nextTabId++;
            var tab = new BrowserTabItem
            {
                TabId = newId,
                Title = initialUrl == "bn://newtab" ? "Thẻ mới" : initialUrl,
                Url = initialUrl,
                IsEntering = true
            };

            _tabMediaMap[newId] = new ObservableCollection<DetectedMediaItem>();
            _tabDeduplicationSet[newId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _openTabs.Add(tab);

            if (switchToTab) SwitchToTab(tab);
            else ScheduleActiveTabGeometryUpdate();
        }

        private void SwitchToTab(BrowserTabItem targetTab)
        {
            if (targetTab.TabId == _currentTabId && targetTab.IsSelected) return;

            foreach (var t in _openTabs) t.IsSelected = (t.TabId == targetTab.TabId);

            _currentTabId = targetTab.TabId;
            if (!_tabMediaMap.ContainsKey(_currentTabId))
            {
                _tabMediaMap[_currentTabId] = new ObservableCollection<DetectedMediaItem>();
                _tabDeduplicationSet[_currentTabId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            LstDetectedMedia.ItemsSource = _tabMediaMap[_currentTabId];
            RefreshDynamicIslandState();
            ScheduleActiveTabGeometryUpdate();
            BringActiveTabIntoView();

            TxtUrl.Text = targetTab.Url;
            UpdateBookmarkIconState(targetTab.Url);
            if (WebView.CoreWebView2 != null) NavigateToTarget(targetTab.Url);
        }

        private void TabItem_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is BrowserTabItem tab) SwitchToTab(tab);
            e.Handled = true;   // không để sự kiện lan lên làm kéo / phóng to cửa sổ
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

        private void CloseTabInternal(BrowserTabItem tab)
        {
            if (tab.IsPinned || _removingTabs.Contains(tab)) return;

            if (_openTabs.Count == 1)
            {
                CreateNewTab("bn://newtab", switchToTab: true);
            }
            else if (tab.IsSelected)
            {
                // Chọn thẻ lân cận trước: viên thuốc trượt sang nó trong lúc thẻ cũ co lại.
                int idx = _openTabs.IndexOf(tab);
                var next = idx + 1 < _openTabs.Count ? _openTabs[idx + 1] : _openTabs[idx - 1];
                SwitchToTab(next);
            }

            _recentlyClosedTabs.Insert(0, tab);
            while (_recentlyClosedTabs.Count > 15) _recentlyClosedTabs.RemoveAt(_recentlyClosedTabs.Count - 1);

            AnimateTabRemoval(tab, () =>
            {
                _openTabs.Remove(tab);
                _tabMediaMap.Remove(tab.TabId);
                _tabDeduplicationSet.Remove(tab.TabId);
                ScheduleActiveTabGeometryUpdate();
            });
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
                _recentlyClosedTabs.Remove(closedTab);
                closedTab.IsEntering = true;
                _openTabs.Add(closedTab);
                _tabSearchSheet.Close();
                SwitchToTab(closedTab);
            }
        }

        // ════════════════════════ ĐIỀU HƯỚNG & CÔNG CỤ ════════════════════════

        private void NavigateToTarget(string rawInput)
        {
            string raw = rawInput.Trim();
            if (string.IsNullOrEmpty(raw)) return;

            var activeTab = _openTabs.FirstOrDefault(t => t.TabId == _currentTabId);
            if (activeTab != null) activeTab.Url = raw;

            if (raw.Equals("bn://newtab", StringComparison.OrdinalIgnoreCase))
            {
                RenderNewTabPage();
                return;
            }

            raw = NormalizeUserInput(raw);
            TxtUrl.Text = raw;
            WebView.CoreWebView2?.Navigate(raw);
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
            if (WebView.CoreWebView2 == null) return;
            await WebView.CoreWebView2.ExecuteScriptAsync(SpeedreaderScript);
            ShowIslandToast("Đã bật Chế độ đọc nhanh");
        }

        private async void BtnSplitView_Click(object sender, RoutedEventArgs e)
        {
            bool enable = !_splitOpen;
            SetSplitViewOpen(enable);

            if (enable && !_splitViewInitialized && _webViewEnv != null)
            {
                _splitViewInitialized = true;
                try
                {
                    await SplitWebView.EnsureCoreWebView2Async(_webViewEnv);
                    var splitCore = SplitWebView.CoreWebView2;
                    AttachAdblock(splitCore);
                    splitCore.NewWindowRequested += HandleNewWindowRequested;
                    await ApplyCosmeticShieldToCoreAsync(splitCore, isSplit: true);
                    splitCore.Navigate(NormalizeUserInput(TxtSplitUrl.Text));
                }
                catch (Exception ex)
                {
                    _splitViewInitialized = false;
                    ShowIslandToast($"Không mở được Split View: {ex.Message}", 3200);
                }
            }
        }

        private void TxtSplitUrl_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            string url = TxtSplitUrl.Text.Trim();
            if (string.IsNullOrEmpty(url)) return;
            SplitWebView.CoreWebView2?.Navigate(NormalizeUserInput(url));
        }

        private void BtnBookmarkPage_Click(object sender, RoutedEventArgs e)
        {
            string url = TxtUrl.Text.Trim();
            string title = WebView.CoreWebView2?.DocumentTitle ?? "Trang đã lưu";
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
                    RenderNewTabPage();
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
            WebView.CoreWebView2?.OpenDevToolsWindow();
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            _backNudgeX.Impulse(-55.0, SpringParameters.Playful);
            if (WebView.CanGoBack) WebView.GoBack();
        }

        private void BtnForward_Click(object sender, RoutedEventArgs e)
        {
            _forwardNudgeX.Impulse(55.0, SpringParameters.Playful);
            if (WebView.CanGoForward) WebView.GoForward();
        }

        private void BtnReload_Click(object sender, RoutedEventArgs e)
        {
            _reloadAngle.SetTarget(_reloadAngle.Target + 360.0, SpringParameters.Smooth);
            WebView.Reload();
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
            WebView.Focus();
        }
    }
}
