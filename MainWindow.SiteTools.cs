#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LocalMediaBrowser.Core.Content;
using LocalMediaBrowser.Core.Navigation;
using Microsoft.Web.WebView2.Core;

namespace LocalMediaBrowser
{
    public partial class MainWindow
    {
        // ════════════════════════ READER / CLEAN VIEW & PER-SITE DATA RESET ════════════════════════

        private bool _isClearingSiteData;

        private static readonly Brush CleanViewActiveIconBrush = FreezeSiteBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        private static readonly Brush CleanViewMutedIconBrush = FreezeSiteBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
        private static readonly Brush CleanViewActiveBgBrush = FreezeSiteBrush(Color.FromArgb(0x2E, 0x38, 0xBD, 0xF8));
        private static readonly Brush CleanViewBadgeOnBg = FreezeSiteBrush(Color.FromArgb(0x30, 0x10, 0xB9, 0x81));
        private static readonly Brush CleanViewBadgeOnFg = FreezeSiteBrush(Color.FromRgb(0x6E, 0xE7, 0xB7));
        private static readonly Brush CleanViewBadgeOffBg = FreezeSiteBrush(Color.FromArgb(0x22, 0x94, 0xA3, 0xB8));
        private static readonly Brush CleanViewBadgeOffFg = FreezeSiteBrush(Color.FromRgb(0x94, 0xA3, 0xB8));

        private static readonly Brush SegmentedSelectedBg = FreezeSiteBrush(Color.FromArgb(0x3D, 0x38, 0xBD, 0xF8));
        private static readonly Brush SegmentedSelectedFg = FreezeSiteBrush(Color.FromRgb(0xE0, 0xF2, 0xFE));
        private static readonly Brush SegmentedIdleBg = FreezeSiteBrush(Color.FromArgb(0x16, 0x94, 0xA3, 0xB8));
        private static readonly Brush SegmentedIdleFg = FreezeSiteBrush(Color.FromRgb(0x94, 0xA3, 0xB8));

        private const string FallbackDesktopEdgeUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0";
        private const string MobileCompatibilityUserAgent =
            "Mozilla/5.0 (Linux; Android 14; Pixel 8 Pro) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36 EdgA/131.0.0.0";

        private static string? s_nativeDesktopEdgeUserAgent;

