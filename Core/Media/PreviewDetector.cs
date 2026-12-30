#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LocalMediaBrowser.Core.Media
{
    public sealed class PreviewInspectionResult
    {
        public double? EstimatedDurationSeconds { get; init; }
        public int? SegmentCount { get; init; }
        public long? PlaylistSizeBytes { get; init; }
        public long? TotalContentLength { get; init; }
        public bool IsPartialRange { get; init; }
        public bool? HasEndList { get; init; }
        public int? MaxResolutionHeight { get; init; }
        public bool HasPreviewUrlHint { get; init; }
        public MediaLengthStatus LengthStatus { get; init; } = MediaLengthStatus.Unknown;
        public string PreviewReason { get; init; } = string.Empty;
    }

    /// <summary>
    /// Bộ phân tích luồng bất đồng bộ (Preview Detector):
    /// - Chạy 100% ở luồng nền (Task.Run / async I/O), dùng chung 1 HttpClient (timeout 4s), không chạm luồng đang phát của WebView2.
    /// - Giới hạn đọc tối đa 256 KB cho playlist .m3u8 (tự động đi sâu tối đa 1 hop từ Master Playlist xuống Media Playlist băng thông cao nhất).
    /// - Nhận diện thận trọng (conservative) các đoạn Preview/Sample ngắn hoặc luồng gốc lớn chia mảnh qua HTTP 206 Partial Content.
    /// </summary>
    public static class PreviewDetector
    {
        private const int MaxPlaylistReadBytes = 256 * 1024; // 256 KB
        private const long LargePartialThresholdBytes = 50L * 1024 * 1024; // 50 MB
        private const long SmallDirectVideoThresholdBytes = 8L * 1024 * 1024; // 8 MB
        private const double ShortPreviewDurationSeconds = 45.0;
        private const long ShortPreviewPlaylistBytes = 2048; // 2 KB
        private const int MaxCacheEntries = 256;

        private static readonly string[] ExplicitPreviewUrlIndicators =
        {
            "reserved_preview=true",
            "preview=true",
            "is_preview=true",
            "sample=true",
            "/preview/",
            "/sample/",
            "_preview.",
            "_sample."
        };

        private static readonly HashSet<string> SkippedForwardHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Range", "Host", "Content-Length", "Accept-Encoding", "Connection", "Transfer-Encoding", "Expect"
        };

        private static readonly HttpClient SharedHttpClient = CreateSharedHttpClient();

        private sealed class CachedHlsProbe
        {
            public double? EstimatedDurationSeconds { get; init; }
            public int? SegmentCount { get; init; }
            public long? PlaylistSizeBytes { get; init; }
            public bool? HasEndList { get; init; }
            public int? MaxResolutionHeight { get; init; }
        }

        private static readonly ConcurrentDictionary<string, CachedHlsProbe> HlsProbeCache =
            new(StringComparer.OrdinalIgnoreCase);

        private static HttpClient CreateSharedHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = false
            };
            return new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(4)
            };
        }

        /// <summary>Kiểm tra nhanh O(1) xem URL API / media có chứa chỉ dấu preview/sample tường minh hay không.</summary>
        public static bool TryDetectPreviewUrlIndicator(string? url, out string matchedIndicator)
        {
            matchedIndicator = string.Empty;
            if (string.IsNullOrWhiteSpace(url)) return false;

            for (int i = 0; i < ExplicitPreviewUrlIndicators.Length; i++)
            {
                string token = ExplicitPreviewUrlIndicators[i];
                if (url.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    matchedIndicator = token;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Phân tích header HTTP 200 / 206 cho tệp trực tiếp (không cần tải lại từ mạng):
        /// nhận diện luồng gốc lớn chia mảnh qua HTTP 206 Partial Content (>= 50 MB hoặc tổng lớn hơn nhiều lần chunk đầu)
        /// và ghi chú các video .mp4/.webm dung lượng nhỏ (< 8 MB) cho bước đánh giá thận trọng.
        /// </summary>
        public static PreviewInspectionResult AnalyzeDirectHttpHeaders(
            string url,
            string? pageUrl,
            int statusCode,
            string? contentRangeHeader,
            long? contentLengthHeader,
            string? detectedExtension,
            double knownDomDurationSeconds,
            bool tabHasPreviewApiHint,
            string? tabPreviewApiIndicator)
        {
            bool urlHasHint = TryDetectPreviewUrlIndicator(url, out string urlToken);
            bool hasContentRange = TryParseContentRange(contentRangeHeader, out long rangeStart, out long rangeEnd, out long? rangeTotal);

            bool isPartial = statusCode == 206 || hasContentRange;
            long? totalLength = rangeTotal ?? (contentLengthHeader is > 0 ? contentLengthHeader : null);
            long firstChunkBytes = hasContentRange && rangeEnd >= rangeStart
                ? (rangeEnd - rangeStart + 1)
                : (contentLengthHeader ?? 0);

            string ext = (detectedExtension ?? string.Empty).ToLowerInvariant();
            bool isDirectVideo = ext is ".mp4" or ".webm" or ".mkv" or ".m4v" or ".mov";
            bool isSmallDirectVideo = isDirectVideo && totalLength is > 0 and < SmallDirectVideoThresholdBytes;

            string smallVideoNote = isSmallDirectVideo
                ? $"Direct {ext.TrimStart('.').ToUpperInvariant()} {DetectedMediaItem.FormatByteSize(totalLength!.Value)} (< 8 MB)"
                : string.Empty;

            bool hasAnyIndicator = urlHasHint || tabHasPreviewApiHint;
            string activeToken = urlHasHint ? urlToken : (tabPreviewApiIndicator ?? "preview");

            double? dur = knownDomDurationSeconds > 0 ? knownDomDurationSeconds : null;

            // 1. ConfirmedPreview cho video trực tiếp ngắn / nhỏ kèm chỉ dấu API hoặc URL tường minh
            if (isDirectVideo && hasAnyIndicator &&
                ((dur.HasValue && dur.Value <= ShortPreviewDurationSeconds) || (isSmallDirectVideo && !dur.HasValue)))
            {
                var reasonParts = new List<string>();
                if (!string.IsNullOrEmpty(smallVideoNote)) reasonParts.Add(smallVideoNote);
                if (dur.HasValue) reasonParts.Add($"~{Math.Round(dur.Value):0}s");
                reasonParts.Add(urlHasHint ? $"URL {activeToken}" : $"API {activeToken}");

                return new PreviewInspectionResult
                {
                    EstimatedDurationSeconds = dur,
                    TotalContentLength = totalLength,
                    IsPartialRange = isPartial,
                    HasPreviewUrlHint = urlHasHint,
                    LengthStatus = MediaLengthStatus.ConfirmedPreview,
                    PreviewReason = string.Join(", ", reasonParts)
                };
            }

            // 2. PartialLargeSource: HTTP 206 với tổng kích thước >= 50 MB (hoặc >= 16 MB và lớn gấp >= 8 lần chunk đầu tiên)
            bool significantlyLargerThanChunk = isPartial &&
                                                totalLength.HasValue &&
                                                totalLength.Value >= 16L * 1024 * 1024 &&
                                                firstChunkBytes > 0 &&
                                                totalLength.Value >= firstChunkBytes * 8;

            if (isPartial && totalLength.HasValue &&
                (totalLength.Value >= LargePartialThresholdBytes || significantlyLargerThanChunk))
            {
                string rangeDetail = hasContentRange
                    ? $"HTTP 206 bytes {rangeStart}-{rangeEnd}/{totalLength.Value:N0} ({DetectedMediaItem.FormatByteSize(totalLength.Value)})"
                    : $"HTTP 206 Partial Content ({DetectedMediaItem.FormatByteSize(totalLength.Value)})";

                return new PreviewInspectionResult
                {
                    EstimatedDurationSeconds = dur,
                    TotalContentLength = totalLength,
                    IsPartialRange = true,
                    HasPreviewUrlHint = urlHasHint,
                    LengthStatus = MediaLengthStatus.PartialLargeSource,
                    PreviewReason = rangeDetail
                };
            }

            MediaLengthStatus normalOrUnknown = totalLength is > 0 ? MediaLengthStatus.Normal : MediaLengthStatus.Unknown;
            return new PreviewInspectionResult
            {
                EstimatedDurationSeconds = dur,
                TotalContentLength = totalLength,
                IsPartialRange = isPartial,
                HasPreviewUrlHint = urlHasHint,
                LengthStatus = normalOrUnknown,
                PreviewReason = smallVideoNote
            };
        }

        /// <summary>
        /// Phân tích bất đồng bộ luồng HLS (.m3u8) hoàn toàn trên background thread (Task.Run),
        /// có cache theo URL và giới hạn 256 KB mỗi playlist.
        /// </summary>
        public static Task<PreviewInspectionResult> AnalyzeHlsAsync(
            string m3u8Url,
            string? pageUrl,
            IReadOnlyDictionary<string, string> sessionHeaders,
            bool tabHasPreviewApiHint,
            string? tabPreviewApiIndicator,
            CancellationToken ct)
        {
            return Task.Run(async () =>
            {
                bool urlHasHint = TryDetectPreviewUrlIndicator(m3u8Url, out string urlToken);

                if (!HlsProbeCache.TryGetValue(m3u8Url, out var probe))
                {
                    probe = await ProbeHlsPlaylistsCoreAsync(m3u8Url, sessionHeaders, ct).ConfigureAwait(false);
                    if (probe != null)
                    {
                        if (HlsProbeCache.Count >= MaxCacheEntries)
                            HlsProbeCache.Clear();
                        HlsProbeCache[m3u8Url] = probe;
                    }
                }

                if (probe == null)
                {
                    return new PreviewInspectionResult
                    {
                        HasPreviewUrlHint = urlHasHint,
                        LengthStatus = MediaLengthStatus.Unknown
                    };
                }

                return EvaluateHlsProbe(
                    m3u8Url,
                    pageUrl,
                    probe,
                    urlHasHint,
                    urlToken,
                    tabHasPreviewApiHint,
                    tabPreviewApiIndicator);
            }, ct);
        }

        private static async Task<CachedHlsProbe?> ProbeHlsPlaylistsCoreAsync(
            string m3u8Url,
            IReadOnlyDictionary<string, string> headers,
            CancellationToken ct)
        {
            var firstHop = await FetchBoundedPlaylistAsync(m3u8Url, headers, ct).ConfigureAwait(false);
            if (firstHop == null || string.IsNullOrWhiteSpace(firstHop.Value.text))
                return null;

            string rootText = firstHop.Value.text;
            long mediaPlaylistBytes = firstHop.Value.sizeBytes;
            int? maxResHeight = null;
            string mediaText = rootText;

            // Nếu là Master Playlist (#EXT-X-STREAM-INF): trích xuất độ phân giải cao nhất và đi sâu tối đa 1 hop vào luồng băng thông lớn nhất
            if (rootText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                ExtractMasterPlaylistInfo(m3u8Url, rootText, out maxResHeight, out string? highestBwMediaUrl);
                if (string.IsNullOrEmpty(highestBwMediaUrl))
                {
                    return new CachedHlsProbe
                    {
                        MaxResolutionHeight = maxResHeight,
                        PlaylistSizeBytes = firstHop.Value.sizeBytes
                    };
                }

                var secondHop = await FetchBoundedPlaylistAsync(highestBwMediaUrl, headers, ct).ConfigureAwait(false);
                if (secondHop == null || string.IsNullOrWhiteSpace(secondHop.Value.text))
                {
                    return new CachedHlsProbe
                    {
                        MaxResolutionHeight = maxResHeight,
                        PlaylistSizeBytes = firstHop.Value.sizeBytes
                    };
                }

                mediaText = secondHop.Value.text;
                mediaPlaylistBytes = secondHop.Value.sizeBytes;
            }

            ParseMediaPlaylistMetrics(
                mediaText,
                out double totalDuration,
                out int segmentCount,
                out bool hasEndList);

            return new CachedHlsProbe
            {
                EstimatedDurationSeconds = segmentCount > 0 && totalDuration > 0 ? Math.Round(totalDuration, 2) : null,
                SegmentCount = segmentCount > 0 ? segmentCount : null,
                PlaylistSizeBytes = mediaPlaylistBytes,
                HasEndList = hasEndList,
                MaxResolutionHeight = maxResHeight
            };
        }

        private static async Task<(string text, long sizeBytes)?> FetchBoundedPlaylistAsync(
            string url,
            IReadOnlyDictionary<string, string> headers,
            CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                foreach (var kv in headers)
                {
                    if (SkippedForwardHeaders.Contains(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        continue;
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }

                using var resp = await SharedHttpClient.SendAsync(
                    req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode) return null;

                long? contentLen = resp.Content.Headers.ContentLength;
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                byte[] buffer = new byte[16 * 1024];
                using var ms = new MemoryStream(capacity: 16 * 1024);
                int totalRead = 0;

                while (totalRead < MaxPlaylistReadBytes)
                {
                    int toRead = Math.Min(buffer.Length, MaxPlaylistReadBytes - totalRead);
                    int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (read <= 0) break;
                    ms.Write(buffer, 0, read);
                    totalRead += read;
                }

                string text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                long reportedBytes = contentLen is > 0 ? contentLen.Value : totalRead;
                return (text, reportedBytes);
            }
            catch
            {
                return null;
            }
        }

        private static void ExtractMasterPlaylistInfo(
            string masterUrl,
            string masterText,
            out int? maxHeight,
            out string? highestBandwidthUrl)
        {
            maxHeight = null;
            highestBandwidthUrl = null;

            if (!Uri.TryCreate(masterUrl, UriKind.Absolute, out var baseUri))
                return;

            long bestBw = -1;
            int bestH = 0;

            using var reader = new StringReader(masterText);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                ReadOnlySpan<char> trimmed = line.AsSpan().Trim();
                if (!trimmed.StartsWith("#EXT-X-STREAM-INF:".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    continue;

                long bw = ParseLongAttribute(trimmed, "BANDWIDTH=");
                int resH = ParseResolutionHeight(trimmed);
                if (resH > bestH) bestH = resH;

                // Đọc dòng URI kế tiếp (bỏ qua dòng trống hoặc comment xen giữa)
                string? nextLine;
                while ((nextLine = reader.ReadLine()) != null)
                {
                    string candidate = nextLine.Trim();
                    if (candidate.Length == 0) continue;
                    if (candidate.StartsWith('#')) continue;

                    if (Uri.TryCreate(baseUri, candidate, out var resolved))
                    {
                        if (bw > bestBw || highestBandwidthUrl == null)
                        {
                            bestBw = bw;
                            highestBandwidthUrl = resolved.ToString();
                        }
                    }
                    break;
                }
            }

            if (bestH > 0) maxHeight = bestH;
        }

        private static long ParseLongAttribute(ReadOnlySpan<char> line, string key)
        {
            int idx = line.IndexOf(key.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return 0;
            ReadOnlySpan<char> rest = line[(idx + key.Length)..];
            int len = 0;
            while (len < rest.Length && char.IsDigit(rest[len])) len++;
            return len > 0 && long.TryParse(rest[..len], NumberStyles.Integer, CultureInfo.InvariantCulture, out long val)
                ? val
                : 0;
        }

        private static int ParseResolutionHeight(ReadOnlySpan<char> line)
        {
            const string key = "RESOLUTION=";
            int idx = line.IndexOf(key.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return 0;

            ReadOnlySpan<char> rest = line[(idx + key.Length)..];
            int wLen = 0;
            while (wLen < rest.Length && char.IsDigit(rest[wLen])) wLen++;
            if (wLen == 0 || wLen >= rest.Length || (rest[wLen] != 'x' && rest[wLen] != 'X'))
                return 0;

            int width = int.TryParse(rest[..wLen], NumberStyles.Integer, CultureInfo.InvariantCulture, out int wv) ? wv : 0;
            ReadOnlySpan<char> hSpan = rest[(wLen + 1)..];
            int hLen = 0;
            while (hLen < hSpan.Length && char.IsDigit(hSpan[hLen])) hLen++;
            int height = hLen > 0 && int.TryParse(hSpan[..hLen], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hv) ? hv : 0;

            if (width <= 0 || height <= 0) return 0;
            return height > width ? width : height;
        }

        private static void ParseMediaPlaylistMetrics(
            string playlistText,
            out double totalDurationSeconds,
            out int segmentCount,
            out bool hasEndList)
        {
            totalDurationSeconds = 0;
            segmentCount = 0;
            hasEndList = false;

            using var reader = new StringReader(playlistText);
            string? raw;
            while ((raw = reader.ReadLine()) != null)
            {
                ReadOnlySpan<char> line = raw.AsSpan().Trim();
                if (line.IsEmpty) continue;

                if (line.StartsWith("#EXTINF:".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    ReadOnlySpan<char> after = line["#EXTINF:".Length..];
                    int comma = after.IndexOf(',');
                    ReadOnlySpan<char> numSpan = (comma >= 0 ? after[..comma] : after).Trim();
                    if (double.TryParse(numSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d > 0)
                    {
                        totalDurationSeconds += d;
                    }
                    continue;
                }

                if (line.StartsWith("#EXT-X-ENDLIST".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    hasEndList = true;
                    continue;
                }

                if (line[0] != '#')
                {
                    segmentCount++;
                }
            }
        }

        private static PreviewInspectionResult EvaluateHlsProbe(
            string m3u8Url,
            string? pageUrl,
            CachedHlsProbe probe,
            bool urlHasHint,
            string urlHintToken,
            bool tabHasPreviewApiHint,
            string? tabPreviewApiIndicator)
        {
            double? dur = probe.EstimatedDurationSeconds;
            long? plBytes = probe.PlaylistSizeBytes;
            bool endList = probe.HasEndList == true;

            bool isShortDuration = dur.HasValue && dur.Value <= ShortPreviewDurationSeconds;
            bool isTinyPlaylist = plBytes.HasValue && plBytes.Value < ShortPreviewPlaylistBytes;

            bool hasExplicitHint = urlHasHint || tabHasPreviewApiHint;
            string hintLabel = urlHasHint
                ? $"URL {urlHintToken}"
                : (!string.IsNullOrWhiteSpace(tabPreviewApiIndicator) ? $"API {tabPreviewApiIndicator}" : "API preview=true");

            string metricsSummary = BuildHlsReasonSummary(plBytes, probe.SegmentCount, dur, endList, hasExplicitHint ? hintLabel : null);

            // Quy tắc 1: ConfirmedPreview
            bool confirmedByApiAndShort = hasExplicitHint && (isShortDuration || isTinyPlaylist);
            bool confirmedByUrlAndEndList = urlHasHint && endList && isShortDuration;

            if (confirmedByApiAndShort || confirmedByUrlAndEndList)
            {
                return new PreviewInspectionResult
                {
                    EstimatedDurationSeconds = dur,
                    SegmentCount = probe.SegmentCount,
                    PlaylistSizeBytes = plBytes,
                    HasEndList = probe.HasEndList,
                    MaxResolutionHeight = probe.MaxResolutionHeight,
                    HasPreviewUrlHint = urlHasHint,
                    LengthStatus = MediaLengthStatus.ConfirmedPreview,
                    PreviewReason = metricsSummary
                };
            }

            // Quy tắc 2: LikelyPreview (bỏ qua trên các nền tảng video ngắn hợp lệ như Shorts, TikTok, Reels, X)
            if (!hasExplicitHint &&
                !IsShortFormVideoDomain(pageUrl, m3u8Url) &&
                endList &&
                isShortDuration &&
                isTinyPlaylist)
            {
                return new PreviewInspectionResult
                {
                    EstimatedDurationSeconds = dur,
                    SegmentCount = probe.SegmentCount,
                    PlaylistSizeBytes = plBytes,
                    HasEndList = probe.HasEndList,
                    MaxResolutionHeight = probe.MaxResolutionHeight,
                    HasPreviewUrlHint = false,
                    LengthStatus = MediaLengthStatus.LikelyPreview,
                    PreviewReason = metricsSummary
                };
            }

            MediaLengthStatus status = (dur is > ShortPreviewDurationSeconds || plBytes is >= ShortPreviewPlaylistBytes)
                ? MediaLengthStatus.Normal
                : MediaLengthStatus.Unknown;

            return new PreviewInspectionResult
            {
                EstimatedDurationSeconds = dur,
                SegmentCount = probe.SegmentCount,
                PlaylistSizeBytes = plBytes,
                HasEndList = probe.HasEndList,
                MaxResolutionHeight = probe.MaxResolutionHeight,
                HasPreviewUrlHint = urlHasHint,
                LengthStatus = status,
                PreviewReason = status == MediaLengthStatus.Normal ? metricsSummary : string.Empty
            };
        }

        private static string BuildHlsReasonSummary(
            long? playlistBytes,
            int? segmentCount,
            double? durationSeconds,
            bool hasEndList,
            string? indicatorLabel)
        {
            var parts = new List<string>(5);
            if (playlistBytes.HasValue)
                parts.Add($"Playlist {playlistBytes.Value:N0} B");
            if (segmentCount.HasValue)
            {
                string durText = durationSeconds.HasValue ? $" (~{Math.Max(1, Math.Round(durationSeconds.Value)):0}s)" : string.Empty;
                parts.Add($"{segmentCount.Value} segments{durText}");
            }
            else if (durationSeconds.HasValue)
            {
                parts.Add($"~{Math.Max(1, Math.Round(durationSeconds.Value)):0}s");
            }

            if (hasEndList)
                parts.Add("#EXT-X-ENDLIST");

            if (!string.IsNullOrWhiteSpace(indicatorLabel))
                parts.Add(indicatorLabel!);

            return string.Join(", ", parts);
        }

        private static bool IsShortFormVideoDomain(string? pageUrl, string? mediaUrl)
        {
            return MatchesShortFormPattern(pageUrl) || MatchesShortFormPattern(mediaUrl);
        }

        private static bool MatchesShortFormPattern(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return false;

            string host = uri.IdnHost.ToLowerInvariant();
            string path = uri.AbsolutePath.ToLowerInvariant();

            if (host.Contains("tiktok.com", StringComparison.Ordinal) ||
                host.Equals("x.com", StringComparison.Ordinal) ||
                host.EndsWith(".x.com", StringComparison.Ordinal) ||
                host.Contains("twitter.com", StringComparison.Ordinal) ||
                host.Contains("twimg.com", StringComparison.Ordinal))
            {
                return true;
            }

            if (host.Contains("youtube.com", StringComparison.Ordinal) &&
                path.StartsWith("/shorts", StringComparison.Ordinal))
            {
                return true;
            }

            if (host.Contains("instagram.com", StringComparison.Ordinal) &&
                (path.StartsWith("/reel/", StringComparison.Ordinal) || path.StartsWith("/reels/", StringComparison.Ordinal)))
            {
                return true;
            }

            if (host.Contains("facebook.com", StringComparison.Ordinal) &&
                path.Contains("/reel/", StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        private static bool TryParseContentRange(
            string? contentRange,
            out long startByte,
            out long endByte,
            out long? totalBytes)
        {
            startByte = 0;
            endByte = 0;
            totalBytes = null;

            if (string.IsNullOrWhiteSpace(contentRange)) return false;

            ReadOnlySpan<char> span = contentRange.AsSpan().Trim();
            if (span.StartsWith("bytes".AsSpan(), StringComparison.OrdinalIgnoreCase))
                span = span[5..].Trim();

            int slash = span.IndexOf('/');
            if (slash < 0) return false;

            ReadOnlySpan<char> rangePart = span[..slash].Trim();
            ReadOnlySpan<char> totalPart = span[(slash + 1)..].Trim();

            if (!totalPart.Equals("*".AsSpan(), StringComparison.Ordinal) &&
                long.TryParse(totalPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedTotal) &&
                parsedTotal > 0)
            {
                totalBytes = parsedTotal;
            }

            int dash = rangePart.IndexOf('-');
            if (dash > 0)
            {
                long.TryParse(rangePart[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out startByte);
                long.TryParse(rangePart[(dash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out endByte);
            }

            return true;
        }
    }
}
