#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace LocalMediaBrowser
{
    public partial class MainWindow
    {
        // ════════════════════════ HỆ THỐNG PHÁT HIỆN MEDIA 3 TẦNG ════════════════════════
        //
        // Tầng (a): Hook DOM qua AddScriptToExecuteOnDocumentCreatedAsync + postMessage (cả trang chính, Shadow DOM & <iframe>)
        //           để bắt mọi thẻ <video> đang hiển thị (YouTube, Shorts, Reels, TikTok, Vimeo, HTML5...).
        // Tầng (b): Phân tích playlist Master M3U8 & MPEG-DASH MPD từ luồng mạng, lọc bỏ triệt để các mảnh range= / .ts / .m4s.
        // Tầng (c): Tích hợp Tools\yt-dlp.exe + cookie trích xuất từ CoreWebView2.CookieManager + Tools\ffmpeg.exe.

        private const string DomMediaProbeScript = """
            (() => {
              if (window.__bnMediaHookInstalled) return;
              window.__bnMediaHookInstalled = true;

              const sentKeys = new Set();
              let scanTimer = null;
              let lastHref = location.href;

              const post = (payload) => {
                try {
                  if (window.chrome && window.chrome.webview) {
                    window.chrome.webview.postMessage(JSON.stringify(payload));
                  }
                } catch (_) {}
              };

              const collectVideos = (root, acc) => {
                if (!root) return;
                try {
                  const vids = root.querySelectorAll ? root.querySelectorAll('video') : [];
                  for (const v of vids) acc.push(v);
                  const all = root.querySelectorAll ? root.querySelectorAll('*') : [];
                  for (const el of all) {
                    if (el.shadowRoot) collectVideos(el.shadowRoot, acc);
                  }
                } catch (_) {}
              };

              const isVisibleOrPlaying = (v) => {
                if (!v) return false;
                if (!v.paused && v.readyState >= 2) return true;
                try {
                  const st = getComputedStyle(v);
                  if (st.display === 'none' || st.visibility === 'hidden' || parseFloat(st.opacity || '1') < 0.05)
                    return false;
                  const r = v.getBoundingClientRect();
                  if (r.width >= 72 && r.height >= 72 && r.bottom > 0 && r.right > 0 &&
                      r.top < (window.innerHeight || 1080) && r.left < (window.innerWidth || 1920))
                    return true;
                } catch (_) {}
                return (v.videoWidth >= 160 && v.videoHeight >= 120);
              };

              const pickBestTitle = (v) => {
                try {
                  const h = document.querySelector(
                    'ytd-reel-video-renderer[is-active] h2, ytd-shorts h2, h1.ytd-watch-metadata, h1');
                  if (h && h.textContent && h.textContent.trim().length > 2)
                    return h.textContent.trim();
                } catch (_) {}
                return document.title || '';
              };

              const inspectVideo = (v) => {
                if (!isVisibleOrPlaying(v)) return;

                let src = v.currentSrc || v.src || '';
                if (!src) {
                  const s = v.querySelector('source[src]');
                  if (s) src = s.src || '';
                }
                if (!src) return;

                const href = location.href || '';
                const dur = Number.isFinite(v.duration) && v.duration > 0 ? Math.round(v.duration * 10) / 10 : 0;
                const w = v.videoWidth || Math.round(v.getBoundingClientRect().width || 0);
                const h = v.videoHeight || Math.round(v.getBoundingClientRect().height || 0);
                const key = `${href}|${src}|${w}x${h}|${Math.round(dur)}`;
                if (sentKeys.has(key)) return;
                sentKeys.add(key);
                if (sentKeys.size > 200) {
                  const first = sentKeys.values().next().value;
                  sentKeys.delete(first);
                }

                post({
                  type: 'bn-video-dom',
                  src,
                  pageUrl: href,
                  referrer: document.referrer || '',
                  title: pickBestTitle(v),
                  duration: dur,
                  width: w,
                  height: h,
                  isIframe: window !== window.top
                });
              };

              const bindVideoEvents = (v) => {
                if (v.__bnBound) return;
                v.__bnBound = true;
                for (const ev of ['loadedmetadata', 'play', 'playing', 'durationchange', 'emptied']) {
                  v.addEventListener(ev, () => scheduleScan(120), { passive: true });
                }
              };

              const scanNow = () => {
                scanTimer = null;
                if (location.href !== lastHref) {
                  lastHref = location.href;
                }
                const list = [];
                collectVideos(document, list);
                for (const v of list) {
                  bindVideoEvents(v);
                  inspectVideo(v);
                }
              };

              const scheduleScan = (delay = 180) => {
                if (scanTimer !== null) return;
                scanTimer = setTimeout(scanNow, delay);
              };

              const startObserver = () => {
                const target = document.documentElement || document;
                if (!target) return;
                const mo = new MutationObserver(() => scheduleScan(220));
                mo.observe(target, { childList: true, subtree: true, attributes: true, attributeFilter: ['src'] });
                scheduleScan(150);
              };

              if (document.documentElement) startObserver();
              else addEventListener('DOMContentLoaded', startObserver, { once: true });

              for (const navEv of ['popstate', 'hashchange', 'yt-navigate-finish', 'yt-page-data-updated']) {
                addEventListener(navEv, () => scheduleScan(200), { passive: true });
              }
              addEventListener('scroll', () => scheduleScan(320), { passive: true, capture: true });
              setInterval(() => {
                if (location.href !== lastHref) scheduleScan(100);
              }, 900);
            })();
            """;

        private static readonly HashSet<string> NonReplayableHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Range", "If-Range", "If-Match", "If-None-Match", "If-Modified-Since", "If-Unmodified-Since",
            "Host", "Connection", "Content-Length", "Content-Type", "Accept-Encoding", "Transfer-Encoding",
            "TE", "Upgrade", "Keep-Alive", "Priority", "Expect", "Cache-Control", "Pragma"
        };

        private static readonly HashSet<string> VolatileQueryKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "token", "expires", "expire", "exp", "e", "st", "sig", "signature", "sign", "hash", "hdnts", "hdnea",
            "policy", "key-pair-id", "t", "ts", "timestamp", "_", "r", "rand", "random", "cb", "nocache",
            "range", "bytestart", "byteend", "rn", "rbuf", "ump", "srfvp", "sq", "seg", "msn", "part", "skip",
            "session", "sessionid", "sid"
        };

        private static readonly HashSet<string> SegmentQueryKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "range", "bytestart", "byteend", "sq", "seg", "segment", "frag", "msn", "part"
        };

        private static readonly string[] YtDlpSupportedHostSuffixes =
        {
            "youtube.com", "youtu.be", "youtube-nocookie.com",
            "tiktok.com", "instagram.com", "facebook.com", "fb.watch",
            "vimeo.com", "dailymotion.com", "dai.ly",
            "twitter.com", "x.com", "twitch.tv", "bilibili.com", "b23.tv",
            "soundcloud.com", "reddit.com", "streamable.com", "rumble.com"
        };

        private static bool IsHttpUrl(string url) =>
            url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        private static string GetPathLower(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath.ToLowerInvariant() : url.ToLowerInvariant();

        private static string GetHeaderOrEmpty(CoreWebView2HttpResponseHeaders headers, string name) =>
            headers.Contains(name) ? (headers.GetHeader(name) ?? string.Empty) : string.Empty;

        private static bool IsYtDlpDomain(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            string host = uri.IdnHost.ToLowerInvariant();
            foreach (var suffix in YtDlpSupportedHostSuffixes)
            {
                if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>Lọc bỏ triệt để các mảnh .ts / .m4s / init / range= để tránh sinh hàng trăm mục trùng lặp.</summary>
        private static bool IsSegmentOrRangeChunk(string url, string contentType = "")
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return true;

            string host = uri.IdnHost.ToLowerInvariant();
            string path = uri.AbsolutePath.ToLowerInvariant();

            // Các luồng videoplayback phân mảnh của YouTube được xử lý sạch qua tầng (a)+(c) bằng yt-dlp.
            if (host.EndsWith("googlevideo.com", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("ttvnw.net", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".ts"))
                return true;

            if (path.EndsWith(".ts") || path.EndsWith(".m4s") || path.EndsWith(".cmfv") || path.EndsWith(".cmfa") ||
                path.EndsWith(".m4f") || path.EndsWith(".aac") || path.EndsWith(".vtt") || path.EndsWith(".srt") ||
                path.EndsWith(".key") || path.EndsWith(".init") || path.Contains("/frag(") || path.Contains("/segment"))
                return true;

            if (!string.IsNullOrEmpty(contentType))
            {
                if (contentType.Contains("mp2t") || contentType.Contains("iso.segment"))
                    return true;
            }

            if (!string.IsNullOrEmpty(uri.Query))
            {
                foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    string key = pair.Split('=', 2)[0];
                    if (SegmentQueryKeys.Contains(key)) return true;
                }
            }

            return false;
        }

        private static bool HasVideoExtension(string path) =>
            path.EndsWith(".mp4") || path.EndsWith(".webm") || path.EndsWith(".m4v") ||
            path.EndsWith(".mkv") || path.EndsWith(".mov");

        private static string GetNormalizedUrlKey(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;

            string host = uri.IdnHost.ToLowerInvariant();
            string path = uri.AbsolutePath;

            // Chuẩn hoá URL YouTube Watch / Shorts / Embed về một khóa duy nhất cho mỗi videoId
            if (host.Contains("youtube.com") || host.Contains("youtube-nocookie.com") || host.Equals("youtu.be"))
            {
                string? vid = TryExtractYouTubeId(uri);
                if (!string.IsNullOrEmpty(vid))
                    return $"yt://{vid}";
            }

            var kept = new List<string>();
            foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string key = part.Split('=', 2)[0];
                if (VolatileQueryKeys.Contains(key) ||
                    key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("x-goog-", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("x-oss-", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("fbclid", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("utm_", StringComparison.OrdinalIgnoreCase))
                    continue;
                kept.Add(part);
            }
            kept.Sort(StringComparer.Ordinal);

            string query = kept.Count > 0 ? "?" + string.Join("&", kept) : string.Empty;
            return $"{uri.Scheme}://{host}{path.TrimEnd('/')}{query}";
        }

        private static string? TryExtractYouTubeId(Uri uri)
        {
            string host = uri.IdnHost.ToLowerInvariant();
            string path = uri.AbsolutePath;

            if (host.Equals("youtu.be"))
            {
                string seg = path.Trim('/');
                return seg.Length >= 6 ? seg.Split('/')[0] : null;
            }

            if (path.StartsWith("/watch", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var kv in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = kv.Split('=', 2);
                    if (parts.Length == 2 && parts[0].Equals("v", StringComparison.OrdinalIgnoreCase) && parts[1].Length >= 6)
                        return Uri.UnescapeDataString(parts[1]);
                }
                return null;
            }

            foreach (var prefix in new[] { "/shorts/", "/embed/", "/live/", "/v/" })
            {
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    string rest = path[prefix.Length..].Split('/')[0];
                    if (rest.Length >= 6) return rest;
                }
            }

            return null;
        }

        /// <summary>Kiểm tra xem URL trang có phải trang xem video hợp lệ cho yt-dlp (tránh bắt nhầm trang chủ trống).</summary>
        private static bool IsSpecificVideoWatchUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsHttpUrl(url)) return false;

            string host = uri.IdnHost.ToLowerInvariant();
            string path = uri.AbsolutePath;

            if (host.Contains("youtube.com") || host.Contains("youtube-nocookie.com") || host.Equals("youtu.be"))
                return TryExtractYouTubeId(uri) != null;

            if (host.Contains("tiktok.com"))
                return path.Contains("/video/", StringComparison.OrdinalIgnoreCase) || path.Contains("/photo/", StringComparison.OrdinalIgnoreCase);

            if (host.Contains("instagram.com"))
                return path.StartsWith("/reel/", StringComparison.OrdinalIgnoreCase) ||
                       path.StartsWith("/reels/", StringComparison.OrdinalIgnoreCase) ||
                       path.StartsWith("/p/", StringComparison.OrdinalIgnoreCase) ||
                       path.StartsWith("/tv/", StringComparison.OrdinalIgnoreCase);

            if (host.Contains("facebook.com") || host.Equals("fb.watch"))
                return host.Equals("fb.watch") ||
                       path.Contains("/reel/", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("/videos/", StringComparison.OrdinalIgnoreCase) ||
                       path.StartsWith("/watch", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("/share/v/", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("/share/r/", StringComparison.OrdinalIgnoreCase);

            if (host.Contains("twitter.com") || host.Contains("x.com"))
                return path.Contains("/status/", StringComparison.OrdinalIgnoreCase);

            if (host.Contains("vimeo.com"))
                return Regex.IsMatch(path, @"^/\d{5,}") || path.StartsWith("/video/", StringComparison.OrdinalIgnoreCase);

            if (host.Contains("dailymotion.com") || host.Equals("dai.ly"))
                return host.Equals("dai.ly") || path.StartsWith("/video/", StringComparison.OrdinalIgnoreCase);

            if (host.Contains("bilibili.com") || host.Equals("b23.tv"))
                return host.Equals("b23.tv") || path.StartsWith("/video/", StringComparison.OrdinalIgnoreCase);

            if (host.Contains("twitch.tv"))
                return path.StartsWith("/videos/", StringComparison.OrdinalIgnoreCase) || path.Contains("/clip/", StringComparison.OrdinalIgnoreCase);

            if (host.Contains("streamable.com") || host.Contains("rumble.com"))
                return path.Trim('/').Length >= 4;

            return false;
        }

        private static string CanonicalizeStreamingUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
            string host = uri.IdnHost.ToLowerInvariant();
            if (host.Contains("youtube.com") || host.Contains("youtube-nocookie.com"))
            {
                if (uri.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase))
                {
                    string? vid = TryExtractYouTubeId(uri);
                    if (!string.IsNullOrEmpty(vid))
                        return $"https://www.youtube.com/watch?v={vid}";
                }
            }
            return url;
        }

        // ════════════════════════ TẦNG (A): XỬ LÝ TIN NHẮN DOM <VIDEO> & URL STREAMING ════════════════════════

        private async void HandleDomMediaMessage(TabWebViewHost host, CoreWebView2 core, string rawJson)
        {
            if (!rawJson.StartsWith("{", StringComparison.Ordinal)) return;

            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "bn-video-dom")
                    return;

                string src = root.TryGetProperty("src", out var sProp) ? (sProp.GetString() ?? string.Empty) : string.Empty;
                string framePageUrl = root.TryGetProperty("pageUrl", out var pProp) ? (pProp.GetString() ?? string.Empty) : string.Empty;
                string referrer = root.TryGetProperty("referrer", out var rProp) ? (rProp.GetString() ?? string.Empty) : string.Empty;
                string domTitle = root.TryGetProperty("title", out var tProp) ? (tProp.GetString() ?? string.Empty) : string.Empty;
                double duration = root.TryGetProperty("duration", out var dProp) && dProp.TryGetDouble(out var dVal) ? dVal : 0;
                int width = root.TryGetProperty("width", out var wProp) && wProp.TryGetInt32(out var wVal) ? wVal : 0;
                int height = root.TryGetProperty("height", out var hProp) && hProp.TryGetInt32(out var hVal) ? hVal : 0;
                bool isIframe = root.TryGetProperty("isIframe", out var iProp) && iProp.ValueKind == JsonValueKind.True;

                string topUrl = core.Source ?? framePageUrl;

                // Trường hợp 1: <video src="blob:..."> (MSE trên YouTube, Shorts, Reels, TikTok, Vimeo, iframe nhúng...)
                if (src.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) || IsYtDlpDomain(framePageUrl) || IsYtDlpDomain(topUrl))
                {
                    string candidateUrl = IsSpecificVideoWatchUrl(framePageUrl) ? framePageUrl
                        : IsSpecificVideoWatchUrl(topUrl) ? topUrl
                        : (isIframe && IsHttpUrl(framePageUrl) ? framePageUrl : topUrl);

                    if (!IsHttpUrl(candidateUrl)) return;

                    // Trên trang chủ YouTube (chưa mở video/shorts cụ thể), bỏ qua các preview câm khi rê chuột
                    if ((candidateUrl.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)) &&
                        !IsSpecificVideoWatchUrl(candidateUrl))
                        return;

                    candidateUrl = CanonicalizeStreamingUrl(candidateUrl);
                    var headers = await BuildDownloadHeadersAsync(core, candidateUrl, Array.Empty<KeyValuePair<string, string>>(), referrer);
                    await RegisterDetectedMediaAsync(
                        host, core, candidateUrl, headers,
                        isHls: false, isMpd: false, requiresYtDlp: true,
                        sourceBadge: isIframe ? "EMBED • YT-DLP" : "YT-DLP",
                        overrideTitle: domTitle, width: width, height: height, durationSeconds: duration,
                        pageUrl: topUrl);
                    return;
                }

                // Trường hợp 2: <video src="https://..."> trực tiếp trong DOM hoặc iframe
                if (!IsHttpUrl(src) || IsSegmentOrRangeChunk(src)) return;

                string pathLower = GetPathLower(src);
                bool isHls = pathLower.EndsWith(".m3u8");
                bool isMpd = pathLower.EndsWith(".mpd");

                var directHeaders = await BuildDownloadHeadersAsync(core, src, Array.Empty<KeyValuePair<string, string>>(), framePageUrl);
                await RegisterDetectedMediaAsync(
                    host, core, src, directHeaders,
                    isHls: isHls, isMpd: isMpd, requiresYtDlp: isMpd,
                    sourceBadge: isMpd ? "DASH" : (isHls ? "HLS" : (isIframe ? "IFRAME • HTML5" : "HTML5")),
                    overrideTitle: domTitle, width: width, height: height, durationSeconds: duration,
                    pageUrl: IsHttpUrl(framePageUrl) ? framePageUrl : topUrl);
            }
            catch { }
        }

        private async void TryRegisterStreamingPageUrl(TabWebViewHost host, CoreWebView2 core, string url)
        {
            if (!IsSpecificVideoWatchUrl(url)) return;
            try
            {
                string canonical = CanonicalizeStreamingUrl(url);
                var headers = await BuildDownloadHeadersAsync(core, canonical, Array.Empty<KeyValuePair<string, string>>());
                await RegisterDetectedMediaAsync(
                    host, core, canonical, headers,
                    isHls: false, isMpd: false, requiresYtDlp: true,
                    sourceBadge: "YT-DLP",
                    overrideTitle: core.DocumentTitle,
                    pageUrl: url);
            }
            catch { }
        }

        private void RefreshTabMediaTitles(TabWebViewHost host)
        {
            string docTitle = host.Core?.DocumentTitle ?? string.Empty;
            if (string.IsNullOrWhiteSpace(docTitle)) return;
            if (!_tabMediaMap.TryGetValue(host.Tab.TabId, out var list)) return;

            foreach (var item in list)
            {
                if (item.PageTitle.StartsWith("Video_", StringComparison.Ordinal) ||
                    item.PageTitle.Equals("YouTube", StringComparison.OrdinalIgnoreCase))
                {
                    item.PageTitle = docTitle;
                }
            }
        }

        // ════════════════════════ TẦNG (B): BẮT MASTER M3U8 / MPD & LỌC PHÂN MẢNH ════════════════════════

        private async void OnWebResourceResponseReceived(TabWebViewHost host, CoreWebView2 core, CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            try
            {
                string url = e.Request.Uri;
                if (!IsHttpUrl(url)) return;

                int status = e.Response.StatusCode;
                if (status != 200 && status != 206) return;

                var rh = e.Response.Headers;
                string contentType = GetHeaderOrEmpty(rh, "Content-Type").ToLowerInvariant();
                string contentDisposition = GetHeaderOrEmpty(rh, "Content-Disposition").ToLowerInvariant();
                string path = GetPathLower(url);

                if (IsSegmentOrRangeChunk(url, contentType)) return;

                bool isHls = contentType.Contains("mpegurl") ||
                             (path.EndsWith(".m3u8") && !contentType.Contains("html"));

                bool isMpd = contentType.Contains("dash+xml") ||
                             (path.EndsWith(".mpd") && !contentType.Contains("html"));

                // Nếu trang hiện tại là YouTube/TikTok/Instagram... thì ưu tiên mục YT-DLP tổng hợp thay vì các playlist phụ rời rạc
                string currentSource = core.Source ?? string.Empty;
                if ((isHls || isMpd) && IsSpecificVideoWatchUrl(currentSource) &&
                    (currentSource.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                     currentSource.Contains("tiktok.com", StringComparison.OrdinalIgnoreCase)))
                {
                    TryRegisterStreamingPageUrl(host, core, currentSource);
                    return;
                }

                bool isDirectVideo = false;
                if (!isHls && !isMpd)
                {
                    long totalSize = 0;
                    string contentRange = GetHeaderOrEmpty(rh, "Content-Range");
                    bool isPartial = status == 206 || contentRange.Length > 0;

                    if (contentRange.Length > 0)
                    {
                        int slash = contentRange.IndexOf('/');
                        if (slash > 0) long.TryParse(contentRange[(slash + 1)..], out totalSize);
                    }
                    else
                    {
                        long.TryParse(GetHeaderOrEmpty(rh, "Content-Length"), out totalSize);
                    }

                    bool nonVideoType = contentType.StartsWith("text/") || contentType.StartsWith("image/") ||
                                        contentType.StartsWith("audio/") || contentType.Contains("json") ||
                                        contentType.Contains("javascript") || contentType.Contains("xml") ||
                                        contentType.Contains("html") || contentType.Contains("font");
                    bool segmentType = contentType.Contains("mp2t") || contentType.Contains("iso.segment");
                    bool videoType = contentType.StartsWith("video/");
                    bool hasVideoExt = HasVideoExtension(path) || contentDisposition.Contains(".mp4") ||
                                       contentDisposition.Contains(".mkv") || contentDisposition.Contains(".webm");
                    bool octetType = contentType.Length == 0 || contentType.Contains("octet-stream") ||
                                     contentType.Contains("binary");

                    isDirectVideo = !nonVideoType && !segmentType &&
                                    (videoType || (octetType && (hasVideoExt || (isPartial && totalSize >= 2 * 1024 * 1024))));

                    if (isDirectVideo && totalSize > 0 && totalSize < 512 * 1024) return;
                }

                if (!isHls && !isMpd && !isDirectVideo) return;

                var headers = await BuildDownloadHeadersAsync(core, url, e.Request.Headers);
                string badge = isMpd ? "DASH • MPD" : (isHls ? "HLS • M3U8" : "DIRECT MP4");
                await RegisterDetectedMediaAsync(
                    host, core, url, headers,
                    isHls: isHls, isMpd: isMpd, requiresYtDlp: isMpd,
                    sourceBadge: badge, pageUrl: currentSource);
            }
            catch { }
        }

        // ════════════════════════ HEADER & TRÍCH XUẤT COOKIE NETSCAPE TỪ WEBVIEW2 ════════════════════════

        private async Task<Dictionary<string, string>> BuildDownloadHeadersAsync(
            CoreWebView2 core,
            string url,
            IEnumerable<KeyValuePair<string, string>> requestHeaders,
            string? fallbackReferer = null)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in requestHeaders)
            {
                if (NonReplayableHeaders.Contains(h.Key) ||
                    h.Key.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase) ||
                    h.Key.StartsWith(":"))
                    continue;
                headers[h.Key] = h.Value;
            }

            string pageUrl = !string.IsNullOrEmpty(fallbackReferer) && IsHttpUrl(fallbackReferer)
                ? fallbackReferer
                : (core.Source ?? string.Empty);

            if (!headers.ContainsKey("Referer") && IsHttpUrl(pageUrl))
                headers["Referer"] = pageUrl;

            if (!headers.ContainsKey("Cookie"))
            {
                try
                {
                    var cookies = await core.CookieManager.GetCookiesAsync(url);
                    if (cookies.Count > 0)
                        headers["Cookie"] = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
                }
                catch { }
            }

            if (!headers.ContainsKey("User-Agent"))
            {
                try { headers["User-Agent"] = core.Settings.UserAgent; } catch { }
            }

            return headers;
        }

        /// <summary>
        /// Xuất cookie từ CoreWebView2.CookieManager ra định dạng chuẩn Netscape cookies.txt cho yt-dlp.exe.
        /// Phải chạy trên luồng giao diện (UI Dispatcher) của WebView2.
        /// </summary>
        private async Task<string?> ExportNetscapeCookiesAsync(string targetUrl, string? pageUrl, string destCookieFile)
        {
            var core = ActiveCore ?? ProfileCore;
            if (core == null) return null;

            try
            {
                var queryUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void AddWithRoot(string? u)
                {
                    if (string.IsNullOrWhiteSpace(u) || !Uri.TryCreate(u, UriKind.Absolute, out var uri) || !IsHttpUrl(u))
                        return;
                    queryUrls.Add($"{uri.Scheme}://{uri.Host}/");

                    // Với YouTube, cần kèm cookie đăng nhập từ google.com / youtube.com
                    if (uri.Host.Contains("youtube", StringComparison.OrdinalIgnoreCase) ||
                        uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
                    {
                        queryUrls.Add("https://www.youtube.com/");
                        queryUrls.Add("https://youtube.com/");
                        queryUrls.Add("https://www.google.com/");
                    }
                }

                AddWithRoot(targetUrl);
                AddWithRoot(pageUrl);

                var seenCookies = new HashSet<string>(StringComparer.Ordinal);
                var sb = new StringBuilder();
                sb.AppendLine("# Netscape HTTP Cookie File");
                sb.AppendLine("# Generated by BN_Browse from CoreWebView2.CookieManager");
                sb.AppendLine();

                int count = 0;
                foreach (var qUrl in queryUrls)
                {
                    IReadOnlyList<CoreWebView2Cookie> list;
                    try { list = await core.CookieManager.GetCookiesAsync(qUrl); }
                    catch { continue; }

                    foreach (var c in list)
                    {
                        string domain = string.IsNullOrEmpty(c.Domain) ? new Uri(qUrl).Host : c.Domain;
                        string path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path;
                        string dedupKey = $"{domain}|{path}|{c.Name}";
                        if (!seenCookies.Add(dedupKey)) continue;

                        string includeSubdomains = domain.StartsWith(".", StringComparison.Ordinal) ? "TRUE" : "FALSE";
                        string secure = c.IsSecure ? "TRUE" : "FALSE";
                        long expiry = c.Expires > DateTime.UtcNow
                            ? new DateTimeOffset(c.Expires.ToUniversalTime()).ToUnixTimeSeconds()
                            : DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();

                        // Loại bỏ ký tự xuống dòng/tab để không làm hỏng cấu trúc cột Netscape
                        string cleanName = c.Name.Replace("\t", "").Replace("\r", "").Replace("\n", "");
                        string cleanVal = (c.Value ?? string.Empty).Replace("\t", "").Replace("\r", "").Replace("\n", "");

                        sb.Append(domain).Append('\t')
                          .Append(includeSubdomains).Append('\t')
                          .Append(path).Append('\t')
                          .Append(secure).Append('\t')
                          .Append(expiry).Append('\t')
                          .Append(cleanName).Append('\t')
                          .AppendLine(cleanVal);
                        count++;
                    }
                }

                if (count == 0) return null;

                string? dir = Path.GetDirectoryName(destCookieFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                await File.WriteAllTextAsync(destCookieFile, sb.ToString(), new UTF8Encoding(false));
                return destCookieFile;
            }
            catch
            {
                return null;
            }
        }

        // ════════════════════════ GHI NHẬN & HỢP NHẤT DANH SÁCH MEDIA THEO THẺ ════════════════════════

        private void ClearTabMedia(TabWebViewHost host)
        {
            host.MediaGeneration++;
            int tabId = host.Tab.TabId;
            if (_tabMediaMap.TryGetValue(tabId, out var list)) list.Clear();
            if (_tabDeduplicationSet.TryGetValue(tabId, out var set)) set.Clear();

            if (IsActive(host))
            {
                RefreshDynamicIslandState();
                _mediaSheet.Close();
            }
        }

        private async Task RegisterDetectedMediaAsync(
            TabWebViewHost host,
            CoreWebView2 core,
            string url,
            Dictionary<string, string> headers,
            bool isHls,
            bool isMpd = false,
            bool requiresYtDlp = false,
            string sourceBadge = "VIDEO",
            string? overrideTitle = null,
            int width = 0,
            int height = 0,
            double durationSeconds = 0,
            string? pageUrl = null)
        {
            int tabId = host.Tab.TabId;
            int generation = host.MediaGeneration;

            if (!_tabDeduplicationSet.TryGetValue(tabId, out var seen) ||
                !_tabMediaMap.TryGetValue(tabId, out var mediaList))
                return;

            string cleanKey = GetNormalizedUrlKey(url);

            // Nếu mục này đã tồn tại (vd. URL YouTube đã bắt trước, sau đó DOM <video> gửi thêm độ phân giải / thời lượng),
            // cập nhật bổ sung metadata trực tiếp trên mục sẵn có thay vì bỏ qua hoặc tạo bản sao.
            if (!seen.Add(cleanKey))
            {
                var existing = mediaList.FirstOrDefault(m => string.Equals(m.CleanUrl, cleanKey, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    if (!string.IsNullOrWhiteSpace(overrideTitle) &&
                        (existing.PageTitle.StartsWith("Video_", StringComparison.Ordinal) ||
                         existing.PageTitle.Equals("YouTube", StringComparison.OrdinalIgnoreCase)))
                        existing.PageTitle = overrideTitle!;
                    if (width > existing.Width) existing.Width = width;
                    if (height > existing.Height) existing.Height = height;
                    if (durationSeconds > existing.DurationSeconds) existing.DurationSeconds = durationSeconds;
                }
                return;
            }

            string docTitle = !string.IsNullOrWhiteSpace(overrideTitle) ? overrideTitle! : (core.DocumentTitle ?? string.Empty);
            string pageTitle = string.IsNullOrWhiteSpace(docTitle)
                ? "Video_" + DateTime.Now.ToString("HHmmss")
                : docTitle.Trim();

            var mediaItem = new DetectedMediaItem
            {
                RawUrl = url,
                CleanUrl = cleanKey,
                PageUrl = !string.IsNullOrWhiteSpace(pageUrl) ? pageUrl! : (core.Source ?? url),
                PageTitle = pageTitle,
                SourceBadge = sourceBadge,
                IsHls = isHls,
                IsMpd = isMpd,
                RequiresYtDlp = requiresYtDlp || IsYtDlpDomain(url),
                Width = width,
                Height = height,
                DurationSeconds = durationSeconds,
                RequestHeaders = headers
            };
            mediaItem.RefreshMetaSummary();

            var variantKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (isHls)
            {
                try
                {
                    var qualities = await _downloader.ParseHlsQualitiesAsync(url, headers);
                    foreach (var q in qualities)
                    {
                        mediaItem.Qualities.Add(q);
                        if (q.Height > mediaItem.Height) mediaItem.Height = q.Height;
                        if (!string.IsNullOrEmpty(q.StreamUrl))
                        {
                            string vk = GetNormalizedUrlKey(q.StreamUrl);
                            if (vk != cleanKey) variantKeys.Add(vk);
                        }
                        if (!string.IsNullOrEmpty(q.AudioStreamUrl))
                        {
                            string ak = GetNormalizedUrlKey(q.AudioStreamUrl);
                            if (ak != cleanKey) variantKeys.Add(ak);
                        }
                    }
                }
                catch { }
            }
            else if (isMpd)
            {
                try
                {
                    var qualities = await _downloader.ParseMpdQualitiesAsync(url, headers);
                    foreach (var q in qualities)
                    {
                        mediaItem.Qualities.Add(q);
                        if (q.Height > mediaItem.Height) mediaItem.Height = q.Height;
                    }
                }
                catch { }
            }

            if (mediaItem.Qualities.Count == 0)
            {
                mediaItem.Qualities.Add(new VideoQualityOption
                {
                    Label = mediaItem.RequiresYtDlp
                        ? "Tự động ghép luồng tối ưu (yt-dlp + FFmpeg)"
                        : (isHls ? "Tự động (luồng HLS gốc)" : "Video Trực tiếp (Đa luồng)"),
                    StreamUrl = url,
                    Height = height
                });
            }

            mediaItem.SelectedQuality = mediaItem.Qualities.FirstOrDefault();

            if (host.IsClosed || generation != host.MediaGeneration) return;

            foreach (var vk in variantKeys) seen.Add(vk);

            foreach (var dup in mediaList.Where(m => variantKeys.Contains(m.CleanUrl)).ToList())
                mediaList.Remove(dup);

            mediaList.Insert(0, mediaItem);
            if (tabId == _currentTabId) RefreshDynamicIslandState();
        }
    }
}
