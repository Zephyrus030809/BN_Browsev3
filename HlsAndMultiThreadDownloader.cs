#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using System.Xml.Linq;

namespace LocalMediaBrowser
{
    public class VideoQualityOption
    {
        public string Label { get; set; } = "Mặc định (Gốc)";
        public string StreamUrl { get; set; } = string.Empty;
        public string? AudioStreamUrl { get; set; }
        public int Height { get; set; }
        public long Bandwidth { get; set; }
    }

    public class HlsAndMultiThreadDownloader
    {
        private readonly DatabaseManager _db;
        private readonly MediaProcessor _mediaProcessor;
        private readonly HttpClient _httpClient;
        private const int MaxConcurrentThreads = 8;
        private const int MaxRetries = 3;

        private static readonly HashSet<string> SkippedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Range", "Host", "Content-Length", "Accept-Encoding", "Connection", "Transfer-Encoding", "Expect"
        };

        private static readonly Regex YtDlpProgressRegex = new(
            @"\[download\]\s+(?<pct>\d+(?:\.\d+)?)%(?:\s+of\s+~?(?<size>\S+))?(?:\s+at\s+(?<speed>\S+))?",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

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

        public string ResolveYtDlpPath()
        {
            string bundled = Path.Combine(_mediaProcessor.ToolsDirectory, "yt-dlp.exe");
            if (File.Exists(bundled)) return bundled;

            string localAppData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BN_Browse", "Tools", "yt-dlp.exe");
            return localAppData;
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
            if (!File.Exists(localPlaylistPath)) return;
            string text = File.ReadAllText(localPlaylistPath);
            if (!text.Contains("#EXT-X-ENDLIST"))
                File.AppendAllText(localPlaylistPath, "#EXT-X-ENDLIST" + Environment.NewLine);
        }

        private static double SumExtInf(string localPlaylistPath)
        {
            if (!File.Exists(localPlaylistPath)) return 0;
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

        // ════════════════════════ PHÂN TÍCH MASTER M3U8 & MPEG-DASH MPD ════════════════════════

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
                var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                   .Select(l => l.Trim()).ToArray();

                // Gom các nhóm âm thanh rời (#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="...",URI="...")
                var audioByGroup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines)
                {
                    if (!line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase) ||
                        !line.Contains("TYPE=AUDIO", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var grpMatch = Regex.Match(line, "GROUP-ID=\"([^\"]+)\"", RegexOptions.IgnoreCase);
                    var uriMatch = Regex.Match(line, "URI=\"([^\"]+)\"", RegexOptions.IgnoreCase);
                    if (!grpMatch.Success || !uriMatch.Success) continue;

                    string grp = grpMatch.Groups[1].Value;
                    string fullAudioUrl = new Uri(baseUri, uriMatch.Groups[1].Value).ToString();
                    if (!audioByGroup.ContainsKey(grp) || line.Contains("DEFAULT=YES", StringComparison.OrdinalIgnoreCase))
                        audioByGroup[grp] = fullAudioUrl;
                }

                if (content.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                {
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase)) continue;

                        string infoLine = lines[i];
                        string nextUrlLine = (i + 1 < lines.Length) ? lines[i + 1] : string.Empty;
                        if (string.IsNullOrEmpty(nextUrlLine) || nextUrlLine.StartsWith("#")) continue;

                        string resolution = "Tự động";
                        int height = 0;
                        var resMatch = Regex.Match(infoLine, @"RESOLUTION=(\d+)x(\d+)", RegexOptions.IgnoreCase);
                        if (resMatch.Success)
                        {
                            int w = int.TryParse(resMatch.Groups[1].Value, out var wv) ? wv : 0;
                            height = int.TryParse(resMatch.Groups[2].Value, out var hv) ? hv : 0;
                            int labelP = height > 0 ? Math.Min(w > 0 ? w : height, height) : 0;
                            if (height >= w && w > 0) labelP = w; // video dọc (Shorts/Reels 1080x1920 -> 1080p)
                            else labelP = height;
                            resolution = $"{labelP}p ({w}x{height})";
                            height = labelP;
                        }

                        long bandwidth = 0;
                        var bwMatch = Regex.Match(infoLine, @"BANDWIDTH=(\d+)", RegexOptions.IgnoreCase);
                        if (bwMatch.Success) long.TryParse(bwMatch.Groups[1].Value, out bandwidth);

                        string? audioUrl = null;
                        var audMatch = Regex.Match(infoLine, "AUDIO=\"([^\"]+)\"", RegexOptions.IgnoreCase);
                        if (audMatch.Success && audioByGroup.TryGetValue(audMatch.Groups[1].Value, out var mappedAudio))
                            audioUrl = mappedAudio;

                        string fullStreamUrl = new Uri(baseUri, nextUrlLine).ToString();
                        string estSizeMb = bandwidth > 0 ? $"~{(bandwidth / 8.0 / 1024 / 1024 * 60):F1} MB/phút" : "";

                        options.Add(new VideoQualityOption
                        {
                            Label = $"{resolution} {estSizeMb}".Trim(),
                            StreamUrl = fullStreamUrl,
                            AudioStreamUrl = audioUrl,
                            Height = height,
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

            return options
                .GroupBy(o => $"{o.Height}|{o.StreamUrl}")
                .Select(g => g.OrderByDescending(x => x.Bandwidth).First())
                .OrderByDescending(o => o.Height)
                .ThenByDescending(o => o.Bandwidth)
                .ToList();
        }

        /// <summary>Phân tích MPEG-DASH (.mpd) để trích xuất danh sách độ phân giải &amp; băng thông từ các thẻ Representation.</summary>
        public async Task<List<VideoQualityOption>> ParseMpdQualitiesAsync(string mpdUrl, Dictionary<string, string> headers)
        {
            var options = new List<VideoQualityOption>();
            try
            {
                using var req = CreateRequest(HttpMethod.Get, mpdUrl, headers);
                using var resp = await _httpClient.SendAsync(req);
                if (!resp.IsSuccessStatusCode) return options;

                string xmlText = await resp.Content.ReadAsStringAsync();
                var doc = XDocument.Parse(xmlText);

                foreach (var rep in doc.Descendants().Where(e => e.Name.LocalName.Equals("Representation", StringComparison.OrdinalIgnoreCase)))
                {
                    var adapt = rep.Ancestors().FirstOrDefault(a => a.Name.LocalName.Equals("AdaptationSet", StringComparison.OrdinalIgnoreCase));
                    string mime = (string?)rep.Attribute("mimeType") ?? (string?)adapt?.Attribute("mimeType") ?? string.Empty;
                    string contentType = (string?)adapt?.Attribute("contentType") ?? string.Empty;

                    int width = int.TryParse((string?)rep.Attribute("width") ?? (string?)adapt?.Attribute("width"), out var w) ? w : 0;
                    int height = int.TryParse((string?)rep.Attribute("height") ?? (string?)adapt?.Attribute("height"), out var h) ? h : 0;
                    long bw = long.TryParse((string?)rep.Attribute("bandwidth"), out var b) ? b : 0;

                    bool isVideo = mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                                   contentType.Equals("video", StringComparison.OrdinalIgnoreCase) ||
                                   height > 0;
                    if (!isVideo || height <= 0) continue;

                    int normP = (width > 0 && height > width) ? width : height;
                    string estSizeMb = bw > 0 ? $"~{(bw / 8.0 / 1024 / 1024 * 60):F1} MB/phút" : "";

                    options.Add(new VideoQualityOption
                    {
                        Label = $"{normP}p ({width}x{height}) {estSizeMb}".Trim(),
                        StreamUrl = mpdUrl,
                        Height = normP,
                        Bandwidth = bw
                    });
                }
            }
            catch { }

            if (options.Count == 0)
            {
                options.Add(new VideoQualityOption { Label = "DASH • Tự động ghép luồng tối ưu", StreamUrl = mpdUrl });
                return options;
            }

            return options
                .GroupBy(o => o.Height)
                .Select(g => g.OrderByDescending(x => x.Bandwidth).First())
                .OrderByDescending(o => o.Height)
                .ToList();
        }

        // ════════════════════════ ĐIỀU PHỐI 3 TẦNG TẢI XUỐNG ════════════════════════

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
                if (task.UseYtDlp || task.IsMpd)
                {
                    await ProcessYtDlpDownloadAsync(task, progress, ct);
                }
                else if (task.IsHls)
                {
                    await ProcessHlsDownloadAsync(task, progress, ct);
                }
                else
                {
                    await ProcessDirectMp4DownloadAsync(task, progress, ct);
                }
            }
            catch (OperationCanceledException)
            {
                await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.PAUSED);
                progress.Report((0, "Đã tạm dừng"));
                throw;
            }
            catch (Exception ex)
            {
                await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.FAILED);
                progress.Report((0, $"Lỗi: {ex.Message}"));
                throw;
            }
            finally
            {
                // Luôn xoá tệp cookie tạm trên đĩa sau khi phiên yt-dlp kết thúc hoặc tạm dừng
                if (!string.IsNullOrEmpty(task.CookiesFilePath) && File.Exists(task.CookiesFilePath))
                {
                    try { File.Delete(task.CookiesFilePath); } catch { }
                }
            }
        }

        // ════════════════════════ TẦNG (C): YT-DLP + COOKIE + FFMPEG MUXING ════════════════════════

        private async Task<string> EnsureYtDlpBinaryAsync(IProgress<(double percentage, string statusText)> progress, CancellationToken ct)
        {
            string path = ResolveYtDlpPath();
            if (File.Exists(path)) return path;

            progress.Report((1, "Đang tải công cụ yt-dlp.exe lần đầu..."));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";

            using var resp = await _httpClient.GetAsync(
                "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe",
                HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await resp.Content.CopyToAsync(fs, ct);
            }

            File.Move(tmp, path, overwrite: true);
            return path;
        }

        private static string BuildYtDlpFormatArguments(DownloadQualitySelection q)
        {
            switch (q.Tier)
            {
                case DownloadQualityTier.HighVideo:
                {
                    int maxH = q.MaxHeight > 0 ? q.MaxHeight : 2160;
                    // Ưu tiên ghép luồng video độ phân giải cao (1080p/2K/4K) + luồng âm thanh tốt nhất qua FFmpeg
                    string fmt = $"bestvideo[height<={maxH}]+bestaudio/best[height<={maxH}]/bestvideo+bestaudio/best";
                    return $"-f \"{fmt}\" --merge-output-format mp4";
                }

                case DownloadQualityTier.LowVideo:
                {
                    int maxH = q.MaxHeight > 0 ? q.MaxHeight : 720;
                    string fmt = $"bestvideo[height<={maxH}][ext=mp4]+bestaudio[ext=m4a]/bestvideo[height<={maxH}]+bestaudio/best[height<={maxH}]/worstvideo+bestaudio/worst";
                    return $"-f \"{fmt}\" --merge-output-format mp4";
                }

                case DownloadQualityTier.HighAudio:
                {
                    string af = string.Equals(q.AudioFormat, "m4a", StringComparison.OrdinalIgnoreCase) ? "m4a" : "mp3";
                    int br = q.AudioBitrateKbps > 0 ? q.AudioBitrateKbps : (af == "m4a" ? 256 : 320);
                    return $"-f \"bestaudio/best\" -x --audio-format {af} --audio-quality {br}K";
                }

                case DownloadQualityTier.LowAudio:
                {
                    string af = string.Equals(q.AudioFormat, "m4a", StringComparison.OrdinalIgnoreCase) ? "m4a" : "mp3";
                    int br = q.AudioBitrateKbps > 0 ? q.AudioBitrateKbps : (af == "m4a" ? 64 : 128);
                    return $"-f \"worstaudio[abr>=48]/bestaudio/best\" -x --audio-format {af} --audio-quality {br}K";
                }

                default:
                    return "-f \"bestvideo+bestaudio/best\" --merge-output-format mp4";
            }
        }

        private async Task ProcessYtDlpDownloadAsync(
            DownloadTaskRecord task,
            IProgress<(double percentage, string statusText)> progress,
            CancellationToken ct)
        {
            string ytDlpPath = await EnsureYtDlpBinaryAsync(progress, ct);
            if (!File.Exists(_mediaProcessor.FfmpegPath))
                throw new FileNotFoundException($"Không tìm thấy ffmpeg.exe tại: {_mediaProcessor.FfmpegPath}");

            Directory.CreateDirectory(task.TempDir);
            string outTemplate = Path.Combine(task.TempDir, "ytdlp_media.%(ext)s");
            string formatArgs = BuildYtDlpFormatArguments(task.Quality);

            var argBuilder = new StringBuilder();
            argBuilder.Append("--no-playlist --newline --continue --concurrent-fragments 6 --no-warnings ");
            argBuilder.Append($"--ffmpeg-location \"{_mediaProcessor.ToolsDirectory}\" ");
            argBuilder.Append(formatArgs).Append(' ');

            if (!string.IsNullOrEmpty(task.CookiesFilePath) && File.Exists(task.CookiesFilePath))
                argBuilder.Append($"--cookies \"{task.CookiesFilePath}\" ");

            if (task.Headers.TryGetValue("User-Agent", out var ua) && !string.IsNullOrWhiteSpace(ua))
                argBuilder.Append($"--user-agent \"{ua.Replace("\"", "")}\" ");

            if (task.Headers.TryGetValue("Referer", out var referer) && !string.IsNullOrWhiteSpace(referer))
                argBuilder.Append($"--referer \"{referer.Replace("\"", "")}\" ");

            argBuilder.Append($"-o \"{outTemplate}\" ");
            argBuilder.Append($"\"{task.Url}\"");

            progress.Report((2, "Đang phân tích luồng video bằng yt-dlp..."));

            var psi = new ProcessStartInfo
            {
                FileName = ytDlpPath,
                Arguments = argBuilder.ToString(),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var proc = new Process { StartInfo = psi };
            var stderrLines = new List<string>();
            int streamStage = 0;

            proc.Start();

            using var cancelReg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            var stdoutTask = Task.Run(async () =>
            {
                string? line;
                while ((line = await proc.StandardOutput.ReadLineAsync()) != null)
                {
                    if (line.Contains("[Destination]", StringComparison.OrdinalIgnoreCase))
                    {
                        streamStage++;
                    }
                    else if (line.StartsWith("[Merger]", StringComparison.OrdinalIgnoreCase) ||
                             line.StartsWith("[ExtractAudio]", StringComparison.OrdinalIgnoreCase) ||
                             line.StartsWith("[Fixup", StringComparison.OrdinalIgnoreCase))
                    {
                        progress.Report((98.5, task.Quality.IsAudioOnly
                            ? "Đang trích xuất âm thanh bằng FFmpeg..."
                            : "Đang ghép luồng Video + Audio bằng FFmpeg..."));
                        continue;
                    }

                    var m = YtDlpProgressRegex.Match(line);
                    if (m.Success && double.TryParse(m.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                    {
                        string speed = m.Groups["speed"].Success ? $" • {m.Groups["speed"].Value}" : string.Empty;
                        double overall = task.Quality.IsAudioOnly
                            ? pct * 0.96
                            : (streamStage <= 1 ? pct * 0.82 : 82.0 + pct * 0.16);
                        string stageLabel = !task.Quality.IsAudioOnly && streamStage >= 2 ? "Tải luồng Audio" : "Đang tải";
                        progress.Report((Math.Clamp(overall, 1, 98), $"{stageLabel} {pct:F1}%{speed}"));
                    }
                }
            }, CancellationToken.None);

            var stderrTask = Task.Run(async () =>
            {
                string? errLine;
                while ((errLine = await proc.StandardError.ReadLineAsync()) != null)
                {
                    if (!string.IsNullOrWhiteSpace(errLine))
                    {
                        lock (stderrLines)
                        {
                            stderrLines.Add(errLine);
                            if (stderrLines.Count > 12) stderrLines.RemoveAt(0);
                        }
                    }
                }
            }, CancellationToken.None);

            await proc.WaitForExitAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask);
            ct.ThrowIfCancellationRequested();

            if (proc.ExitCode != 0)
            {
                string errMsg;
                lock (stderrLines) errMsg = string.Join(" | ", stderrLines);
                MediaProcessor.Log($"[yt-dlp lỗi] URL={task.Url} | {errMsg}");
                throw new Exception(string.IsNullOrWhiteSpace(errMsg) ? "yt-dlp không tải được video này." : errMsg);
            }

            // Tìm tệp đầu ra hoàn chỉnh (bỏ qua .part, .ytdl, cookies.txt)
            var producedFile = Directory.EnumerateFiles(task.TempDir, "ytdlp_media.*")
                .Where(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                            !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) &&
                            !f.EndsWith(".temp", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => new FileInfo(f).Length)
                .FirstOrDefault();

            if (producedFile == null || new FileInfo(producedFile).Length == 0)
                throw new IOException("Không tìm thấy tệp đầu ra sau khi yt-dlp xử lý.");

            string finalOutPath = task.OutputPath;
            string actualExt = Path.GetExtension(producedFile);
            if (!string.IsNullOrEmpty(actualExt) &&
                !string.Equals(Path.GetExtension(finalOutPath), actualExt, StringComparison.OrdinalIgnoreCase))
            {
                finalOutPath = Path.ChangeExtension(finalOutPath, actualExt);
                task.OutputPath = finalOutPath;
            }

            string? outDir = Path.GetDirectoryName(finalOutPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            if (File.Exists(finalOutPath)) File.Delete(finalOutPath);
            File.Move(producedFile, finalOutPath);

            try { Directory.Delete(task.TempDir, recursive: true); } catch { }
            await FinishAsync(task, true, progress);
        }

        // ════════════════════════ TẦNG (B): HLS ĐA LUỒNG + GHÉP AUDIO RỜI ════════════════════════

        private async Task<(string url, string text)> FetchMediaPlaylistAsync(
            string url, Dictionary<string, string> headers, int preferredMaxHeight, CancellationToken ct)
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

                var candidates = new List<(string streamUrl, int height, long bw)>();
                for (int i = 0; i < lines.Length; i++)
                {
                    if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)) continue;
                    if (i + 1 >= lines.Length || lines[i + 1].StartsWith("#")) continue;

                    long bw = 0;
                    var m = Regex.Match(lines[i], @"BANDWIDTH=(\d+)");
                    if (m.Success) long.TryParse(m.Groups[1].Value, out bw);

                    int h = 0;
                    var rm = Regex.Match(lines[i], @"RESOLUTION=(\d+)x(\d+)");
                    if (rm.Success)
                    {
                        int wv = int.TryParse(rm.Groups[1].Value, out var x) ? x : 0;
                        int hv = int.TryParse(rm.Groups[2].Value, out var y) ? y : 0;
                        h = (wv > 0 && hv > wv) ? wv : hv;
                    }

                    candidates.Add((new Uri(baseUri, lines[i + 1]).ToString(), h, bw));
                }

                if (candidates.Count == 0) return (url, text);

                string chosen;
                if (preferredMaxHeight > 0)
                {
                    var underCap = candidates.Where(c => c.height == 0 || c.height <= preferredMaxHeight)
                                             .OrderByDescending(c => c.height)
                                             .ThenByDescending(c => c.bw)
                                             .FirstOrDefault();
                    chosen = underCap.streamUrl ?? candidates.OrderBy(c => c.height).ThenBy(c => c.bw).First().streamUrl;
                }
                else
                {
                    chosen = candidates.OrderByDescending(c => c.bw).First().streamUrl;
                }

                url = chosen;
            }

            throw new Exception("Playlist lồng nhau quá sâu, không xử lý được.");
        }

        private async Task<(string localText, List<DownloadSegmentRecord> segments)> BuildLocalPlaylistAsync(
            DownloadTaskRecord task, string mediaUrl, string playlistText, string prefix, CancellationToken ct)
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
                            localKey = Path.Combine(task.TempDir, $"{prefix}key_{keyIndex++}.key");
                            await DownloadToFileAsync(keyUrl, task.Headers, localKey, null, ct);
                            keyFiles[keyUrl] = localKey;
                        }
                        line = line.Replace(m.Groups[1].Value, localKey.Replace('\\', '/'));
                    }
                    else if (!line.Contains("METHOD=NONE") && !line.Contains("METHOD=AES-128"))
                    {
                        unsupportedKeyCount++;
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
                            localMap = Path.Combine(task.TempDir, $"{prefix}init_{mapIndex++}.mp4");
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
                    continue;
                }

                if (line.StartsWith("#"))
                {
                    sb.AppendLine(line);
                    continue;
                }

                string segUrl = new Uri(baseUri, line).ToString();
                string segPath = Path.Combine(task.TempDir, $"{prefix}seg_{segIndex:D5}{GetSegmentExtension(segUrl)}");

                var seg = new DownloadSegmentRecord
                {
                    TaskId = task.TaskId,
                    SegmentIndex = segIndex,
                    SegmentUrl = segUrl,
                    LocalFilePath = segPath,
                    IsCompleted = false
                };

                if (pendingLen.HasValue)
                {
                    long start = pendingOffset ?? (nextOffsetByUrl.TryGetValue(segUrl, out var nx) ? nx : 0);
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
                throw new Exception("Playlist không có mảnh media nào.");

            if (unsupportedKeyCount > 0)
                throw new Exception("Video dùng kiểu mã hoá (SAMPLE-AES) chưa được hỗ trợ.");

            if (!sb.ToString().Contains("#EXT-X-ENDLIST"))
                sb.AppendLine("#EXT-X-ENDLIST");

            return (sb.ToString(), segments);
        }

        private async Task DownloadHlsSegmentListAsync(
            DownloadTaskRecord task,
            List<DownloadSegmentRecord> segments,
            bool persistProgressInDb,
            IProgress<(double percentage, string statusText)> progress,
            double pctStart,
            double pctSpan,
            string label,
            CancellationToken ct)
        {
            int totalSegments = segments.Count;
            int completedCount = segments.Count(s => s.IsCompleted && File.Exists(s.LocalFilePath));
            var pending = segments.Where(s => !(s.IsCompleted && File.Exists(s.LocalFilePath))).ToList();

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
                    if (persistProgressInDb)
                        await _db.UpdateSegmentProgressAsync(task.TaskId, seg.SegmentIndex, bytes, true);

                    int done = Interlocked.Increment(ref completedCount);
                    double pct = pctStart + (double)done / totalSegments * pctSpan;
                    progress.Report((pct, $"{label} ({done}/{totalSegments} mảnh)..."));
                }
                finally
                {
                    semaphore.Release();
                }
            }).ToList();

            await Task.WhenAll(downloadTasks);

            foreach (var seg in segments)
            {
                if (!File.Exists(seg.LocalFilePath) || new FileInfo(seg.LocalFilePath).Length == 0)
                    throw new IOException($"Thiếu mảnh media {seg.SegmentIndex} sau khi tải.");
            }
        }

        private async Task ProcessHlsDownloadAsync(
            DownloadTaskRecord task,
            IProgress<(double percentage, string statusText)> progress,
            CancellationToken ct)
        {
            // Nếu chỉ cần tải âm thanh và luồng HLS có sẵn kênh âm thanh rời -> chỉ tải luồng âm thanh để cực nhanh!
            bool audioOnlyWithSeparateTrack = task.Quality.IsAudioOnly && !string.IsNullOrEmpty(task.SecondaryAudioUrl);
            string primaryPlaylistUrl = audioOnlyWithSeparateTrack ? task.SecondaryAudioUrl! : task.Url;
            int maxHeight = task.Quality.IsAudioOnly ? 360 : task.Quality.MaxHeight;

            string localM3u8Path = Path.Combine(task.TempDir, "index_local.m3u8");
            var existingSegments = await _db.GetSegmentsByTaskAsync(task.TaskId);

            if (existingSegments.Count == 0)
            {
                var (mediaUrl, text) = await FetchMediaPlaylistAsync(primaryPlaylistUrl, task.Headers, maxHeight, ct);
                var (localText, newSegments) = await BuildLocalPlaylistAsync(task, mediaUrl, text, prefix: "", ct);

                await File.WriteAllTextAsync(localM3u8Path, localText, ct);
                await _db.InsertSegmentsBatchAsync(newSegments);
                existingSegments = newSegments;
            }
            else
            {
                EnsureEndList(localM3u8Path);
            }

            bool hasSeparateAudioToMux = !task.Quality.IsAudioOnly && !string.IsNullOrEmpty(task.SecondaryAudioUrl);
            double videoSpan = hasSeparateAudioToMux ? 78.0 : 97.0;

            await DownloadHlsSegmentListAsync(
                task, existingSegments, persistProgressInDb: true,
                progress, pctStart: 0, pctSpan: videoSpan,
                label: task.Quality.IsAudioOnly ? "Đang tải âm thanh HLS" : "Đang tải HLS", ct);

            string? localAudioM3u8Path = null;
            if (hasSeparateAudioToMux)
            {
                localAudioM3u8Path = Path.Combine(task.TempDir, "audio_local.m3u8");
                var (audioMediaUrl, audioText) = await FetchMediaPlaylistAsync(task.SecondaryAudioUrl!, task.Headers, 0, ct);
                var (localAudioText, audioSegments) = await BuildLocalPlaylistAsync(task, audioMediaUrl, audioText, prefix: "aud_", ct);
                await File.WriteAllTextAsync(localAudioM3u8Path, localAudioText, ct);

                await DownloadHlsSegmentListAsync(
                    task, audioSegments, persistProgressInDb: false,
                    progress, pctStart: 78.0, pctSpan: 19.0,
                    label: "Đang tải luồng Audio HLS", ct);
            }

            await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.REMUXING);

            bool ok;
            if (task.Quality.IsAudioOnly)
            {
                progress.Report((98.5, $"Đang trích xuất {task.Quality.AudioFormat.ToUpperInvariant()} {task.Quality.AudioBitrateKbps}kbps..."));
                ok = await _mediaProcessor.ExtractAudioAsync(
                    localM3u8Path, task.OutputPath, task.Quality.AudioFormat, task.Quality.AudioBitrateKbps,
                    task.TempDir, isHls: true, ct: ct);
            }
            else if (localAudioM3u8Path != null)
            {
                progress.Report((98.5, "Đang ghép luồng Video + Audio bằng FFmpeg..."));
                double expectedSeconds = SumExtInf(localM3u8Path);
                ok = await _mediaProcessor.MuxVideoAndAudioAsync(
                    localM3u8Path, localAudioM3u8Path, task.OutputPath, task.TempDir,
                    isHls: true, expectedSeconds: expectedSeconds);
            }
            else
            {
                progress.Report((98.5, "Đang ghép luồng & chuẩn hóa thời lượng bằng FFmpeg..."));
                double expectedSeconds = SumExtInf(localM3u8Path);
                ok = await _mediaProcessor.RemuxAndFixDurationAsync(
                    localM3u8Path, task.OutputPath, task.TempDir, isHls: true, expectedSeconds: expectedSeconds);
            }

            await FinishAsync(task, ok, progress);
        }

        // ════════════════════════ TẦNG (A/B): MP4 TRỰC TIẾP ĐA LUỒNG ════════════════════════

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

            async Task<bool> DownloadPartAsync(DownloadSegmentRecord seg)
            {
                bool knownSize = seg.EndByte >= 0;
                long expected = knownSize ? seg.EndByte - seg.StartByte + 1 : 0;
                long existingLen = File.Exists(seg.LocalFilePath) ? new FileInfo(seg.LocalFilePath).Length : 0;

                if (knownSize && existingLen == expected)
                {
                    await _db.UpdateSegmentProgressAsync(task.TaskId, seg.SegmentIndex, existingLen, true);
                    return true;
                }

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

            bool ok;
            if (task.Quality.IsAudioOnly)
            {
                progress.Report((98.5, $"Đang trích xuất {task.Quality.AudioFormat.ToUpperInvariant()} {task.Quality.AudioBitrateKbps}kbps..."));
                ok = await _mediaProcessor.ExtractAudioAsync(
                    mergedRawMp4, task.OutputPath, task.Quality.AudioFormat, task.Quality.AudioBitrateKbps,
                    task.TempDir, isHls: false, ct: ct);
            }
            else
            {
                progress.Report((99, "Đang chuẩn hóa mốc thời gian bằng FFmpeg..."));
                ok = await _mediaProcessor.RemuxAndFixDurationAsync(
                    mergedRawMp4, task.OutputPath, task.TempDir, isHls: false);
            }

            await FinishAsync(task, ok, progress);
        }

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
                progress.Report((0, "Lỗi xử lý media (xem ffmpeg_errors.log trong AppData\\Local\\BN_Browse)"));
            }
        }
    }
}
