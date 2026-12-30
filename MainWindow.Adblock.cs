#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalMediaBrowser.Core.Adblock;
using Microsoft.Web.WebView2.Core;

namespace LocalMediaBrowser
{
    public partial class MainWindow
    {
        // ════════════════════════ NATIVE ADBLOCK-RUST + 6-LAYER SHIELD INTEGRATION ════════════════════════
        //
        // 1. 3-parameter AddWebResourceRequestedFilter("*", All, SourceKinds):
        //    registers ServiceWorker | SharedWorker ONCE per CoreWebView2Profile to prevent duplicate callbacks.
        // 2. Native brave/adblock-rust evaluation (with 0-heap-alloc fast path on allowed requests and safe C# fallback):
        //    - Serves local surrogate replacement responses ($redirect) via CreateWebResourceResponse (200 OK + MIME body)
        //      to prevent anti-adblock breakage.
        //    - Strips URL tracking parameters ($removeparam) cleanly on navigation and GET subresources.
        //    - Blocks ad/gambling requests immediately with 204/403.
        // 3. Injects domain-matched cosmetic CSS + ##+js(...) scriptlets + #?# procedural filters via
        //    AddScriptToExecuteOnDocumentCreatedAsync alongside dedicated YouTubeAdShield (*.youtube.com).
        // 4. 6-Layer Shield Settings panel (100% DynamicResource for Dark Liquid Glass & Light White-Orange Blur)
        //    with MV3 Extension duplicate-filtering guard.

        private static readonly object s_profileFilterSync = new();
        private static readonly Dictionary<string, CoreWebView2> s_workerFilterOwnerByProfile = new(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, string> s_redirectResponseHeaderCache =
            new(StringComparer.OrdinalIgnoreCase);

        private const string BlockCorsHeader = "Access-Control-Allow-Origin: *";

        private readonly ConcurrentDictionary<int, int> _pendingPerTabAdIncrements = new();
        private int _adUiPending;
        private bool _updatingShieldPanelControls;

        private static string GetProfileFilterKey(CoreWebView2 core)
        {
            try
            {
                var p = core.Profile;
                return $"{p.IsInPrivateModeEnabled}|{p.ProfilePath}|{p.ProfileName}";
            }
            catch
            {
                return "default-profile";
            }
        }

        private static string GetCachedRedirectHeaders(string? mimeType)
        {
            string mime = string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType;
            return s_redirectResponseHeaderCache.GetOrAdd(
                mime,
                static m => $"Content-Type: {m}\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-store");
        }

        /// <summary>
        /// Registers the 3-parameter resource filter overload. Exactly ONE CoreWebView2 per Profile registers
        /// <see cref="CoreWebView2WebResourceRequestSourceKinds.All"/> (including ServiceWorker &amp; SharedWorker);
        /// additional tabs on the same Profile register <see cref="CoreWebView2WebResourceRequestSourceKinds.Document"/>.
        /// </summary>
        private static void EnsureResourceFilterRegistered(CoreWebView2 core)
        {
            string key = GetProfileFilterKey(core);
            bool registerWorkers = false;

            lock (s_profileFilterSync)
            {
                if (!s_workerFilterOwnerByProfile.TryGetValue(key, out var existingOwner) ||
                    ReferenceEquals(existingOwner, core))
                {
                    s_workerFilterOwnerByProfile[key] = core;
                    registerWorkers = true;
                }
            }

            var sourceKinds = registerWorkers
                ? CoreWebView2WebResourceRequestSourceKinds.All
                : CoreWebView2WebResourceRequestSourceKinds.Document;

            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, sourceKinds);
        }

