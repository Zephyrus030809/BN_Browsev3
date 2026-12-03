#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LocalMediaBrowser
{
    public partial class MainWindow
    {
        // ════════════════════════ ĐA THẺ & SPLIT VIEW: QUẢN LÝ VÒNG ĐỜI WEBVIEW2 ════════════════════════
        //
        // - Mỗi thẻ sở hữu một WebView2CompositionControl độc lập trong WebViewsHost.
        // - Thẻ ẩn/không hoạt động được hạ MemoryUsageTargetLevel = Low để tiết kiệm RAM/GPU; thẻ đang chọn đặt Normal.
        // - Split View dùng chung CoreWebView2Environment với các thẻ chính, khởi tạo hoàn toàn bất đồng bộ (không khoá UI),
        //   và gỡ toàn bộ event handler trước khi gọi Dispose() khi đóng Split View.

        private sealed class FrameListenerBinding
        {
            public FrameListenerBinding(
                CoreWebView2Frame frame,
                EventHandler<CoreWebView2WebMessageReceivedEventArgs> msgHandler,
                EventHandler<object> destroyedHandler)
            {
                Frame = frame;
                MsgHandler = msgHandler;
                DestroyedHandler = destroyedHandler;
            }

            public CoreWebView2Frame Frame { get; }
            public EventHandler<CoreWebView2WebMessageReceivedEventArgs> MsgHandler { get; }
            public EventHandler<object> DestroyedHandler { get; }
        }

        private sealed class TabWebViewHost
        {
            public TabWebViewHost(BrowserTabItem tab, WebView2CompositionControl view)
            {
                Tab = tab;
                View = view;
            }

            public BrowserTabItem Tab { get; }
            public WebView2CompositionControl View { get; }
            public CoreWebView2? Core { get; set; }

            public TaskCompletionSource<CoreWebView2?> Ready { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool NavigateWhenReady { get; set; }
            public bool HasNavigated { get; set; }
            public bool IsClosed { get; set; }

            public string TopLevelNavigationUri { get; set; } = string.Empty;
            public string LastBasePageUrl { get; set; } = string.Empty;
            public string LastPageKey { get; set; } = string.Empty;
            public string? CosmeticScriptId { get; set; }
            public int MediaGeneration { get; set; }

            // Lưu tham chiếu tất cả handler để huỷ đăng ký sạch sẽ trước khi Dispose()
            public EventHandler<CoreWebView2WebMessageReceivedEventArgs>? WebMessageHandler { get; set; }
            public EventHandler<CoreWebView2FrameCreatedEventArgs>? FrameCreatedHandler { get; set; }
            public EventHandler<CoreWebView2WebResourceRequestedEventArgs>? AdblockHandler { get; set; }
            public EventHandler<CoreWebView2WebResourceResponseReceivedEventArgs>? ResourceResponseHandler { get; set; }
            public EventHandler<CoreWebView2NewWindowRequestedEventArgs>? NewWindowHandler { get; set; }
            public EventHandler<object>? WindowCloseHandler { get; set; }
            public EventHandler<CoreWebView2NavigationStartingEventArgs>? NavStartingHandler { get; set; }
            public EventHandler<CoreWebView2SourceChangedEventArgs>? SourceChangedHandler { get; set; }
            public EventHandler<object>? DocTitleHandler { get; set; }
            public EventHandler<CoreWebView2NavigationCompletedEventArgs>? NavCompletedHandler { get; set; }
            public EventHandler<object>? HistoryChangedHandler { get; set; }
            public List<FrameListenerBinding> FrameBindings { get; } = new();
        }

        private sealed class SplitWebViewSession
        {
            public SplitWebViewSession(WebView2CompositionControl view) => View = view;

            public WebView2CompositionControl View { get; }
            public CoreWebView2? Core { get; set; }
            public bool IsClosed { get; set; }
            public bool HasNavigated { get; set; }
            public string TopLevelNavigationUri { get; set; } = string.Empty;
            public string? CosmeticScriptId { get; set; }

            public EventHandler<CoreWebView2WebMessageReceivedEventArgs>? WebMessageHandler { get; set; }
            public EventHandler<CoreWebView2FrameCreatedEventArgs>? FrameCreatedHandler { get; set; }
            public EventHandler<CoreWebView2WebResourceRequestedEventArgs>? AdblockHandler { get; set; }
            public EventHandler<CoreWebView2WebResourceResponseReceivedEventArgs>? ResourceResponseHandler { get; set; }
            public EventHandler<CoreWebView2NewWindowRequestedEventArgs>? NewWindowHandler { get; set; }
            public EventHandler<CoreWebView2NavigationStartingEventArgs>? NavStartingHandler { get; set; }
            public EventHandler<CoreWebView2SourceChangedEventArgs>? SourceChangedHandler { get; set; }
            public EventHandler<CoreWebView2NavigationCompletedEventArgs>? NavCompletedHandler { get; set; }
            public List<FrameListenerBinding> FrameBindings { get; } = new();
        }

        private readonly Dictionary<int, TabWebViewHost> _tabHosts = new();
        private SplitWebViewSession? _splitSession;

        private readonly TaskCompletionSource<CoreWebView2Environment?> _envReady =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private CoreWebView2ControllerOptions? _privateControllerOptions;
        private bool _privateModeUnsupported;

        private TabWebViewHost? ActiveHost => _tabHosts.TryGetValue(_currentTabId, out var h) ? h : null;
        private CoreWebView2? ActiveCore => ActiveHost?.Core;

        /// <summary>Core dùng cho thao tác cấp profile (tiện ích mở rộng, trích xuất cookie...): mọi thẻ dùng chung một profile.</summary>
        private CoreWebView2? ProfileCore => ActiveCore ?? _tabHosts.Values.FirstOrDefault(h => h.Core != null)?.Core ?? _splitSession?.Core;
        private bool IsActive(TabWebViewHost host) => !host.IsClosed && host.Tab.TabId == _currentTabId;

        private static void SetTabMemoryTarget(CoreWebView2? core, bool isActiveTab)
        {
            if (core == null) return;
            try
            {
                core.MemoryUsageTargetLevel = isActiveTab
                    ? CoreWebView2MemoryUsageTargetLevel.Normal
                    : CoreWebView2MemoryUsageTargetLevel.Low;
            }
            catch { }
        }

        // ════════════════════════ VÒNG ĐỜI THẺ ════════════════════════

        private TabWebViewHost CreateNewTab(string initialUrl, bool switchToTab, bool navigateOnReady = true, bool openedFromPage = false)
        {
            int newId = _nextTabId++;
            var tab = new BrowserTabItem
            {
                TabId = newId,
                Title = initialUrl == "bn://newtab" ? "Thẻ mới" : initialUrl,
                Url = initialUrl,
                IsEntering = true
            };

            EnsureTabMediaState(newId);

            int insertAt = _openTabs.Count;
            if (openedFromPage)
            {
                int cur = _openTabs.ToList().FindIndex(t => t.TabId == _currentTabId);
                if (cur >= 0) insertAt = cur + 1;
            }
            _openTabs.Insert(insertAt, tab);

            var host = CreateTabHost(tab, navigateOnReady);

            if (switchToTab) SwitchToTab(tab);
            else ScheduleActiveTabGeometryUpdate();

            return host;
        }

        private void EnsureTabMediaState(int tabId)
        {
            if (!_tabMediaMap.ContainsKey(tabId))
                _tabMediaMap[tabId] = new ObservableCollection<DetectedMediaItem>();
            if (!_tabDeduplicationSet.ContainsKey(tabId))
                _tabDeduplicationSet[tabId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private TabWebViewHost CreateTabHost(BrowserTabItem tab, bool navigateOnReady)
        {
            if (_tabHosts.TryGetValue(tab.TabId, out var existing)) return existing;

            var view = new WebView2CompositionControl
            {
                Visibility = Visibility.Hidden,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            try { view.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0x07, 0x0A, 0x12); } catch { }

            WebViewsHost.Children.Add(view);

            var host = new TabWebViewHost(tab, view) { NavigateWhenReady = navigateOnReady };
            _tabHosts[tab.TabId] = host;

            _ = InitializeTabWebViewAsync(host);
            return host;
        }

        private void UnwireTabCore(TabWebViewHost host)
        {
            var core = host.Core;
            if (core != null)
            {
                try { if (host.WebMessageHandler != null) core.WebMessageReceived -= host.WebMessageHandler; } catch { }
                try { if (host.FrameCreatedHandler != null) core.FrameCreated -= host.FrameCreatedHandler; } catch { }
                try { if (host.AdblockHandler != null) core.WebResourceRequested -= host.AdblockHandler; } catch { }
                try { if (host.ResourceResponseHandler != null) core.WebResourceResponseReceived -= host.ResourceResponseHandler; } catch { }
                try { if (host.NewWindowHandler != null) core.NewWindowRequested -= host.NewWindowHandler; } catch { }
                try { if (host.WindowCloseHandler != null) core.WindowCloseRequested -= host.WindowCloseHandler; } catch { }
                try { if (host.NavStartingHandler != null) core.NavigationStarting -= host.NavStartingHandler; } catch { }
                try { if (host.SourceChangedHandler != null) core.SourceChanged -= host.SourceChangedHandler; } catch { }
                try { if (host.DocTitleHandler != null) core.DocumentTitleChanged -= host.DocTitleHandler; } catch { }
                try { if (host.NavCompletedHandler != null) core.NavigationCompleted -= host.NavCompletedHandler; } catch { }
                try { if (host.HistoryChangedHandler != null) core.HistoryChanged -= host.HistoryChangedHandler; } catch { }
            }

            UnwireFrameBindings(host.FrameBindings);
            host.Core = null;
        }

        private static void UnwireFrameBindings(List<FrameListenerBinding> bindings)
        {
            foreach (var b in bindings.ToList())
            {
                try { b.Frame.WebMessageReceived -= b.MsgHandler; } catch { }
                try { b.Frame.Destroyed -= b.DestroyedHandler; } catch { }
            }
            bindings.Clear();
        }

        private void DestroyTabHost(int tabId)
        {
            if (!_tabHosts.Remove(tabId, out var host)) return;

            host.IsClosed = true;
            host.Ready.TrySetResult(null);
            UnwireTabCore(host);
            WebViewsHost.Children.Remove(host.View);
            try { host.View.Dispose(); } catch { }
        }

        private void DisposeAllWebViews()
        {
            foreach (var id in _tabHosts.Keys.ToList())
                DestroyTabHost(id);

            CloseSplitViewAndDispose(animate: false);
        }

        private async Task EnsureWebViewWithWindowProfileAsync(WebView2CompositionControl view, CoreWebView2Environment env)
        {
            if (_isPrivateWindow && !_privateModeUnsupported)
            {
                try
                {
                    _privateControllerOptions ??= CreatePrivateControllerOptions(env);
                    await view.EnsureCoreWebView2Async(env, _privateControllerOptions);
                    return;
                }
                catch
                {
                    _privateModeUnsupported = true;
                }
            }

            await view.EnsureCoreWebView2Async(env);
        }

        private void SwitchToTab(BrowserTabItem targetTab)
        {
            if (targetTab.TabId == _currentTabId && targetTab.IsSelected) return;

            foreach (var t in _openTabs) t.IsSelected = (t.TabId == targetTab.TabId);

            _currentTabId = targetTab.TabId;
            EnsureTabMediaState(_currentTabId);
            var host = CreateTabHost(targetTab, navigateOnReady: true);

            foreach (var h in _tabHosts.Values)
            {
                bool active = ReferenceEquals(h, host);
                h.View.Visibility = active ? Visibility.Visible : Visibility.Hidden;
                SetTabMemoryTarget(h.Core, isActiveTab: active);
            }

            LstDetectedMedia.ItemsSource = _tabMediaMap[_currentTabId];
            _mediaSheet.Close();
            RefreshDynamicIslandState();
            ScheduleActiveTabGeometryUpdate();
            BringActiveTabIntoView();

            TxtUrl.Text = targetTab.Url;
            UpdateBookmarkIconState(targetTab.Url);
            UpdateNavButtons();

            GlassManager.Instance.SetBackdropSource(host.View);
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
                int idx = _openTabs.IndexOf(tab);
                var next = idx + 1 < _openTabs.Count ? _openTabs[idx + 1] : _openTabs[idx - 1];
                SwitchToTab(next);
            }

            DestroyTabHost(tab.TabId);

            tab.IsSelected = false;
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

        private void ReopenClosedTab(BrowserTabItem closedTab)
        {
            _recentlyClosedTabs.Remove(closedTab);
            if (_openTabs.Contains(closedTab)) { SwitchToTab(closedTab); return; }

            closedTab.IsEntering = true;
            closedTab.IsSelected = false;
            EnsureTabMediaState(closedTab.TabId);
            _openTabs.Add(closedTab);
            CreateTabHost(closedTab, navigateOnReady: true);
            SwitchToTab(closedTab);
        }

        // ════════════════════════ KHỞI TẠO WEBVIEW CHO TỪNG THẺ ════════════════════════

        private async Task InitializeTabWebViewAsync(TabWebViewHost host)
        {
            var env = await _envReady.Task;
            if (env == null || host.IsClosed)
            {
                host.Ready.TrySetResult(null);
                return;
            }

            try
            {
                await EnsureWebViewWithWindowProfileAsync(host.View, env);
            }
            catch (Exception ex)
            {
                host.Ready.TrySetResult(null);
                if (!host.IsClosed) ShowIslandToast($"Không khởi tạo được thẻ: {ex.Message}", 3200);
                return;
            }

            if (host.IsClosed || host.View.CoreWebView2 == null)
            {
                host.Ready.TrySetResult(null);
                return;
            }

            var core = host.View.CoreWebView2;
            host.Core = core;

            try { await WireTabCoreAsync(host, core); } catch { }

            if (host.IsClosed)
            {
                UnwireTabCore(host);
                host.Ready.TrySetResult(null);
                return;
            }

            SetTabMemoryTarget(core, isActiveTab: IsActive(host));
            host.Ready.TrySetResult(core);

            if (IsActive(host)) UpdateNavButtons();
            if (host.NavigateWhenReady)
            {
                host.NavigateWhenReady = false;
                NavigateHost(host, host.Tab.Url);
            }
        }

        private static CoreWebView2ControllerOptions CreatePrivateControllerOptions(CoreWebView2Environment env)
        {
            var opts = env.CreateCoreWebView2ControllerOptions();
            opts.IsInPrivateModeEnabled = true;
            return opts;
        }

        private void AttachIframeMessageBridge(
            CoreWebView2 core,
            List<FrameListenerBinding> bindings,
            Func<bool> isClosed,
            Action<string> onWebMessage)
        {
            core.FrameCreated += OnFrameCreated;
            return;

            void OnFrameCreated(object? s, CoreWebView2FrameCreatedEventArgs e)
            {
                if (isClosed()) return;
                var frame = e.Frame;
                FrameListenerBinding? binding = null;

                EventHandler<CoreWebView2WebMessageReceivedEventArgs> msgHandler = (_, msgArgs) =>
                {
                    if (isClosed()) return;
                    try
                    {
                        string? raw = msgArgs.TryGetWebMessageAsString();
                        if (!string.IsNullOrEmpty(raw)) onWebMessage(raw);
                    }
                    catch { }
                };

                EventHandler<object> destroyedHandler = (_, _) =>
                {
                    if (binding != null)
                    {
                        try { frame.WebMessageReceived -= binding.MsgHandler; } catch { }
                        try { frame.Destroyed -= binding.DestroyedHandler; } catch { }
                        bindings.Remove(binding);
                    }
                };

                binding = new FrameListenerBinding(frame, msgHandler, destroyedHandler);
                bindings.Add(binding);
                frame.WebMessageReceived += msgHandler;
                frame.Destroyed += destroyedHandler;
            }
        }

        private async Task WireTabCoreAsync(TabWebViewHost host, CoreWebView2 core)
        {
            try
            {
                Directory.CreateDirectory(AssetsDir);
                core.SetVirtualHostNameToFolderMapping("bn.assets", AssetsDir, CoreWebView2HostResourceAccessKind.Allow);
            }
            catch { }

            void ProcessWebMessage(string raw)
            {
                if (raw == "bn-scroll")
                {
                    if (IsActive(host)) GlassManager.Instance.Poke();
                    return;
                }
                HandleDomMediaMessage(host, core, raw);
            }

            host.WebMessageHandler = (_, e) =>
            {
                if (host.IsClosed) return;
                try
                {
                    string? raw = e.TryGetWebMessageAsString();
                    if (!string.IsNullOrEmpty(raw)) ProcessWebMessage(raw);
                }
                catch { }
            };
            core.WebMessageReceived += host.WebMessageHandler;

            // Bắt postMessage từ cả các <iframe> nhúng video (YouTube embed, Vimeo, trình phát bên thứ ba...)
            host.FrameCreatedHandler = (_, e) =>
            {
                if (host.IsClosed) return;
                var frame = e.Frame;
                FrameListenerBinding? binding = null;

                EventHandler<CoreWebView2WebMessageReceivedEventArgs> msgHandler = (_, msgArgs) =>
                {
                    if (host.IsClosed) return;
                    try
                    {
                        string? raw = msgArgs.TryGetWebMessageAsString();
                        if (!string.IsNullOrEmpty(raw)) ProcessWebMessage(raw);
                    }
                    catch { }
                };

                EventHandler<object> destroyedHandler = (_, _) =>
                {
                    if (binding != null)
                    {
                        try { frame.WebMessageReceived -= binding.MsgHandler; } catch { }
                        try { frame.Destroyed -= binding.DestroyedHandler; } catch { }
                        host.FrameBindings.Remove(binding);
                    }
                };

                binding = new FrameListenerBinding(frame, msgHandler, destroyedHandler);
                host.FrameBindings.Add(binding);
                frame.WebMessageReceived += msgHandler;
                frame.Destroyed += destroyedHandler;
            };
            core.FrameCreated += host.FrameCreatedHandler;

            try { await core.AddScriptToExecuteOnDocumentCreatedAsync(GlassScrollProbe); } catch { }
            try { await core.AddScriptToExecuteOnDocumentCreatedAsync(DomMediaProbeScript); } catch { }

            host.AdblockHandler = AttachAdblock(core, () => host.TopLevelNavigationUri);
            host.ResourceResponseHandler = (_, e) => OnWebResourceResponseReceived(host, core, e);
            core.WebResourceResponseReceived += host.ResourceResponseHandler;

            host.NewWindowHandler = HandleNewWindowRequested;
            core.NewWindowRequested += host.NewWindowHandler;

            host.WindowCloseHandler = (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (!host.IsClosed && _openTabs.Contains(host.Tab)) CloseTabInternal(host.Tab);
            });
            core.WindowCloseRequested += host.WindowCloseHandler;

            try { host.CosmeticScriptId = await ReapplyCosmeticShieldAsync(core, host.CosmeticScriptId, executeNow: false); } catch { }

            host.NavStartingHandler = (_, e) =>
            {
                host.HasNavigated = true;
                host.TopLevelNavigationUri = e.Uri;
                bool active = IsActive(host);

                if (!e.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    host.Tab.Url = e.Uri;
                    if (!_isPrivateWindow) _browsingHistory.Add($"{DateTime.Now:HH:mm} - {e.Uri}");
                    if (active)
                    {
                        TxtUrl.Text = e.Uri;
                        UpdateBookmarkIconState(e.Uri);
                    }
                }

                string newBaseUrl = e.Uri.Split('#')[0];
                if (!string.Equals(host.LastBasePageUrl, newBaseUrl, StringComparison.OrdinalIgnoreCase))
                {
                    host.LastBasePageUrl = newBaseUrl;
                    ClearTabMedia(host);
                }
            };
            core.NavigationStarting += host.NavStartingHandler;

            host.SourceChangedHandler = (_, e) =>
            {
                if (e.IsNewDocument) return;
                string src = core.Source ?? string.Empty;
                if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;

                host.Tab.Url = src;
                if (IsActive(host))
                {
                    TxtUrl.Text = src;
                    UpdateBookmarkIconState(src);
                }

                string pageKey = GetPageKey(src);
                if (!string.Equals(host.LastPageKey, pageKey, StringComparison.OrdinalIgnoreCase))
                {
                    host.LastPageKey = pageKey;
                    ClearTabMedia(host);
                }

                // SPA điều hướng (YouTube Watch / Shorts / Reels / TikTok...): kiểm tra URL trang xem video ngay.
                TryRegisterStreamingPageUrl(host, core, src);
            };
            core.SourceChanged += host.SourceChangedHandler;

            host.DocTitleHandler = (_, _) =>
            {
                UpdateTabTitle(host);
                RefreshTabMediaTitles(host);
            };
            core.DocumentTitleChanged += host.DocTitleHandler;

            host.NavCompletedHandler = (_, _) =>
            {
                UpdateTabTitle(host);
                string currentSrc = core.Source ?? string.Empty;
                host.LastPageKey = GetPageKey(currentSrc);
                TryRegisterStreamingPageUrl(host, core, currentSrc);

                if (IsActive(host))
                {
                    GlassManager.Instance.Poke();
                    ScheduleActiveTabGeometryUpdate();
                }
            };
            core.NavigationCompleted += host.NavCompletedHandler;

            host.HistoryChangedHandler = (_, _) => { if (IsActive(host)) UpdateNavButtons(); };
            core.HistoryChanged += host.HistoryChangedHandler;
        }

        private void UpdateTabTitle(TabWebViewHost host)
        {
            if (host.IsClosed || host.Core == null) return;
            if (host.Tab.Url == "bn://newtab") { host.Tab.Title = "Thẻ mới"; return; }
            string title = host.Core.DocumentTitle;
            if (!string.IsNullOrWhiteSpace(title)) host.Tab.Title = title;
        }

        // ════════════════════════ SPLIT VIEW BẤT ĐỒNG BỘ & HỦY SẠCH TRƯỚC KHI DISPOSE ════════════════════════

        private async Task OpenSplitViewAsync()
        {
            if (_splitSession != null && !_splitSession.IsClosed) return;

            var view = new WebView2CompositionControl
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            try { view.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0x0A, 0x0E, 0x17); } catch { }

            SplitWebViewHost.Children.Clear();
            SplitWebViewHost.Children.Add(view);

            var session = new SplitWebViewSession(view);
            _splitSession = session;

            SetSplitViewOpen(true);

            // Nhường luồng UI hoàn tất khung hình mở bảng chia đôi trước khi khởi tạo COM controller của WebView2.
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (session.IsClosed || !ReferenceEquals(_splitSession, session)) return;

            var env = await _envReady.Task;
            if (env == null || session.IsClosed || !ReferenceEquals(_splitSession, session)) return;

            try
            {
                await EnsureWebViewWithWindowProfileAsync(view, env);
            }
            catch (Exception ex)
            {
                if (!session.IsClosed && ReferenceEquals(_splitSession, session))
                {
                    CloseSplitViewAndDispose(animate: true);
                    ShowIslandToast($"Không mở được Split View: {ex.Message}", 3200);
                }
                return;
            }

            if (session.IsClosed || !ReferenceEquals(_splitSession, session) || view.CoreWebView2 == null)
            {
                UnwireAndDisposeSplitSession(session);
                return;
            }

            var splitCore = view.CoreWebView2;
            session.Core = splitCore;

            try
            {
                await WireSplitCoreAsync(session, splitCore);
                if (!session.IsClosed && ReferenceEquals(_splitSession, session))
                {
                    string target = NormalizeUserInput(TxtSplitUrl.Text);
                    TxtSplitUrl.Text = target;
                    splitCore.Navigate(target);
                }
            }
            catch (Exception ex)
            {
                if (!session.IsClosed) ShowIslandToast($"Lỗi khởi tạo Split View: {ex.Message}", 3200);
            }
        }

        private async Task WireSplitCoreAsync(SplitWebViewSession session, CoreWebView2 splitCore)
        {
            void ProcessSplitMessage(string raw)
            {
                if (raw == "bn-scroll") return;
                var activeHost = ActiveHost;
                if (activeHost != null) HandleDomMediaMessage(activeHost, splitCore, raw);
            }

            session.WebMessageHandler = (_, e) =>
            {
                if (session.IsClosed) return;
                try
                {
                    string? raw = e.TryGetWebMessageAsString();
                    if (!string.IsNullOrEmpty(raw)) ProcessSplitMessage(raw);
                }
                catch { }
            };
            splitCore.WebMessageReceived += session.WebMessageHandler;

            session.FrameCreatedHandler = (_, e) =>
            {
                if (session.IsClosed) return;
                var frame = e.Frame;
                FrameListenerBinding? binding = null;

                EventHandler<CoreWebView2WebMessageReceivedEventArgs> msgHandler = (_, msgArgs) =>
                {
                    if (session.IsClosed) return;
                    try
                    {
                        string? raw = msgArgs.TryGetWebMessageAsString();
                        if (!string.IsNullOrEmpty(raw)) ProcessSplitMessage(raw);
                    }
                    catch { }
                };

                EventHandler<object> destroyedHandler = (_, _) =>
                {
                    if (binding != null)
                    {
                        try { frame.WebMessageReceived -= binding.MsgHandler; } catch { }
                        try { frame.Destroyed -= binding.DestroyedHandler; } catch { }
                        session.FrameBindings.Remove(binding);
                    }
                };

                binding = new FrameListenerBinding(frame, msgHandler, destroyedHandler);
                session.FrameBindings.Add(binding);
                frame.WebMessageReceived += msgHandler;
                frame.Destroyed += destroyedHandler;
            };
            splitCore.FrameCreated += session.FrameCreatedHandler;

            try { await splitCore.AddScriptToExecuteOnDocumentCreatedAsync(DomMediaProbeScript); } catch { }

            session.NavStartingHandler = (_, ev) =>
            {
                session.HasNavigated = true;
                session.TopLevelNavigationUri = ev.Uri;
                if (!ev.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    TxtSplitUrl.Text = ev.Uri;
            };
            splitCore.NavigationStarting += session.NavStartingHandler;

            session.SourceChangedHandler = (_, _) =>
            {
                string src = splitCore.Source ?? string.Empty;
                if (!string.IsNullOrEmpty(src) && !src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    TxtSplitUrl.Text = src;
                    var activeHost = ActiveHost;
                    if (activeHost != null) TryRegisterStreamingPageUrl(activeHost, splitCore, src);
                }
            };
            splitCore.SourceChanged += session.SourceChangedHandler;

            session.NavCompletedHandler = (_, _) =>
            {
                string src = splitCore.Source ?? string.Empty;
                var activeHost = ActiveHost;
                if (activeHost != null) TryRegisterStreamingPageUrl(activeHost, splitCore, src);
            };
            splitCore.NavigationCompleted += session.NavCompletedHandler;

            session.AdblockHandler = AttachAdblock(splitCore, () => session.TopLevelNavigationUri);

            session.ResourceResponseHandler = (_, ev) =>
            {
                var activeHost = ActiveHost;
                if (activeHost != null) OnWebResourceResponseReceived(activeHost, splitCore, ev);
            };
            splitCore.WebResourceResponseReceived += session.ResourceResponseHandler;

            session.NewWindowHandler = HandleNewWindowRequested;
            splitCore.NewWindowRequested += session.NewWindowHandler;

            session.CosmeticScriptId = await ReapplyCosmeticShieldAsync(splitCore, session.CosmeticScriptId, executeNow: false);
        }

        private void CloseSplitViewAndDispose(bool animate = true)
        {
            if (_isDraggingSplit) EndSplitSplitterDrag(SplitViewSplitter);

            var session = _splitSession;
            _splitSession = null;

            if (session != null)
            {
                UnwireAndDisposeSplitSession(session);
            }

            if (animate)
            {
                SetSplitViewOpen(false);
            }
            else
            {
                _splitOpen = false;
                SplitViewSplitter.Visibility = Visibility.Collapsed;
                SplitViewContainer.Visibility = Visibility.Collapsed;
            }
        }

        private void UnwireAndDisposeSplitSession(SplitWebViewSession session)
        {
            session.IsClosed = true;
            var core = session.Core;
            if (core != null)
            {
                // Huỷ đăng ký TOÀN BỘ event handler trước khi gọi Dispose() trên WebView2
                try { if (session.WebMessageHandler != null) core.WebMessageReceived -= session.WebMessageHandler; } catch { }
                try { if (session.FrameCreatedHandler != null) core.FrameCreated -= session.FrameCreatedHandler; } catch { }
                try { if (session.AdblockHandler != null) core.WebResourceRequested -= session.AdblockHandler; } catch { }
                try { if (session.ResourceResponseHandler != null) core.WebResourceResponseReceived -= session.ResourceResponseHandler; } catch { }
                try { if (session.NewWindowHandler != null) core.NewWindowRequested -= session.NewWindowHandler; } catch { }
                try { if (session.NavStartingHandler != null) core.NavigationStarting -= session.NavStartingHandler; } catch { }
                try { if (session.SourceChangedHandler != null) core.SourceChanged -= session.SourceChangedHandler; } catch { }
                try { if (session.NavCompletedHandler != null) core.NavigationCompleted -= session.NavCompletedHandler; } catch { }
            }

            UnwireFrameBindings(session.FrameBindings);
            session.Core = null;

            SplitWebViewHost.Children.Remove(session.View);
            try { session.View.Dispose(); } catch { }
        }

        private void NavigateSplitView(string rawUrl)
        {
            string url = rawUrl.Trim();
            if (string.IsNullOrEmpty(url)) return;
            string normalized = NormalizeUserInput(url);
            TxtSplitUrl.Text = normalized;
            _splitSession?.Core?.Navigate(normalized);
        }

        // ════════════════════════ ĐIỀU HƯỚNG THEO THẺ ════════════════════════

        private void NavigateHost(TabWebViewHost host, string rawInput)
        {
            string raw = rawInput.Trim();
            if (string.IsNullOrEmpty(raw) || host.IsClosed) return;

            host.Tab.Url = raw;

            if (host.Core == null)
            {
                host.NavigateWhenReady = true;
                if (IsActive(host)) TxtUrl.Text = raw;
                return;
            }

            if (raw.Equals("bn://newtab", StringComparison.OrdinalIgnoreCase))
            {
                RenderNewTabPage(host);
                return;
            }

            raw = NormalizeUserInput(raw);
            if (IsActive(host)) TxtUrl.Text = raw;
            host.Core.Navigate(raw);
        }

        // ════════════════════════ CỬA SỔ MỚI (target="_blank", chuột giữa, window.open) ════════════════════════

        private async void HandleNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            string uri = e.Uri ?? string.Empty;
            bool isExtensionPage =
                uri.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
                uri.StartsWith("edge-extension://", StringComparison.OrdinalIgnoreCase);

            e.Handled = true;

            if (_adblockEnabled && !isExtensionPage && (!e.IsUserInitiated || IsAdRequest(uri)))
            {
                IncrementBlockedAds();
                return;
            }

            var mods = System.Windows.Input.Keyboard.Modifiers;
            bool openInBackground = (mods & (System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift))
                                    == System.Windows.Input.ModifierKeys.Control;

            var deferral = e.GetDeferral();
            TabWebViewHost? host = null;
            bool assignedNewWindow = false;
            try
            {
                host = CreateNewTab(string.IsNullOrEmpty(uri) ? "about:blank" : uri,
                                    switchToTab: !openInBackground, navigateOnReady: false, openedFromPage: true);

                var newCore = await host.Ready.Task;
                if (newCore != null && !host.IsClosed)
                {
                    e.NewWindow = newCore;
                    host.HasNavigated = true;
                    assignedNewWindow = true;

                    try { newCore.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All); } catch { }
                    try { newCore.SetVirtualHostNameToFolderMapping("bn.assets", AssetsDir, CoreWebView2HostResourceAccessKind.Allow); } catch { }
                }
            }
            catch
            {
                assignedNewWindow = false;
            }
            finally
            {
                deferral.Complete();
            }

            if (!assignedNewWindow && host != null && !host.IsClosed && host.Core != null && !string.IsNullOrEmpty(uri))
                NavigateHost(host, uri);
        }
    }
}
