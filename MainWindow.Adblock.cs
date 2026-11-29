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

        private async Task ApplyCosmeticShieldAsync()
        {
            if (WebView.CoreWebView2 != null)
                await ApplyCosmeticShieldToCoreAsync(WebView.CoreWebView2, isSplit: false);

            if (_splitViewInitialized && SplitWebView.CoreWebView2 != null)
                await ApplyCosmeticShieldToCoreAsync(SplitWebView.CoreWebView2, isSplit: true);
        }

        private async Task ApplyCosmeticShieldToCoreAsync(CoreWebView2 core, bool isSplit)
        {
            string? oldId = isSplit ? _splitCosmeticScriptId : _cosmeticScriptId;
            if (oldId != null)
            {
                core.RemoveScriptToExecuteOnDocumentCreated(oldId);
                if (isSplit) _splitCosmeticScriptId = null;
                else _cosmeticScriptId = null;
            }

            if (_adblockEnabled)
            {
                string newId = await core.AddScriptToExecuteOnDocumentCreatedAsync(CosmeticShieldScript);
                if (isSplit) _splitCosmeticScriptId = newId;
                else _cosmeticScriptId = newId;
                await core.ExecuteScriptAsync(CosmeticShieldScript);
            }
            else
            {
                await core.ExecuteScriptAsync("document.getElementById('bn-shield-css')?.remove();");
            }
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

        private void AttachAdblock(CoreWebView2 core)
        {
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
        }

        private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            if (!_adblockEnabled || sender is not CoreWebView2 core) return;

            string url = e.Request.Uri;
            if (e.ResourceContext == CoreWebView2WebResourceContext.Document &&
                string.Equals(url, _topLevelNavigationUri, StringComparison.OrdinalIgnoreCase))
                return;

            if (!IsAdRequest(url)) return;

            e.Response = core.Environment.CreateWebResourceResponse(Stream.Null, 204, "No Content", "");
            IncrementBlockedAds();
        }

        private void HandleNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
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

            CreateNewTab(uri, switchToTab: true);
        }

    }
}