        private void ReleaseResourceFilterOwner(CoreWebView2 core)
        {
            string key = GetProfileFilterKey(core);
            bool wasOwner = false;

            lock (s_profileFilterSync)
            {
                if (s_workerFilterOwnerByProfile.TryGetValue(key, out var owner) && ReferenceEquals(owner, core))
                {
                    s_workerFilterOwnerByProfile.Remove(key);
                    wasOwner = true;
                }
            }

            if (!wasOwner) return;

            var replacement = _tabHosts.Values
                .Select(h => h.Core)
                .FirstOrDefault(c => c != null && !ReferenceEquals(c, core) && GetProfileFilterKey(c) == key)
                ?? (_splitSession?.Core != null && !ReferenceEquals(_splitSession.Core, core) && GetProfileFilterKey(_splitSession.Core) == key
                    ? _splitSession.Core
                    : null);

            if (replacement == null) return;

            bool promoted = false;
            lock (s_profileFilterSync)
            {
                if (!s_workerFilterOwnerByProfile.ContainsKey(key))
                {
                    s_workerFilterOwnerByProfile[key] = replacement;
                    promoted = true;
                }
            }

            if (promoted)
            {
                try
                {
                    replacement.AddWebResourceRequestedFilter(
                        "*",
                        CoreWebView2WebResourceContext.All,
                        CoreWebView2WebResourceRequestSourceKinds.ServiceWorker | CoreWebView2WebResourceRequestSourceKinds.SharedWorker);
                }
                catch { }
            }
        }

        // ════════════════════════ BATCHED PER-TAB & SESSION BLOCKED AD COUNTER (120MS) ════════════════════════

        private void IncrementBlockedAds(BrowserTabItem? tab = null, int count = 1)
        {
            if (count <= 0) return;
            Interlocked.Add(ref _adsBlockedCount, count);

            int tabId = tab?.TabId ?? _currentTabId;
            _pendingPerTabAdIncrements.AddOrUpdate(tabId, count, (_, prev) => prev + count);

            if (Interlocked.Exchange(ref _adUiPending, 1) != 0) return;

            _ = Dispatcher.InvokeAsync(async () =>
            {
                await Task.Delay(120);
                Interlocked.Exchange(ref _adUiPending, 0);

                foreach (var kv in _pendingPerTabAdIncrements.ToArray())
                {
                    if (_pendingPerTabAdIncrements.TryRemove(kv.Key, out int delta) && delta > 0)
                    {
                        var targetTab = _openTabs.FirstOrDefault(t => t.TabId == kv.Key);
                        if (targetTab != null)
                            targetTab.BlockedAdsCount += delta;
                    }
                }

                RefreshShieldCounterUI(animate: true);
            });
        }

        private void RefreshShieldCounterUI(bool animate)
        {
            long tabCount = ActiveTabItem?.BlockedAdsCount ?? 0;
            long sessionTotal = Interlocked.Read(ref _adsBlockedCount);

            if (animate)
            {
                OnAdsBlockedBatch(tabCount, sessionTotal);
            }
            else
            {
                TxtShieldCount.Text = tabCount.ToString();
                TxtShieldTotalHint.Text = sessionTotal > tabCount ? $"/{sessionTotal}" : string.Empty;
                BtnShieldToggle.ToolTip =
                    $"{AdBlockEngine.Instance.BackendStatusSummary} — Thẻ này: {tabCount} đã chặn (Tổng phiên: {sessionTotal})\nChuột trái: Cấu hình 6 tầng • Chuột phải: Bật/Tắt nhanh";
            }

            if (ShieldMenuRoot != null && ShieldMenuRoot.Visibility == Visibility.Visible)
            {
                UpdateShieldMenuLiveMetrics(tabCount, sessionTotal);
            }
        }

        // ════════════════════════ NETWORK INTERCEPTION ($redirect, $removeparam, 204/403) ════════════════════════

        private EventHandler<CoreWebView2WebResourceRequestedEventArgs> AttachAdblock(
            CoreWebView2 core,
            Func<string?> topLevelUri,
            Func<BrowserTabItem?> ownerTab)
        {
            EnsureResourceFilterRegistered(core);
            EventHandler<CoreWebView2WebResourceRequestedEventArgs> handler =
                (_, e) => OnWebResourceRequested(core, e, topLevelUri(), ownerTab());
            core.WebResourceRequested += handler;
            return handler;
        }

