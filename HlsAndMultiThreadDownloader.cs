using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LocalMediaBrowser
{
    public class VideoQualityOption
    {
        public string Label { get; set; } = "Mặc định (Gốc)";
        public string StreamUrl { get; set; } = string.Empty;
        public long Bandwidth { get; set; }
    }

    public class HlsAndMultiThreadDownloader
    {
        private readonly DatabaseManager _db;
        private readonly MediaProcessor _mediaProcessor;
        private readonly HttpClient _httpClient;
        private const int MaxConcurrentThreads = 8;
        private const int MaxRetries = 3;

        // Các header không được gửi lại: Range (sẽ làm bộ tải chỉ nhận một mẩu),
        // Accept-Encoding (HttpClient tự xử lý), và các header kết nối.
        private static readonly HashSet<string> SkippedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Range", "Host", "Content-Length", "Accept-Encoding", "Connection", "Transfer-Encoding", "Expect"
        };

        public HlsAndMultiThreadDownloader(DatabaseManager db, MediaProcessor mediaProcessor)
        {
            _db = db;
            _mediaProcessor = mediaProcessor;
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = false
            };
            _httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(15) };
        }

        private HttpRequestMessage CreateRequest(HttpMethod method, string url, Dictionary<string, string> headers)
        {
            var req = new HttpRequestMessage(method, url);
            foreach (var kv in headers)
            {
                if (SkippedRequestHeaders.Contains(kv.Key)) continue;
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
            return req;
        }

        // ════════════════════════ TIỆN ÍCH CHUNG ════════════════════════

        private static bool IsTransient(Exception ex, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return false;
            if (ex is HttpRequestException hre)
            {
                // Lỗi 4xx (trừ 408/429) thường là link hết hạn -> không thử lại vô ích.
                return hre.StatusCode is null
                    || (int)hre.StatusCode >= 500
                    || hre.StatusCode == HttpStatusCode.RequestTimeout
                    || hre.StatusCode == (HttpStatusCode)429;
            }
            return ex is IOException || ex is TaskCanceledException;
        }

        private async Task<T> WithRetryAsync<T>(Func<Task<T>> action, CancellationToken ct)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return await action();
                }
                catch (Exception ex) when (attempt < MaxRetries && IsTransient(ex, ct))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct);
                }
            }
        }

        private static void EnsureEndList(string localPlaylistPath)
        {
            string text = File.ReadAllText(localPlaylistPath);
            if (!text.Contains("#EXT-X-ENDLIST"))
                File.AppendAllText(localPlaylistPath, "#EXT-X-ENDLIST" + Environment.NewLine);
        }

        private static double SumExtInf(string localPlaylistPath)
        {
            double total = 0;
            foreach (var raw in File.ReadLines(localPlaylistPath))
            {
                string line = raw.Trim();
                if (!line.StartsWith("#EXTINF:", StringComparison.Ordinal)) continue;
                string value = line.Substring("#EXTINF:".Length).Split(',')[0];
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                    total += d;
            }
            return total;
        }

        private static string GetSegmentExtension(string url)
        {
            string path = Uri.TryCreate(url, UriKind.Absolute, out var uri)
                ? uri.AbsolutePath.ToLowerInvariant()
                : url.ToLowerInvariant();
            foreach (var ext in new[] { ".m4s", ".mp4", ".aac", ".ts" })
                if (path.EndsWith(ext, StringComparison.Ordinal)) return ext;
            return ".ts";
        }

        // Tải một tệp về đĩa. Ghi xong mới đặt tên cuối cùng nên không bao giờ để lại tệp dở dang.
        private async Task<long> DownloadToFileAsync(
            string url, Dictionary<string, string> headers, string destPath, RangeHeaderValue? range, CancellationToken ct)
        {
            return await WithRetryAsync(async () =>
            {
                using var req = CreateRequest(HttpMethod.Get, url, headers);
                if (range != null) req.Headers.Range = range;

                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();

                string mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (mediaType.Contains("text/html") || mediaType.Contains("application/json"))
                    throw new Exception("Link video hết hạn hoặc bị chặn (máy chủ trả về trang lỗi).");

                if (range != null && resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new Exception("Máy chủ không hỗ trợ tải theo mẩu byte (BYTERANGE).");

                byte[] data = await resp.Content.ReadAsByteArrayAsync(ct);
                await File.WriteAllBytesAsync(destPath, data, ct);
                return (long)data.Length;
            }, ct);
        }

        // ════════════════════════ PHÂN TÍCH CHẤT LƯỢNG ════════════════════════

        public async Task<List<VideoQualityOption>> ParseHlsQualitiesAsync(string m3u8Url, Dictionary<string, string> headers)
        {
            var options = new List<VideoQualityOption>();
            try
            {
                using var req = CreateRequest(HttpMethod.Get, m3u8Url, headers);
                using var resp = await _httpClient.SendAsync(req);
                if (!resp.IsSuccessStatusCode) return options;

                string content = await resp.Content.ReadAsStringAsync();
                var baseUri = new Uri(m3u8Url);

                if (content.Contains("#EXT-X-STREAM-INF"))
                {
                    var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (!lines[i].StartsWith("#EXT-X-STREAM-INF")) continue;

                        string infoLine = lines[i];
                        string nextUrlLine = (i + 1 < lines.Length) ? lines[i + 1].Trim() : string.Empty;
                        if (string.IsNullOrEmpty(nextUrlLine) || nextUrlLine.StartsWith("#")) continue;

                        string resolution = "Tự động";
                        var resMatch = Regex.Match(infoLine, @"RESOLUTION=(\d+x\d+)");
                        if (resMatch.Success)
                        {
                            string[] dims = resMatch.Groups[1].Value.Split('x');
                            resolution = dims.Length == 2 ? $"{dims[1]}p ({resMatch.Groups[1].Value})" : resMatch.Groups[1].Value;
                        }

                        long bandwidth = 0;
                        var bwMatch = Regex.Match(infoLine, @"BANDWIDTH=(\d+)");
                        if (bwMatch.Success) long.TryParse(bwMatch.Groups[1].Value, out bandwidth);

                        string fullStreamUrl = new Uri(baseUri, nextUrlLine).ToString();
                        string estSizeMb = bandwidth > 0 ? $"~{(bandwidth / 8.0 / 1024 / 1024 * 60):F1} MB/phút" : "";

                        options.Add(new VideoQualityOption
                        {
                            Label = $"{resolution} {estSizeMb}".Trim(),
                            StreamUrl = fullStreamUrl,
                            Bandwidth = bandwidth
                        });
                    }
                }

                if (options.Count == 0)
                {
                    options.Add(new VideoQualityOption { Label = "Chất lượng gốc (HLS)", StreamUrl = m3u8Url });
                }
            }
            catch
            {
                options.Add(new VideoQualityOption { Label = "Mặc định", StreamUrl = m3u8Url });
            }

            return options.OrderByDescending(o => o.Bandwidth).ToList();
        }

        // ════════════════════════ ĐIỀU PHỐI ════════════════════════

        public async Task StartOrResumeDownloadAsync(
            DownloadTaskRecord task,
            IProgress<(double percentage, string statusText)> progress,
            CancellationToken ct)
        {
            Directory.CreateDirectory(task.TempDir);
            await _db.CreateTaskAsync(task);
            await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.DOWNLOADING);

            try
            {
                if (task.IsHls)
                    await ProcessHlsDownloadAsync(task, progress, ct);
                else
                    await ProcessDirectMp4DownloadAsync(task, progress, ct);
            }
            catch (OperationCanceledException)
            {
                await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.PAUSED);
                progress.Report((0, "Đã tạm dừng"));
            }
            catch (Exception ex)
            {
                await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.FAILED);
                progress.Report((0, $"Lỗi: {ex.Message}"));
            }
        }

        // ════════════════════════ HLS ════════════════════════

        // Nếu link là playlist chính (master), chọn biến thể có băng thông cao nhất rồi tải playlist con.
        private async Task<(string url, string text)> FetchMediaPlaylistAsync(
            string url, Dictionary<string, string> headers, CancellationToken ct)
        {
            for (int depth = 0; depth < 3; depth++)
            {
                string currentUrl = url;
                string text = await WithRetryAsync(async () =>
                {
                    using var req = CreateRequest(HttpMethod.Get, currentUrl, headers);
                    using var resp = await _httpClient.SendAsync(req, ct);
                    resp.EnsureSuccessStatusCode();
                    return await resp.Content.ReadAsStringAsync(ct);
                }, ct);

                if (!text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
                    return (url, text);

                var baseUri = new Uri(url);
                var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(l => l.Trim()).ToArray();

                string? best = null;
                long bestBw = -1;
                for (int i = 0; i < lines.Length; i++)
                {
                    if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)) continue;
                    if (i + 1 >= lines.Length || lines[i + 1].StartsWith("#")) continue;

                    long bw = 0;
                    var m = Regex.Match(lines[i], @"BANDWIDTH=(\d+)");
                    if (m.Success) long.TryParse(m.Groups[1].Value, out bw);

                    if (bw > bestBw)
                    {
                        bestBw = bw;
                        best = new Uri(baseUri, lines[i + 1]).ToString();
                    }
                }

                if (best == null) return (url, text);
                url = best;
            }

            throw new Exception("Playlist lồng nhau quá sâu, không xử lý được.");
        }

        // Viết playlist cục bộ: tải khoá AES, init map (fMP4) và từng mảnh về thư mục tạm.
        private async Task<(string localText, List<DownloadSegmentRecord> segments)> BuildLocalPlaylistAsync(
            DownloadTaskRecord task, string mediaUrl, string playlistText, CancellationToken ct)
        {
            var baseUri = new Uri(mediaUrl);
            var sb = new StringBuilder();
            var segments = new List<DownloadSegmentRecord>();

            var keyFiles = new Dictionary<string, string>();
            var mapFiles = new Dictionary<string, string>();
            var nextOffsetByUrl = new Dictionary<string, long>();
            int segIndex = 0, keyIndex = 0, mapIndex = 0;
            long? pendingLen = null;
            long? pendingOffset = null;
            int unsupportedKeyCount = 0;

            var lines = playlistText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (var raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("#EXT-X-KEY", StringComparison.Ordinal))
                {
                    var m = Regex.Match(line, "URI=\"([^\"]+)\"");
                    if (line.Contains("METHOD=AES-128") && m.Success)
                    {
                        string keyUrl = new Uri(baseUri, m.Groups[1].Value).ToString();
                        if (!keyFiles.TryGetValue(keyUrl, out var localKey))
                        {
                            localKey = Path.Combine(task.TempDir, $"key_{keyIndex++}.key");
                            await DownloadToFileAsync(keyUrl, task.Headers, localKey, null, ct);
                            keyFiles[keyUrl] = localKey;
                        }
                        line = line.Replace(m.Groups[1].Value, localKey.Replace('\\', '/'));
                    }
                    else if (!line.Contains("METHOD=NONE") && !line.Contains("METHOD=AES-128"))
                    {
                        unsupportedKeyCount++; // SAMPLE-AES... không giải mã được
                    }
                    sb.AppendLine(line);
                    continue;
                }

                if (line.StartsWith("#EXT-X-MAP", StringComparison.Ordinal))
                {
                    var m = Regex.Match(line, "URI=\"([^\"]+)\"");
                    if (m.Success)
                    {
                        string mapUrl = new Uri(baseUri, m.Groups[1].Value).ToString();
                        if (!mapFiles.TryGetValue(mapUrl, out var localMap))
                        {
                            localMap = Path.Combine(task.TempDir, $"init_{mapIndex++}.mp4");
                            await DownloadToFileAsync(mapUrl, task.Headers, localMap, null, ct);
                            mapFiles[mapUrl] = localMap;
                        }
                        line = line.Replace(m.Groups[1].Value, localMap.Replace('\\', '/'));
                    }
                    sb.AppendLine(line);
                    continue;
                }

                if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
                {
                    var parts = line.Substring("#EXT-X-BYTERANGE:".Length).Split('@');
                    if (long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var len))
                        pendingLen = len;
                    if (parts.Length > 1 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var off))
                        pendingOffset = off;
                    continue; // không giữ dòng này: mảnh đã được tách thành tệp riêng
                }

                if (line.StartsWith("#"))
                {
                    sb.AppendLine(line);
                    continue;
                }

                // Dòng là URL của một mảnh
                string segUrl = new Uri(baseUri, line).ToString();
                string segPath = Path.Combine(task.TempDir, $"seg_{segIndex:D5}{GetSegmentExtension(segUrl)}");

                var seg = new DownloadSegmentRecord
                {
                    TaskId = task.TaskId,
                    SegmentIndex = segIndex,
                    SegmentUrl = segUrl,
                    LocalFilePath = segPath,
                    IsCompleted = false
                };

                // Quy ước: EndByte > 0 nghĩa là mảnh cần tải theo khoảng byte [StartByte, EndByte].
                if (pendingLen.HasValue)
                {
                    long start;
                    if (pendingOffset.HasValue) start = pendingOffset.Value;
                    else start = nextOffsetByUrl.TryGetValue(segUrl, out var nx) ? nx : 0;

                    seg.StartByte = start;
                    seg.EndByte = start + pendingLen.Value - 1;
                    nextOffsetByUrl[segUrl] = start + pendingLen.Value;
                    pendingLen = null;
                    pendingOffset = null;
                }

                segments.Add(seg);
                sb.AppendLine(segPath.Replace('\\', '/'));
                segIndex++;
            }

            if (segments.Count == 0)
                throw new Exception("Playlist không có mảnh video nào.");

            if (unsupportedKeyCount > 0)
                throw new Exception("Video dùng kiểu mã hoá (SAMPLE-AES) chưa được hỗ trợ.");

            // Đánh dấu playlist là VOD đầy đủ, tránh ffmpeg coi là live và chỉ đọc vài mảnh cuối.
            if (!sb.ToString().Contains("#EXT-X-ENDLIST"))
                sb.AppendLine("#EXT-X-ENDLIST");

            return (sb.ToString(), segments);
        }

        private async Task ProcessHlsDownloadAsync(
            DownloadTaskRecord task,
            IProgress<(double percentage, string statusText)> progress,
            CancellationToken ct)
        {
            string localM3u8Path = Path.Combine(task.TempDir, "index_local.m3u8");
            var existingSegments = await _db.GetSegmentsByTaskAsync(task.TaskId);

            if (existingSegments.Count == 0)
            {
                var (mediaUrl, text) = await FetchMediaPlaylistAsync(task.Url, task.Headers, ct);
                var (localText, newSegments) = await BuildLocalPlaylistAsync(task, mediaUrl, text, ct);

                await File.WriteAllTextAsync(localM3u8Path, localText, ct);
                await _db.InsertSegmentsBatchAsync(newSegments);
                existingSegments = newSegments;
            }
            else
            {
                // Tiếp tục từ lần trước: playlist cũ có thể chưa có ENDLIST.
                EnsureEndList(localM3u8Path);
            }

            int totalSegments = existingSegments.Count;
            int completedCount = existingSegments.Count(s => s.IsCompleted && File.Exists(s.LocalFilePath));
            var pending = existingSegments.Where(s => !(s.IsCompleted && File.Exists(s.LocalFilePath))).ToList();

            using var semaphore = new SemaphoreSlim(MaxConcurrentThreads);

            var downloadTasks = pending.Select(async seg =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    RangeHeaderValue? range = seg.EndByte > 0
                        ? new RangeHeaderValue(seg.StartByte, seg.EndByte)
                        : null;

                    long bytes = await DownloadToFileAsync(seg.SegmentUrl, task.Headers, seg.LocalFilePath, range, ct);
                    await _db.UpdateSegmentProgressAsync(task.TaskId, seg.SegmentIndex, bytes, true);

                    int done = Interlocked.Increment(ref completedCount);
                    double pct = (double)done / totalSegments * 98.0;
                    progress.Report((pct, $"Đang tải HLS ({done}/{totalSegments} mảnh)..."));
                }
                finally
                {
                    semaphore.Release();
                }
            }).ToList();

            await Task.WhenAll(downloadTasks);

            foreach (var seg in existingSegments)
            {
                if (!File.Exists(seg.LocalFilePath) || new FileInfo(seg.LocalFilePath).Length == 0)
                    throw new IOException($"Thiếu mảnh video {seg.SegmentIndex} sau khi tải.");
            }

            await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.REMUXING);
            progress.Report((99, "Đang ghép luồng & chuẩn hóa thời lượng bằng FFmpeg..."));

            double expectedSeconds = SumExtInf(localM3u8Path);
            bool remuxOk = await _mediaProcessor.RemuxAndFixDurationAsync(
                localM3u8Path, task.OutputPath, task.TempDir, isHls: true, expectedSeconds: expectedSeconds);

            await FinishAsync(task, remuxOk, progress);
        }

        // ════════════════════════ MP4 TRỰC TIẾP ════════════════════════

        private async Task ProcessDirectMp4DownloadAsync(
            DownloadTaskRecord task,
            IProgress<(double percentage, string statusText)> progress,
            CancellationToken ct)
        {
            var segments = await _db.GetSegmentsByTaskAsync(task.TaskId);
            long totalFileSize;

            if (segments.Count == 0)
            {
                bool supportsRange = false;

                using var probeReq = CreateRequest(HttpMethod.Get, task.Url, task.Headers);
                probeReq.Headers.Range = new RangeHeaderValue(0, 0);

                using var probeResp = await _httpClient.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, ct);
                probeResp.EnsureSuccessStatusCode();

                string respType = probeResp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (respType.Contains("text/html") || respType.Contains("application/json"))
                    throw new Exception("Link video đã hết hạn hoặc bị chặn. Hãy tải lại trang web và bắt lại link.");

                if (probeResp.StatusCode == HttpStatusCode.PartialContent)
                {
                    // Với 206, Content-Length chỉ là 1 byte; tổng dung lượng nằm trong Content-Range.
                    totalFileSize = probeResp.Content.Headers.ContentRange?.Length ?? 0;
                    supportsRange = totalFileSize > 2 * 1024 * 1024;
                }
                else
                {
                    totalFileSize = probeResp.Content.Headers.ContentLength ?? 0;
                }

                int partCount = supportsRange ? 4 : 1;
                long partSize = totalFileSize > 0 ? totalFileSize / partCount : 0;

                var newSegments = new List<DownloadSegmentRecord>();
                for (int i = 0; i < partCount; i++)
                {
                    long start = i * partSize;
                    long end = (i == partCount - 1) ? totalFileSize - 1 : start + partSize - 1;

                    newSegments.Add(new DownloadSegmentRecord
                    {
                        TaskId = task.TaskId,
                        SegmentIndex = i,
                        SegmentUrl = task.Url,
                        LocalFilePath = Path.Combine(task.TempDir, $"part_{i}.tmp"),
                        StartByte = start,
                        EndByte = end,
                        DownloadedBytes = 0,
                        IsCompleted = false
                    });
                }

                await _db.InsertSegmentsBatchAsync(newSegments);
                segments = newSegments;
            }
            else
            {
                totalFileSize = segments.Max(s => s.EndByte) + 1;
            }

            bool isMultiPart = segments.Count > 1;
            long totalDownloaded = segments.Sum(s => File.Exists(s.LocalFilePath) ? new FileInfo(s.LocalFilePath).Length : 0L);
            using var semaphore = new SemaphoreSlim(4);

            // Tải một phần. Nếu lỗi giữa chừng, lần thử lại sẽ tiếp tục từ byte đã có trên đĩa.
            async Task<bool> DownloadPartAsync(DownloadSegmentRecord seg)
            {
                bool knownSize = seg.EndByte >= 0;
                long expected = knownSize ? seg.EndByte - seg.StartByte + 1 : 0;
                long existingLen = File.Exists(seg.LocalFilePath) ? new FileInfo(seg.LocalFilePath).Length : 0;

                // Phần đã đủ: không tải lại, không nối thêm (bản cũ làm phình file -> hỏng video).
                if (knownSize && existingLen == expected)
                {
                    await _db.UpdateSegmentProgressAsync(task.TaskId, seg.SegmentIndex, existingLen, true);
                    return true;
                }

                // File thừa, hoặc không biết kích thước nên không thể tiếp tục theo byte -> tải lại từ đầu.
                if ((knownSize && existingLen > expected) || (!knownSize && existingLen > 0))
                {
                    File.Delete(seg.LocalFilePath);
                    Interlocked.Add(ref totalDownloaded, -existingLen);
                    existingLen = 0;
                }

                bool wantRange = knownSize && (isMultiPart || existingLen > 0);
                bool append = existingLen > 0;

                using var req = CreateRequest(HttpMethod.Get, seg.SegmentUrl, task.Headers);
                if (wantRange)
                    req.Headers.Range = new RangeHeaderValue(seg.StartByte + existingLen, seg.EndByte);

                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();

                string mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (mediaType.Contains("text/html") || mediaType.Contains("application/json"))
                    throw new Exception("Link video hết hạn giữa chừng (máy chủ trả về trang lỗi).");

                if (wantRange && resp.StatusCode != HttpStatusCode.PartialContent)
                {
                    if (isMultiPart)
                        throw new Exception("Máy chủ từ chối chia mảnh tải song song (trả về 200 OK thay vì 206).");

                    // Một luồng, máy chủ bỏ qua Range -> tải lại toàn bộ.
                    Interlocked.Add(ref totalDownloaded, -existingLen);
                    existingLen = 0;
                    append = false;
                }

                long segDownloaded = existingLen;

                using (var netStream = await resp.Content.ReadAsStreamAsync(ct))
                using (var fileStream = new FileStream(
                    seg.LocalFilePath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] buffer = new byte[65536];
                    int n;
                    while ((n = await netStream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                    {
                        await fileStream.WriteAsync(buffer, 0, n, ct);
                        segDownloaded += n;
                        long currentTotal = Interlocked.Add(ref totalDownloaded, n);

                        if (totalFileSize > 0)
                        {
                            double pct = (double)currentTotal / totalFileSize * 100.0;
                            progress.Report((Math.Min(98, pct), $"Đang tải ({pct:F1}%)..."));
                        }
                    }
                }

                // Kết nối đứt giữa chừng mà không báo lỗi -> ném IOException để lần thử lại tiếp tục từ đây.
                if (knownSize && segDownloaded != expected)
                    throw new IOException($"Phần {seg.SegmentIndex} thiếu dữ liệu ({segDownloaded}/{expected} byte).");

                await _db.UpdateSegmentProgressAsync(task.TaskId, seg.SegmentIndex, segDownloaded, true);
                return true;
            }

            var partTasks = segments.Select(async seg =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    await WithRetryAsync(() => DownloadPartAsync(seg), ct);
                }
                finally
                {
                    semaphore.Release();
                }
            }).ToList();

            await Task.WhenAll(partTasks);

            // Kiểm tra từng phần trước khi ghép
            foreach (var seg in segments)
            {
                if (seg.EndByte < 0) continue;
                long expected = seg.EndByte - seg.StartByte + 1;
                long actual = File.Exists(seg.LocalFilePath) ? new FileInfo(seg.LocalFilePath).Length : -1;
                if (actual != expected)
                    throw new IOException($"Phần {seg.SegmentIndex} không đủ dung lượng ({actual}/{expected} byte).");
            }

            string mergedRawMp4 = Path.Combine(task.TempDir, "merged_raw.mp4");
            using (var outputStream = new FileStream(mergedRawMp4, FileMode.Create, FileAccess.Write))
            {
                foreach (var seg in segments.OrderBy(s => s.SegmentIndex))
                {
                    using var partStream = new FileStream(seg.LocalFilePath, FileMode.Open, FileAccess.Read);
                    await partStream.CopyToAsync(outputStream, ct);
                }
            }

            if (totalFileSize > 0 && new FileInfo(mergedRawMp4).Length != totalFileSize)
                throw new IOException("Tệp sau khi ghép không khớp dung lượng gốc.");

            await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.REMUXING);
            progress.Report((99, "Đang chuẩn hóa mốc thời gian bằng FFmpeg..."));

            bool remuxOk = await _mediaProcessor.RemuxAndFixDurationAsync(
                mergedRawMp4, task.OutputPath, task.TempDir, isHls: false);

            await FinishAsync(task, remuxOk, progress);
        }

        // ════════════════════════ KẾT THÚC ════════════════════════

        private async Task FinishAsync(
            DownloadTaskRecord task,
            bool ok,
            IProgress<(double percentage, string statusText)> progress)
        {
            if (ok)
            {
                await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.COMPLETED);
                progress.Report((100, "Hoàn tất 100%"));
            }
            else
            {
                await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.FAILED);
                progress.Report((0, "Lỗi ghép video (xem ffmpeg_errors.log trong AppData\\Local\\BN_Browse)"));
            }
        }
    }
}
