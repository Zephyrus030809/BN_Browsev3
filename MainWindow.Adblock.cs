using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace LocalMediaBrowser
{
    public partial class MainWindow
    {
        // ════════════════════════ 3-LAYER ADBLOCK ════════════════════════

        private static readonly HashSet<string> AdDomains = new(StringComparer.OrdinalIgnoreCase)
        {
            "doubleclick.net", "googlesyndication.com", "googleadservices.com", "adservice.google.com",
            "googletagservices.com", "adnxs.com", "taboola.com", "outbrain.com", "popads.net", "popcash.net",
            "criteo.com", "criteo.net", "adsrvr.org", "pubmatic.com", "rubiconproject.com", "openx.net",
            "mgid.com", "exoclick.com", "propellerads.com", "adsterra.com", "trafficjunky.net",
            "scorecardresearch.com", "zedo.com", "mc.yandex.ru", "hotjar.com", "clarity.ms",
            "google-analytics.com", "amazon-adsystem.com", "adform.net", "smartadserver.com",
            "casalemedia.com", "indexww.com", "moatads.com", "2mdn.net", "advertising.com",
            "bidswitch.net", "teads.tv", "sharethrough.com", "sovrn.com", "quantserve.com",
            "revcontent.com", "adskeeper.com", "yieldmo.com", "33across.com", "tapad.com",
            "adsafeprotected.com", "serving-sys.com", "everesttech.net", "demdex.net", "bluekai.com",
            "admicro.vn", "adtima.vn", "eclick.vn", "adsplay.net"
        };

        private static readonly string[] AdPathKeywords =
        {
            "/pagead/", "/adsid/", "/adserver", "banner_ad", "popunder",
            "/vast.xml", "/vmap.xml", "ad_break", "/prebid",
            "analytics.google.com/g/collect"
        };


        private const string CosmeticShieldScript = @"
(() => {
  const ID = 'bn-shield-css';
  const css = `
    ins.adsbygoogle, .adsbygoogle, [id^='google_ads_'], [id^='div-gpt-ad'], [id^='ad-slot'],
    iframe[id^='google_ads_iframe'], iframe[src*='doubleclick.net'], iframe[src*='googlesyndication.com'],
    iframe[src*='adservice.google'], a[href*='doubleclick.net/'], a[href*='googleadservices.com/'],
    [class*='ad-banner'], [class~='adbanner'], [class~='ad-slot'], [class*='sponsored-'],
    [data-ad-slot], [data-google-query-id], .ad-container, .adsbox, .pop-ad, #sticky-ad,
    [id^='taboola-'], [id^='outbrain'], .OUTBRAIN, .taboola {
      display: none !important;
    }`;
  const tryInject = () => {
    if (document.getElementById(ID)) return true;
    const root = document.head || document.documentElement;
    if (!root) return false;
    const style = document.createElement('style');
    style.id = ID;
    style.textContent = css;
    root.appendChild(style);
    return true;
  };
  if (!tryInject()) {
    const mo = new MutationObserver(() => { if (tryInject()) mo.disconnect(); });
    mo.observe(document, { childList: true, subtree: true });
  }
})();";

        /// <summary>Bật/tắt CSS chặn quảng cáo cho MỌI thẻ đang mở và Split View.</summary>
        private async Task ApplyCosmeticShieldAsync()
        {
            foreach (var host in _tabHosts.Values.ToList())
            {
                if (host.Core == null || host.IsClosed) continue;
                try
                {
                    host.CosmeticScriptId = await ReapplyCosmeticShieldAsync(host.Core, host.CosmeticScriptId, executeNow: host.HasNavigated);
                }
                catch { }
            }

            if (_splitSession?.Core != null && !_splitSession.IsClosed)
            {
                try
                {
                    _splitSession.CosmeticScriptId = await ReapplyCosmeticShieldAsync(
                        _splitSession.Core, _splitSession.CosmeticScriptId, executeNow: _splitSession.HasNavigated);
                }
                catch { }
            }
        }

        /// <summary>
        /// Gỡ script cũ (nếu có), đăng ký lại theo trạng thái khiên và trả về ID script mới.
        /// Trả về giá trị thay vì truyền ref qua await (tránh lại lỗi CS9217).
        /// </summary>
        private async Task<string?> ReapplyCosmeticShieldAsync(CoreWebView2 core, string? oldId, bool executeNow)
        {
            if (oldId != null) core.RemoveScriptToExecuteOnDocumentCreated(oldId);

            if (_adblockEnabled)
            {
                string newId = await core.AddScriptToExecuteOnDocumentCreatedAsync(CosmeticShieldScript);
                if (executeNow) await core.ExecuteScriptAsync(CosmeticShieldScript);
                return newId;
            }

            if (executeNow) await core.ExecuteScriptAsync("document.getElementById('bn-shield-css')?.remove();");
            return null;
        }

        private bool IsAdRequest(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;

            string host = uri.IdnHost.ToLowerInvariant();

            string h = host;
            while (true)
            {
                if (AdDomains.Contains(h)) return true;
                int dot = h.IndexOf('.');
                if (dot < 0) break;
                h = h[(dot + 1)..];
                if (!h.Contains('.')) break;
            }

            string hostAndPath = host + uri.AbsolutePath.ToLowerInvariant();
            foreach (var k in AdPathKeywords)
                if (hostAndPath.Contains(k)) return true;

            return false;
        }

        private int _adUiPending;

        private void IncrementBlockedAds()
        {
            Interlocked.Increment(ref _adsBlockedCount);

            // Một trang có thể bị chặn hàng trăm yêu cầu/giây: gom lại thành một lần cập nhật giao diện mỗi ~120ms
            // (bản cũ gọi Dispatcher.BeginInvoke cho từng yêu cầu và bắn lại animation liên tục).
            if (Interlocked.Exchange(ref _adUiPending, 1) != 0) return;

            _ = Dispatcher.InvokeAsync(async () =>
            {
                await Task.Delay(120);
                Interlocked.Exchange(ref _adUiPending, 0);
                OnAdsBlockedBatch(Interlocked.Read(ref _adsBlockedCount));
            });
        }

        /// <param name="topLevelUri">URL tài liệu chính hiện tại của CHÍNH WebView này (mỗi thẻ một giá trị riêng).</param>
        private EventHandler<CoreWebView2WebResourceRequestedEventArgs> AttachAdblock(CoreWebView2 core, Func<string?> topLevelUri)
        {
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            EventHandler<CoreWebView2WebResourceRequestedEventArgs> handler = (_, e) => OnWebResourceRequested(core, e, topLevelUri());
            core.WebResourceRequested += handler;
            return handler;
        }

        private void OnWebResourceRequested(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs e, string? topLevelUri)
        {
            if (!_adblockEnabled) return;

            string url = e.Request.Uri;
            if (e.ResourceContext == CoreWebView2WebResourceContext.Document &&
                string.Equals(url, topLevelUri, StringComparison.OrdinalIgnoreCase))
                return;

            if (!IsAdRequest(url)) return;

            e.Response = core.Environment.CreateWebResourceResponse(Stream.Null, 204, "No Content", "");
            IncrementBlockedAds();
        }

        // HandleNewWindowRequested: xem MainWindow.Tabs.cs (mở target="_blank"/chuột giữa/window.open thành thẻ mới).
    }
}
