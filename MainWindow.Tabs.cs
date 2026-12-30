#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LocalMediaBrowser.Core.Configuration;
using LocalMediaBrowser.Core.Diagnostics;
using LocalMediaBrowser.Core.Navigation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LocalMediaBrowser
{
    public partial class MainWindow
    {
        // ════════════════════════ QUẢN LÝ TRẠNG THÁI TAB NỀN (SLEEPING TABS, LOW-RAM & TAB DISCARD) ════════════════════════
        //
        // Nguyên tắc cốt lõi:
        // 1. MỖI TAB CHỈ DÙNG ĐÚNG MỘT CƠ CHẾ GIẢM RAM (TUYỆT ĐỐI KHÔNG TRỘN LẪN TRÊN CÙNG MỘT TAB):
        //    - Nhóm A (Tab nền không cần chạy script / theo dõi mạng): Đưa vào trạng thái ngủ bằng CoreWebView2.TrySuspendAsync()
        //      SAU khoảng thời gian chờ không hoạt động (IdleSuspendTimeout) để không bị khựng khi chuyển qua lại nhanh giữa 2 tab.
        //      Khi đã gọi TrySuspendAsync(), KHÔNG gán MemoryUsageTargetLevel (vì TrySuspendAsync đã tự hạ về Low).
        //    - Nhóm B (Tab nền vẫn cần chạy script / kết nối mạng: phát âm thanh, đang tải/upload tệp, ghim/giữ thức,
        //      HOẶC khi người dùng thu nhỏ toàn bộ cửa sổ ứng dụng): Chỉ hạ CoreWebView2.MemoryUsageTargetLevel = Low
        //      và KHÔNG gọi TrySuspendAsync(). Khi tab hoặc cửa sổ kích hoạt lại, khôi phục tường minh về Normal.
        // 2. Trang Thẻ Mới ("aurelius://newtab", tương thích ngược với "bn://newtab") dựng 100% bằng WPF XAML thuần -> KHÔNG khởi tạo WebView2 cho đến khi điều hướng tới URL thực.
        // 3. Tab Discard: Khi mở song song nhiều tab (>= 10 tab), các tab nền quá lâu không mở (>= 15 phút) và không nằm trong
        //    danh sách loại trừ sẽ được lưu lại URL + Title rồi Dispose hoàn toàn WebView2; chỉ nạp lại khi người dùng bấm vào.

        private enum TabMemoryMode
        {
            Normal = 0,          // Đang hoạt động bình thường (MemoryUsageTargetLevel.Normal)
            LowMemoryTarget = 1, // Chỉ hạ MemoryUsageTargetLevel = Low (tab nền chạy script/audio/download hoặc cửa sổ Minimized)
            Suspended = 2        // Đang ngủ qua CoreWebView2.TrySuspendAsync() (tuyệt đối không ghi đè MemoryUsageTargetLevel)
        }

        private static readonly TimeSpan IdleSuspendTimeout = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan IdleDiscardTimeout = TimeSpan.FromMinutes(15);
        private const int TabDiscardOpenCountThreshold = 10;

        private DispatcherTimer? _backgroundTabTimer;
        private int _activeDownloadTabId = -1;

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

        private sealed class DownloadListenerBinding
        {
            public DownloadListenerBinding(
                CoreWebView2DownloadOperation operation,
                EventHandler<object> stateChangedHandler)
            {
                Operation = operation;
                StateChangedHandler = stateChangedHandler;
            }

            public CoreWebView2DownloadOperation Operation { get; }
            public EventHandler<object> StateChangedHandler { get; }
        }

        private sealed class TabWebViewHost
        {
            public TabWebViewHost(BrowserTabItem tab, WebView2CompositionControl view)
            {
                Tab = tab;
                View = view;
                LastActiveUtc = DateTime.UtcNow;
            }

            public BrowserTabItem Tab { get; }
            public WebView2CompositionControl? View { get; set; }
            public CoreWebView2? Core { get; set; }

            public TaskCompletionSource<CoreWebView2?> Ready { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool NavigateWhenReady { get; set; }
            public bool HasNavigated { get; set; }
            public bool IsClosed { get; set; }

            // Trạng thái bộ nhớ & hoạt động nền
            public TabMemoryMode CurrentMemoryMode { get; set; } = TabMemoryMode.Normal;
            public DateTime LastActiveUtc { get; set; }
            public bool IsSuspending { get; set; }
            public bool HasActiveUploadOrRealtimeTask { get; set; }
            public bool PendingCosmeticRefresh { get; set; }
            public bool PendingCleanViewRefresh { get; set; }

            public string TopLevelNavigationUri { get; set; } = string.Empty;
            public string LastRewrittenNavigationUrl { get; set; } = string.Empty;
            public string LastBasePageUrl { get; set; } = string.Empty;
            public string LastPageKey { get; set; } = string.Empty;
            public string LastCosmeticHost { get; set; } = string.Empty;
            public string? CosmeticScriptId { get; set; }
            public string? YouTubeShieldScriptId { get; set; }
            public string? CleanViewScriptId { get; set; }
            public string? ReferrerPolicyScriptId { get; set; }
            public long LastValidLinkClickTick { get; set; }
            public int MediaGeneration { get; set; }

            // Trạng thái Preview Detector theo thẻ (tự đặt lại khi điều hướng trang cấp cao nhất hoặc đóng thẻ)
            public bool TabHasPreviewApiHint { get; set; }
            public string TabPreviewApiIndicator { get; set; } = string.Empty;
            public CancellationTokenSource PreviewAnalysisCts { get; set; } = new();

            // Danh sách tên Host Object (nếu có đăng ký) để RemoveHostObjectFromScript sạch sẽ khi đóng tab
            public HashSet<string> RegisteredHostObjects { get; } = new(StringComparer.Ordinal);

            // Lưu tham chiếu tường minh mọi delegate để gỡ (-=) và xoá null trước khi Dispose() (chống rò rỉ closure)
            public EventHandler<CoreWebView2WebMessageReceivedEventArgs>? WebMessageHandler { get; set; }
            public EventHandler<CoreWebView2FrameCreatedEventArgs>? FrameCreatedHandler { get; set; }
            public EventHandler<CoreWebView2WebResourceRequestedEventArgs>? AdblockHandler { get; set; }
            public EventHandler<CoreWebView2WebResourceResponseReceivedEventArgs>? ResourceResponseHandler { get; set; }
            public EventHandler<CoreWebView2NewWindowRequestedEventArgs>? NewWindowHandler { get; set; }
            public EventHandler<CoreWebView2NavigationStartingEventArgs>? FrameNavStartingHandler { get; set; }
            public EventHandler<object>? WindowCloseHandler { get; set; }
            public EventHandler<CoreWebView2NavigationStartingEventArgs>? NavStartingHandler { get; set; }
            public EventHandler<CoreWebView2SourceChangedEventArgs>? SourceChangedHandler { get; set; }
            public EventHandler<object>? DocTitleHandler { get; set; }
            public EventHandler<CoreWebView2NavigationCompletedEventArgs>? NavCompletedHandler { get; set; }
            public EventHandler<object>? HistoryChangedHandler { get; set; }
            public EventHandler<object>? AudioPlayingChangedHandler { get; set; }
            public EventHandler<object>? FullScreenChangedHandler { get; set; }
            public EventHandler<CoreWebView2DownloadStartingEventArgs>? DownloadStartingHandler { get; set; }

            public List<FrameListenerBinding> FrameBindings { get; } = new();
            public List<DownloadListenerBinding> ActiveDownloads { get; } = new();
        }

        private sealed class SplitWebViewSession
        {
            public SplitWebViewSession(WebView2CompositionControl view) => View = view;

            public WebView2CompositionControl? View { get; set; }
            public CoreWebView2? Core { get; set; }
            public bool IsClosed { get; set; }
            public bool HasNavigated { get; set; }
            public string TopLevelNavigationUri { get; set; } = string.Empty;
            public string LastRewrittenNavigationUrl { get; set; } = string.Empty;
            public string LastCosmeticHost { get; set; } = string.Empty;
            public string? CosmeticScriptId { get; set; }
            public string? YouTubeShieldScriptId { get; set; }
            public string? CleanViewScriptId { get; set; }
            public long LastValidLinkClickTick { get; set; }
            public HashSet<string> RegisteredHostObjects { get; } = new(StringComparer.Ordinal);

            public EventHandler<CoreWebView2WebMessageReceivedEventArgs>? WebMessageHandler { get; set; }
            public EventHandler<CoreWebView2FrameCreatedEventArgs>? FrameCreatedHandler { get; set; }
            public EventHandler<CoreWebView2WebResourceRequestedEventArgs>? AdblockHandler { get; set; }
            public EventHandler<CoreWebView2WebResourceResponseReceivedEventArgs>? ResourceResponseHandler { get; set; }
            public EventHandler<CoreWebView2NewWindowRequestedEventArgs>? NewWindowHandler { get; set; }
            public EventHandler<CoreWebView2NavigationStartingEventArgs>? FrameNavStartingHandler { get; set; }
            public EventHandler<CoreWebView2NavigationStartingEventArgs>? NavStartingHandler { get; set; }
            public EventHandler<CoreWebView2SourceChangedEventArgs>? SourceChangedHandler { get; set; }
            public EventHandler<CoreWebView2NavigationCompletedEventArgs>? NavCompletedHandler { get; set; }
            public EventHandler<object>? FullScreenChangedHandler { get; set; }
            public List<FrameListenerBinding> FrameBindings { get; } = new();
        }

        private readonly Dictionary<int, TabWebViewHost> _tabHosts = new();
        private readonly List<OAuthPopupWindow> _oauthPopups = new();
        private SplitWebViewSession? _splitSession;

        // Dùng chung DUY NHẤT một CoreWebView2Environment trên toàn tiến trình ứng dụng (mọi tab, Split View và Cửa sổ Riêng tư).
        private static readonly object s_envSync = new();
        private static Task<CoreWebView2Environment?>? s_sharedEnvTask;
        private static bool s_sharedExtensionsAvailable = true;

        private CoreWebView2ControllerOptions? _privateControllerOptions;
        private bool _privateModeUnsupported;

        private BrowserTabItem? ActiveTabItem => _openTabs.FirstOrDefault(t => t.TabId == _currentTabId);
        private TabWebViewHost? ActiveHost => _tabHosts.TryGetValue(_currentTabId, out var h) ? h : null;
        private CoreWebView2? ActiveCore => ActiveHost?.Core;

        /// <summary>Core dùng cho thao tác cấp profile (tiện ích mở rộng, trích xuất cookie...).</summary>
        private CoreWebView2? ProfileCore => ActiveCore ?? _tabHosts.Values.FirstOrDefault(h => h.Core != null)?.Core ?? _splitSession?.Core;
        private bool IsActiveHost(TabWebViewHost host) => !host.IsClosed && host.Tab.TabId == _currentTabId;

        private FrameworkElement ActiveBackdropElement
        {
            get
            {
                var tab = ActiveTabItem;
                if (tab != null && IsNewTabUrl(tab.Url))
                    return NewTabXamlRoot;
                return ActiveHost?.View ?? (FrameworkElement)WebViewsHost;
            }
        }

        // ════════════════════════ BỘ HẸN GIỜ & PHÂN LOẠI RAM CHO TAB NỀN ════════════════════════

        private void StartBackgroundTabMaintenanceTimer()
        {
            if (_backgroundTabTimer != null) return;
            _backgroundTabTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(20)
            };
            _backgroundTabTimer.Tick += async (_, _) => await RunBackgroundTabMaintenanceAsync();
            _backgroundTabTimer.Start();
        }

        private void StopBackgroundTabMaintenanceTimer()
        {
            _backgroundTabTimer?.Stop();
            _backgroundTabTimer = null;
        }

        /// <summary>
        /// Kiểm tra xem một tab nền có nằm trong danh sách loại trừ khỏi TrySuspendAsync / Tab Discard hay không:
        /// - Đang phát âm thanh (CoreWebView2.IsDocumentPlayingAudio == true kể cả khi tab bị mute).
        /// - Đang tải xuống hoặc tải lên tệp (WebView2 DownloadStarting, bộ tải media tích hợp, hoặc input/XHR upload).
        /// - Đang chạy tác vụ nền quan trọng (WebRTC, tab đã Ghim, hoặc người dùng bật "Giữ thẻ chạy nền").
        /// </summary>
        private bool RequiresBackgroundExecution(TabWebViewHost host)
        {
            if (host.Tab.IsPinned || host.Tab.KeepAwakeInBackground) return true;
            if (host.HasActiveUploadOrRealtimeTask) return true;
            if (host.ActiveDownloads.Count > 0) return true;
            if (_isDownloadingActive && _activeDownloadTabId == host.Tab.TabId) return true;

            var core = host.Core;
            if (core != null)
            {
                try
                {
                    if (core.IsDocumentPlayingAudio) return true;
                }
                catch { }
            }

            return false;
        }

        /// <summary>
        /// Áp dụng chính sách bộ nhớ khi một tab vừa chuyển xuống chạy nền (KHÔNG trộn lẫn 2 cơ chế):
        /// - Nếu tab cần chạy script/mạng (phát nhạc, tải tệp, ghim, giữ thức): dùng MemoryUsageTargetLevel = Low.
        /// - Nếu tab bình thường không cần chạy nền: giữ nguyên Normal trong giai đoạn đệm (IdleSuspendTimeout)
        ///   để chuyển qua lại không khựng, sau đó bộ hẹn giờ sẽ gọi TrySuspendAsync().
        /// </summary>
        private void ApplyDeactivatedTabPolicy(TabWebViewHost host)
        {
            host.LastActiveUtc = DateTime.UtcNow;
            var core = host.Core;
            if (core == null || host.IsClosed) return;

            try
            {
                // Tuyệt đối không ghi đè MemoryUsageTargetLevel nếu tab đang ở trạng thái Suspended.
                if (core.IsSuspended || host.CurrentMemoryMode == TabMemoryMode.Suspended)
                {
                    host.CurrentMemoryMode = TabMemoryMode.Suspended;
                    host.Tab.IsSleeping = true;
                    return;
                }

                if (RequiresBackgroundExecution(host))
                {
                    if (host.CurrentMemoryMode != TabMemoryMode.LowMemoryTarget)
                    {
                        core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                        host.CurrentMemoryMode = TabMemoryMode.LowMemoryTarget;
                    }
                }
                else if (WindowState == WindowState.Minimized)
                {
                    if (host.CurrentMemoryMode != TabMemoryMode.LowMemoryTarget)
                    {
                        core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                        host.CurrentMemoryMode = TabMemoryMode.LowMemoryTarget;
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Khôi phục tường minh trạng thái tab khi người dùng mở lại tab hoặc khôi phục cửa sổ từ Minimized:
        /// - Tab ngủ qua TrySuspendAsync() tự thức dậy khi IsVisible = true (và tự trả MemoryUsageTargetLevel về Normal).
        /// - Tab hạ qua MemoryUsageTargetLevel.Low KHÔNG tự về Normal -> bắt buộc gán lại Normal tường minh.
        /// </summary>
        private async void RestoreActiveTabState(TabWebViewHost host)
        {
            host.LastActiveUtc = DateTime.UtcNow;
            host.Tab.IsSleeping = false;

            var core = host.Core;
            if (core == null || host.IsClosed) return;

            try
            {
                if (host.CurrentMemoryMode == TabMemoryMode.Suspended || core.IsSuspended)
                {
                    // Hiển thị lại WebView sẽ tự đánh thức tab; gọi Resume() dự phòng nếu controller chưa kịp đồng bộ.
                    if (core.IsSuspended) core.Resume();
                    host.CurrentMemoryMode = TabMemoryMode.Normal;
                }

                // Always guarantee the currently visible active tab runs at Normal memory priority (never left deprioritized at Low)
                if (WindowState != WindowState.Minimized)
                {
                    if (core.MemoryUsageTargetLevel != CoreWebView2MemoryUsageTargetLevel.Normal)
                        core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                    host.CurrentMemoryMode = TabMemoryMode.Normal;
                }
            }
            catch { }

            if (host.PendingCosmeticRefresh && !host.IsClosed && host.Core != null)
            {
                host.PendingCosmeticRefresh = false;
                try
                {
                    await SyncCoreShieldScriptsAsync(
                        host.Core,
                        host.TopLevelNavigationUri.Length > 0 ? host.TopLevelNavigationUri : host.Tab.Url,
                        executeNow: host.HasNavigated,
                        oldCosmeticId: host.CosmeticScriptId,
                        oldYtId: host.YouTubeShieldScriptId,
                        setIds: (cosId, ytId) =>
                        {
                            host.CosmeticScriptId = cosId;
                            host.YouTubeShieldScriptId = ytId;
                        });
                }
                catch { }
            }

            if (host.PendingCleanViewRefresh && !host.IsClosed && host.Core != null)
            {
                host.PendingCleanViewRefresh = false;
                try
                {
                    await SyncCoreCleanViewScriptAsync(
                        host.Core,
                        host.CleanViewScriptId,
                        id => host.CleanViewScriptId = id);

                    if (host.HasNavigated)
                    {
                        string currentUrl = host.Core.Source ?? host.Tab.Url;
                        bool enabled = LocalMediaBrowser.Core.Content.CleanViewService.Instance.IsEnabledForUrl(currentUrl);
                        await host.Core.ExecuteScriptAsync(LocalMediaBrowser.Core.Content.CleanViewService.BuildImmediateToggleScript(enabled));
                    }
                }
                catch { }
            }
        }

        /// <summary>Xử lý thu nhỏ / khôi phục toàn bộ cửa sổ ứng dụng mà không đè lên các tab đã Suspended.</summary>
        private void HandleWindowMinimizedStateChanged()
        {
            bool minimized = WindowState == WindowState.Minimized;

            foreach (var host in _tabHosts.Values.ToList())
            {
                var core = host.Core;
                if (core == null || host.IsClosed) continue;

                try
                {
                    // Tab đã ngủ qua TrySuspendAsync() đã ở mức Low -> không đụng vào MemoryUsageTargetLevel.
                    if (core.IsSuspended || host.CurrentMemoryMode == TabMemoryMode.Suspended)
                        continue;

                    if (minimized)
                    {
                        if (host.CurrentMemoryMode != TabMemoryMode.LowMemoryTarget)
                        {
                            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                            host.CurrentMemoryMode = TabMemoryMode.LowMemoryTarget;
                        }
                    }
                    else if (IsActiveHost(host))
                    {
                        if (host.CurrentMemoryMode == TabMemoryMode.LowMemoryTarget)
                        {
                            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                            host.CurrentMemoryMode = TabMemoryMode.Normal;
                        }
                    }
                    else if (!RequiresBackgroundExecution(host) && host.CurrentMemoryMode == TabMemoryMode.LowMemoryTarget)
                    {
                        // Tab nền bình thường từng bị hạ Low do Minimize cửa sổ: trả về Normal để chuyển giao sạch sang chu trình Idle Suspend.
                        core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                        host.CurrentMemoryMode = TabMemoryMode.Normal;
                        host.LastActiveUtc = DateTime.UtcNow;
                    }
                }
                catch { }
            }
        }

        private async Task RunBackgroundTabMaintenanceAsync()
        {
            if (WindowState == WindowState.Minimized)
            {
                // Khi cửa sổ đang thu nhỏ, vẫn cho phép Discard các tab quá lâu không dùng nếu mở >= 10 tab.
                TryDiscardLongUnusedTabs();
                return;
            }

            DateTime now = DateTime.UtcNow;

            foreach (var host in _tabHosts.Values.ToList())
            {
                if (host.IsClosed || IsActiveHost(host) || host.Core == null) continue;

                bool needsBg = RequiresBackgroundExecution(host);

                if (needsBg)
                {
                    // Tab cần chạy nền: đảm bảo dùng cơ chế MemoryUsageTargetLevel = Low (nếu chưa bị Suspended).
                    try
                    {
                        if (!host.Core.IsSuspended && host.CurrentMemoryMode == TabMemoryMode.Normal)
                        {
                            host.Core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                            host.CurrentMemoryMode = TabMemoryMode.LowMemoryTarget;
                        }
                    }
                    catch { }
                    continue;
                }

                // Nếu trước đó tab phát âm thanh/tải tệp (đang ở LowMemoryTarget) nhưng nay đã xong:
                // trả tường minh về Normal và đặt lại mốc idle để không trộn 2 cơ chế trên cùng một tab.
                if (host.CurrentMemoryMode == TabMemoryMode.LowMemoryTarget)
                {
                    try
                    {
                        if (!host.Core.IsSuspended)
                            host.Core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                    }
                    catch { }
                    host.CurrentMemoryMode = TabMemoryMode.Normal;
                    host.LastActiveUtc = now;
                    continue;
                }

                if (host.CurrentMemoryMode == TabMemoryMode.Suspended || host.Core.IsSuspended)
                {
                    host.CurrentMemoryMode = TabMemoryMode.Suspended;
                    host.Tab.IsSleeping = true;
                    continue;
                }

                if (now - host.LastActiveUtc >= IdleSuspendTimeout)
                {
                    await TrySuspendBackgroundTabAsync(host);
                }
            }

            TryDiscardLongUnusedTabs();
        }

        private async Task<bool> TrySuspendBackgroundTabAsync(TabWebViewHost host, bool ignoreExclusions = false)
        {
            var core = host.Core;
            var view = host.View;
            if (core == null || view == null || host.IsClosed || host.IsSuspending || IsActiveHost(host))
                return false;

            if (!ignoreExclusions && RequiresBackgroundExecution(host))
                return false;

            try
            {
                if (core.IsSuspended)
                {
                    host.CurrentMemoryMode = TabMemoryMode.Suspended;
                    host.Tab.IsSleeping = true;
                    return true;
                }

                // Đảm bảo tab đã ở trạng thái ẩn hoàn toàn (IsVisible == false) trước khi gọi TrySuspendAsync().
                if (view.Visibility == Visibility.Visible)
                    view.Visibility = Visibility.Hidden;

                if (view.IsVisible)
                {
                    await Dispatcher.Yield(DispatcherPriority.Render);
                    if (host.IsClosed || IsActiveHost(host) || view.IsVisible)
                        return false;
                }

                // Nếu tab đang ở LowMemoryTarget (vd. người dùng bấm "Ngủ thẻ ngay" thủ công), trả về Normal trước để không chồng 2 cơ chế.
                if (host.CurrentMemoryMode == TabMemoryMode.LowMemoryTarget)
                {
                    core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                    host.CurrentMemoryMode = TabMemoryMode.Normal;
                }

                host.IsSuspending = true;
                bool ok = await core.TrySuspendAsync();
                if (ok && !host.IsClosed && !IsActiveHost(host))
                {
                    host.CurrentMemoryMode = TabMemoryMode.Suspended;
                    host.Tab.IsSleeping = true;
                    return true;
                }
            }
            catch { }
            finally
            {
                host.IsSuspending = false;
            }

            return false;
        }

        private void TryDiscardLongUnusedTabs()
        {
            if (_openTabs.Count < TabDiscardOpenCountThreshold) return;

            DateTime now = DateTime.UtcNow;
            var candidates = _tabHosts.Values
                .Where(h => !h.IsClosed &&
                            !IsActiveHost(h) &&
                            !RequiresBackgroundExecution(h) &&
                            now - h.LastActiveUtc >= IdleDiscardTimeout &&
                            IsHttpUrl(h.Tab.Url))
                .OrderBy(h => h.LastActiveUtc)
                .ToList();

            foreach (var host in candidates)
            {
                // Giữ tổng số WebView sống dưới ngưỡng hợp lý nhưng không cần quét sạch các tab vừa mới mở.
                if (_tabHosts.Count < TabDiscardOpenCountThreshold - 2) break;
                DiscardBackgroundTab(host);
            }
        }

        private bool DiscardBackgroundTab(TabWebViewHost host, bool force = false)
        {
            if (host.IsClosed || IsActiveHost(host)) return false;
            if (!force && RequiresBackgroundExecution(host)) return false;
            if (IsNewTabUrl(host.Tab.Url) || string.Equals(host.Tab.Url, "about:blank", StringComparison.OrdinalIgnoreCase))
                return false;

            // Lưu lại URL & Title mới nhất từ CoreWebView2 (nếu không đang ngủ) trước khi giải phóng hoàn toàn WebView2.
            if (host.Core != null)
            {
                try
                {
                    if (!host.Core.IsSuspended)
                    {
                        string src = host.Core.Source ?? string.Empty;
                        if (IsHttpUrl(src)) host.Tab.Url = src;
                        string title = host.Core.DocumentTitle ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(title)) host.Tab.Title = title;
                    }
                }
                catch { }
            }

            host.Tab.IsPlayingAudio = false;
            host.Tab.IsSleeping = false;
            host.Tab.IsDiscarded = true;

            DestroyTabHost(host.Tab.TabId);
            return true;
        }

        // ════════════════════════ VÒNG ĐỜI THẺ & KHỞI TẠO LƯỜI (LAZY WEBVIEW2 INIT) ════════════════════════

        private TabWebViewHost? CreateNewTab(string initialUrl, bool switchToTab, bool navigateOnReady = true, bool openedFromPage = false)
        {
            var tabSw = System.Diagnostics.Stopwatch.StartNew();
            int newId = _nextTabId++;
            bool isNtp = IsNewTabUrl(initialUrl) && navigateOnReady;
            string normalizedInitial = isNtp
                ? AureliusPaths.NewTabUri
                : (AureliusPaths.TryNormalizeInternalUri(initialUrl, out string canonInit) ? canonInit : initialUrl);

            var tab = new BrowserTabItem
            {
                TabId = newId,
                Title = isNtp ? "Thẻ mới" : initialUrl,
                Url = normalizedInitial,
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

            // Tối ưu hoá khởi tạo: Thẻ Mới ("aurelius://newtab") thuần XAML KHÔNG tạo WebView2 cho đến khi người dùng nhập địa chỉ web!
            TabWebViewHost? host = isNtp ? null : EnsureTabHost(tab, navigateOnReady);

            if (switchToTab) SwitchToTab(tab);
            else ScheduleActiveTabGeometryUpdate();

            tabSw.Stop();
            StartupPerfLogger.LogNewTabOpened(tabSw.Elapsed.TotalMilliseconds, isNtp, _openTabs.Count);

            return host;
        }

        private void EnsureTabMediaState(int tabId)
        {
            if (!_tabMediaMap.ContainsKey(tabId))
                _tabMediaMap[tabId] = new ObservableCollection<DetectedMediaItem>();
            if (!_tabDeduplicationSet.ContainsKey(tabId))
                _tabDeduplicationSet[tabId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private TabWebViewHost EnsureTabHost(BrowserTabItem tab, bool navigateOnReady)
        {
            if (_tabHosts.TryGetValue(tab.TabId, out var existing)) return existing;

            tab.IsDiscarded = false;

            var view = new WebView2CompositionControl
            {
                Visibility = Visibility.Hidden,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            ApplyThemeDefaultBackground(view, ThemeManager.CurrentTheme);

            WebViewsHost.Children.Add(view);

            var host = new TabWebViewHost(tab, view) { NavigateWhenReady = navigateOnReady };
            _tabHosts[tab.TabId] = host;

            _ = InitializeTabWebViewAsync(host);
            return host;
        }

        /// <summary>
        /// Kiểm toán giải phóng bộ nhớ triệt để khi đóng hoặc Discard một tab:
        /// 1. Huỷ đăng ký toàn bộ event handler trên CoreWebView2, Frame con và DownloadOperation.
        /// 2. Gỡ mọi Host Object đã đăng ký (RemoveHostObjectFromScript).
        /// 3. Xoá null toàn bộ trường delegate &amp; tham chiếu COM/UI trên TabWebViewHost để không closure nào giữ sống WebView2.
        /// 4. Tháo control khỏi cây giao diện và gọi Dispose().
        /// </summary>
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
                try { if (host.FrameNavStartingHandler != null) core.FrameNavigationStarting -= host.FrameNavStartingHandler; } catch { }
                try { if (host.WindowCloseHandler != null) core.WindowCloseRequested -= host.WindowCloseHandler; } catch { }
                try { if (host.NavStartingHandler != null) core.NavigationStarting -= host.NavStartingHandler; } catch { }
                try { if (host.SourceChangedHandler != null) core.SourceChanged -= host.SourceChangedHandler; } catch { }
                try { if (host.DocTitleHandler != null) core.DocumentTitleChanged -= host.DocTitleHandler; } catch { }
                try { if (host.NavCompletedHandler != null) core.NavigationCompleted -= host.NavCompletedHandler; } catch { }
                try { if (host.HistoryChangedHandler != null) core.HistoryChanged -= host.HistoryChangedHandler; } catch { }
                try { if (host.AudioPlayingChangedHandler != null) core.IsDocumentPlayingAudioChanged -= host.AudioPlayingChangedHandler; } catch { }
                try { if (host.FullScreenChangedHandler != null) core.ContainsFullScreenElementChanged -= host.FullScreenChangedHandler; } catch { }
                try { if (host.DownloadStartingHandler != null) core.DownloadStarting -= host.DownloadStartingHandler; } catch { }

                foreach (var hostObjName in host.RegisteredHostObjects)
                {
                    try { core.RemoveHostObjectFromScript(hostObjName); } catch { }
                }
                host.RegisteredHostObjects.Clear();

                ReleaseResourceFilterOwner(core);
            }

            UnwireFrameBindings(host.FrameBindings);
            UnwireDownloadBindings(host.ActiveDownloads);

            try { host.PreviewAnalysisCts.Cancel(); host.PreviewAnalysisCts.Dispose(); } catch { }

            // Xoá trắng toàn bộ tham chiếu delegate để cắt đứt mọi closure có thể giữ mạnh đối tượng COM
            host.WebMessageHandler = null;
            host.FrameCreatedHandler = null;
            host.AdblockHandler = null;
            host.ResourceResponseHandler = null;
            host.NewWindowHandler = null;
            host.FrameNavStartingHandler = null;
            host.WindowCloseHandler = null;
            host.NavStartingHandler = null;
            host.SourceChangedHandler = null;
            host.DocTitleHandler = null;
            host.NavCompletedHandler = null;
            host.HistoryChangedHandler = null;
            host.AudioPlayingChangedHandler = null;
            host.FullScreenChangedHandler = null;
            host.DownloadStartingHandler = null;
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

        private static void UnwireDownloadBindings(List<DownloadListenerBinding> downloads)
        {
            foreach (var d in downloads.ToList())
            {
                try { d.Operation.StateChanged -= d.StateChangedHandler; } catch { }
            }
            downloads.Clear();
        }

        private void DestroyTabHost(int tabId)
        {
            if (!_tabHosts.Remove(tabId, out var host)) return;

            if (_isHtml5VideoFullscreen && _fullscreenOwnerTabId == tabId)
            {
                ExitHtml5VideoFullscreen();
            }

            host.IsClosed = true;
            host.Tab.IsPlayingAudio = false;
            host.Ready.TrySetResult(null);
            UnwireTabCore(host);

            var view = host.View;
            host.View = null;
            if (view != null)
            {
                try { WebViewsHost.Children.Remove(view); } catch { }

                // Defer native WebView2 Dispose to background Dispatcher queue so queued COM callbacks finish without crashing
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    try { view.Dispose(); }
                    catch (Exception ex) { BrowserDiagnosticsLogger.LogWarning("DestroyTabHost.Dispose", "Suppressed WebView2 teardown exception", ex); }
                }));
            }
        }

        private void DisposeAllWebViews()
        {
            StopBackgroundTabMaintenanceTimer();
            StopNewTabClockTimer();

            foreach (var popup in _oauthPopups.ToList())
            {
                try { popup.SafeClosePopupOnly(); } catch { }
            }
            _oauthPopups.Clear();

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

            if (_isHtml5VideoFullscreen)
            {
                RequestDocumentExitFullscreenAndRestoreWindow();
            }

            int previousTabId = _currentTabId;
            TabWebViewHost? previousHost = _tabHosts.TryGetValue(previousTabId, out var ph) ? ph : null;

            foreach (var t in _openTabs) t.IsSelected = (t.TabId == targetTab.TabId);

            _currentTabId = targetTab.TabId;
            EnsureTabMediaState(_currentTabId);

            bool showPureXamlNewTab = IsNewTabUrl(targetTab.Url);
            TabWebViewHost? activeHost = null;

            if (showPureXamlNewTab)
            {
                foreach (var h in _tabHosts.Values)
                {
                    if (h.View != null) h.View.Visibility = Visibility.Hidden;
                }
                ShowNewTabXaml(resetSearchInput: false);
            }
            else
            {
                HideNewTabXaml();
                // Nếu thẻ từng bị Discard hoặc vừa khôi phục từ "Vừa đóng", EnsureTabHost sẽ tạo lại WebView2 và tải lại URL.
                activeHost = EnsureTabHost(targetTab, navigateOnReady: true);

                foreach (var h in _tabHosts.Values)
                {
                    bool isTarget = ReferenceEquals(h, activeHost);
                    if (h.View != null)
                        h.View.Visibility = isTarget ? Visibility.Visible : Visibility.Hidden;
                }

                RestoreActiveTabState(activeHost);
            }

            if (previousHost != null && !ReferenceEquals(previousHost, activeHost))
            {
                ApplyDeactivatedTabPolicy(previousHost);
            }

            LstDetectedMedia.ItemsSource = _tabMediaMap[_currentTabId];
            ApplyInspectorFilterToActiveTab();
            _mediaSheet.Close();
            RefreshDynamicIslandState();
            ScheduleActiveTabGeometryUpdate();
            BringActiveTabIntoView();

            TxtUrl.Text = targetTab.Url;
            UpdateBookmarkIconState(targetTab.Url);
            UpdateSiteControlsUI(targetTab.Url);
            UpdateNavButtons();
            RefreshShieldCounterUI(animate: false);

            GlassManager.Instance.SetBackdropSource(ActiveBackdropElement);
        }

        private void CloseTabInternal(BrowserTabItem tab)
        {
            if (tab.IsPinned || _removingTabs.Contains(tab)) return;

            if (_openTabs.Count == 1)
            {
                CreateNewTab(AureliusPaths.NewTabUri, switchToTab: true);
            }
            else if (tab.IsSelected)
            {
                int idx = _openTabs.IndexOf(tab);
                var next = idx + 1 < _openTabs.Count ? _openTabs[idx + 1] : _openTabs[idx - 1];
                SwitchToTab(next);
            }

            DestroyTabHost(tab.TabId);

            tab.IsSelected = false;
            tab.IsSleeping = false;
            tab.IsDiscarded = false;
            tab.IsPlayingAudio = false;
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
            closedTab.IsSleeping = false;
            closedTab.IsDiscarded = false;
            EnsureTabMediaState(closedTab.TabId);
            _openTabs.Add(closedTab);

            if (!IsNewTabUrl(closedTab.Url))
                EnsureTabHost(closedTab, navigateOnReady: true);

            SwitchToTab(closedTab);
        }

        // ════════════════════════ KHỞI TẠO WEBVIEW CHO TỪNG THẺ (CHUNG MỘT ENVIRONMENT) ════════════════════════

        private async Task InitializeTabWebViewAsync(TabWebViewHost host)
        {
            var env = await GetOrCreateSharedEnvironmentAsync();
            if (env == null || host.IsClosed || host.View == null)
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

            if (host.IsClosed || host.View == null || host.View.CoreWebView2 == null)
            {
                host.Ready.TrySetResult(null);
                return;
            }

            var core = host.View.CoreWebView2;
            host.Core = core;
            ApplyThemeColorSchemeToCore(core, ThemeManager.CurrentTheme);

            try { await WireTabCoreAsync(host, core); } catch { }

            if (host.IsClosed)
            {
                UnwireTabCore(host);
                host.Ready.TrySetResult(null);
                return;
            }

            host.Ready.TrySetResult(core);

            // Tự động nạp các tiện ích mở rộng Manifest V3 dạng giải nén trong Tools/Extensions/ (1 lần / Profile)
            _ = AutoLoadBundledExtensionsAsync(core);

            if (IsActiveHost(host))
            {
                UpdateNavButtons();
                try
                {
                    if (WindowState == WindowState.Minimized)
                    {
                        core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                        host.CurrentMemoryMode = TabMemoryMode.LowMemoryTarget;
                    }
                    else
                    {
                        core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                        host.CurrentMemoryMode = TabMemoryMode.Normal;
                    }
                }
                catch { }
            }
            else
            {
                ApplyDeactivatedTabPolicy(host);
            }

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

        /// <summary>
        /// Gắn sự kiện cho CoreWebView2 của một thẻ. Mọi handler đọc host.Core động thay vì bắt giữ biến cục bộ core
        /// trong closure, giúp GC giải phóng hoàn toàn RCW của WebView2 ngay sau khi UnwireTabCore chạy.
        /// </summary>
        private async Task WireTabCoreAsync(TabWebViewHost host, CoreWebView2 core)
        {
            void ProcessWebMessage(string raw)
            {
                if (raw == "bn-scroll")
                {
                    if (IsActiveHost(host)) GlassManager.Instance.Poke();
                    return;
                }
                if (raw.StartsWith("{\"type\":\"bn-click\"", StringComparison.Ordinal))
                {
                    if (raw.Contains("\"valid\":true", StringComparison.Ordinal))
                        host.LastValidLinkClickTick = Environment.TickCount64;
                    return;
                }
                if (raw.StartsWith("{\"type\":\"bn-ad-blocked\"", StringComparison.Ordinal))
                {
                    if (_adblockEnabled)
                        IncrementBlockedAds(host.Tab, ParseBlockedCountMessage(raw));
                    return;
                }
                if (raw.StartsWith("{\"type\":\"bn-activity\"", StringComparison.Ordinal))
                {
                    HandleTabActivityMessage(host, raw);
                    return;
                }
                var currentCore = host.Core;
                if (currentCore != null)
                    HandleDomMediaMessage(host, currentCore, raw);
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

            // Theo dõi phát âm thanh (IsDocumentPlayingAudio vẫn true kể cả khi tab bị mute) để đưa vào danh sách loại trừ khỏi ngủ.
            host.AudioPlayingChangedHandler = (_, _) =>
            {
                var c = host.Core;
                if (host.IsClosed || c == null) return;
                try
                {
                    bool playing = c.IsDocumentPlayingAudio;
                    host.Tab.IsPlayingAudio = playing;

                    if (!IsActiveHost(host))
                    {
                        if (playing && !c.IsSuspended && host.CurrentMemoryMode == TabMemoryMode.Normal)
                        {
                            c.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                            host.CurrentMemoryMode = TabMemoryMode.LowMemoryTarget;
                        }
                        else if (!playing && !RequiresBackgroundExecution(host) && host.CurrentMemoryMode == TabMemoryMode.LowMemoryTarget)
                        {
                            if (!c.IsSuspended)
                                c.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                            host.CurrentMemoryMode = TabMemoryMode.Normal;
                            host.LastActiveUtc = DateTime.UtcNow;
                        }
                    }
                }
                catch { }
            };
            core.IsDocumentPlayingAudioChanged += host.AudioPlayingChangedHandler;

            // Theo dõi tệp đang tải xuống trực tiếp trong WebView2 để không đưa tab vào trạng thái ngủ giữa chừng.
            host.DownloadStartingHandler = (_, dlArgs) =>
            {
                if (host.IsClosed) return;
                var op = dlArgs.DownloadOperation;
                if (op == null) return;

                DownloadListenerBinding? dlBinding = null;
                EventHandler<object> stateHandler = (_, _) =>
                {
                    try
                    {
                        if (op.State != CoreWebView2DownloadState.InProgress && dlBinding != null)
                        {
                            op.StateChanged -= dlBinding.StateChangedHandler;
                            host.ActiveDownloads.Remove(dlBinding);
                            host.LastActiveUtc = DateTime.UtcNow;
                        }
                    }
                    catch { }
                };

                dlBinding = new DownloadListenerBinding(op, stateHandler);
                host.ActiveDownloads.Add(dlBinding);
                op.StateChanged += stateHandler;
            };
            core.DownloadStarting += host.DownloadStartingHandler;

            // Giao tiếp nhẹ qua postMessage (không dùng AddHostObjectToScript)
            try { await core.AddScriptToExecuteOnDocumentCreatedAsync(GlassScrollProbe); } catch { }
            try { await core.AddScriptToExecuteOnDocumentCreatedAsync(DomMediaProbeScript); } catch { }

            host.AdblockHandler = AttachAdblock(core, () => host.TopLevelNavigationUri, () => host.Tab);
            host.ResourceResponseHandler = (s, e) =>
            {
                if (host.IsClosed || s is not CoreWebView2 senderCore) return;
                OnWebResourceResponseReceived(host, senderCore, e);
            };
            core.WebResourceResponseReceived += host.ResourceResponseHandler;

            host.NewWindowHandler = HandleNewWindowRequested;
            core.NewWindowRequested += host.NewWindowHandler;

            // Tầng 2: Chặn iframe tự chuyển hướng sang miền quảng cáo / cờ bạc / trung gian (FrameNavigationStarting)
            host.FrameNavStartingHandler = (_, frameEv) =>
            {
                if (!_adblockEnabled || host.IsClosed) return;
                if (AdBlockEngine.Instance.ShouldBlockFrameNavigation(frameEv.Uri, host.TopLevelNavigationUri))
                {
                    frameEv.Cancel = true;
                    IncrementBlockedAds(host.Tab);
                }
            };
            core.FrameNavigationStarting += host.FrameNavStartingHandler;

            host.WindowCloseHandler = (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                try
                {
                    // Never close MainWindow when a web script executes window.close()—only close the specific tab
                    if (!host.IsClosed && _openTabs.Contains(host.Tab))
                    {
                        BrowserDiagnosticsLogger.LogInfo("TabWebViewHost.WindowCloseRequested", $"Closing tab {host.Tab.TabId} ('{host.Tab.Url}') without closing MainWindow.");
                        CloseTabInternal(host.Tab);
                    }
                }
                catch (Exception ex)
                {
                    BrowserDiagnosticsLogger.LogError("TabWebViewHost.WindowCloseRequested", ex);
                }
            }));
            core.WindowCloseRequested += host.WindowCloseHandler;

            host.FullScreenChangedHandler = (_, _) =>
            {
                var c = host.Core;
                if (host.IsClosed || c == null) return;
                try
                {
                    bool wantsFullScreen = c.ContainsFullScreenElement;
                    if (wantsFullScreen)
                    {
                        if (IsActiveHost(host))
                            EnterHtml5VideoFullscreen(host.Tab.TabId);
                    }
                    else if (_isHtml5VideoFullscreen && _fullscreenOwnerTabId == host.Tab.TabId)
                    {
                        ExitHtml5VideoFullscreen();
                    }
                }
                catch (Exception ex)
                {
                    BrowserDiagnosticsLogger.LogError("TabWebViewHost.ContainsFullScreenElementChanged", ex);
                }
            };
            core.ContainsFullScreenElementChanged += host.FullScreenChangedHandler;

            host.LastCosmeticHost = ExtractHostKeyFast(host.Tab.Url);
            try
            {
                await SyncCoreShieldScriptsAsync(
                    core,
                    host.Tab.Url,
                    executeNow: false,
                    oldCosmeticId: host.CosmeticScriptId,
                    oldYtId: host.YouTubeShieldScriptId,
                    setIds: (cosId, ytId) =>
                    {
                        host.CosmeticScriptId = cosId;
                        host.YouTubeShieldScriptId = ytId;
                    });

                await SyncCoreCleanViewScriptAsync(
                    core,
                    host.CleanViewScriptId,
                    id => host.CleanViewScriptId = id);

                await ApplyPerTabCompatibilitySettingsAsync(host, reloadActivePage: false);
            }
            catch { }

            host.NavStartingHandler = (s, e) =>
            {
                // Backward-compatible internal protocol handler: redirect bn://... or aurelius://... cleanly to internal UI
                if (AureliusPaths.TryNormalizeInternalUri(e.Uri, out string canonicalInternal))
                {
                    e.Cancel = true;
                    if (IsActiveHost(host))
                        Dispatcher.BeginInvoke(() => NavigateToTarget(canonicalInternal));
                    else
                        Dispatcher.BeginInvoke(() => NavigateHost(host, canonicalInternal));
                    return;
                }

                string prevTopUri = host.TopLevelNavigationUri;
                host.HasNavigated = true;
                host.HasActiveUploadOrRealtimeTask = false;
                host.TopLevelNavigationUri = e.Uri;
                bool active = IsActiveHost(host);

                bool isAuthUri = AdBlockEngine.IsAuthenticationOrOAuthUrl(e.Uri);
                if (isAuthUri && s is CoreWebView2 authCore &&
                    (host.Tab.UserAgentProfile != TabUserAgentProfile.DesktopEdge ||
                     host.Tab.ReferrerPolicyMode != TabReferrerPolicyMode.Default))
                {
                    // Ensure genuine User-Agent and Referer when an existing tab navigates into Google/OAuth sign-in
                    _ = ApplyPerTabCompatibilitySettingsAsync(host, reloadActivePage: false);
                }

                // Tầng 1 & 2: Đánh giá điều hướng cấp trang chính (chặn miền nhà cái/cờ bạc + tách bỏ tham số tracking qua $removeparam)
                if (_adblockEnabled && !isAuthUri)
                {
                    var navEval = AdBlockEngine.Instance.EvaluateNetworkRequestDetailed(
                        e.Uri,
                        prevTopUri,
                        CoreWebView2WebResourceContext.Document,
                        isMainFrameDocument: true,
                        isSubFrameDocument: false);

                    if (navEval.Decision == NetworkBlockDecision.Block403)
                    {
                        e.Cancel = true;
                        IncrementBlockedAds(host.Tab);
                        if (active) ShowIslandToast("Đã chặn chuyển hướng tới trang quảng cáo / cờ bạc", 2800);
                        return;
                    }

                    if (!string.IsNullOrEmpty(navEval.RewrittenUrl) &&
                        !string.Equals(navEval.RewrittenUrl, e.Uri, StringComparison.Ordinal) &&
                        !string.Equals(host.LastRewrittenNavigationUrl, navEval.RewrittenUrl, StringComparison.Ordinal))
                    {
                        string cleanUrl = navEval.RewrittenUrl!;
                        host.LastRewrittenNavigationUrl = cleanUrl;
                        e.Cancel = true;
                        IncrementBlockedAds(host.Tab);
                        Dispatcher.BeginInvoke(() =>
                        {
                            try
                            {
                                if (!host.IsClosed && host.Core != null)
                                    host.Core.Navigate(cleanUrl);
                            }
                            catch { }
                        });
                        return;
                    }
                }

                // Đặt lại bộ đếm theo thẻ khi chuyển sang một trang gốc mới (giữ nguyên nếu chỉ redirect nội bộ cùng miền)
                string newHost = ExtractHostKeyFast(e.Uri);
                if (!string.IsNullOrEmpty(newHost))
                {
                    bool sameSite = !string.IsNullOrEmpty(host.LastCosmeticHost) &&
                                    AdBlockEngine.IsSameRegistrableSite(newHost.AsSpan(), host.LastCosmeticHost.AsSpan());
                    if (!sameSite)
                    {
                        host.Tab.BlockedAdsCount = 0;
                        if (active) RefreshShieldCounterUI(animate: false);
                    }

                    // Tầng 4: Khi đổi tên miền, cập nhật bộ CSS ABPVN chỉ khớp đúng với tên miền đang ghé thăm
                    if (!string.Equals(newHost, host.LastCosmeticHost, StringComparison.OrdinalIgnoreCase))
                    {
                        host.LastCosmeticHost = newHost;
                        if (s is CoreWebView2 navCore)
                        {
                            _ = SyncCoreShieldScriptsAsync(
                                navCore,
                                e.Uri,
                                executeNow: false,
                                oldCosmeticId: host.CosmeticScriptId,
                                oldYtId: host.YouTubeShieldScriptId,
                                setIds: (cosId, ytId) =>
                                {
                                    host.CosmeticScriptId = cosId;
                                    host.YouTubeShieldScriptId = ytId;
                                });
                        }
                    }
                }

                if (!e.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    host.Tab.Url = e.Uri;
                    if (!_isPrivateWindow) _browsingHistory.Add($"{DateTime.Now:HH:mm} - {e.Uri}");
                    if (active)
                    {
                        TxtUrl.Text = e.Uri;
                        UpdateBookmarkIconState(e.Uri);
                        UpdateSiteControlsUI(e.Uri);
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

            host.SourceChangedHandler = (s, e) =>
            {
                if (e.IsNewDocument || s is not CoreWebView2 senderCore || senderCore.IsSuspended) return;
                string src = senderCore.Source ?? string.Empty;
                if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;

                host.Tab.Url = src;
                if (IsActiveHost(host))
                {
                    TxtUrl.Text = src;
                    UpdateBookmarkIconState(src);
                    UpdateSiteControlsUI(src);
                }

                string pageKey = GetPageKey(src);
                if (!string.Equals(host.LastPageKey, pageKey, StringComparison.OrdinalIgnoreCase))
                {
                    host.LastPageKey = pageKey;
                    ClearTabMedia(host);
                }

                TryRegisterStreamingPageUrl(host, senderCore, src);
            };
            core.SourceChanged += host.SourceChangedHandler;

            host.DocTitleHandler = (_, _) =>
            {
                UpdateTabTitle(host);
                RefreshTabMediaTitles(host);
            };
            core.DocumentTitleChanged += host.DocTitleHandler;

            host.NavCompletedHandler = (s, navArgs) =>
            {
                if (s is not CoreWebView2 senderCore || senderCore.IsSuspended) return;
                UpdateTabTitle(host);
                string currentSrc = senderCore.Source ?? string.Empty;
                host.LastPageKey = GetPageKey(currentSrc);
                TryRegisterStreamingPageUrl(host, senderCore, currentSrc);

                // Đảm bảo CSS ẩn banner ABPVN theo miền được áp dụng ngay cả trên lần tải đầu tiên khi script ID vừa cập nhật
                if (_adblockEnabled && !string.IsNullOrEmpty(currentSrc))
                {
                    string domainScript = AdBlockEngine.Instance.BuildCosmeticScriptForUrl(currentSrc);
                    _ = senderCore.ExecuteScriptAsync(domainScript);
                }

                if (IsActiveHost(host))
                {
                    UpdateBookmarkIconState(currentSrc);
                    GlassManager.Instance.Poke();
                    ScheduleActiveTabGeometryUpdate();
                }
            };
            core.NavigationCompleted += host.NavCompletedHandler;

            host.HistoryChangedHandler = (_, _) => { if (IsActiveHost(host)) UpdateNavButtons(); };
            core.HistoryChanged += host.HistoryChangedHandler;
        }

        private static int ParseBlockedCountMessage(string rawJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                if (doc.RootElement.TryGetProperty("count", out var cProp) && cProp.TryGetInt32(out int n) && n > 0)
                    return Math.Min(n, 50);
            }
            catch { }
            return 1;
        }

        private void HandleTabActivityMessage(TabWebViewHost host, string rawJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                if (doc.RootElement.TryGetProperty("busy", out var busyProp))
                {
                    host.HasActiveUploadOrRealtimeTask = busyProp.ValueKind == JsonValueKind.True;
                    if (host.HasActiveUploadOrRealtimeTask)
                        host.LastActiveUtc = DateTime.UtcNow;
                }
            }
            catch { }
        }

        private void UpdateTabTitle(TabWebViewHost host)
        {
            var core = host.Core;
            if (host.IsClosed || core == null) return;
            try
            {
                if (core.IsSuspended) return;
                if (IsNewTabUrl(host.Tab.Url)) { host.Tab.Title = "Thẻ mới"; return; }
                string title = core.DocumentTitle;
                if (!string.IsNullOrWhiteSpace(title)) host.Tab.Title = title;
            }
            catch { }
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
            ApplyThemeDefaultBackground(view, ThemeManager.CurrentTheme);

            SplitWebViewHost.Children.Clear();
            SplitWebViewHost.Children.Add(view);

            var session = new SplitWebViewSession(view);
            _splitSession = session;

            SetSplitViewOpen(true);

            await Dispatcher.Yield(DispatcherPriority.Background);
            if (session.IsClosed || !ReferenceEquals(_splitSession, session)) return;

            var env = await GetOrCreateSharedEnvironmentAsync();
            if (env == null || session.IsClosed || !ReferenceEquals(_splitSession, session) || session.View == null) return;

            try
            {
                await EnsureWebViewWithWindowProfileAsync(session.View, env);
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

            if (session.IsClosed || !ReferenceEquals(_splitSession, session) || session.View?.CoreWebView2 == null)
            {
                UnwireAndDisposeSplitSession(session);
                return;
            }

            var splitCore = session.View.CoreWebView2;
            session.Core = splitCore;
            ApplyThemeColorSchemeToCore(splitCore, ThemeManager.CurrentTheme);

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
                if (raw == "bn-scroll" || raw.StartsWith("{\"type\":\"bn-activity\"", StringComparison.Ordinal)) return;
                if (raw.StartsWith("{\"type\":\"bn-click\"", StringComparison.Ordinal))
                {
                    if (raw.Contains("\"valid\":true", StringComparison.Ordinal))
                        session.LastValidLinkClickTick = Environment.TickCount64;
                    return;
                }
                if (raw.StartsWith("{\"type\":\"bn-ad-blocked\"", StringComparison.Ordinal))
                {
                    if (_adblockEnabled)
                        IncrementBlockedAds(ActiveTabItem, ParseBlockedCountMessage(raw));
                    return;
                }
                var activeHost = ActiveHost;
                var currentSplitCore = session.Core;
                if (activeHost != null && currentSplitCore != null)
                    HandleDomMediaMessage(activeHost, currentSplitCore, raw);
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

            try { await splitCore.AddScriptToExecuteOnDocumentCreatedAsync(GlassScrollProbe); } catch { }
            try { await splitCore.AddScriptToExecuteOnDocumentCreatedAsync(DomMediaProbeScript); } catch { }

            session.NavStartingHandler = (s, ev) =>
            {
                if (AureliusPaths.TryNormalizeInternalUri(ev.Uri, out string canonicalSplitInternal))
                {
                    ev.Cancel = true;
                    TxtSplitUrl.Text = canonicalSplitInternal;
                    return;
                }

                string prevUri = session.TopLevelNavigationUri;
                session.HasNavigated = true;
                session.TopLevelNavigationUri = ev.Uri;

                if (_adblockEnabled)
                {
                    var splitEval = AdBlockEngine.Instance.EvaluateNetworkRequestDetailed(
                        ev.Uri,
                        prevUri,
                        CoreWebView2WebResourceContext.Document,
                        isMainFrameDocument: true,
                        isSubFrameDocument: false);

                    if (splitEval.Decision == NetworkBlockDecision.Block403)
                    {
                        ev.Cancel = true;
                        IncrementBlockedAds(ActiveTabItem);
                        return;
                    }

                    if (!string.IsNullOrEmpty(splitEval.RewrittenUrl) &&
                        !string.Equals(splitEval.RewrittenUrl, ev.Uri, StringComparison.Ordinal) &&
                        !string.Equals(session.LastRewrittenNavigationUrl, splitEval.RewrittenUrl, StringComparison.Ordinal))
                    {
                        string cleanSplitUrl = splitEval.RewrittenUrl!;
                        session.LastRewrittenNavigationUrl = cleanSplitUrl;
                        ev.Cancel = true;
                        IncrementBlockedAds(ActiveTabItem);
                        Dispatcher.BeginInvoke(() =>
                        {
                            try
                            {
                                if (!session.IsClosed && session.Core != null)
                                    session.Core.Navigate(cleanSplitUrl);
                            }
                            catch { }
                        });
                        return;
                    }
                }

                string newHost = ExtractHostKeyFast(ev.Uri);
                if (!string.IsNullOrEmpty(newHost) && !string.Equals(newHost, session.LastCosmeticHost, StringComparison.OrdinalIgnoreCase))
                {
                    session.LastCosmeticHost = newHost;
                    if (s is CoreWebView2 sc)
                    {
                        _ = SyncCoreShieldScriptsAsync(
                            sc, ev.Uri, executeNow: false,
                            oldCosmeticId: session.CosmeticScriptId,
                            oldYtId: session.YouTubeShieldScriptId,
                            setIds: (cosId, ytId) =>
                            {
                                session.CosmeticScriptId = cosId;
                                session.YouTubeShieldScriptId = ytId;
                            });
                    }
                }

                if (!ev.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    TxtSplitUrl.Text = ev.Uri;
            };
            splitCore.NavigationStarting += session.NavStartingHandler;

            session.FrameNavStartingHandler = (_, frameEv) =>
            {
                if (!_adblockEnabled || session.IsClosed) return;
                if (AdBlockEngine.Instance.ShouldBlockFrameNavigation(frameEv.Uri, session.TopLevelNavigationUri))
                {
                    frameEv.Cancel = true;
                    IncrementBlockedAds(ActiveTabItem);
                }
            };
            splitCore.FrameNavigationStarting += session.FrameNavStartingHandler;

            session.SourceChangedHandler = (s, _) =>
            {
                if (s is not CoreWebView2 sc) return;
                string src = sc.Source ?? string.Empty;
                if (!string.IsNullOrEmpty(src) && !src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    TxtSplitUrl.Text = src;
                    var activeHost = ActiveHost;
                    if (activeHost != null) TryRegisterStreamingPageUrl(activeHost, sc, src);
                }
            };
            splitCore.SourceChanged += session.SourceChangedHandler;

            session.NavCompletedHandler = (s, navArgs) =>
            {
                if (s is not CoreWebView2 sc) return;
                string src = sc.Source ?? string.Empty;
                var activeHost = ActiveHost;
                if (activeHost != null) TryRegisterStreamingPageUrl(activeHost, sc, src);
                if (_adblockEnabled && !string.IsNullOrEmpty(src))
                {
                    _ = sc.ExecuteScriptAsync(AdBlockEngine.Instance.BuildCosmeticScriptForUrl(src));
                }
            };
            splitCore.NavigationCompleted += session.NavCompletedHandler;

            session.AdblockHandler = AttachAdblock(splitCore, () => session.TopLevelNavigationUri, () => ActiveTabItem);

            session.ResourceResponseHandler = (s, ev) =>
            {
                if (s is not CoreWebView2 sc) return;
                var activeHost = ActiveHost;
                if (activeHost != null) OnWebResourceResponseReceived(activeHost, sc, ev);
            };
            splitCore.WebResourceResponseReceived += session.ResourceResponseHandler;

            session.NewWindowHandler = HandleNewWindowRequested;
            splitCore.NewWindowRequested += session.NewWindowHandler;

            session.FullScreenChangedHandler = (_, _) =>
            {
                var sc = session.Core;
                if (session.IsClosed || sc == null || !_splitOpen) return;
                try
                {
                    if (sc.ContainsFullScreenElement)
                        EnterHtml5VideoFullscreen(-2);
                    else if (_isHtml5VideoFullscreen && _fullscreenOwnerTabId == -2)
                        ExitHtml5VideoFullscreen();
                }
                catch (Exception ex)
                {
                    BrowserDiagnosticsLogger.LogError("SplitSession.ContainsFullScreenElementChanged", ex);
                }
            };
            splitCore.ContainsFullScreenElementChanged += session.FullScreenChangedHandler;

            await SyncCoreShieldScriptsAsync(
                splitCore, TxtSplitUrl.Text, executeNow: false,
                oldCosmeticId: session.CosmeticScriptId,
                oldYtId: session.YouTubeShieldScriptId,
                setIds: (cosId, ytId) =>
                {
                    session.CosmeticScriptId = cosId;
                    session.YouTubeShieldScriptId = ytId;
                });

            await SyncCoreCleanViewScriptAsync(
                splitCore,
                session.CleanViewScriptId,
                id => session.CleanViewScriptId = id);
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
                try { if (session.WebMessageHandler != null) core.WebMessageReceived -= session.WebMessageHandler; } catch { }
                try { if (session.FrameCreatedHandler != null) core.FrameCreated -= session.FrameCreatedHandler; } catch { }
                try { if (session.AdblockHandler != null) core.WebResourceRequested -= session.AdblockHandler; } catch { }
                try { if (session.ResourceResponseHandler != null) core.WebResourceResponseReceived -= session.ResourceResponseHandler; } catch { }
                try { if (session.NewWindowHandler != null) core.NewWindowRequested -= session.NewWindowHandler; } catch { }
                try { if (session.FrameNavStartingHandler != null) core.FrameNavigationStarting -= session.FrameNavStartingHandler; } catch { }
                try { if (session.NavStartingHandler != null) core.NavigationStarting -= session.NavStartingHandler; } catch { }
                try { if (session.SourceChangedHandler != null) core.SourceChanged -= session.SourceChangedHandler; } catch { }
                try { if (session.NavCompletedHandler != null) core.NavigationCompleted -= session.NavCompletedHandler; } catch { }
                try { if (session.FullScreenChangedHandler != null) core.ContainsFullScreenElementChanged -= session.FullScreenChangedHandler; } catch { }

                foreach (var hostObjName in session.RegisteredHostObjects)
                {
                    try { core.RemoveHostObjectFromScript(hostObjName); } catch { }
                }
                session.RegisteredHostObjects.Clear();

                ReleaseResourceFilterOwner(core);
            }

            UnwireFrameBindings(session.FrameBindings);

            session.WebMessageHandler = null;
            session.FrameCreatedHandler = null;
            session.AdblockHandler = null;
            session.ResourceResponseHandler = null;
            session.NewWindowHandler = null;
            session.FrameNavStartingHandler = null;
            session.NavStartingHandler = null;
            session.SourceChangedHandler = null;
            session.NavCompletedHandler = null;
            session.FullScreenChangedHandler = null;
            session.Core = null;

            if (_isHtml5VideoFullscreen && _fullscreenOwnerTabId == -2)
            {
                ExitHtml5VideoFullscreen();
            }

            var view = session.View;
            session.View = null;
            if (view != null)
            {
                try { SplitWebViewHost.Children.Remove(view); } catch { }
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    try { view.Dispose(); }
                    catch (Exception ex) { BrowserDiagnosticsLogger.LogWarning("UnwireSplitSession.Dispose", "Suppressed Split WebView2 Dispose exception", ex); }
                }));
            }
        }

        private static void ApplyThemeDefaultBackground(WebView2CompositionControl? view, AppThemeMode mode)
        {
            if (view == null) return;
            try
            {
                view.DefaultBackgroundColor = mode == AppThemeMode.LightSunriseOrange
                    ? System.Drawing.Color.FromArgb(255, 0xFF, 0xF9, 0xF5)
                    : System.Drawing.Color.FromArgb(255, 0x07, 0x0A, 0x12);
            }
            catch { }
        }

        private static void ApplyThemeColorSchemeToCore(CoreWebView2? core, AppThemeMode mode)
        {
            if (core == null) return;
            try
            {
                core.Profile.PreferredColorScheme = mode == AppThemeMode.LightSunriseOrange
                    ? CoreWebView2PreferredColorScheme.Light
                    : CoreWebView2PreferredColorScheme.Dark;
            }
            catch { }
        }

        private void SyncAllWebViewsTheme(AppThemeMode mode)
        {
            foreach (var host in _tabHosts.Values.ToList())
            {
                if (host.IsClosed) continue;
                ApplyThemeDefaultBackground(host.View, mode);
            }

            if (_splitSession != null && !_splitSession.IsClosed)
            {
                ApplyThemeDefaultBackground(_splitSession.View, mode);
            }

            ApplyThemeColorSchemeToCore(ProfileCore, mode);
        }

        private void NavigateSplitView(string rawUrl)
        {
            string url = rawUrl.Trim();
            if (string.IsNullOrEmpty(url)) return;
            string normalized = NormalizeUserInput(url);
            TxtSplitUrl.Text = normalized;
            _splitSession?.Core?.Navigate(normalized);
        }

        // ════════════════════════ ĐIỀU HƯỚNG THEO THẺ (KIỂM TRA IsSuspended TRƯỚC KHI ĐÁNH THỨC) ════════════════════════

        private void NavigateHost(TabWebViewHost host, string rawInput)
        {
            string raw = rawInput.Trim();
            if (string.IsNullOrEmpty(raw) || host.IsClosed) return;

            if (IsNewTabUrl(raw))
            {
                host.Tab.Url = AureliusPaths.NewTabUri;
                host.Tab.Title = "Thẻ mới";
                if (IsActiveHost(host))
                {
                    if (host.View != null) host.View.Visibility = Visibility.Hidden;
                    ShowNewTabXaml(resetSearchInput: true);
                    TxtUrl.Text = AureliusPaths.NewTabUri;
                    UpdateBookmarkIconState(AureliusPaths.NewTabUri);
                    UpdateNavButtons();
                    GlassManager.Instance.SetBackdropSource(NewTabXamlRoot);
                }
                return;
            }

            string normalized = NormalizeUserInput(raw);
            host.Tab.Url = normalized;

            var core = host.Core;
            if (core == null)
            {
                host.NavigateWhenReady = true;
                if (IsActiveHost(host)) TxtUrl.Text = normalized;
                return;
            }

            // Kiểm tra IsSuspended trước khi gọi Navigate:
            // - Nếu đây là tab nền đang ngủ và URL yêu cầu trùng với URL đã nạp của nó -> KHÔNG gọi Navigate để tránh vô tình đánh thức tab!
            // - Nếu thực sự cần điều hướng sang URL mới, gọi Resume() rõ ràng và cập nhật trạng thái bộ nhớ.
            try
            {
                if (core.IsSuspended)
                {
                    if (!IsActiveHost(host) &&
                        string.Equals(core.Source, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    core.Resume();
                    host.Tab.IsSleeping = false;
                    host.CurrentMemoryMode = TabMemoryMode.Normal;
                }
            }
            catch { }

            if (IsActiveHost(host))
            {
                if (WindowState != WindowState.Minimized)
                {
                    try
                    {
                        if (core.MemoryUsageTargetLevel != CoreWebView2MemoryUsageTargetLevel.Normal)
                            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                        host.CurrentMemoryMode = TabMemoryMode.Normal;
                    }
                    catch { }
                }

                HideNewTabXaml();
                if (host.View != null) host.View.Visibility = Visibility.Visible;
                TxtUrl.Text = normalized;
                GlassManager.Instance.SetBackdropSource(host.View);
            }

            if (IsHttpUrl(normalized))
                StartupPerfLogger.MarkFirstNavigationStarted(normalized);

            core.Navigate(normalized);
        }

        // ════════════════════════ MENU NGỮ CẢNH QUẢN LÝ TRẠNG THÁI TAB NỀN ════════════════════════

        private void MenuToggleKeepAwake_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem mi || mi.Tag is not BrowserTabItem tab) return;
            tab.KeepAwakeInBackground = !tab.KeepAwakeInBackground;

            if (_tabHosts.TryGetValue(tab.TabId, out var host) && !IsActiveHost(host) && host.Core != null)
            {
                if (tab.KeepAwakeInBackground)
                {
                    try
                    {
                        if (host.Core.IsSuspended)
                        {
                            host.Core.Resume();
                            tab.IsSleeping = false;
                        }
                        host.Core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                        host.CurrentMemoryMode = TabMemoryMode.LowMemoryTarget;
                    }
                    catch { }
                }
                else
                {
                    host.LastActiveUtc = DateTime.UtcNow;
                }
            }

            ShowIslandToast(tab.KeepAwakeInBackground
                ? "Đã giữ thẻ chạy nền (chỉ hạ RAM mức Low, không ngủ)"
                : "Đã bật lại chế độ ngủ tự động khi thẻ không hoạt động");
        }

        private async void MenuSleepTabNow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem mi || mi.Tag is not BrowserTabItem tab) return;

            if (tab.TabId == _currentTabId)
            {
                ShowIslandToast("Hãy chuyển sang thẻ khác trước khi đưa thẻ này vào trạng thái ngủ", 2800);
                return;
            }

            if (!_tabHosts.TryGetValue(tab.TabId, out var host) || host.Core == null)
            {
                ShowIslandToast(tab.IsDiscarded ? "Thẻ này đã được giải phóng RAM (Discarded)" : "Thẻ Mới thuần XAML không dùng RAM WebView2", 2600);
                return;
            }

            if (RequiresBackgroundExecution(host))
            {
                ShowIslandToast("Thẻ đang phát âm thanh / tải tệp / giữ thức nên được bảo vệ khỏi chế độ ngủ", 3000);
                return;
            }

            bool ok = await TrySuspendBackgroundTabAsync(host);
            ShowIslandToast(ok ? $"Đã đưa \"{tab.Title}\" vào trạng thái ngủ" : "Trình duyệt chưa thể tạm ngưng thẻ này lúc này");
        }

        private void MenuDiscardTabNow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem mi || mi.Tag is not BrowserTabItem tab) return;

            if (tab.TabId == _currentTabId)
            {
                ShowIslandToast("Không thể Discard thẻ đang mở trực tiếp — hãy chuyển sang thẻ khác trước", 2800);
                return;
            }

            if (!_tabHosts.TryGetValue(tab.TabId, out var host))
            {
                ShowIslandToast(tab.IsDiscarded ? "Thẻ này đã được giải phóng RAM trước đó" : "Thẻ Mới thuần XAML không tốn tiến trình WebView2", 2600);
                return;
            }

            if (DiscardBackgroundTab(host, force: false))
                ShowIslandToast($"Đã giải phóng WebView2 cho \"{tab.Title}\" (sẽ tự nạp lại khi bấm vào)");
            else
                ShowIslandToast("Thẻ đang phát âm thanh / tải tệp / ghim nên được giữ lại", 2800);
        }

        // ════════════════════════ CỬA SỔ MỚI & POP-UP ĐĂNG NHẬP OAUTH (SHARED ENVIRONMENT & PROFILE) ════════════════════════

        private static bool HasPopupWindowFeatures(CoreWebView2WindowFeatures? wf)
        {
            if (wf == null) return false;
            try
            {
                if (!wf.ShouldDisplayToolbar || !wf.ShouldDisplayMenuBar)
                    return true;

                if (wf.HasSize && (wf.Width <= 1120 || wf.Height <= 900))
                    return true;
            }
            catch { }
            return false;
        }

        private async void HandleNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            try
            {
                string uri = e.Uri ?? string.Empty;
                e.Handled = true;

                var senderCore = sender as CoreWebView2;
                var openerHost = senderCore != null
                    ? _tabHosts.Values.FirstOrDefault(h => ReferenceEquals(h.Core, senderCore))
                    : null;
                bool fromSplit = openerHost == null && senderCore != null && ReferenceEquals(_splitSession?.Core, senderCore);

                string? openerUrl = openerHost?.TopLevelNavigationUri
                                    ?? (fromSplit ? _splitSession?.TopLevelNavigationUri : null)
                                    ?? senderCore?.Source;
                long lastValidClickTick = openerHost?.LastValidLinkClickTick
                                          ?? (fromSplit ? (_splitSession?.LastValidLinkClickTick ?? 0) : 0);
                bool hadValidDomLinkClick = lastValidClickTick > 0 && (Environment.TickCount64 - lastValidClickTick) <= 1800;

                bool isAuthFlow = AdBlockEngine.IsAuthenticationOrOAuthUrl(uri) ||
                                  AdBlockEngine.IsAuthenticationOrOAuthUrl(openerUrl);
                bool isSmallWindowOpenPopup = HasPopupWindowFeatures(e.WindowFeatures);

                // Tầng 2 (Popup & Redirect Guard): luôn cho phép luồng đăng nhập OAuth/SSO; kiểm tra các popup quảng cáo khác
                if (_adblockEnabled && !isAuthFlow &&
                    AdBlockEngine.Instance.ShouldBlockPopupOrRedirect(uri, openerUrl, e.IsUserInitiated, hadValidDomLinkClick))
                {
                    IncrementBlockedAds(openerHost?.Tab ?? ActiveTabItem);
                    return;
                }

                CoreWebView2Deferral? deferral = null;
                try
                {
                    deferral = e.GetDeferral();
                }
                catch (Exception defEx)
                {
                    BrowserDiagnosticsLogger.LogError("HandleNewWindowRequested.GetDeferral", defEx);
                    return;
                }

                TabWebViewHost? host = null;
                bool assignedNewWindow = false;
                try
                {
                    // Nhánh 1: Luồng đăng nhập Google / OAuth / SSO hoặc cửa sổ pop-up nhỏ (window.open) ->
                    // Mở cửa sổ pop-up riêng nhẹ (OAuthPopupWindow), DÙNG CHUNG CoreWebView2Environment & Profile để chia sẻ phiên/cookie!
                    if (isAuthFlow || isSmallWindowOpenPopup)
                    {
                        var sharedEnv = await GetOrCreateSharedEnvironmentAsync();
                        if (sharedEnv != null && IsLoaded)
                        {
                            CoreWebView2ControllerOptions? privateOpts = null;
                            if (_isPrivateWindow && !_privateModeUnsupported)
                            {
                                try { privateOpts = _privateControllerOptions ??= CreatePrivateControllerOptions(sharedEnv); }
                                catch { _privateModeUnsupported = true; }
                            }

                            var popupWin = new OAuthPopupWindow(
                                owner: this,
                                features: e.WindowFeatures,
                                initialUri: uri,
                                delegateExternalTabOpen: externalUrl =>
                                {
                                    Dispatcher.BeginInvoke(() => CreateNewTab(externalUrl, switchToTab: true, openedFromPage: true));
                                    return true;
                                });

                            _oauthPopups.Add(popupWin);
                            popupWin.Closed += (_, _) => _oauthPopups.Remove(popupWin);
                            popupWin.Show();

                            var popupCore = await popupWin.InitializeSharedCoreAsync(sharedEnv, privateOpts);
                            if (popupCore != null)
                            {
                                e.NewWindow = popupCore;
                                e.Handled = true;
                                assignedNewWindow = true;
                                BrowserDiagnosticsLogger.LogInfo("HandleNewWindowRequested", $"Opened shared-profile OAuth/Popup window for '{uri}'.");
                                return;
                            }

                            popupWin.SafeClosePopupOnly();
                        }
                    }

                    // Nhánh 2: Liên kết mở thẻ mới thông thường (<a target="_blank">, Ctrl+Click, Middle-Click)
                    var mods = System.Windows.Input.Keyboard.Modifiers;
                    bool openInBackground = (mods & (System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift))
                                            == System.Windows.Input.ModifierKeys.Control;

                    host = CreateNewTab(string.IsNullOrEmpty(uri) ? "about:blank" : uri,
                                        switchToTab: !openInBackground, navigateOnReady: false, openedFromPage: true);

                    if (host != null)
                    {
                        var newCore = await host.Ready.Task;
                        if (newCore != null && !host.IsClosed)
                        {
                            e.NewWindow = newCore;
                            host.HasNavigated = true;
                            assignedNewWindow = true;

                            try { EnsureResourceFilterRegistered(newCore); } catch { }
                        }
                    }
                }
                catch (Exception innerEx)
                {
                    assignedNewWindow = false;
                    BrowserDiagnosticsLogger.LogError("HandleNewWindowRequested.AssignNewWindow", innerEx, $"uri={uri}");
                }
                finally
                {
                    try
                    {
                        deferral?.Complete();
                    }
                    catch (Exception compEx)
                    {
                        BrowserDiagnosticsLogger.LogError("HandleNewWindowRequested.DeferralComplete", compEx);
                    }
                }

                if (!assignedNewWindow && host != null && !host.IsClosed && host.Core != null && !string.IsNullOrEmpty(uri))
                {
                    NavigateHost(host, uri);
                }
            }
            catch (Exception outerEx)
            {
                BrowserDiagnosticsLogger.LogError("HandleNewWindowRequested.Outer", outerEx);
            }
        }
    }
}