        private void OnWebResourceRequested(
            CoreWebView2 core,
            CoreWebView2WebResourceRequestedEventArgs e,
            string? topLevelUri,
            BrowserTabItem? tab)
        {
            string url = e.Request.Uri;
            bool isAuthContext = AdBlockEngine.IsAuthenticationOrOAuthUrl(url) ||
                                 AdBlockEngine.IsAuthenticationOrOAuthUrl(topLevelUri);

            // Never override or strip Referer on OAuth / SSO authentication endpoints
            if (!isAuthContext && tab != null && tab.ReferrerPolicyMode != TabReferrerPolicyMode.Default)
            {
                ApplyTabReferrerPolicyToRequest(e.Request, tab.ReferrerPolicyMode);
            }

            if (!_adblockEnabled || isAuthContext) return;

            bool isDoc = e.ResourceContext == CoreWebView2WebResourceContext.Document;
            bool isMainDoc = isDoc && !string.IsNullOrEmpty(topLevelUri) &&
                             string.Equals(url, topLevelUri, StringComparison.OrdinalIgnoreCase);
            bool isSubFrameDoc = isDoc && !isMainDoc;

            var eval = AdBlockEngine.Instance.EvaluateNetworkRequestDetailed(
                url,
                topLevelUri,
                e.ResourceContext,
                isMainDoc,
                isSubFrameDoc);

            if (eval.Decision == NetworkBlockDecision.Allow)
            {
                // Apply $removeparam tracking parameter stripping on non-document GET subresources
                if (!isDoc &&
                    !string.IsNullOrEmpty(eval.RewrittenUrl) &&
                    !string.Equals(eval.RewrittenUrl, url, StringComparison.Ordinal) &&
                    string.Equals(e.Request.Method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    e.Response = core.Environment.CreateWebResourceResponse(
                        Stream.Null,
                        307,
                        "Temporary Redirect",
                        $"Location: {eval.RewrittenUrl}\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-store");
                    IncrementBlockedAds(tab ?? ActiveTabItem);
                }
                return;
            }

            // Serve local surrogate resource ($redirect) via CreateWebResourceResponse to avoid breaking anti-adblock checks
            if (eval.HasRedirect && eval.RedirectBody != null)
            {
                var bodyStream = eval.RedirectBody.Length > 0
                    ? new MemoryStream(eval.RedirectBody, writable: false)
                    : Stream.Null;
                e.Response = core.Environment.CreateWebResourceResponse(
                    bodyStream,
                    200,
                    "OK",
                    GetCachedRedirectHeaders(eval.RedirectMimeType));
                IncrementBlockedAds(tab ?? ActiveTabItem);
                return;
            }

            int statusCode = eval.Decision == NetworkBlockDecision.Block403 ? 403 : 204;
            string reason = statusCode == 403 ? "Forbidden" : "No Content";

            e.Response = core.Environment.CreateWebResourceResponse(Stream.Null, statusCode, reason, BlockCorsHeader);
            IncrementBlockedAds(tab ?? ActiveTabItem);
        }

        // ════════════════════════ YOUTUBE AD SHIELD + DOMAIN COSMETIC CSS & ##+JS SCRIPTLETS ════════════════════════

        private async Task ApplyCosmeticShieldAsync()
        {
            RefreshShieldCounterUI(animate: false);
            if (ShieldMenuRoot != null && ShieldMenuRoot.Visibility == Visibility.Visible)
            {
                RefreshShieldSettingsPanelUI();
            }

            foreach (var host in _tabHosts.Values.ToList())
            {
                var core = host.Core;
                if (core == null || host.IsClosed) continue;
                try
                {
                    if (core.IsSuspended)
                    {
                        host.PendingCosmeticRefresh = true;
                        continue;
                    }

                    await SyncCoreShieldScriptsAsync(
                        core,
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

            if (_splitSession?.Core != null && !_splitSession.IsClosed)
            {
                try
                {
                    var s = _splitSession;
                    await SyncCoreShieldScriptsAsync(
                        s.Core!,
                        s.TopLevelNavigationUri,
                        executeNow: s.HasNavigated,
                        oldCosmeticId: s.CosmeticScriptId,
                        oldYtId: s.YouTubeShieldScriptId,
                        setIds: (cosId, ytId) =>
                        {
                            s.CosmeticScriptId = cosId;
                            s.YouTubeShieldScriptId = ytId;
                        });
                }
                catch { }
            }
        }

        private async Task SyncCoreShieldScriptsAsync(
            CoreWebView2 core,
            string? targetUrl,
            bool executeNow,
            string? oldCosmeticId,
            string? oldYtId,
            Action<string?, string?> setIds)
        {
            if (oldCosmeticId != null)
            {
                try { core.RemoveScriptToExecuteOnDocumentCreated(oldCosmeticId); } catch { }
            }

            if (!_adblockEnabled)
            {
                if (oldYtId != null)
                {
                    try { core.RemoveScriptToExecuteOnDocumentCreated(oldYtId); } catch { }
                }
                setIds(null, null);

                if (executeNow)
                {
                    try
                    {
                        await core.ExecuteScriptAsync(
                            "document.getElementById('bn-shield-css')?.remove(); document.getElementById('bn-yt-adshield-css')?.remove();");
                    }
                    catch { }
                }
                return;
            }

            string? ytId = oldYtId;
            if (ytId == null)
            {
                ytId = await core.AddScriptToExecuteOnDocumentCreatedAsync(AdBlockEngine.YouTubeAdShieldScript);
            }

            string domainCosmeticScript = AdBlockEngine.Instance.BuildCosmeticScriptForUrl(targetUrl);
            string newCosmeticId = await core.AddScriptToExecuteOnDocumentCreatedAsync(domainCosmeticScript);
            setIds(newCosmeticId, ytId);

            if (executeNow)
            {
                try { await core.ExecuteScriptAsync(domainCosmeticScript); } catch { }
            }
        }

        private static string ExtractHostKeyFast(string? url)
        {
            if (string.IsNullOrEmpty(url)) return string.Empty;
            return AdBlockEngine.TryExtractHostAndPath(url.AsSpan(), out ReadOnlySpan<char> host, out _)
                ? SpanDomainSuffixSet.NormalizeDomainString(host.ToString())
                : string.Empty;
        }

        // ════════════════════════ 6-LAYER SHIELD SETTINGS POPUP HANDLERS ════════════════════════

        private void BtnOpenShieldSettings_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            RefreshShieldSettingsPanelUI();
            _shieldSheet.Toggle();
        }

        private async void BtnShieldToggle_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            await ToggleMasterAdblockAsync();
        }

        private async void BtnShieldMasterSwitch_Click(object sender, RoutedEventArgs e)
        {
            await ToggleMasterAdblockAsync();
        }

        private async Task ToggleMasterAdblockAsync()
        {
            _adblockEnabled = !_adblockEnabled;
            BtnShieldToggle.Opacity = _adblockEnabled ? 1.0 : 0.42;
            _shieldScale.Impulse(_adblockEnabled ? 4.2 : -3.0, SpringParameters.Playful);
            RefreshShieldSettingsPanelUI();
            ShowIslandToast(_adblockEnabled ? "Khiên quảng cáo 6 tầng: Đang bật" : "Khiên quảng cáo: Đã tạm tắt");
            try { await ApplyCosmeticShieldAsync(); } catch { }
        }

        private void RefreshShieldSettingsPanelUI()
        {
            if (ShieldMenuRoot == null) return;

            _updatingShieldPanelControls = true;
            try
            {
                var cfg = FilterManager.Instance.CurrentConfig;

                TxtShieldEngineBackend.Text = AdBlockEngine.Instance.BackendStatusSummary;
                int netRules = AdBlockEngine.Instance.LoadedNetworkRulesCount;
                int cosRules = AdBlockEngine.Instance.LoadedCosmeticRulesCount;
                TxtShieldRulesStats.Text =
                    $"Rules: {netRules:N0} network • {cosRules:N0} cosmetic/scriptlets";

                long tabCount = ActiveTabItem?.BlockedAdsCount ?? 0;
                long sessionTotal = Interlocked.Read(ref _adsBlockedCount);
                UpdateShieldMenuLiveMetrics(tabCount, sessionTotal);

                BtnShieldMasterSwitch.Content = _adblockEnabled ? "ENABLED" : "PAUSED";
                BtnShieldMasterSwitch.SetResourceReference(
                    Control.BackgroundProperty,
                    _adblockEnabled ? "SuccessBadgeBgBrush" : "SegmentedIdleBgBrush");
                BtnShieldMasterSwitch.SetResourceReference(
                    Control.ForegroundProperty,
                    _adblockEnabled ? "SuccessBadgeFgBrush" : "SegmentedIdleFgBrush");

                ChkLayerDefault.IsChecked = cfg.DefaultEnabled;
                ChkLayerPrivacy.IsChecked = cfg.PrivacyEnabled;
                ChkLayerFirstParty.IsChecked = cfg.FirstPartyEnabled;
                ChkLayerUnbreak.IsChecked = cfg.IsUnbreakEffective;
                ChkLayerUnbreak.IsEnabled = !cfg.DefaultEnabled; // Locked ON alongside Default
                ChkLayerFanboyAnnoyances.IsChecked = cfg.FanboyAnnoyancesEnabled;
                ChkLayerCookieAnnoyances.IsChecked = cfg.CookieAnnoyancesEnabled;
                ChkLayerCustom.IsChecked = cfg.CustomEnabled;

                if (!TxtCustomAdblockRules.IsKeyboardFocusWithin)
                    TxtCustomAdblockRules.Text = cfg.UserCustomRules;
                if (!TxtCustomFilterUrls.IsKeyboardFocusWithin)
                    TxtCustomFilterUrls.Text = cfg.CustomFilterUrls;

                bool hasMv3 = FilterManager.Instance.HasActiveMv3Adblocker;
                Mv3WarningBanner.Visibility = hasMv3 ? Visibility.Visible : Visibility.Collapsed;
                if (hasMv3)
                {
                    string extName = FilterManager.Instance.DetectedMv3ExtensionName;
                    TxtMv3WarningDetail.Text = FilterManager.Instance.ShouldYieldToMv3Extension
                        ? $"Đã phát hiện \"{extName}\" — Đang tự động nhường lọc mạng/CSS cho MV3 Extension để tránh xử lý trùng lặp."
                        : $"Đã phát hiện \"{extName}\" đang bật song song với Native adblock-rust. Chọn Auto-Switch bên dưới hoặc tắt bớt 1 bên để tránh lọc trùng.";
                }

                ApplySegmentedPillVisual(BtnMv3WarnNative, cfg.Mv3Mode == Mv3ConflictMode.WarnAndPreferNative);
                ApplySegmentedPillVisual(BtnMv3AutoExtension, cfg.Mv3Mode == Mv3ConflictMode.AutoSwitchToExtension);
                ApplySegmentedPillVisual(BtnMv3RunBoth, cfg.Mv3Mode == Mv3ConflictMode.RunBoth);
            }
            finally
            {
                _updatingShieldPanelControls = false;
            }
        }

        private void UpdateShieldMenuLiveMetrics(long tabCount, long sessionTotal)
        {
            if (TxtShieldMenuCounters == null) return;
            TxtShieldMenuCounters.Text = $"Blocked on this tab: {tabCount:N0}  •  Session total: {sessionTotal:N0}";
        }

        private async void ChkAdblockLayer_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || _updatingShieldPanelControls) return;
            if (ChkLayerDefault == null ||
                ChkLayerPrivacy == null ||
                ChkLayerFirstParty == null ||
                ChkLayerUnbreak == null ||
                ChkLayerFanboyAnnoyances == null ||
                ChkLayerCookieAnnoyances == null ||
                ChkLayerCustom == null)
            {
                return;
            }

            var next = FilterManager.Instance.CurrentConfig.Clone();
            next.DefaultEnabled = ChkLayerDefault.IsChecked == true;
            next.PrivacyEnabled = ChkLayerPrivacy.IsChecked == true;
            next.FirstPartyEnabled = ChkLayerFirstParty.IsChecked == true;
            next.UnbreakEnabled = next.DefaultEnabled || ChkLayerUnbreak.IsChecked == true;
            next.FanboyAnnoyancesEnabled = ChkLayerFanboyAnnoyances.IsChecked == true;
            next.CookieAnnoyancesEnabled = ChkLayerCookieAnnoyances.IsChecked == true;
            next.CustomEnabled = ChkLayerCustom.IsChecked == true;

            try
            {
                RefreshShieldSettingsPanelUI();
                if (TxtShieldEngineBackend != null)
                    TxtShieldEngineBackend.Text = "Compiling FlatBuffer binary blob...";

                await FilterManager.Instance.SaveAndRebuildAsync(next, _dbManager, fetchRemoteUrls: false);
                RefreshShieldSettingsPanelUI();
                ShowIslandToast("Đã cập nhật & hoán đổi nguyên tử (atomic swap) bộ lọc 6 tầng", 2400);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Adblock] Lỗi cập nhật bộ lọc: {ex}");
                ShowIslandToast("Lỗi cập nhật bộ lọc 6 tầng", 2400);
            }
        }

