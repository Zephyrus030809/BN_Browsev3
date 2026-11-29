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
        // ════════════════════════ RESPONSE-LEVEL MEDIA SNIFFING ════════════════════════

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
            "range", "start", "end", "bytestart", "byteend", "session", "sessionid", "sid"
        };

        private static bool IsHttpUrl(string url) =>
            url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        private static string GetPathLower(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath.ToLowerInvariant() : url.ToLowerInvariant();

        private static string GetHeaderOrEmpty(CoreWebView2HttpResponseHeaders headers, string name) =>
            headers.Contains(name) ? (headers.GetHeader(name) ?? string.Empty) : string.Empty;

        private static bool IsSegmentFile(string url)
        {
            string path = GetPathLower(url);
            return path.EndsWith(".ts") || path.EndsWith(".m4s") || path.EndsWith(".vtt") || path.EndsWith(".srt") ||
                   path.EndsWith(".aac") || path.EndsWith(".key");
        }

        private static bool HasVideoExtension(string path) =>
            path.EndsWith(".mp4") || path.EndsWith(".webm") || path.EndsWith(".m4v") ||
            path.EndsWith(".mkv") || path.EndsWith(".mov");

        private static bool IsUnsupportedMediaHost(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Host.EndsWith("googlevideo.com", StringComparison.OrdinalIgnoreCase);

        private static string GetNormalizedUrlKey(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;

            var kept = new List<string>();
            foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string key = part.Split('=', 2)[0];
                if (VolatileQueryKeys.Contains(key) ||
                    key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("x-goog-", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("x-oss-", StringComparison.OrdinalIgnoreCase))
                    continue;
                kept.Add(part);
            }
            kept.Sort(StringComparer.Ordinal);

            string query = kept.Count > 0 ? "?" + string.Join("&", kept) : string.Empty;
            return $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}{query}";
        }

        private async void OnWebResourceResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            try
            {
                string url = e.Request.Uri;
                if (!IsHttpUrl(url) || IsSegmentFile(url) || IsUnsupportedMediaHost(url)) return;

                int status = e.Response.StatusCode;
                if (status != 200 && status != 206) return;

                var rh = e.Response.Headers;
                string contentType = GetHeaderOrEmpty(rh, "Content-Type").ToLowerInvariant();
                string contentDisposition = GetHeaderOrEmpty(rh, "Content-Disposition").ToLowerInvariant();
                string path = GetPathLower(url);

                if (contentType.Contains("dash+xml") || path.EndsWith(".mpd")) return;

                bool isHls = contentType.Contains("mpegurl") ||
                             (path.EndsWith(".m3u8") && !contentType.Contains("html"));

                bool isDirectVideo = false;
                if (!isHls)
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

                    if (isDirectVideo && totalSize > 0 && totalSize < 1024 * 1024) return;
                }

                if (!isHls && !isDirectVideo) return;

                var headers = await BuildDownloadHeadersAsync(url, e.Request.Headers);
                await RegisterDetectedMediaAsync(url, headers, isHls);
            }
            catch { }
        }

        private async Task<Dictionary<string, string>> BuildDownloadHeadersAsync(
            string url, IEnumerable<KeyValuePair<string, string>> requestHeaders)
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

            var core = WebView.CoreWebView2;

            string pageUrl = WebView.Source?.ToString() ?? string.Empty;
            if (!headers.ContainsKey("Referer") && IsHttpUrl(pageUrl))
                headers["Referer"] = pageUrl;

            if (!headers.ContainsKey("Cookie") && core != null)
            {
                try
                {
                    var cookies = await core.CookieManager.GetCookiesAsync(url);
                    if (cookies.Count > 0)
                        headers["Cookie"] = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
                }
                catch { }
            }

            if (!headers.ContainsKey("User-Agent") && core != null)
                headers["User-Agent"] = core.Settings.UserAgent;

            return headers;
        }

        private void ClearCurrentTabMedia()
        {
            Interlocked.Increment(ref _mediaGeneration);
            if (_tabMediaMap.TryGetValue(_currentTabId, out var list)) list.Clear();
            if (_tabDeduplicationSet.TryGetValue(_currentTabId, out var set)) set.Clear();
            RefreshDynamicIslandState();
            _mediaSheet.Close();
        }

        private async Task RegisterDetectedMediaAsync(string url, Dictionary<string, string> headers, bool isHls)
        {
            int tabId = _currentTabId;
            int generation = _mediaGeneration;

            if (!_tabDeduplicationSet.TryGetValue(tabId, out var seen) ||
                !_tabMediaMap.TryGetValue(tabId, out var mediaList))
                return;

            string cleanKey = GetNormalizedUrlKey(url);
            if (!seen.Add(cleanKey)) return;

            string pageTitle = string.IsNullOrWhiteSpace(WebView.CoreWebView2?.DocumentTitle)
                ? "Video_" + DateTime.Now.ToString("HHmmss")
                : WebView.CoreWebView2!.DocumentTitle;

            var mediaItem = new DetectedMediaItem
            {
                RawUrl = url,
                CleanUrl = cleanKey,
                PageTitle = pageTitle,
                IsHls = isHls,
                RequestHeaders = headers
            };

            var variantKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (isHls)
            {
                try
                {
                    var qualities = await _downloader.ParseHlsQualitiesAsync(url, headers);
                    foreach (var q in qualities)
                    {
                        mediaItem.Qualities.Add(q);
                        if (!string.IsNullOrEmpty(q.StreamUrl))
                        {
                            string vk = GetNormalizedUrlKey(q.StreamUrl);
                            if (vk != cleanKey) variantKeys.Add(vk);
                        }
                    }
                }
                catch { }
            }

            if (mediaItem.Qualities.Count == 0)
            {
                mediaItem.Qualities.Add(new VideoQualityOption
                {
                    Label = isHls ? "Tự động (luồng HLS gốc)" : "Video Trực tiếp (Đa luồng)",
                    StreamUrl = url
                });
            }

            mediaItem.SelectedQuality = mediaItem.Qualities.FirstOrDefault();

            if (generation != _mediaGeneration) return;

            foreach (var vk in variantKeys) seen.Add(vk);

            foreach (var dup in mediaList.Where(m => variantKeys.Contains(m.CleanUrl)).ToList())
                mediaList.Remove(dup);

            mediaList.Add(mediaItem);
            if (tabId == _currentTabId) RefreshDynamicIslandState();
        }

    }
}