        private static SolidColorBrush FreezeSiteBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private void OnCleanViewDomainsLoaded()
        {
            Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    UpdateSiteControlsUI(CurrentSiteTargetUrl);
                    await SyncAllCoresCleanViewAsync();
                }
                catch { }
            });
        }

        private string CurrentSiteTargetUrl
        {
            get
            {
                var tab = ActiveTabItem;
                if (tab != null && IsNewTabUrl(tab.Url))
                    return LocalMediaBrowser.Core.Configuration.AureliusPaths.NewTabUri;

                var core = ActiveCore;
                if (core != null)
                {
                    try
                    {
                        if (!core.IsSuspended && !string.IsNullOrWhiteSpace(core.Source))
                            return core.Source;
                    }
                    catch { }
                }

                return tab?.Url ?? TxtUrl.Text.Trim();
            }
        }

        /// <summary>Cập nhật trạng thái nút Reader / Clean View và bảng menu tên miền trên thanh địa chỉ (O(1), DynamicResource).</summary>
        private void UpdateSiteControlsUI(string? url)
        {
            if (BtnCleanView == null) return;

            bool hasDomain = CleanViewService.TryExtractDomainKey(url, out string domain);
            bool cleanEnabled = hasDomain && CleanViewService.Instance.IsDomainEnabled(domain);

            BtnCleanView.Opacity = hasDomain ? 1.0 : 0.45;
            if (cleanEnabled)
            {
                CleanViewPillBg.SetResourceReference(Border.BackgroundProperty, "PrimaryAccentSoftBgBrush");
                CleanViewIconPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "PrimaryAccentBrush");
            }
            else
            {
                CleanViewPillBg.Background = Brushes.Transparent;
                CleanViewIconPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "IconMutedBrush");
            }

            BtnCleanView.ToolTip = !hasDomain
                ? "Reader / Clean View (mở một trang web để bật cố định theo tên miền)"
                : (cleanEnabled
                    ? $"Reader / Clean View: ĐANG BẬT cho {domain} (Ẩn popup, gỡ blur, mở cuộn mượt)"
                    : $"Reader / Clean View: Đang tắt cho {domain} (Bấm để bật cho miền này)");

            if (hasDomain && Uri.TryCreate(url, UriKind.Absolute, out var parsedUri))
            {
                TxtSiteMenuDomain.Text = domain;
                TxtSiteMenuScheme.Text = parsedUri.Scheme.ToUpperInvariant();
                BtnSiteMenuCleanView.IsEnabled = true;
                BtnClearSiteData.IsEnabled = !_isClearingSiteData;
            }
            else
            {
                string internalLabel = LocalMediaBrowser.Core.Configuration.AureliusPaths.TryNormalizeInternalUri(url, out string canon)
                    ? canon
                    : LocalMediaBrowser.Core.Configuration.AureliusPaths.NewTabUri;
                TxtSiteMenuDomain.Text = $"Trang nội bộ ({internalLabel})";
                TxtSiteMenuScheme.Text = "LOCAL";
                BtnSiteMenuCleanView.IsEnabled = false;
                BtnClearSiteData.IsEnabled = false;
            }

            TxtSiteMenuCleanViewState.Text = cleanEnabled ? "ON" : "OFF";
            TxtSiteMenuCleanViewState.SetResourceReference(
                TextBlock.ForegroundProperty,
                cleanEnabled ? "SuccessBadgeFgBrush" : "SegmentedIdleFgBrush");
            SiteMenuCleanViewBadge.SetResourceReference(
                Border.BackgroundProperty,
                cleanEnabled ? "SuccessBadgeBgBrush" : "SegmentedIdleBgBrush");

            bool canArchive = ArchiveLookupService.TryStripTrackingParameters(url, out _);
            BtnArchiveWayback.IsEnabled = canArchive;
            BtnArchiveToday.IsEnabled = canArchive;
            BtnArchiveWayback.Opacity = canArchive ? 1.0 : 0.45;
            BtnArchiveToday.Opacity = canArchive ? 1.0 : 0.45;

            RefreshTabCompatibilityMenuUI();
        }

        private void RefreshTabCompatibilityMenuUI()
        {
            var tab = ActiveTabItem;
            var uaProfile = tab?.UserAgentProfile ?? TabUserAgentProfile.DesktopEdge;
            var refMode = tab?.ReferrerPolicyMode ?? TabReferrerPolicyMode.Default;

            ApplySegmentedPillVisual(BtnUaDesktop, uaProfile == TabUserAgentProfile.DesktopEdge);
            ApplySegmentedPillVisual(BtnUaMobile, uaProfile == TabUserAgentProfile.Mobile);
            ApplySegmentedPillVisual(BtnUaCustom, uaProfile == TabUserAgentProfile.Custom);

            CustomUaInputRow.Visibility = uaProfile == TabUserAgentProfile.Custom
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (uaProfile == TabUserAgentProfile.Custom && !TxtCustomUserAgent.IsKeyboardFocusWithin)
            {
                TxtCustomUserAgent.Text = !string.IsNullOrWhiteSpace(tab?.CustomUserAgent)
                    ? tab!.CustomUserAgent
                    : (s_nativeDesktopEdgeUserAgent ?? FallbackDesktopEdgeUserAgent);
            }

            ApplySegmentedPillVisual(BtnRefDefault, refMode == TabReferrerPolicyMode.Default);
            ApplySegmentedPillVisual(BtnRefStrictOrigin, refMode == TabReferrerPolicyMode.StrictOrigin);
            ApplySegmentedPillVisual(BtnRefNoReferrer, refMode == TabReferrerPolicyMode.NoReferrer);

            bool hasCompatOverride = uaProfile != TabUserAgentProfile.DesktopEdge ||
                                     refMode != TabReferrerPolicyMode.Default;
            SiteMenuIconPath.SetResourceReference(
                System.Windows.Shapes.Shape.StrokeProperty,
                hasCompatOverride ? "PrimaryAccentBrush" : "IconMutedBrush");
        }

        private static void ApplySegmentedPillVisual(Button btn, bool selected)
        {
            btn.SetResourceReference(Control.BackgroundProperty, selected ? "SegmentedSelectedBgBrush" : "SegmentedIdleBgBrush");
            btn.SetResourceReference(Control.ForegroundProperty, selected ? "SegmentedSelectedFgBrush" : "SegmentedIdleFgBrush");
        }

        /// <summary>Đăng ký / cập nhật script Clean View chạy ngay ở thời điểm DocumentCreated trên một CoreWebView2.</summary>
        private async Task SyncCoreCleanViewScriptAsync(
            CoreWebView2 core,
            string? oldScriptId,
            Action<string?> setScriptId)
        {
            if (!string.IsNullOrEmpty(oldScriptId))
            {
                try { core.RemoveScriptToExecuteOnDocumentCreated(oldScriptId); } catch { }
            }

            string? script = CleanViewService.Instance.BuildDocumentCreatedScript();
            if (string.IsNullOrEmpty(script))
            {
                setScriptId(null);
                return;
            }

            string newId = await core.AddScriptToExecuteOnDocumentCreatedAsync(script);
            setScriptId(newId);
        }

        /// <summary>
        /// Đồng bộ script Clean View cho mọi WebView2 đang thức (các tab đang ngủ được đánh dấu PendingCleanViewRefresh
        /// để tuyệt đối không vô tình đánh thức tab nền).
        /// </summary>
        private async Task SyncAllCoresCleanViewAsync(string? toggledDomain = null, bool? enabledState = null)
        {
            string? immediateJs = enabledState.HasValue
                ? CleanViewService.BuildImmediateToggleScript(enabledState.Value)
                : null;

            foreach (var host in _tabHosts.Values.ToList())
            {
                var core = host.Core;
                if (core == null || host.IsClosed) continue;

                try
                {
                    if (core.IsSuspended)
                    {
                        host.PendingCleanViewRefresh = true;
                        continue;
                    }

                    await SyncCoreCleanViewScriptAsync(
                        core,
                        host.CleanViewScriptId,
                        id => host.CleanViewScriptId = id);

                    if (immediateJs != null && toggledDomain != null && host.HasNavigated)
                    {
                        string tabUrl = core.Source ?? host.Tab.Url;
                        if (UrlMatchesToggledDomain(tabUrl, toggledDomain))
                        {
                            await core.ExecuteScriptAsync(immediateJs);
                        }
                    }
                }
                catch { }
            }

            if (_splitSession?.Core != null && !_splitSession.IsClosed)
            {
                try
                {
                    var s = _splitSession;
                    await SyncCoreCleanViewScriptAsync(
                        s.Core!,
                        s.CleanViewScriptId,
                        id => s.CleanViewScriptId = id);

                    if (immediateJs != null && toggledDomain != null && s.HasNavigated)
                    {
                        string splitUrl = s.Core!.Source ?? s.TopLevelNavigationUri;
                        if (UrlMatchesToggledDomain(splitUrl, toggledDomain))
                        {
                            await s.Core.ExecuteScriptAsync(immediateJs);
                        }
                    }
                }
                catch { }
            }
        }

        private static bool UrlMatchesToggledDomain(string? url, string toggledDomain)
        {
            if (!CleanViewService.TryExtractDomainKey(url, out string host)) return false;
            return string.Equals(host, toggledDomain, StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith("." + toggledDomain, StringComparison.OrdinalIgnoreCase);
        }

        private async void BtnCleanView_Click(object sender, RoutedEventArgs e)
        {
            string targetUrl = CurrentSiteTargetUrl;
            if (!CleanViewService.TryExtractDomainKey(targetUrl, out _))
            {
                ShowIslandToast("Hãy mở một trang web trước khi bật Reader / Clean View", 2400);
                return;
            }

            bool enabled = CleanViewService.Instance.ToggleForUrl(targetUrl, out string domain);
            UpdateSiteControlsUI(targetUrl);

            await SyncAllCoresCleanViewAsync(domain, enabled);

            ShowIslandToast(
                enabled
                    ? $"Clean View: ON ({domain})"
                    : $"Clean View: OFF ({domain})",
                2600);
        }

        private void BtnSiteMenu_Click(object sender, RoutedEventArgs e)
        {
            UpdateSiteControlsUI(CurrentSiteTargetUrl);
            _siteMenuSheet.Toggle();
        }

        // ════════════════════════ WEB ARCHIVE LOOKUP (1-CLICK, STRIPS UTM_* / FBCLID / GCLID) ════════════════════════

        private void BtnArchiveWayback_Click(object sender, RoutedEventArgs e)
        {
            OpenCurrentUrlInArchive(ArchiveProvider.WaybackMachine);
        }

        private void BtnArchiveToday_Click(object sender, RoutedEventArgs e)
        {
            OpenCurrentUrlInArchive(ArchiveProvider.ArchiveToday);
        }

        private void OpenCurrentUrlInArchive(ArchiveProvider provider)
        {
            _siteMenuSheet.Close();

            string currentUrl = CurrentSiteTargetUrl;
            if (!ArchiveLookupService.TryBuildArchiveLookupUrl(currentUrl, provider, out string archiveUrl, out _))
            {
                ShowIslandToast("Hãy mở một trang web HTTP/HTTPS trước khi tra cứu Web Archive", 2500);
                return;
            }

            CreateNewTab(archiveUrl, switchToTab: true);
            string label = provider == ArchiveProvider.ArchiveToday ? "archive.today" : "web.archive.org";
            ShowIslandToast($"Đang tra cứu bản lưu sạch trên {label}...", 2400);
        }

        // ════════════════════════ PER-TAB USER-AGENT & REFERRER-POLICY SWITCHER ════════════════════════

        private async void BtnTabUserAgent_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string tag) return;
            var tab = ActiveTabItem;
            if (tab == null) return;

            if (!Enum.TryParse<TabUserAgentProfile>(tag, out var profile)) return;

            tab.UserAgentProfile = profile;
            if (profile == TabUserAgentProfile.Custom && string.IsNullOrWhiteSpace(tab.CustomUserAgent))
            {
                tab.CustomUserAgent = s_nativeDesktopEdgeUserAgent ?? FallbackDesktopEdgeUserAgent;
            }

            RefreshTabCompatibilityMenuUI();

            if (profile == TabUserAgentProfile.Custom)
            {
                TxtCustomUserAgent.Focus();
                TxtCustomUserAgent.SelectAll();
                return;
            }

            if (ActiveHost != null)
            {
                await ApplyPerTabCompatibilitySettingsAsync(ActiveHost, reloadActivePage: true);
            }

            string uaName = profile == TabUserAgentProfile.Mobile ? "Mobile" : "Desktop Edge";
            ShowIslandToast($"Thẻ này: User-Agent → {uaName}", 2400);
        }

        private async void BtnApplyCustomUa_Click(object sender, RoutedEventArgs e)
        {
            await ApplyCustomUserAgentInputAsync();
        }

        private async void TxtCustomUserAgent_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await ApplyCustomUserAgentInputAsync();
        }

        private async Task ApplyCustomUserAgentInputAsync()
        {
            var tab = ActiveTabItem;
            if (tab == null) return;

            string rawUa = SanitizeSingleHeaderValue(TxtCustomUserAgent.Text);
            if (string.IsNullOrWhiteSpace(rawUa))
            {
                ShowIslandToast("Chuỗi User-Agent không được để trống", 2200);
                return;
            }

            tab.CustomUserAgent = rawUa;
            tab.UserAgentProfile = TabUserAgentProfile.Custom;
            RefreshTabCompatibilityMenuUI();

            if (ActiveHost != null)
            {
                await ApplyPerTabCompatibilitySettingsAsync(ActiveHost, reloadActivePage: true);
            }

            ShowIslandToast("Đã áp dụng Custom User-Agent cho thẻ này", 2400);
        }

        private async void BtnTabReferrerPolicy_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string tag) return;
            var tab = ActiveTabItem;
            if (tab == null) return;

            if (!Enum.TryParse<TabReferrerPolicyMode>(tag, out var mode)) return;

            tab.ReferrerPolicyMode = mode;
            RefreshTabCompatibilityMenuUI();

            if (ActiveHost != null)
            {
                await ApplyPerTabCompatibilitySettingsAsync(ActiveHost, reloadActivePage: true);
            }

            string modeLabel = mode switch
            {
                TabReferrerPolicyMode.NoReferrer => "No-Referrer",
                TabReferrerPolicyMode.StrictOrigin => "Strict-Origin",
                _ => "Default"
            };
            ShowIslandToast($"Thẻ này: Referrer-Policy → {modeLabel}", 2400);
        }

        private static string SanitizeSingleHeaderValue(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return string.Empty;
            return input.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static string ResolveEffectiveTabUserAgent(BrowserTabItem tab)
        {
            string defaultDesktop = s_nativeDesktopEdgeUserAgent ?? FallbackDesktopEdgeUserAgent;
            return tab.UserAgentProfile switch
            {
                TabUserAgentProfile.Mobile => MobileCompatibilityUserAgent,
                TabUserAgentProfile.Custom => !string.IsNullOrWhiteSpace(tab.CustomUserAgent)
                    ? SanitizeSingleHeaderValue(tab.CustomUserAgent)
                    : defaultDesktop,
                _ => defaultDesktop
            };
        }

        private static string? BuildReferrerPolicyDocumentScript(TabReferrerPolicyMode mode)
        {
            if (mode == TabReferrerPolicyMode.Default) return null;

            string policyToken = mode == TabReferrerPolicyMode.NoReferrer ? "no-referrer" : "strict-origin";
            bool isNoRef = mode == TabReferrerPolicyMode.NoReferrer;

            return $$"""
                (() => {
                  try {
                    const POLICY = '{{policyToken}}';
                    const applyMeta = () => {
                      const root = document.head || document.documentElement;
                      if (!root) return;
                      let meta = document.getElementById('bn-tab-referrer-policy');
                      if (!meta) {
                        meta = document.createElement('meta');
                        meta.id = 'bn-tab-referrer-policy';
                        meta.name = 'referrer';
                        root.insertBefore(meta, root.firstChild);
                      }
                      if (meta.content !== POLICY) meta.content = POLICY;
                    };
                    applyMeta();
                    if (document.readyState === 'loading') {
                      document.addEventListener('DOMContentLoaded', applyMeta, { once: true });
                    }

                    const origDesc = Object.getOwnPropertyDescriptor(Document.prototype, 'referrer');
                    if ({{(isNoRef ? "true" : "false")}}) {
                      Object.defineProperty(document, 'referrer', {
                        configurable: true,
                        get: () => ''
                      });
                    } else if (origDesc && typeof origDesc.get === 'function') {
                      Object.defineProperty(document, 'referrer', {
                        configurable: true,
                        get: function() {
                          const raw = origDesc.get.call(this) || '';
                          if (!raw) return '';
                          try {
                            const refUrl = new URL(raw);
                            if (refUrl.protocol === 'https:' && location.protocol === 'http:') return '';
                            return refUrl.origin + '/';
                          } catch (_) { return ''; }
                        }
                      });
                    }
                  } catch (_) {}
                })();
                """;
        }

        private async Task ApplyPerTabCompatibilitySettingsAsync(TabWebViewHost host, bool reloadActivePage)
        {
            var core = host.Core;
            if (core == null || host.IsClosed) return;

            try
            {
                if (core.IsSuspended) return;

                s_nativeDesktopEdgeUserAgent ??= core.Settings.UserAgent;

                string currentProbeUrl = !string.IsNullOrWhiteSpace(host.TopLevelNavigationUri)
                    ? host.TopLevelNavigationUri
                    : (core.Source ?? host.Tab.Url);
                bool isAuthDomain = AdBlockEngine.IsAuthenticationOrOAuthUrl(currentProbeUrl);

                // Never spoof User-Agent or inject Referrer-Policy overrides on Google/Apple/Microsoft/GitHub/X OAuth pages
                string effectiveUa = isAuthDomain
                    ? (s_nativeDesktopEdgeUserAgent ?? FallbackDesktopEdgeUserAgent)
                    : ResolveEffectiveTabUserAgent(host.Tab);
                core.Settings.UserAgent = effectiveUa;

                bool isMobile = !isAuthDomain && host.Tab.UserAgentProfile == TabUserAgentProfile.Mobile;
                string cdpPayload = JsonSerializer.Serialize(new
                {
                    userAgent = isAuthDomain ? string.Empty : effectiveUa,
                    platform = isMobile ? "Android" : "Win32"
                });
                try { await core.CallDevToolsProtocolMethodAsync("Emulation.setUserAgentOverride", cdpPayload); } catch { }

                if (!string.IsNullOrEmpty(host.ReferrerPolicyScriptId))
                {
                    try { core.RemoveScriptToExecuteOnDocumentCreated(host.ReferrerPolicyScriptId); } catch { }
                    host.ReferrerPolicyScriptId = null;
                }

                string? refScript = isAuthDomain ? null : BuildReferrerPolicyDocumentScript(host.Tab.ReferrerPolicyMode);
                if (!string.IsNullOrEmpty(refScript))
                {
                    host.ReferrerPolicyScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(refScript);
                }

                if (reloadActivePage && host.HasNavigated && !IsNewTabUrl(host.Tab.Url))
                {
                    _reloadAngle.SetTarget(_reloadAngle.Target + 360.0, SpringParameters.Smooth);
                    core.Reload();
                }
            }
            catch { }
        }

        /// <summary>Áp dụng chính sách Referrer-Policy riêng của từng thẻ ngay tại tầng HTTP request của WebView2.</summary>
        private static void ApplyTabReferrerPolicyToRequest(
            CoreWebView2WebResourceRequest request,
            TabReferrerPolicyMode mode)
        {
            try
            {
                var headers = request.Headers;
                if (!headers.Contains("Referer")) return;

                if (mode == TabReferrerPolicyMode.NoReferrer)
                {
                    headers.RemoveHeader("Referer");
                    return;
                }

                if (mode == TabReferrerPolicyMode.StrictOrigin)
                {
                    string rawRef = headers.GetHeader("Referer") ?? string.Empty;
                    if (!Uri.TryCreate(rawRef, UriKind.Absolute, out var refUri))
                    {
                        headers.RemoveHeader("Referer");
                        return;
                    }

                    // Ngăn rò rỉ Referer khi hạ cấp bảo mật từ HTTPS xuống HTTP
                    if (refUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
                        Uri.TryCreate(request.Uri, UriKind.Absolute, out var destUri) &&
                        destUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
                    {
                        headers.RemoveHeader("Referer");
                        return;
                    }

                    string originOnly = $"{refUri.Scheme.ToLowerInvariant()}://{refUri.Authority}/";
                    if (!string.Equals(rawRef, originOnly, StringComparison.Ordinal))
                    {
                        headers.SetHeader("Referer", originOnly);
                    }
                }
            }
            catch { }
        }

        // ════════════════════════ PER-SITE DATA RESET (COOKIES, STORAGE & CACHE) ════════════════════════

        private async void BtnClearSiteData_Click(object sender, RoutedEventArgs e)
        {
            _siteMenuSheet.Close();
            _menuSheet.Close();

            if (_isClearingSiteData) return;

            var host = ActiveHost;
            var core = host?.Core;
            string currentUrl = CurrentSiteTargetUrl;

            if (host == null || core == null ||
                !Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri) ||
                !(uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                  uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                ShowIslandToast("Hãy mở một trang web để xoá Cookie & dữ liệu của miền đó", 2600);
                return;
            }

            _isClearingSiteData = true;
            UpdateSiteControlsUI(currentUrl);

            try
            {
                RestoreActiveTabState(host);

                string exactHost = uri.IdnHost.Trim('.').ToLowerInvariant();
                string baseDomain = ExtractRegistrableBaseDomain(exactHost);
                string displaySite = string.IsNullOrEmpty(baseDomain) ? exactHost : baseDomain;

                // 1. Xoá toàn bộ Cookie thuộc tên miền hiện tại (gồm cả cookie host-only, .domain và subdomain cùng gốc) qua CoreWebView2CookieManager
                int deletedCookies = await ClearDomainCookiesAsync(core.CookieManager, currentUrl, exactHost, baseDomain);

                // 2. Xoá sạch Storage & Cache theo miền (LocalStorage, SessionStorage, IndexedDB, CacheStorage, ServiceWorkers...)
                await ClearDomainStorageAndCacheAsync(core, uri, exactHost, baseDomain);

                // 3. Tải lại trang bỏ qua bộ nhớ đệm HTTP cũ của trang đó (Page.reload ignoreCache: true, fallback core.Reload)
                _reloadAngle.SetTarget(_reloadAngle.Target + 360.0, SpringParameters.Smooth);
                bool reloadedViaCdp = false;
                try
                {
                    await core.CallDevToolsProtocolMethodAsync("Page.reload", "{\"ignoreCache\":true}");
                    reloadedViaCdp = true;
                }
                catch { }

                if (!reloadedViaCdp)
                {
                    core.Reload();
                }

                ShowIslandToast($"Đã xoá {deletedCookies} cookie & bộ nhớ của {displaySite}", 3200);
            }
            catch (Exception ex)
            {
                ShowIslandToast($"Lỗi xoá dữ liệu trang: {ex.Message}", 3000);
            }
            finally
            {
                _isClearingSiteData = false;
                UpdateSiteControlsUI(CurrentSiteTargetUrl);
            }
        }

        private static async Task<int> ClearDomainCookiesAsync(
            CoreWebView2CookieManager cookieManager,
            string currentUrl,
            string exactHost,
            string baseDomain)
        {
            var matchedCookies = new List<CoreWebView2Cookie>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);

            void CollectIfMatches(IEnumerable<CoreWebView2Cookie>? cookies, bool requireDomainMatch)
            {
                if (cookies == null) return;
                foreach (var c in cookies)
                {
                    if (requireDomainMatch && !DoesCookieMatchSite(c.Domain, exactHost, baseDomain))
                        continue;

                    string key = $"{c.Domain}|{c.Path}|{c.Name}";
                    if (seenKeys.Add(key))
                        matchedCookies.Add(c);
                }
            }

            var candidateUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                currentUrl,
                $"https://{exactHost}/",
                $"http://{exactHost}/"
            };

            if (!string.IsNullOrEmpty(baseDomain))
            {
                candidateUrls.Add($"https://{baseDomain}/");
                candidateUrls.Add($"http://{baseDomain}/");
                candidateUrls.Add($"https://www.{baseDomain}/");
                candidateUrls.Add($"http://www.{baseDomain}/");
            }

            foreach (var u in candidateUrls)
            {
                try
                {
                    var list = await cookieManager.GetCookiesAsync(u);
                    CollectIfMatches(list, requireDomainMatch: true);
                }
                catch { }
            }

            // Quét toàn bộ kho cookie của Profile để bắt trọn các cookie có Path sâu (/api, /auth) hoặc subdomain phụ
            try
            {
                var allCookies = await cookieManager.GetCookiesAsync(null);
                CollectIfMatches(allCookies, requireDomainMatch: true);
            }
            catch
            {
                try
                {
                    var allCookiesFallback = await cookieManager.GetCookiesAsync(string.Empty);
                    CollectIfMatches(allCookiesFallback, requireDomainMatch: true);
                }
                catch { }
            }

            int deleted = 0;
            foreach (var cookie in matchedCookies)
            {
                try
                {
                    cookieManager.DeleteCookie(cookie);
                    deleted++;
                }
                catch
                {
                    try
                    {
                        cookieManager.DeleteCookiesWithDomainAndPath(cookie.Name, cookie.Domain, cookie.Path);
                        deleted++;
                    }
                    catch { }
                }
            }

            return deleted;
        }

        private static async Task ClearDomainStorageAndCacheAsync(
            CoreWebView2 core,
            Uri currentUri,
            string exactHost,
            string baseDomain)
        {
            // Dọn ngay bộ nhớ phía trang trước khi chuyển tiếp sang CDP Storage Service
            try
            {
                await core.ExecuteScriptAsync(
                    "(() => { try { localStorage.clear(); } catch(_){} try { sessionStorage.clear(); } catch(_){} })();");
            }
            catch { }

            var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                currentUri.GetLeftPart(UriPartial.Authority),
                $"https://{exactHost}",
                $"http://{exactHost}"
            };

            if (!string.IsNullOrEmpty(baseDomain))
            {
                origins.Add($"https://{baseDomain}");
                origins.Add($"http://{baseDomain}");
                origins.Add($"https://www.{baseDomain}");
                origins.Add($"http://www.{baseDomain}");
            }

            foreach (var origin in origins)
            {
                string payload = JsonSerializer.Serialize(new
                {
                    origin,
                    storageTypes = "all"
                });

                try
                {
                    await core.CallDevToolsProtocolMethodAsync("Storage.clearDataForOrigin", payload);
                }
                catch { }
            }
        }

        private static bool DoesCookieMatchSite(string? rawCookieDomain, string exactHost, string baseDomain)
        {
            if (string.IsNullOrWhiteSpace(rawCookieDomain)) return false;
            string cd = rawCookieDomain.Trim().Trim('.').ToLowerInvariant();
            if (string.IsNullOrEmpty(cd)) return false;

            if (string.Equals(cd, exactHost, StringComparison.OrdinalIgnoreCase) ||
                exactHost.EndsWith("." + cd, StringComparison.OrdinalIgnoreCase) ||
                cd.EndsWith("." + exactHost, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!string.IsNullOrEmpty(baseDomain))
            {
                if (string.Equals(cd, baseDomain, StringComparison.OrdinalIgnoreCase) ||
                    cd.EndsWith("." + baseDomain, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return AdBlockEngine.IsSameRegistrableSite(cd.AsSpan(), exactHost.AsSpan());
        }

        private static string ExtractRegistrableBaseDomain(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return string.Empty;
            host = host.Trim('.').ToLowerInvariant();

            // Nếu là localhost hoặc địa chỉ IPv4/IPv6 thì giữ nguyên host
            if (!host.Contains('.') || host[0] == '[' || host.All(ch => char.IsDigit(ch) || ch == '.'))
                return host;

            string[] parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length <= 2) return host;

            string tld = parts[^1];
            string sld = parts[^2];
            bool multiPartSuffix = tld.Length == 2 &&
                (sld is "com" or "net" or "org" or "edu" or "gov" or "co" or "ac" or "biz" or "info");

            if (multiPartSuffix && parts.Length >= 3)
                return $"{parts[^3]}.{sld}.{tld}";

            return $"{sld}.{tld}";
        }
    }
}