        private async void BtnMv3ConflictMode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string modeStr) return;
            if (!Enum.TryParse<Mv3ConflictMode>(modeStr, out var parsedMode)) return;

            var next = FilterManager.Instance.CurrentConfig.Clone();
            next.Mv3Mode = parsedMode;
            await FilterManager.Instance.SaveAndRebuildAsync(next, _dbManager, fetchRemoteUrls: false);
            RefreshShieldSettingsPanelUI();
            await ApplyCosmeticShieldAsync();
        }

        private async void BtnSaveCustomAdblockRules_Click(object sender, RoutedEventArgs e)
        {
            BtnSaveCustomAdblockRules.IsEnabled = false;
            try
            {
                var next = FilterManager.Instance.CurrentConfig.Clone();
                next.UserCustomRules = TxtCustomAdblockRules.Text ?? string.Empty;
                next.CustomFilterUrls = TxtCustomFilterUrls.Text ?? string.Empty;

                bool hasRemote = !string.IsNullOrWhiteSpace(next.CustomFilterUrls);
                TxtShieldEngineBackend.Text = hasRemote
                    ? "Fetching filter URLs & compiling binary blob..."
                    : "Compiling FlatBuffer binary blob...";

                await FilterManager.Instance.SaveAndRebuildAsync(next, _dbManager, fetchRemoteUrls: hasRemote);
                RefreshShieldSettingsPanelUI();
                ShowIslandToast("Đã biên dịch & lưu quy tắc tuỳ chỉnh vào Filters/compiled/", 2600);
            }
            finally
            {
                BtnSaveCustomAdblockRules.IsEnabled = true;
            }
        }

        private void BtnOpenExtensionsFromShield_Click(object sender, RoutedEventArgs e)
        {
            _shieldSheet.Close();
            BtnExtensions_Click(sender, e);
        }
    }
}
