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
using LocalMediaBrowser.Core.Configuration;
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

    public sealed class YtDlpDownloadException : Exception
    {
        public string ShortLabel { get; }
        public string FullErrorLog { get; }
        public bool SuggestsUpdate { get; }
        public bool IsUnsupportedUrl { get; }

        public YtDlpDownloadException(
            string shortLabel,
            string fullErrorLog,
            bool suggestsUpdate = true,
            bool isUnsupportedUrl = false)
            : base(shortLabel)
        {
            ShortLabel = shortLabel;
            FullErrorLog = fullErrorLog;
            SuggestsUpdate = suggestsUpdate;
            IsUnsupportedUrl = isUnsupportedUrl;
        }
    }

    public class HlsAndMultiThreadDownloader
    {
        private readonly DatabaseManager _db;
        private readonly MediaProcessor _mediaProcessor;
        private readonly HttpClient _httpClient;
        private const int MaxConcurrentThreads = 8;
        private const int MaxRetries = 3;

        private static readonly object NodeDetectLock = new();
        private static bool _nodeRuntimeChecked;
        private static string? _cachedNodeRuntimeSpec;

        private static readonly HashSet<string> SkippedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Range", "Host", "Content-Length", "Accept-Encoding", "Connection", "Transfer-Encoding", "Expect"
        };

        private static readonly Regex YtDlpProgressRegex = new(
            @"\[download\]\s+(?<pct>\d+(?:\.\d+)?)%(?:\s+of\s+~?(?<size>\S+))?(?:\s+at\s+(?<speed>\S+))?",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex FfmpegDurationRegex = new(
            @"Duration:\s*(?<h>\d{2}):(?<m>\d{2}):(?<s>\d{2}(?:\.\d+)?)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex FfmpegTimeRegex = new(
            @"time=(?<h>\d{2}):(?<m>\d{2}):(?<s>\d{2}(?:\.\d+)?)",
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

            string localAppData = Path.Combine(AureliusPaths.ToolsAppDataDir, "yt-dlp.exe");
            return localAppData;
        }

        public string? ResolveDenoPath()
        {
            string bundled = Path.Combine(_mediaProcessor.ToolsDirectory, "deno.exe");
            if (File.Exists(bundled)) return bundled;

            string localAppData = Path.Combine(AureliusPaths.ToolsAppDataDir, "deno.exe");
            if (File.Exists(localAppData)) return localAppData;

            return null;
        }

        /// <summary>Kiểm tra máy có cài sẵn Node.js >= 22 để làm JS runtime dự phòng cho YouTube EJS khi không có Tools\deno.exe.</summary>
        private static string? TryDetectNode22RuntimeSpec()
        {
            lock (NodeDetectLock)
            {
                if (_nodeRuntimeChecked) return _cachedNodeRuntimeSpec;
                _nodeRuntimeChecked = true;

                string[] candidates =
                {
                    "node",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe")
                };

                foreach (var candidate in candidates)
                {
                    if (candidate != "node" && !File.Exists(candidate)) continue;

                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = candidate,
                            Arguments = "--version",
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true
                        };

                        using var proc = Process.Start(psi);
                        if (proc == null) continue;

                        string output = proc.StandardOutput.ReadToEnd().Trim();
                        if (!proc.WaitForExit(1500))
                        {
                            try { proc.Kill(); } catch { }
                            continue;
                        }

                        if (proc.ExitCode == 0 && output.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                        {
                            string majorPart = output[1..].Split('.')[0];
                            if (int.TryParse(majorPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int major) && major >= 22)
                            {
                                _cachedNodeRuntimeSpec = candidate == "node" ? "node" : $"node:{candidate}";
                                return _cachedNodeRuntimeSpec;
                            }
                        }
                    }
                    catch
                    {
                        // Bỏ qua nếu máy chưa cài Node.js
                    }
                }

                _cachedNodeRuntimeSpec = null;
                return null;
            }
        }

        public static (string shortLabel, string fullLog, bool suggestsUpdate) ClassifyExceptionForToolbar(Exception ex)
        {
            if (ex is YtDlpDownloadException yex)
                return (yex.ShortLabel, yex.FullErrorLog, yex.SuggestsUpdate);

            if (ex is HttpRequestException hre)
            {
                string code = hre.StatusCode.HasValue ? $"HTTP {(int)hre.StatusCode.Value}" : "Network error";
                return ($"{code} download error", hre.ToString(), false);
            }

            if (ex is FileNotFoundException fnf)
                return ("Missing FFmpeg / tool", fnf.Message, false);

            return ("Download failed", ex.ToString(), false);
        }

        private static (string shortLabel, bool suggestsUpdate) ClassifyYtDlpStderr(string stderr, string url)
        {
            if (string.IsNullOrWhiteSpace(stderr))
                return ("yt-dlp download error", true);

            if (stderr.Contains("Requested format is not available", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("format is not available", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("Only images are available", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("No video formats found", StringComparison.OrdinalIgnoreCase))
                return ("yt-dlp format error", true);

            if (stderr.Contains("js-runtimes", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("JavaScript runtime", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("ejs", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("challenge solver", StringComparison.OrdinalIgnoreCase))
                return ("JS runtime / EJS error", true);

            if (stderr.Contains("Signature extraction failed", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("nsig extraction failed", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("Unable to extract", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("Precondition check failed", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("Deprecated Feature", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("PO Token", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("Reload the page", StringComparison.OrdinalIgnoreCase))
                return ("yt-dlp update required", true);

            if (stderr.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("Private video", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("members-only", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("age-restricted", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("login required", StringComparison.OrdinalIgnoreCase))
                return ("Sign-in / cookie error", false);

            if (stderr.Contains("HTTP Error 403", StringComparison.OrdinalIgnoreCase))
            {
                bool isYt = url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                            url.Contains("youtu.be", StringComparison.OrdinalIgnoreCase);
                return isYt ? ("yt-dlp update required", true) : ("HTTP 403 access denied", false);
            }

            if (stderr.Contains("Unsupported URL", StringComparison.OrdinalIgnoreCase))
                return ("Unsupported video URL", false);

            if (stderr.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("Unable to download webpage", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("getaddrinfo failed", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("Connection reset", StringComparison.OrdinalIgnoreCase))
                return ("Network connection error", false);

            if (stderr.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("Postprocessing", StringComparison.OrdinalIgnoreCase))
                return ("FFmpeg muxing error", false);

            bool isYouTubeUrl = url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                                url.Contains("youtu.be", StringComparison.OrdinalIgnoreCase);
            return isYouTubeUrl ? ("yt-dlp update required", true) : ("yt-dlp download error", true);
        }

        public async Task<(bool success, string shortMessage, string fullLog)> UpdateYtDlpAsync(CancellationToken ct = default)
        {
            string ytDlpPath = ResolveYtDlpPath();
            if (!File.Exists(ytDlpPath))
            {
                var dummyProgress = new Progress<(double, string)>();
                ytDlpPath = await EnsureYtDlpBinaryAsync(dummyProgress, ct);
                return (true, "yt-dlp installed", $"Downloaded latest yt-dlp.exe to: {ytDlpPath}");
            }

            var psi = new ProcessStartInfo
            {
                FileName = ytDlpPath,
                Arguments = "-U",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var proc = new Process { StartInfo = psi };
            proc.Start();

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            string stdOut = (await outTask).Trim();
            string stdErr = (await errTask).Trim();
            string combined = string.Join(Environment.NewLine,
                new[] { stdOut, stdErr }.Where(s => !string.IsNullOrWhiteSpace(s)));

            MediaProcessor.Log($"[yt-dlp -U] Exit={proc.ExitCode} | {combined}");

            if (proc.ExitCode == 0)
            {
                if (combined.Contains("up to date", StringComparison.OrdinalIgnoreCase))
                    return (true, "yt-dlp is up to date", combined);
                return (true, "yt-dlp updated", combined);
            }

            return (false, "yt-dlp -U failed", string.IsNullOrWhiteSpace(combined) ? $"Exit code {proc.ExitCode}" : combined);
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
                // Tier 1: HLS (.m3u8), DASH (.mpd) và tệp trực tiếp (.mp4, .mkv, .webm, .mp3, .pdf, .docx, .zip, .rar, .7z, .epub)
                // đi thẳng qua luồng tải tích hợp kèm Cookie + Referer + User-Agent (bỏ qua yt-dlp).
                if (task.IsHls && !task.UseYtDlp)
                {
                    await ProcessHlsDownloadAsync(task, progress, ct);
                }
                else if (task.IsMpd && !task.UseYtDlp)
                {
                    await ProcessMpdDownloadAsync(task, progress, ct);
                }
                else if (task.UseYtDlp)
                {
                    await ProcessYtDlpDownloadAsync(task, progress, ct);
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
            catch (YtDlpDownloadException yex) when (yex.IsUnsupportedUrl)
            {
                // Giữ trạng thái mượt để MainWindow.Download.cs chuyển sang Tier 3 fallback mà không nháy lỗi đỏ
                await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.FAILED);
                progress.Report((4, "Đang dò luồng trực tiếp trên trang (Tier 3)..."));
                throw;
            }
            catch (Exception ex)
            {
                await _db.UpdateTaskStatusAsync(task.TaskId, DownloadStatus.FAILED);
                var (shortLabel, _, _) = ClassifyExceptionForToolbar(ex);
                progress.Report((0, shortLabel));
                throw;
            }
            finally
            {
                // Tier 2: Luôn xoá tệp cookie Netscape tạm trong khối finally ngay khi kết thúc hoặc huỷ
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

        /// <summary>
        /// Bộ chọn định dạng an toàn với chuỗi fallback đầy đủ:
        /// tuyệt đối không gán cứng format ID (-f 137+140), không dùng "-f b" đơn lẻ và không ép [ext=mp4] không có fallback.
        /// </summary>
        private static string BuildYtDlpFormatArguments(DownloadQualitySelection q, bool ultraSafeFallback = false)
        {
            if (ultraSafeFallback)
            {
                if (q.IsAudioOnly)
                {
                    string af = string.Equals(q.AudioFormat, "m4a", StringComparison.OrdinalIgnoreCase) ? "m4a" : "mp3";
                    int br = q.AudioBitrateKbps > 0 ? q.AudioBitrateKbps : (af == "m4a" ? 256 : 320);
                    return $"-f \"ba/ba*/b\" -x --audio-format {af} --audio-quality {br}K";
                }

                return "-f \"bv*+ba/b\" --merge-output-format mp4";
            }

            switch (q.Tier)
            {
                case DownloadQualityTier.HighVideo:
                {
                    int maxH = q.MaxHeight > 0 ? q.MaxHeight : 2160;
                    string fmt = $"bv*[height<={maxH}]+ba/b[height<={maxH}]/bv*+ba/b";
                    return $"-f \"{fmt}\" -S \"res:{maxH},ext:mp4:m4a\" --merge-output-format mp4";
                }

                case DownloadQualityTier.LowVideo:
                {
                    int maxH = q.MaxHeight > 0 ? q.MaxHeight : 720;
                    string fmt = $"bv*[height<={maxH}]+ba/b[height<={maxH}]/bv*+ba/b";
                    return $"-f \"{fmt}\" -S \"res:{maxH},ext:mp4:m4a\" --merge-output-format mp4";
                }

                case DownloadQualityTier.HighAudio:
                {
                    string af = string.Equals(q.AudioFormat, "m4a", StringComparison.OrdinalIgnoreCase) ? "m4a" : "mp3";
                    int br = q.AudioBitrateKbps > 0 ? q.AudioBitrateKbps : (af == "m4a" ? 256 : 320);
                    return $"-f \"ba/ba*/b\" -x --audio-format {af} --audio-quality {br}K";
                }

                case DownloadQualityTier.LowAudio:
                {
                    string af = string.Equals(q.AudioFormat, "m4a", StringComparison.OrdinalIgnoreCase) ? "m4a" : "mp3";
                    int br = q.AudioBitrateKbps > 0 ? q.AudioBitrateKbps : (af == "m4a" ? 64 : 128);
                    return $"-f \"ba[abr<=160]/ba/ba*/b\" -x --audio-format {af} --audio-quality {br}K";
                }

                default:
                    return "-f \"bv*+ba/b\" -S \"ext:mp4:m4a\" --merge-output-format mp4";
            }
        }

        private string BuildJsRuntimeAndEjsArguments(string url, bool requestRemoteEjs, out bool hasJsRuntime)
        {
            var sb = new StringBuilder();
            string? denoPath = ResolveDenoPath();
            if (!string.IsNullOrEmpty(denoPath))
            {
                hasJsRuntime = true;
                sb.Append($"--js-runtimes \"deno:{denoPath}\" ");
            }
            else
            {
                string? nodeSpec = TryDetectNode22RuntimeSpec();
                if (!string.IsNullOrEmpty(nodeSpec))
                {
                    hasJsRuntime = true;
                    sb.Append(nodeSpec == "node"
                        ? "--js-runtimes node "
                        : $"--js-runtimes \"{nodeSpec}\" ");
                }
                else
                {
                    hasJsRuntime = false;
                }
            }

            bool isYouTube = url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                             url.Contains("youtu.be", StringComparison.OrdinalIgnoreCase) ||
                             url.Contains("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase);

            if (hasJsRuntime && (isYouTube || requestRemoteEjs))
            {
                sb.Append("--remote-components ejs:github ");
            }
            else if (requestRemoteEjs)
            {
                sb.Append("--remote-components ejs:github ");
            }

            return sb.ToString();
        }

        private async Task<(int exitCode, string rawStderr, string argsSummary)> RunSingleYtDlpAttemptAsync(
            string ytDlpPath,
            DownloadTaskRecord task,
            string outTemplate,
            bool includeCookies,
            bool ultraSafeFallback,
            bool forceRemoteEjs,
            IProgress<(double percentage, string statusText)> progress,
            CancellationToken ct)
        {
            string formatArgs = BuildYtDlpFormatArguments(task.Quality, ultraSafeFallback);
            string jsArgs = BuildJsRuntimeAndEjsArguments(task.Url, forceRemoteEjs, out _);

            var argBuilder = new StringBuilder();
            if (task.NoPlaylist)
                argBuilder.Append("--no-playlist ");

            argBuilder.Append("--newline --continue --concurrent-fragments 6 --no-warnings ");
            argBuilder.Append($"--ffmpeg-location \"{_mediaProcessor.FfmpegPath}\" ");
            if (!string.IsNullOrEmpty(jsArgs))
                argBuilder.Append(jsArgs);

            argBuilder.Append(formatArgs).Append(' ');

            if (includeCookies && !string.IsNullOrEmpty(task.CookiesFilePath) && File.Exists(task.CookiesFilePath))
                argBuilder.Append($"--cookies \"{task.CookiesFilePath}\" ");

            if (task.Headers.TryGetValue("User-Agent", out var ua) && !string.IsNullOrWhiteSpace(ua))
                argBuilder.Append($"--user-agent \"{ua.Replace("\"", "")}\" ");

            string effectiveReferer = task.Headers.TryGetValue("Referer", out var referer) && !string.IsNullOrWhiteSpace(referer)
                ? referer
                : task.PageUrl;

            if (!string.IsNullOrWhiteSpace(effectiveReferer) &&
                (effectiveReferer.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 effectiveReferer.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                argBuilder.Append($"--referer \"{effectiveReferer.Replace("\"", "")}\" ");
            }

            argBuilder.Append($"-o \"{outTemplate}\" ");
            argBuilder.Append($"\"{task.Url}\"");

            string finalArgs = argBuilder.ToString();

            var psi = new ProcessStartInfo
            {
                FileName = ytDlpPath,
                Arguments = finalArgs,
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
                            if (stderrLines.Count > 50) stderrLines.RemoveAt(0);
                        }
                    }
                }
            }, CancellationToken.None);

            await proc.WaitForExitAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask);
            ct.ThrowIfCancellationRequested();

            string rawStderr;
            lock (stderrLines)
            {
                rawStderr = string.Join(Environment.NewLine, stderrLines);
            }

            return (proc.ExitCode, rawStderr, finalArgs);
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
            bool hasCookies = !string.IsNullOrEmpty(task.CookiesFilePath) && File.Exists(task.CookiesFilePath);

            progress.Report((2, "Đang phân tích luồng video bằng yt-dlp..."));

            var (exitCode, rawStderr, argsUsed) = await RunSingleYtDlpAttemptAsync(
                ytDlpPath, task, outTemplate,
                includeCookies: hasCookies,
                ultraSafeFallback: false,
                forceRemoteEjs: false,
                progress, ct);

            // Tự động thử lại với fallback phổ quát (bv*+ba/b + EJS, hoặc bỏ cookie phiên nếu cookie ép YouTube vào web client thiếu JS runtime)
            if (exitCode != 0)
            {
                bool isFormatOrChallengeFailure =
                    rawStderr.Contains("Requested format is not available", StringComparison.OrdinalIgnoreCase) ||
                    rawStderr.Contains("Only images are available", StringComparison.OrdinalIgnoreCase) ||
                    rawStderr.Contains("Signature extraction failed", StringComparison.OrdinalIgnoreCase) ||
                    rawStderr.Contains("nsig", StringComparison.OrdinalIgnoreCase) ||
                    rawStderr.Contains("ejs", StringComparison.OrdinalIgnoreCase) ||
                    rawStderr.Contains("format is not available", StringComparison.OrdinalIgnoreCase);

                if (isFormatOrChallengeFailure)
                {
                    BuildJsRuntimeAndEjsArguments(task.Url, requestRemoteEjs: false, out bool hasJsRuntime);
                    bool retryWithCookies = hasCookies && hasJsRuntime;

                    progress.Report((3, "Đang chuyển sang luồng dự phòng tương thích..."));
                    var retry = await RunSingleYtDlpAttemptAsync(
                        ytDlpPath, task, outTemplate,
                        includeCookies: retryWithCookies,
                        ultraSafeFallback: true,
                        forceRemoteEjs: hasJsRuntime,
                        progress, ct);

                    exitCode = retry.exitCode;
                    if (exitCode != 0 && !string.IsNullOrWhiteSpace(retry.rawStderr))
                    {
                        rawStderr = retry.rawStderr;
                        argsUsed = retry.argsSummary;
                    }
                }
            }

            if (exitCode != 0)
            {
                bool isUnsupportedUrl = rawStderr.Contains("Unsupported URL", StringComparison.OrdinalIgnoreCase);
                var (shortLabel, suggestsUpdate) = ClassifyYtDlpStderr(rawStderr, task.Url);
                string denoState = ResolveDenoPath() ?? (TryDetectNode22RuntimeSpec() ?? "none");
                string fullLog =
                    $"[{shortLabel}] ExitCode={exitCode} | JSRuntime={denoState}{Environment.NewLine}" +
                    $"URL: {task.Url}{Environment.NewLine}" +
                    (string.IsNullOrWhiteSpace(rawStderr) ? "yt-dlp exited with non-zero status without stderr output." : rawStderr);

                MediaProcessor.Log($"[yt-dlp lỗi] {fullLog} | Args={argsUsed}");
                throw new YtDlpDownloadException(shortLabel, fullLog, suggestsUpdate, isUnsupportedUrl);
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

        // ════════════════════════ TIER 1: MPEG-DASH (.MPD) TRỰC TIẾP QUA FFMPEG + SESSION HEADERS ════════════════════════

        private async Task ProcessMpdDownloadAsync(
            DownloadTaskRecord task,
            IProgress<(double percentage, string statusText)> progress,
            CancellationToken ct)
        {
            if (!File.Exists(_mediaProcessor.FfmpegPath))
                throw new FileNotFoundException($"Không tìm thấy ffmpeg.exe tại: {_mediaProcessor.FfmpegPath}");

            string? outDir = Path.GetDirectoryName(task.OutputPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

            progress.Report((2, "Đang kết nối luồng DASH (.mpd)..."));

            bool ok = await RunDirectFfmpegStreamCaptureAsync(
                task, task.OutputPath, transcodeAudioToAac: false, progress, ct);

            // Nếu luồng DASH chứa codec âm thanh Opus/Vorbis không đóng gói trực tiếp được vào container .mp4 với -c copy,
            // tự động thử lại chuyển âm thanh sang AAC 256k mà vẫn copy nguyên vẹn luồng hình ảnh.
            if (!ok && !task.Quality.IsAudioOnly)
            {
                if (File.Exists(task.OutputPath))
                {
                    try { File.Delete(task.OutputPath); } catch { }
                }

                ok = await RunDirectFfmpegStreamCaptureAsync(
                    task, task.OutputPath, transcodeAudioToAac: true, progress, ct);
            }

            try { Directory.Delete(task.TempDir, recursive: true); } catch { }
            await FinishAsync(task, ok, progress);
        }

        private async Task<bool> RunDirectFfmpegStreamCaptureAsync(
            DownloadTaskRecord task,
            string targetOutputPath,
            bool transcodeAudioToAac,
            IProgress<(double percentage, string statusText)> progress,
            CancellationToken ct)
        {
            if (File.Exists(targetOutputPath))
            {
                try { File.Delete(targetOutputPath); } catch { }
            }

            var psi = new ProcessStartInfo
            {
                FileName = _mediaProcessor.FfmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8
            };

            psi.ArgumentList.Add("-y");

            if (task.Headers.TryGetValue("User-Agent", out var ua) && !string.IsNullOrWhiteSpace(ua))
            {
                psi.ArgumentList.Add("-user_agent");
                psi.ArgumentList.Add(ua.Replace("\r", " ").Replace("\n", " ").Trim());
            }

            var headerLines = new StringBuilder();
            foreach (var kv in task.Headers)
            {
                if (SkippedRequestHeaders.Contains(kv.Key) ||
                    kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(kv.Value))
                    continue;

                string cleanVal = kv.Value.Replace("\r", " ").Replace("\n", " ").Trim();
                headerLines.Append(kv.Key).Append(": ").Append(cleanVal).Append("\r\n");
            }

            if (headerLines.Length > 0)
            {
                psi.ArgumentList.Add("-headers");
                psi.ArgumentList.Add(headerLines.ToString());
            }

            psi.ArgumentList.Add("-protocol_whitelist");
            psi.ArgumentList.Add("file,http,https,tcp,tls,crypto,data");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(task.Url);

            if (task.Quality.IsAudioOnly)
            {
                bool isM4a = string.Equals(task.Quality.AudioFormat, "m4a", StringComparison.OrdinalIgnoreCase);
                int br = task.Quality.AudioBitrateKbps > 0 ? task.Quality.AudioBitrateKbps : (isM4a ? 256 : 320);
                psi.ArgumentList.Add("-vn");
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add(isM4a ? "aac" : "libmp3lame");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add($"{br}k");
                if (isM4a)
                {
                    psi.ArgumentList.Add("-movflags");
                    psi.ArgumentList.Add("+faststart");
                }
            }
            else if (transcodeAudioToAac)
            {
                psi.ArgumentList.Add("-c:v");
                psi.ArgumentList.Add("copy");
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("256k");
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
            }
            else
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("copy");
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
            }

            psi.ArgumentList.Add(targetOutputPath);

            using var proc = new Process { StartInfo = psi };
            proc.Start();

            using var cancelReg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            double totalSeconds = 0;
            var errLog = new List<string>();

            string? line;
            while ((line = await proc.StandardError.ReadLineAsync(ct)) != null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    errLog.Add(line);
                    if (errLog.Count > 30) errLog.RemoveAt(0);
                }

                if (totalSeconds <= 0)
                {
                    var dm = FfmpegDurationRegex.Match(line);
                    if (dm.Success)
                        totalSeconds = ParseHmsToSeconds(dm);
                }

                var tm = FfmpegTimeRegex.Match(line);
                if (tm.Success)
                {
                    double curSec = ParseHmsToSeconds(tm);
                    if (totalSeconds > 0)
                    {
                        double pct = Math.Clamp(curSec / totalSeconds * 98.0, 1.0, 98.0);
                        progress.Report((pct, $"Đang tải DASH ({pct:F1}%)..."));
                    }
                    else
                    {
                        progress.Report((50, $"Đang tải DASH ({TimeSpan.FromSeconds(curSec):mm\\:ss})..."));
                    }
                }
            }

            await proc.WaitForExitAsync(ct);
            ct.ThrowIfCancellationRequested();

            bool success = proc.ExitCode == 0 &&
                           File.Exists(targetOutputPath) &&
                           new FileInfo(targetOutputPath).Length > 0;

            if (!success)
            {
                MediaProcessor.Log($"[DASH FFmpeg] Exit={proc.ExitCode} | {string.Join(" | ", errLog)}");
            }

            return success;
        }

        private static double ParseHmsToSeconds(Match m)
        {
            double h = double.TryParse(m.Groups["h"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var hv) ? hv : 0;
            double min = double.TryParse(m.Groups["m"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var mv) ? mv : 0;
            double sec = double.TryParse(m.Groups["s"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sv) ? sv : 0;
            return h * 3600.0 + min * 60.0 + sec;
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
                    throw new Exception("Link tài nguyên đã hết hạn hoặc bị chặn. Hãy tải lại trang web và bắt lại link.");

                if (probeResp.StatusCode == HttpStatusCode.PartialContent)
                {
                    totalFileSize = probeResp.Content.Headers.ContentRange?.Length ?? 0;
                    supportsRange = totalFileSize > 1024 * 1024;
                }
                else
                {
                    totalFileSize = probeResp.Content.Headers.ContentLength ?? 0;
                }

                int partCount = supportsRange
                    ? (totalFileSize >= 16 * 1024 * 1024 ? MaxConcurrentThreads : 4)
                    : 1;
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
            using var semaphore = new SemaphoreSlim(MaxConcurrentThreads);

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
                            progress.Report((Math.Min(98, pct), $"Đang tải đa luồng ({pct:F1}%)..."));
                        }
                        else
                        {
                            progress.Report((50, $"Đang tải ({DetectedMediaItem.FormatByteSize(currentTotal)})..."));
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

            // Đối với tài liệu (.pdf, .docx, .zip, .epub) hoặc tệp nguyên bản tải trực tiếp đa luồng:
            // ghép thẳng các phân mảnh vào tệp đích mà không chạy FFmpeg remux.
            if (task.IsRawFileDownload)
            {
                string? outDir = Path.GetDirectoryName(task.OutputPath);
                if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                if (File.Exists(task.OutputPath)) File.Delete(task.OutputPath);

                await using (var rawOutStream = new FileStream(task.OutputPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    foreach (var seg in segments.OrderBy(s => s.SegmentIndex))
                    {
                        await using var partStream = new FileStream(seg.LocalFilePath, FileMode.Open, FileAccess.Read);
                        await partStream.CopyToAsync(rawOutStream, ct);
                    }
                }

                if (totalFileSize > 0 && new FileInfo(task.OutputPath).Length != totalFileSize)
                    throw new IOException("Tệp sau khi ghép đa luồng không khớp dung lượng gốc.");

                try { Directory.Delete(task.TempDir, recursive: true); } catch { }
                await FinishAsync(task, ok: true, progress);
                return;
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
                progress.Report((0, "Lỗi xử lý media (xem ffmpeg_errors.log trong AppData\\Local\\Aurelius)"));
            }
        }
    }
}
