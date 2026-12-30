#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using LocalMediaBrowser.Core.Media;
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

        private static readonly HashSet<string> DangerousExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".bat", ".ps1", ".scr", ".lnk", ".cmd", ".msi", ".vbs", ".hta", ".com", ".pif"
        };

        private enum InspectorFilterMode
        {
            All = 0,
            Media = 1,
            Documents = 2
        }

        private InspectorFilterMode _inspectorFilterMode = InspectorFilterMode.All;
        private const int MaxInspectorEntriesPerTab = 150;

        private static readonly Brush ActiveFilterPillBg = FreezeInspectorBrush(Color.FromArgb(0x38, 0x38, 0xBD, 0xF8));
        private static readonly Brush ActiveFilterPillFg = FreezeInspectorBrush(Color.FromRgb(0xE0, 0xF2, 0xFE));
        private static readonly Brush InactiveFilterPillBg = FreezeInspectorBrush(Color.FromArgb(0x18, 0x94, 0xA3, 0xB8));
        private static readonly Brush InactiveFilterPillFg = FreezeInspectorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));

        private static SolidColorBrush FreezeInspectorBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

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

            // Tách riêng video đơn lẻ khỏi Playlist / Radio Mix (&list=RD..., &start_radio=1, &index=...)
            if (host.Contains("youtube.com") || host.Contains("youtube-nocookie.com") || host.Equals("youtu.be"))
            {
                string? vid = TryExtractYouTubeId(uri);
                if (!string.IsNullOrEmpty(vid))
                {
                    if (uri.AbsolutePath.StartsWith("/shorts/", StringComparison.OrdinalIgnoreCase))
                        return $"https://www.youtube.com/shorts/{vid}";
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
                bool isHls = pathLower.EndsWith(".m3u8", StringComparison.Ordinal);
                bool isMpd = pathLower.EndsWith(".mpd", StringComparison.Ordinal);
                string ext = isMpd ? ".mpd" : (isHls ? ".m3u8" : Path.GetExtension(pathLower));

                var directHeaders = await BuildDownloadHeadersAsync(core, src, Array.Empty<KeyValuePair<string, string>>(), framePageUrl);
                await RegisterDetectedMediaAsync(
                    host, core, src, directHeaders,
                    isHls: isHls, isMpd: isMpd, requiresYtDlp: false,
                    sourceBadge: isMpd ? "MPD • DASH" : (isHls ? "M3U8 • HLS" : (isIframe ? "IFRAME • HTML5" : "HTML5")),
                    overrideTitle: domTitle, width: width, height: height, durationSeconds: duration,
                    pageUrl: IsHttpUrl(framePageUrl) ? framePageUrl : topUrl,
                    detectedExtension: ext);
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
            var core = host.Core;
            if (host.IsClosed || core == null) return;

            string docTitle;
            try
            {
                if (core.IsSuspended) return;
                docTitle = core.DocumentTitle ?? string.Empty;
            }
            catch { return; }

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

        // ════════════════════════ NETWORK RESOURCE INSPECTOR (MEDIA, DOCUMENTS & SECURITY CHECKS) ════════════════════════

        private static string NormalizeMimeType(string rawContentType)
        {
            if (string.IsNullOrWhiteSpace(rawContentType)) return string.Empty;
            int semi = rawContentType.IndexOf(';');
            string mime = (semi >= 0 ? rawContentType[..semi] : rawContentType).Trim().ToLowerInvariant();
            return mime;
        }

        private static long ParseResponseTotalSize(int status, CoreWebView2HttpResponseHeaders rh)
        {
            string contentRange = GetHeaderOrEmpty(rh, "Content-Range");
            if (contentRange.Length > 0)
            {
                int slash = contentRange.LastIndexOf('/');
                if (slash >= 0 && slash + 1 < contentRange.Length)
                {
                    ReadOnlySpan<char> totalPart = contentRange.AsSpan(slash + 1).Trim();
                    if (!totalPart.Equals("*".AsSpan(), StringComparison.Ordinal) &&
                        long.TryParse(totalPart, out long rangeTotal) && rangeTotal > 0)
                    {
                        return rangeTotal;
                    }
                }
            }

            if (long.TryParse(GetHeaderOrEmpty(rh, "Content-Length"), out long contentLen) && contentLen > 0)
            {
                // Nếu là phản hồi 206 không kèm tổng kích thước trong Content-Range thì Content-Length chỉ là kích thước mảnh lẻ
                if (status == 200 || contentRange.Length == 0)
                    return contentLen;
            }

            return 0;
        }

        private static string TryExtractDispositionFileName(string rawDisposition)
        {
            if (string.IsNullOrWhiteSpace(rawDisposition)) return string.Empty;

            // Ưu tiên chuẩn RFC 5987: filename*=UTF-8''ten_tep.pdf
            int starIdx = rawDisposition.IndexOf("filename*=", StringComparison.OrdinalIgnoreCase);
            if (starIdx >= 0)
            {
                string rest = rawDisposition[(starIdx + "filename*=".Length)..].Split(';')[0].Trim().Trim('"', '\'');
                int quoteQuote = rest.IndexOf("''", StringComparison.Ordinal);
                if (quoteQuote >= 0 && quoteQuote + 2 < rest.Length)
                    rest = rest[(quoteQuote + 2)..];
                try { rest = Uri.UnescapeDataString(rest); } catch { }
                string cleaned = SanitizeFileNameCandidate(rest);
                if (!string.IsNullOrEmpty(cleaned)) return cleaned;
            }

            int fnIdx = rawDisposition.IndexOf("filename=", StringComparison.OrdinalIgnoreCase);
            if (fnIdx >= 0)
            {
                string rest = rawDisposition[(fnIdx + "filename=".Length)..].Split(';')[0].Trim().Trim('"', '\'');
                try { rest = Uri.UnescapeDataString(rest); } catch { }
                string cleaned = SanitizeFileNameCandidate(rest);
                if (!string.IsNullOrEmpty(cleaned)) return cleaned;
            }

            return string.Empty;
        }

        private static string TryExtractUrlFileName(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return string.Empty;
            string seg = Path.GetFileName(uri.AbsolutePath.TrimEnd('/'));
            if (string.IsNullOrWhiteSpace(seg)) return string.Empty;
            try { seg = Uri.UnescapeDataString(seg); } catch { }
            return SanitizeFileNameCandidate(seg);
        }

        private static string SanitizeFileNameCandidate(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string name = Path.GetFileName(raw.Trim());
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char ch in name)
            {
                sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
            }
            string res = sb.ToString().Trim();
            return res.Length > 120 ? res[..120] : res;
        }

        public static bool HasDangerousExecutableExtension(
            string? url,
            string? fileNameHint,
            string? detectedExtension,
            out string matchedExtension)
        {
            matchedExtension = string.Empty;

            if (!string.IsNullOrWhiteSpace(detectedExtension))
            {
                string normExt = detectedExtension!.StartsWith('.') ? detectedExtension.ToLowerInvariant() : "." + detectedExtension.ToLowerInvariant();
                if (DangerousExecutableExtensions.Contains(normExt))
                {
                    matchedExtension = normExt;
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(fileNameHint))
            {
                string fnExt = Path.GetExtension(fileNameHint!.Trim()).ToLowerInvariant();
                if (DangerousExecutableExtensions.Contains(fnExt))
                {
                    matchedExtension = fnExt;
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                string unescapedPath = uri.AbsolutePath;
                try { unescapedPath = Uri.UnescapeDataString(unescapedPath); } catch { }
                string urlExt = Path.GetExtension(unescapedPath.TrimEnd('/')).ToLowerInvariant();
                if (DangerousExecutableExtensions.Contains(urlExt))
                {
                    matchedExtension = urlExt;
                    return true;
                }
            }

            return false;
        }

        public static bool IsUnfamiliarCrossDomainResource(
            string? resourceUrl,
            string? originPageUrl,
            out string resourceHost,
            out string originPageHost)
        {
            resourceHost = string.Empty;
            originPageHost = string.Empty;

            if (string.IsNullOrWhiteSpace(resourceUrl) || string.IsNullOrWhiteSpace(originPageUrl))
                return false;

            if (!Uri.TryCreate(resourceUrl, UriKind.Absolute, out var resUri) ||
                !Uri.TryCreate(originPageUrl, UriKind.Absolute, out var pageUri))
                return false;

            if (!IsHttpUrl(resourceUrl!) || !IsHttpUrl(originPageUrl!))
                return false;

            resourceHost = resUri.IdnHost.Trim('.').ToLowerInvariant();
            originPageHost = pageUri.IdnHost.Trim('.').ToLowerInvariant();

            if (string.IsNullOrEmpty(resourceHost) || string.IsNullOrEmpty(originPageHost))
                return false;

            if (AdBlockEngine.IsSameRegistrableSite(resourceHost.AsSpan(), originPageHost.AsSpan()))
                return false;

            // Các cặp CDN chính chủ đã xác thực của các nền tảng video lớn
            if (IsKnownFirstPartyCompanionHost(originPageHost, resourceHost))
                return false;

            return true;
        }

        private static bool IsKnownFirstPartyCompanionHost(string pageHost, string resourceHost)
        {
            static bool Ends(string h, string suffix) =>
                h.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
                h.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase);

            if ((Ends(pageHost, "youtube.com") || Ends(pageHost, "youtu.be")) &&
                (Ends(resourceHost, "googlevideo.com") || Ends(resourceHost, "youtube.com") ||
                 Ends(resourceHost, "youtu.be") || Ends(resourceHost, "youtube-nocookie.com")))
                return true;

            if ((Ends(pageHost, "facebook.com") || Ends(pageHost, "fb.watch")) &&
                (Ends(resourceHost, "fbcdn.net") || Ends(resourceHost, "facebook.com") || Ends(resourceHost, "fb.watch")))
                return true;

            if (Ends(pageHost, "instagram.com") && Ends(resourceHost, "cdninstagram.com"))
                return true;

            if (Ends(pageHost, "tiktok.com") &&
                (Ends(resourceHost, "tiktokcdn.com") || Ends(resourceHost, "tiktokv.com") || Ends(resourceHost, "byteoversea.com")))
                return true;

            if ((Ends(pageHost, "x.com") || Ends(pageHost, "twitter.com")) &&
                (Ends(resourceHost, "twimg.com") || Ends(resourceHost, "twitter.com") || Ends(resourceHost, "x.com")))
                return true;

            if (Ends(pageHost, "vimeo.com") && Ends(resourceHost, "vimeocdn.com"))
                return true;

            return false;
        }

        /// <summary>
        /// Phân loại tài nguyên Tài liệu (.pdf, .docx, .zip, .epub) hoặc Tệp thực thi nguy hiểm (.exe, .bat, .ps1, .scr, .lnk)
        /// từ URL path, Content-Disposition và Content-Type với chi phí O(1).
        /// </summary>
        public static bool TryClassifyDocumentOrExecutable(
            string pathLower,
            string mimeType,
            string dispositionFileName,
            out NetworkResourceCategory category,
            out string detectedExt,
            out string badge,
            out string normalizedMime)
        {
            category = NetworkResourceCategory.Document;
            detectedExt = string.Empty;
            badge = string.Empty;
            normalizedMime = mimeType;

            // Tuyệt đối không nhận nhầm trang HTML hoặc JSON/JS là tài liệu nhị phân
            if (mimeType is "text/html" or "application/xhtml+xml" or "application/json" or
                "text/javascript" or "application/javascript" or "text/css" or "text/plain")
            {
                return false;
            }

            string dispExt = string.IsNullOrEmpty(dispositionFileName)
                ? string.Empty
                : Path.GetExtension(dispositionFileName).ToLowerInvariant();
            string pathExt = Path.GetExtension(pathLower).ToLowerInvariant();
            string candidateExt = !string.IsNullOrEmpty(dispExt) ? dispExt : pathExt;

            // 1. Kiểm tra tệp thực thi nguy hiểm (.exe, .bat, .ps1, .scr, .lnk...)
            if ((!string.IsNullOrEmpty(candidateExt) && DangerousExecutableExtensions.Contains(candidateExt)) ||
                mimeType is "application/x-msdownload" or "application/x-dosexec" or "application/x-msdos-program")
            {
                category = NetworkResourceCategory.ExecutableOrOther;
                detectedExt = !string.IsNullOrEmpty(candidateExt) && DangerousExecutableExtensions.Contains(candidateExt)
                    ? candidateExt
                    : ".exe";
                badge = $"EXEC • {detectedExt.TrimStart('.').ToUpperInvariant()}";
                if (string.IsNullOrEmpty(normalizedMime)) normalizedMime = "application/x-msdownload";
                return true;
            }

            // 2. Kiểm tra định dạng tài liệu & lưu trữ: .pdf, .docx, .zip, .epub
            if (candidateExt == ".pdf" || mimeType is "application/pdf" or "application/x-pdf")
            {
                detectedExt = ".pdf";
                badge = "PDF • DOC";
                if (string.IsNullOrEmpty(normalizedMime)) normalizedMime = "application/pdf";
                return true;
            }

            if (candidateExt == ".docx" ||
                mimeType == "application/vnd.openxmlformats-officedocument.wordprocessingml.document")
            {
                detectedExt = ".docx";
                badge = "DOCX • DOC";
                if (string.IsNullOrEmpty(normalizedMime))
                    normalizedMime = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
                return true;
            }

            if (candidateExt == ".zip" ||
                mimeType is "application/zip" or "application/x-zip-compressed" or "multipart/x-zip")
            {
                detectedExt = ".zip";
                badge = "ZIP • ARCHIVE";
                if (string.IsNullOrEmpty(normalizedMime)) normalizedMime = "application/zip";
                return true;
            }

            if (candidateExt == ".rar" ||
                mimeType is "application/vnd.rar" or "application/x-rar-compressed" or "application/x-rar")
            {
                detectedExt = ".rar";
                badge = "RAR • ARCHIVE";
                if (string.IsNullOrEmpty(normalizedMime)) normalizedMime = "application/vnd.rar";
                return true;
            }

            if (candidateExt == ".7z" || mimeType == "application/x-7z-compressed")
            {
                detectedExt = ".7z";
                badge = "7Z • ARCHIVE";
                if (string.IsNullOrEmpty(normalizedMime)) normalizedMime = "application/x-7z-compressed";
                return true;
            }

            if (candidateExt == ".epub" || mimeType == "application/epub+zip")
            {
                detectedExt = ".epub";
                badge = "EPUB • BOOK";
                if (string.IsNullOrEmpty(normalizedMime)) normalizedMime = "application/epub+zip";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Tier 1 Smart Router Classifier: kiểm tra phần mở rộng URL hoặc Content-Type xem có thuộc nhóm
        /// luồng HLS/DASH (.m3u8, .mpd) hoặc tệp trực tiếp (.mp4, .mkv, .webm, .mp3, .pdf, .docx, .zip, .rar, .7z, .epub)
        /// để định tuyến thẳng qua HlsAndMultiThreadDownloader.cs (bỏ qua yt-dlp).
        /// </summary>
        public static bool TryClassifyTier1DirectResource(
            string url,
            string? recordedMimeType,
            string? fileNameHint,
            out bool isHls,
            out bool isMpd,
            out bool isDirectRawFile,
            out NetworkResourceCategory category,
            out string detectedExt,
            out string badge,
            out string resolvedMime)
        {
            isHls = false;
            isMpd = false;
            isDirectRawFile = false;
            category = NetworkResourceCategory.Media;
            detectedExt = string.Empty;
            badge = string.Empty;
            resolvedMime = NormalizeMimeType(recordedMimeType ?? string.Empty);

            string pathLower = GetPathLower(url);
            string dispFile = fileNameHint ?? string.Empty;

            if (TryClassifyDocumentOrExecutable(pathLower, resolvedMime, dispFile,
                out category, out detectedExt, out badge, out resolvedMime))
            {
                isDirectRawFile = true;
                return true;
            }

            string dispLower = dispFile.ToLowerInvariant();
            string candidateExt = !string.IsNullOrEmpty(dispLower) && Path.HasExtension(dispLower)
                ? Path.GetExtension(dispLower)
                : Path.GetExtension(pathLower);

            if (candidateExt == ".m3u8" || resolvedMime.Contains("mpegurl", StringComparison.Ordinal))
            {
                if (resolvedMime.Contains("html", StringComparison.Ordinal)) return false;
                isHls = true;
                detectedExt = ".m3u8";
                badge = "M3U8 • HLS";
                if (string.IsNullOrEmpty(resolvedMime)) resolvedMime = "application/vnd.apple.mpegurl";
                return true;
            }

            if (candidateExt == ".mpd" || resolvedMime.Contains("dash+xml", StringComparison.Ordinal))
            {
                if (resolvedMime.Contains("html", StringComparison.Ordinal)) return false;
                isMpd = true;
                detectedExt = ".mpd";
                badge = "MPD • DASH";
                if (string.IsNullOrEmpty(resolvedMime)) resolvedMime = "application/dash+xml";
                return true;
            }

            if (candidateExt == ".mp3" || resolvedMime is "audio/mpeg" or "audio/mp3")
            {
                isDirectRawFile = true;
                detectedExt = ".mp3";
                badge = "MP3 • AUDIO";
                if (string.IsNullOrEmpty(resolvedMime)) resolvedMime = "audio/mpeg";
                return true;
            }

            if (candidateExt is ".mp4" or ".mkv" or ".webm" or ".m4v" or ".mov" ||
                resolvedMime is "video/mp4" or "video/webm" or "video/x-matroska" or "video/quicktime")
            {
                detectedExt = candidateExt switch
                {
                    ".mkv" => ".mkv",
                    ".webm" => ".webm",
                    ".m4v" => ".m4v",
                    ".mov" => ".mov",
                    ".mp4" => ".mp4",
                    _ => resolvedMime.Contains("webm", StringComparison.Ordinal) ? ".webm"
                       : (resolvedMime.Contains("matroska", StringComparison.Ordinal) ? ".mkv" : ".mp4")
                };

                // .mkv / .webm giữ nguyên container gốc khi tải trực tiếp đa luồng
                isDirectRawFile = detectedExt is ".mkv" or ".webm";
                badge = $"{detectedExt.TrimStart('.').ToUpperInvariant()} • MEDIA";
                if (string.IsNullOrEmpty(resolvedMime))
                {
                    resolvedMime = detectedExt switch
                    {
                        ".webm" => "video/webm",
                        ".mkv" => "video/x-matroska",
                        _ => "video/mp4"
                    };
                }
                return true;
            }

            return false;
        }

        private async void OnWebResourceResponseReceived(TabWebViewHost host, CoreWebView2 core, CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            try
            {
                string url = e.Request.Uri;
                if (!IsHttpUrl(url)) return;

                int status = e.Response.StatusCode;
                if (status >= 200 && status < 400 &&
                    !host.TabHasPreviewApiHint &&
                    PreviewDetector.TryDetectPreviewUrlIndicator(url, out string previewApiToken))
                {
                    host.TabHasPreviewApiHint = true;
                    host.TabPreviewApiIndicator = previewApiToken;
                    ReevaluateTabItemsWithPreviewApiHint(host);
                }

                if (status != 200 && status != 206) return;

                var rh = e.Response.Headers;
                string rawContentType = GetHeaderOrEmpty(rh, "Content-Type");
                string mimeType = NormalizeMimeType(rawContentType);
                string rawDisposition = GetHeaderOrEmpty(rh, "Content-Disposition");
                string dispFileName = TryExtractDispositionFileName(rawDisposition);
                string path = GetPathLower(url);
                string contentRangeHeader = GetHeaderOrEmpty(rh, "Content-Range");
                long? rawContentLengthHeader = long.TryParse(GetHeaderOrEmpty(rh, "Content-Length"), out long clParsed) && clParsed > 0
                    ? clParsed
                    : null;
                long totalSize = ParseResponseTotalSize(status, rh);

                string currentSource = string.Empty;
                string fallbackUa = string.Empty;
                try
                {
                    if (!core.IsSuspended)
                    {
                        currentSource = core.Source ?? string.Empty;
                        fallbackUa = core.Settings.UserAgent ?? string.Empty;
                    }
                }
                catch { }

                // Nhánh 1: Tài liệu (.pdf, .docx, .zip, .epub) hoặc Tệp thực thi (.exe, .bat, .ps1, .scr, .lnk)
                if (TryClassifyDocumentOrExecutable(path, mimeType, dispFileName,
                    out var docCategory, out string docExt, out string docBadge, out string docMime))
                {
                    var reqSnapshot = SnapshotRequestHeaders(e.Request.Headers);
                    var docHeaders = await BuildDownloadHeadersAsync(core, url, reqSnapshot, currentSource, fallbackUa);
                    string fileHint = !string.IsNullOrEmpty(dispFileName) ? dispFileName : TryExtractUrlFileName(url);
                    if (!string.IsNullOrEmpty(fileHint) && string.IsNullOrEmpty(Path.GetExtension(fileHint)))
                        fileHint += docExt;

                    await RegisterDetectedMediaAsync(
                        host, core, url, docHeaders,
                        isHls: false, isMpd: false, requiresYtDlp: false,
                        sourceBadge: docBadge,
                        overrideTitle: fileHint,
                        pageUrl: currentSource,
                        category: docCategory,
                        contentType: docMime,
                        contentLengthBytes: totalSize,
                        detectedExtension: docExt,
                        fileNameHint: fileHint,
                        isDirectFileResource: true,
                        httpStatus: status,
                        contentRangeHeader: contentRangeHeader,
                        rawContentLengthHeader: rawContentLengthHeader);
                    return;
                }

                // Nhánh 1.5: Tệp âm thanh trực tiếp (.mp3 / audio/mpeg) -> định tuyến thẳng qua bộ tải đa luồng (Tier 1)
                string dispLowerForAudio = dispFileName.ToLowerInvariant();
                bool isDirectMp3 = !mimeType.Contains("html", StringComparison.Ordinal) &&
                                   (path.EndsWith(".mp3", StringComparison.Ordinal) ||
                                    dispLowerForAudio.EndsWith(".mp3", StringComparison.Ordinal) ||
                                    mimeType is "audio/mpeg" or "audio/mp3");
                if (isDirectMp3)
                {
                    if (totalSize > 0 && totalSize < 32 * 1024) return; // bỏ qua âm thanh hiệu ứng UI siêu nhỏ
                    var mp3Snap = SnapshotRequestHeaders(e.Request.Headers);
                    var mp3Headers = await BuildDownloadHeadersAsync(core, url, mp3Snap, currentSource, fallbackUa);
                    string mp3Hint = !string.IsNullOrEmpty(dispFileName) ? dispFileName : TryExtractUrlFileName(url);
                    if (!string.IsNullOrEmpty(mp3Hint) && string.IsNullOrEmpty(Path.GetExtension(mp3Hint)))
                        mp3Hint += ".mp3";

                    await RegisterDetectedMediaAsync(
                        host, core, url, mp3Headers,
                        isHls: false, isMpd: false, requiresYtDlp: false,
                        sourceBadge: "MP3 • AUDIO",
                        overrideTitle: mp3Hint,
                        pageUrl: currentSource,
                        category: NetworkResourceCategory.Media,
                        contentType: string.IsNullOrEmpty(mimeType) ? "audio/mpeg" : mimeType,
                        contentLengthBytes: totalSize,
                        detectedExtension: ".mp3",
                        fileNameHint: mp3Hint,
                        isDirectFileResource: true,
                        httpStatus: status,
                        contentRangeHeader: contentRangeHeader,
                        rawContentLengthHeader: rawContentLengthHeader);
                    return;
                }

                // Nhánh 2: Tài nguyên Media (.m3u8, .mpd, .mp4, .mkv, .webm...) — lọc bỏ phân mảnh .ts / .m4s / range=
                if (IsSegmentOrRangeChunk(url, mimeType)) return;

                bool isHls = mimeType.Contains("mpegurl", StringComparison.Ordinal) ||
                             (path.EndsWith(".m3u8", StringComparison.Ordinal) && !mimeType.Contains("html", StringComparison.Ordinal));

                bool isMpd = mimeType.Contains("dash+xml", StringComparison.Ordinal) ||
                             (path.EndsWith(".mpd", StringComparison.Ordinal) && !mimeType.Contains("html", StringComparison.Ordinal));

                // Nếu trang hiện tại là YouTube/TikTok... thì ưu tiên mục YT-DLP tổng hợp thay vì các playlist phụ rời rạc
                if ((isHls || isMpd) && IsSpecificVideoWatchUrl(currentSource) &&
                    (currentSource.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                     currentSource.Contains("tiktok.com", StringComparison.OrdinalIgnoreCase)))
                {
                    TryRegisterStreamingPageUrl(host, core, currentSource);
                    return;
                }

                bool isDirectVideo = false;
                string mediaExt = isMpd ? ".mpd" : (isHls ? ".m3u8" : string.Empty);

                if (!isHls && !isMpd)
                {
                    bool isPartial = status == 206 || GetHeaderOrEmpty(rh, "Content-Range").Length > 0;
                    bool nonVideoType = mimeType.StartsWith("text/", StringComparison.Ordinal) ||
                                        mimeType.StartsWith("image/", StringComparison.Ordinal) ||
                                        mimeType.StartsWith("audio/", StringComparison.Ordinal) ||
                                        mimeType.Contains("json", StringComparison.Ordinal) ||
                                        mimeType.Contains("javascript", StringComparison.Ordinal) ||
                                        mimeType.Contains("xml", StringComparison.Ordinal) ||
                                        mimeType.Contains("html", StringComparison.Ordinal) ||
                                        mimeType.Contains("font", StringComparison.Ordinal);
                    bool segmentType = mimeType.Contains("mp2t", StringComparison.Ordinal) ||
                                       mimeType.Contains("iso.segment", StringComparison.Ordinal);
                    bool videoType = mimeType.StartsWith("video/", StringComparison.Ordinal);
                    string dispLower = dispFileName.ToLowerInvariant();
                    bool hasVideoExt = HasVideoExtension(path) || HasVideoExtension(dispLower);
                    bool octetType = mimeType.Length == 0 ||
                                     mimeType.Contains("octet-stream", StringComparison.Ordinal) ||
                                     mimeType.Contains("binary", StringComparison.Ordinal);

                    isDirectVideo = !nonVideoType && !segmentType &&
                                    (videoType || (octetType && (hasVideoExt || (isPartial && totalSize >= 2 * 1024 * 1024))));

                    // Chỉ loại bỏ các tệp quá nhỏ (< 32 KB với video rõ định dạng, < 512 KB với octet-stream mờ) để tránh beacon rỗng
                    long minBytes = (videoType || hasVideoExt) ? 32 * 1024 : 512 * 1024;
                    if (isDirectVideo && totalSize > 0 && totalSize < minBytes) return;

                    if (isDirectVideo)
                    {
                        string extFromDisp = !string.IsNullOrEmpty(dispLower) ? Path.GetExtension(dispLower) : string.Empty;
                        string extFromPath = Path.GetExtension(path);
                        if (HasVideoExtension(extFromDisp)) mediaExt = extFromDisp;
                        else if (HasVideoExtension(extFromPath)) mediaExt = extFromPath;
                        else if (mimeType.Contains("webm", StringComparison.Ordinal)) mediaExt = ".webm";
                        else mediaExt = ".mp4";
                    }
                }

                if (!isHls && !isMpd && !isDirectVideo) return;

                var mediaReqSnapshot = SnapshotRequestHeaders(e.Request.Headers);
                var headers = await BuildDownloadHeadersAsync(core, url, mediaReqSnapshot, currentSource, fallbackUa);

                string resolvedMime = !string.IsNullOrEmpty(mimeType)
                    ? mimeType
                    : (isMpd ? "application/dash+xml" : (isHls ? "application/vnd.apple.mpegurl" : (mediaExt == ".webm" ? "video/webm" : "video/mp4")));

                string badge = isMpd
                    ? "MPD • DASH"
                    : (isHls
                        ? "M3U8 • HLS"
                        : (mediaExt == ".webm" ? "WEBM • MEDIA" : $"{mediaExt.TrimStart('.').ToUpperInvariant()} • MEDIA"));

                string mediaFileHint = !string.IsNullOrEmpty(dispFileName) ? dispFileName : TryExtractUrlFileName(url);

                await RegisterDetectedMediaAsync(
                    host, core, url, headers,
                    isHls: isHls, isMpd: isMpd, requiresYtDlp: false,
                    sourceBadge: badge,
                    pageUrl: currentSource,
                    category: NetworkResourceCategory.Media,
                    contentType: resolvedMime,
                    contentLengthBytes: totalSize,
                    detectedExtension: mediaExt,
                    fileNameHint: mediaFileHint,
                    isDirectFileResource: false,
                    httpStatus: status,
                    contentRangeHeader: contentRangeHeader,
                    rawContentLengthHeader: rawContentLengthHeader);
            }
            catch { }
        }

        private static List<KeyValuePair<string, string>> SnapshotRequestHeaders(IEnumerable<KeyValuePair<string, string>> requestHeaders)
        {
            var list = new List<KeyValuePair<string, string>>();
            try
            {
                foreach (var kv in requestHeaders)
                    list.Add(kv);
            }
            catch { }
            return list;
        }

        // ════════════════════════ HEADER & TRÍCH XUẤT COOKIE NETSCAPE TỪ WEBVIEW2 ════════════════════════

        private async Task<Dictionary<string, string>> BuildDownloadHeadersAsync(
            CoreWebView2 core,
            string url,
            IEnumerable<KeyValuePair<string, string>> requestHeaders,
            string? fallbackReferer = null,
            string? preReadUserAgent = null)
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
                : string.Empty;

            if (string.IsNullOrEmpty(pageUrl))
            {
                try { if (!core.IsSuspended) pageUrl = core.Source ?? string.Empty; } catch { }
            }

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
                if (!string.IsNullOrWhiteSpace(preReadUserAgent))
                {
                    headers["User-Agent"] = preReadUserAgent!;
                }
                else
                {
                    try { headers["User-Agent"] = core.Settings.UserAgent; } catch { }
                }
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

                    // Bao gồm cả URL đầy đủ (để lấy cookie giới hạn theo Path như /courses, /portal) + gốc Origin + miền cha SSO
                    queryUrls.Add(u);
                    queryUrls.Add($"{uri.Scheme}://{uri.Host}/");

                    string baseDomain = ExtractRegistrableBaseDomain(uri.IdnHost);
                    if (!string.IsNullOrEmpty(baseDomain) && !string.Equals(baseDomain, uri.IdnHost, StringComparison.OrdinalIgnoreCase))
                    {
                        queryUrls.Add($"{uri.Scheme}://{baseDomain}/");
                    }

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
                sb.AppendLine("# Generated by Aurelius from CoreWebView2.CookieManager");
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
            host.TabHasPreviewApiHint = false;
            host.TabPreviewApiIndicator = string.Empty;

            var oldCts = host.PreviewAnalysisCts;
            host.PreviewAnalysisCts = new CancellationTokenSource();
            try { oldCts.Cancel(); oldCts.Dispose(); } catch { }

            int tabId = host.Tab.TabId;
            if (_tabMediaMap.TryGetValue(tabId, out var list)) list.Clear();
            if (_tabDeduplicationSet.TryGetValue(tabId, out var set)) set.Clear();

            if (IsActiveHost(host))
            {
                RefreshInspectorFilterUI();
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
            string? pageUrl = null,
            NetworkResourceCategory category = NetworkResourceCategory.Media,
            string? contentType = null,
            long contentLengthBytes = 0,
            string? detectedExtension = null,
            string? fileNameHint = null,
            bool isDirectFileResource = false,
            int httpStatus = 0,
            string? contentRangeHeader = null,
            long? rawContentLengthHeader = null)
        {
            int tabId = host.Tab.TabId;
            int generation = host.MediaGeneration;

            if (!_tabDeduplicationSet.TryGetValue(tabId, out var seen) ||
                !_tabMediaMap.TryGetValue(tabId, out var mediaList))
                return;

            string cleanKey = GetNormalizedUrlKey(url);

            // Nếu mục này đã tồn tại (vd. phản hồi 200 đầu tiên sau đó có thêm 206 Content-Range báo tổng dung lượng, hoặc DOM <video> gửi thêm metadata),
            // cập nhật bổ sung trực tiếp trên mục sẵn có thay vì tạo bản sao.
            if (!seen.Add(cleanKey))
            {
                var existing = mediaList.FirstOrDefault(m => string.Equals(m.CleanUrl, cleanKey, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    if (!string.IsNullOrWhiteSpace(overrideTitle) &&
                        (existing.PageTitle.StartsWith("Video_", StringComparison.Ordinal) ||
                         existing.PageTitle.Equals("YouTube", StringComparison.OrdinalIgnoreCase)))
                        existing.PageTitle = overrideTitle!;
                    if (!string.IsNullOrWhiteSpace(fileNameHint) && string.IsNullOrEmpty(existing.FileNameHint))
                        existing.FileNameHint = fileNameHint!;
                    if (!string.IsNullOrWhiteSpace(contentType) && string.IsNullOrEmpty(existing.ContentType))
                        existing.ContentType = contentType!;
                    if (contentLengthBytes > existing.ContentLengthBytes)
                        existing.ContentLengthBytes = contentLengthBytes;
                    if (width > existing.Width) existing.Width = width;
                    if (height > existing.Height) existing.Height = height;
                    if (durationSeconds > existing.DurationSeconds) existing.DurationSeconds = durationSeconds;

                    foreach (var kv in headers)
                    {
                        if (!existing.RequestHeaders.ContainsKey(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                            existing.RequestHeaders[kv.Key] = kv.Value;
                    }

                    if (!existing.IsHls && !existing.RequiresYtDlp && (httpStatus > 0 || durationSeconds > 0 || !string.IsNullOrEmpty(contentRangeHeader)))
                    {
                        var updatedProbe = PreviewDetector.AnalyzeDirectHttpHeaders(
                            url,
                            existing.PageUrl,
                            httpStatus > 0 ? httpStatus : (existing.IsPartialRange ? 206 : 200),
                            contentRangeHeader,
                            rawContentLengthHeader ?? (contentLengthBytes > 0 ? contentLengthBytes : null),
                            existing.DetectedExtension,
                            existing.DurationSeconds,
                            host.TabHasPreviewApiHint,
                            host.TabPreviewApiIndicator);

                        if (existing.LengthStatus is MediaLengthStatus.Unknown or MediaLengthStatus.Normal ||
                            updatedProbe.LengthStatus is MediaLengthStatus.PartialLargeSource or MediaLengthStatus.ConfirmedPreview)
                        {
                            ApplyPreviewInspectionResult(existing, updatedProbe);
                            if (tabId == _currentTabId) RefreshDynamicIslandState();
                        }
                    }

                    existing.RefreshMetaSummary();
                }
                return;
            }

            // Đọc toàn bộ thuộc tính cần thiết từ CoreWebView2 TRƯỚC các điểm await để state machine bất đồng bộ
            // không giữ mạnh tham chiếu RCW của CoreWebView2 nếu người dùng đóng hoặc Discard tab trong lúc đang phân tích M3U8/MPD.
            string rawDocTitle = string.Empty;
            string rawSource = url;
            try
            {
                if (!core.IsSuspended)
                {
                    rawDocTitle = core.DocumentTitle ?? string.Empty;
                    rawSource = core.Source ?? url;
                }
            }
            catch { }

            string docTitle = !string.IsNullOrWhiteSpace(overrideTitle) ? overrideTitle! : rawDocTitle;
            string pageTitle = string.IsNullOrWhiteSpace(docTitle)
                ? "Video_" + DateTime.Now.ToString("HHmmss")
                : docTitle.Trim();

            string resolvedPageUrl = !string.IsNullOrWhiteSpace(pageUrl) ? pageUrl! : rawSource;
            string resolvedExt = detectedExtension ?? string.Empty;
            string resolvedFileHint = fileNameHint ?? string.Empty;

            bool isDangerousExec = HasDangerousExecutableExtension(url, resolvedFileHint, resolvedExt, out string matchedDangerExt);
            if (isDangerousExec && string.IsNullOrEmpty(resolvedExt))
                resolvedExt = matchedDangerExt;

            bool isCrossDomain = IsUnfamiliarCrossDomainResource(url, resolvedPageUrl, out _, out _);

            var mediaItem = new DetectedMediaItem
            {
                RawUrl = url,
                CleanUrl = cleanKey,
                PageUrl = resolvedPageUrl,
                PageTitle = pageTitle,
                FileNameHint = resolvedFileHint,
                SourceBadge = sourceBadge,
                Category = isDangerousExec ? NetworkResourceCategory.ExecutableOrOther : category,
                ContentType = contentType ?? (requiresYtDlp || IsYtDlpDomain(url) ? "video/streaming" : string.Empty),
                ContentLengthBytes = contentLengthBytes,
                DetectedExtension = resolvedExt,
                IsDirectFileResource = isDirectFileResource || isDangerousExec,
                IsDangerousExecutable = isDangerousExec,
                IsCrossDomainResource = isCrossDomain,
                IsHls = isHls,
                IsMpd = isMpd,
                RequiresYtDlp = !isDirectFileResource && !isDangerousExec && (requiresYtDlp || IsYtDlpDomain(url)),
                Width = width,
                Height = height,
                DurationSeconds = durationSeconds,
                HasPreviewUrlHint = PreviewDetector.TryDetectPreviewUrlIndicator(url, out _),
                RequestHeaders = headers
            };

            if (!isHls && !mediaItem.RequiresYtDlp)
            {
                var directProbe = PreviewDetector.AnalyzeDirectHttpHeaders(
                    url,
                    resolvedPageUrl,
                    httpStatus,
                    contentRangeHeader,
                    rawContentLengthHeader ?? (contentLengthBytes > 0 ? contentLengthBytes : null),
                    resolvedExt,
                    durationSeconds,
                    host.TabHasPreviewApiHint,
                    host.TabPreviewApiIndicator);
                ApplyPreviewInspectionResult(mediaItem, directProbe);
            }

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
                    Label = mediaItem.IsDirectFileResource
                        ? "Tải trực tiếp đa luồng (HTTP Range + Session Headers)"
                        : (mediaItem.RequiresYtDlp
                            ? "Tự động ghép luồng tối ưu (yt-dlp + FFmpeg)"
                            : (isHls ? "Tự động (luồng HLS gốc)" : "Video Trực tiếp (Đa luồng)")),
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
            while (mediaList.Count > MaxInspectorEntriesPerTab)
            {
                mediaList.RemoveAt(mediaList.Count - 1);
            }

            if (isHls)
            {
                bool tabHintSnapshot = host.TabHasPreviewApiHint;
                string tabIndicatorSnapshot = host.TabPreviewApiIndicator;
                CancellationToken previewCt = host.PreviewAnalysisCts.Token;
                var headersCopy = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
                _ = RunHlsPreviewInspectionAsync(
                    host, mediaItem, generation, headersCopy, tabHintSnapshot, tabIndicatorSnapshot, previewCt);
            }

            if (tabId == _currentTabId)
            {
                RefreshInspectorFilterUI();
                RefreshDynamicIslandState();
            }
        }

        private async Task RunHlsPreviewInspectionAsync(
            TabWebViewHost host,
            DetectedMediaItem mediaItem,
            int generation,
            Dictionary<string, string> sessionHeaders,
            bool tabApiHint,
            string tabApiIndicator,
            CancellationToken ct)
        {
            PreviewInspectionResult result;
            try
            {
                result = await PreviewDetector.AnalyzeHlsAsync(
                    mediaItem.RawUrl,
                    mediaItem.PageUrl,
                    sessionHeaders,
                    tabApiHint,
                    tabApiIndicator,
                    ct);
            }
            catch
            {
                return;
            }

            if (ct.IsCancellationRequested || host.IsClosed || host.MediaGeneration != generation)
                return;

            ApplyPreviewInspectionResult(mediaItem, result);

            // Nếu trong lúc luồng nền đang đọc playlist, một API khác trên cùng tab vừa báo chỉ dấu preview (reserved_preview=true...)
            if (host.TabHasPreviewApiHint && !tabApiHint)
            {
                ReevaluateTabItemsWithPreviewApiHint(host);
            }

            if (host.Tab.TabId == _currentTabId)
            {
                RefreshDynamicIslandState();
            }
        }

        private static void ApplyPreviewInspectionResult(DetectedMediaItem item, PreviewInspectionResult res)
        {
            if (res.EstimatedDurationSeconds.HasValue)
                item.EstimatedDurationSeconds = res.EstimatedDurationSeconds;
            if (res.SegmentCount.HasValue)
                item.SegmentCount = res.SegmentCount;
            if (res.PlaylistSizeBytes.HasValue)
                item.PlaylistSizeBytes = res.PlaylistSizeBytes;
            if (res.TotalContentLength.HasValue &&
                (!item.TotalContentLength.HasValue || res.TotalContentLength.Value > item.TotalContentLength.Value))
            {
                item.TotalContentLength = res.TotalContentLength;
            }
            if (res.IsPartialRange)
                item.IsPartialRange = true;
            if (res.HasEndList.HasValue)
                item.HasEndList = res.HasEndList;
            if (res.MaxResolutionHeight.HasValue &&
                (!item.MaxResolutionHeight.HasValue || res.MaxResolutionHeight.Value > item.MaxResolutionHeight.Value))
            {
                item.MaxResolutionHeight = res.MaxResolutionHeight;
            }
            if (res.HasPreviewUrlHint)
                item.HasPreviewUrlHint = true;

            item.LengthStatus = res.LengthStatus;
            if (!string.IsNullOrWhiteSpace(res.PreviewReason))
                item.PreviewReason = res.PreviewReason;

            item.RefreshMetaSummary();
        }

        private void ReevaluateTabItemsWithPreviewApiHint(TabWebViewHost host)
        {
            if (!host.TabHasPreviewApiHint) return;
            if (!_tabMediaMap.TryGetValue(host.Tab.TabId, out var list) || list.Count == 0)
                return;

            string token = string.IsNullOrWhiteSpace(host.TabPreviewApiIndicator)
                ? "preview=true"
                : host.TabPreviewApiIndicator;
            bool changed = false;

            foreach (var item in list)
            {
                if (item.LengthStatus is MediaLengthStatus.ConfirmedPreview or MediaLengthStatus.PartialLargeSource)
                    continue;

                if (item.IsHls)
                {
                    bool shortHls = (item.EstimatedDurationSeconds is > 0 and <= 45.0) ||
                                    (item.PlaylistSizeBytes is > 0 and < 2048);
                    if (shortHls)
                    {
                        item.LengthStatus = MediaLengthStatus.ConfirmedPreview;
                        if (!item.PreviewReason.Contains(token, StringComparison.OrdinalIgnoreCase))
                        {
                            item.PreviewReason = string.IsNullOrWhiteSpace(item.PreviewReason)
                                ? $"API {token}"
                                : $"{item.PreviewReason}, API {token}";
                        }
                        changed = true;
                    }
                }
                else if (!item.RequiresYtDlp && item.Category == NetworkResourceCategory.Media && !item.IsDirectFileResource)
                {
                    double? dur = item.EstimatedDurationSeconds ?? (item.DurationSeconds > 0 ? item.DurationSeconds : null);
                    long? totalBytes = item.TotalContentLength ?? (item.ContentLengthBytes > 0 ? item.ContentLengthBytes : null);
                    bool shortOrSmall = (dur is > 0 and <= 45.0) || (!dur.HasValue && totalBytes is > 0 and < 8L * 1024 * 1024);
                    if (shortOrSmall)
                    {
                        item.LengthStatus = MediaLengthStatus.ConfirmedPreview;
                        if (!item.PreviewReason.Contains(token, StringComparison.OrdinalIgnoreCase))
                        {
                            item.PreviewReason = string.IsNullOrWhiteSpace(item.PreviewReason)
                                ? $"API {token}"
                                : $"{item.PreviewReason}, API {token}";
                        }
                        changed = true;
                    }
                }
            }

            if (changed && host.Tab.TabId == _currentTabId)
            {
                RefreshDynamicIslandState();
            }
        }

        // ════════════════════════ BỘ LỌC & THAO TÁC NETWORK RESOURCE INSPECTOR ════════════════════════

        private bool MatchesInspectorFilter(object? obj)
        {
            if (obj is not DetectedMediaItem item) return false;
            return _inspectorFilterMode switch
            {
                InspectorFilterMode.Media => item.Category == NetworkResourceCategory.Media,
                InspectorFilterMode.Documents => item.Category is NetworkResourceCategory.Document or NetworkResourceCategory.ExecutableOrOther,
                _ => true
            };
        }

        private void ApplyInspectorFilterToActiveTab()
        {
            if (!_tabMediaMap.TryGetValue(_currentTabId, out var list)) return;

            var view = CollectionViewSource.GetDefaultView(list);
            if (view != null)
            {
                view.Filter = MatchesInspectorFilter;
                view.Refresh();
            }

            RefreshInspectorFilterUI();
        }

        private void RefreshInspectorFilterUI()
        {
            if (BtnInspectorFilterAll == null) return;

            _tabMediaMap.TryGetValue(_currentTabId, out var list);
            int total = list?.Count ?? 0;
            int mediaCount = list?.Count(i => i.Category == NetworkResourceCategory.Media) ?? 0;
            int docCount = total - mediaCount;

            BtnInspectorFilterAll.Content = $"All ({total})";
            BtnInspectorFilterMedia.Content = $"Media ({mediaCount})";
            BtnInspectorFilterDocs.Content = $"Docs ({docCount})";

            ApplyFilterPillVisual(BtnInspectorFilterAll, _inspectorFilterMode == InspectorFilterMode.All);
            ApplyFilterPillVisual(BtnInspectorFilterMedia, _inspectorFilterMode == InspectorFilterMode.Media);
            ApplyFilterPillVisual(BtnInspectorFilterDocs, _inspectorFilterMode == InspectorFilterMode.Documents);

            int visibleCount = _inspectorFilterMode switch
            {
                InspectorFilterMode.Media => mediaCount,
                InspectorFilterMode.Documents => docCount,
                _ => total
            };

            TxtInspectorEmptyHint.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static void ApplyFilterPillVisual(Button btn, bool active)
        {
            btn.SetResourceReference(Control.BackgroundProperty, active ? "SegmentedSelectedBgBrush" : "SegmentedIdleBgBrush");
            btn.SetResourceReference(Control.ForegroundProperty, active ? "SegmentedSelectedFgBrush" : "SegmentedIdleFgBrush");
        }

        private void BtnInspectorFilter_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string tag) return;
            _inspectorFilterMode = tag switch
            {
                "Media" => InspectorFilterMode.Media,
                "Docs" => InspectorFilterMode.Documents,
                _ => InspectorFilterMode.All
            };
            ApplyInspectorFilterToActiveTab();
        }

        private void BtnCopyResourceUrl_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not DetectedMediaItem item || string.IsNullOrWhiteSpace(item.RawUrl))
                return;

            try
            {
                Clipboard.SetText(item.RawUrl);
                ShowIslandToast("Đã sao chép URL tài nguyên vào Clipboard", 2200);
            }
            catch (Exception ex)
            {
                ShowIslandToast($"Không sao chép được URL: {ex.Message}", 2600);
            }
        }

        private void BtnClearInspector_Click(object sender, RoutedEventArgs e)
        {
            if (_tabMediaMap.TryGetValue(_currentTabId, out var list)) list.Clear();
            if (_tabDeduplicationSet.TryGetValue(_currentTabId, out var set)) set.Clear();
            RefreshInspectorFilterUI();
            RefreshDynamicIslandState();
        }

        private void BtnOpenResourceInspector_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            _siteMenuSheet.Close();
            ApplyInspectorFilterToActiveTab();
            _mediaSheet.Toggle();
        }

        // ════════════════════════ TIER 3 (B): QUÉT NHANH DOM (VIDEO, AUDIO, SOURCE, IFRAME) QUA EXECUTESCRIPTASYNC ════════════════════════

        private sealed class DiscoveredDomSource
        {
            public string Url { get; set; } = string.Empty;
            public string Tag { get; set; } = string.Empty;
            public bool IsTier1Direct { get; set; }
            public int PriorityScore { get; set; }
        }

        private const string DomFallbackSourceScanScript = """
            (() => {
              const out = [];
              const seen = new Set();

              const addCandidate = (raw, tag) => {
                if (!raw || typeof raw !== 'string') return;
                const trimmed = raw.trim();
                if (!trimmed) return;
                const lower = trimmed.toLowerCase();
                if (lower.startsWith('blob:') || lower.startsWith('data:') ||
                    lower.startsWith('javascript:') || lower.startsWith('about:')) {
                  return;
                }
                try {
                  const full = new URL(trimmed, document.baseURI || location.href).href;
                  if (!full.startsWith('http://') && !full.startsWith('https://')) return;
                  if (seen.has(full)) return;
                  seen.add(full);
                  out.push({ url: full, tag });
                } catch (_) {}
              };

              const scanRoot = (doc) => {
                if (!doc || !doc.querySelectorAll) return;

                const mediaNodes = doc.querySelectorAll('video, audio, source');
                for (let i = 0; i < mediaNodes.length && out.length < 40; i++) {
                  const el = mediaNodes[i];
                  const t = (el.tagName || 'VIDEO').toLowerCase();
                  addCandidate(el.currentSrc, t);
                  addCandidate(el.src, t);
                  if (el.getAttribute) {
                    for (const attr of ['src', 'data-src', 'data-video-src', 'data-hls', 'data-mp4', 'data-stream']) {
                      addCandidate(el.getAttribute(attr), t);
                    }
                  }
                }

                const frames = doc.querySelectorAll('iframe, embed, object');
                for (let i = 0; i < frames.length && out.length < 50; i++) {
                  const f = frames[i];
                  try {
                    const r = f.getBoundingClientRect ? f.getBoundingClientRect() : { width: 300, height: 200 };
                    if (r.width > 0 && r.height > 0 && (r.width < 64 || r.height < 64)) continue;
                  } catch (_) {}

                  const fTag = (f.tagName || 'IFRAME').toLowerCase();
                  addCandidate(f.src || (f.getAttribute && (f.getAttribute('src') || f.getAttribute('data-src') || f.getAttribute('data'))), fTag);

                  try {
                    if (f.contentDocument) scanRoot(f.contentDocument);
                  } catch (_) {}
                }

                const allEls = doc.querySelectorAll('*');
                for (let i = 0; i < allEls.length && i < 600 && out.length < 50; i++) {
                  if (allEls[i].shadowRoot) scanRoot(allEls[i].shadowRoot);
                }
              };

              try { scanRoot(document); } catch (_) {}
              return out;
            })();
            """;

        private async Task<List<DiscoveredDomSource>> ScanDomMediaSourcesAsync(CoreWebView2 core, string mainPageUrl)
        {
            var results = new List<DiscoveredDomSource>();
            try
            {
                if (core.IsSuspended) return results;

                string json = await core.ExecuteScriptAsync(DomFallbackSourceScanScript);
                if (string.IsNullOrWhiteSpace(json) || json == "null") return results;

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return results;

                string normalizedMain = CanonicalizeStreamingUrl(mainPageUrl);

                foreach (var elem in doc.RootElement.EnumerateArray())
                {
                    string url = elem.TryGetProperty("url", out var uProp) ? (uProp.GetString() ?? string.Empty) : string.Empty;
                    string tag = elem.TryGetProperty("tag", out var tProp) ? (tProp.GetString() ?? "video") : "video";

                    if (!IsHttpUrl(url)) continue;
                    if (string.Equals(CanonicalizeStreamingUrl(url), normalizedMain, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Loại bỏ các iframe quảng cáo / tracking để không bao giờ thử tải nhầm khung quảng cáo
                    if (_adblockEnabled && AdBlockEngine.Instance.ShouldBlockFrameNavigation(url, mainPageUrl))
                        continue;

                    bool isTier1 = TryClassifyTier1DirectResource(
                        url, recordedMimeType: null, fileNameHint: null,
                        out bool isHls, out bool isMpd, out _, out _, out string ext, out _, out _);

                    if (!isTier1 && IsSegmentOrRangeChunk(url))
                        continue;

                    int score = isHls ? 100
                        : isMpd ? 95
                        : ext == ".mp4" ? 90
                        : isTier1 ? 80
                        : tag is "video" or "source" or "audio" ? 60
                        : IsYtDlpDomain(url) ? 55
                        : 35;

                    results.Add(new DiscoveredDomSource
                    {
                        Url = CanonicalizeStreamingUrl(url),
                        Tag = tag,
                        IsTier1Direct = isTier1,
                        PriorityScore = score
                    });
                }
            }
            catch { }

            return results
                .GroupBy(r => GetNormalizedUrlKey(r.Url), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.PriorityScore).First())
                .OrderByDescending(r => r.PriorityScore)
                .ToList();
        }
    }
}
