#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LocalMediaBrowser
{
    public class MediaProcessor
    {
        private readonly string _ffmpegPath;
        private readonly string _ffprobePath;

        public string ToolsDirectory { get; }
        public string FfmpegPath => _ffmpegPath;

        private static readonly string LogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BN_Browse", "ffmpeg_errors.log");

        public MediaProcessor()
        {
            ToolsDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Tools");
            _ffmpegPath = Path.Combine(ToolsDirectory, "ffmpeg.exe");
            _ffprobePath = Path.Combine(ToolsDirectory, "ffprobe.exe");
        }

        /// <param name="expectedSeconds">Thời lượng dự kiến (tổng #EXTINF với HLS). 0 = không kiểm tra.</param>
        public async Task<bool> RemuxAndFixDurationAsync(
            string inputPath, string outputMp4Path, string tempDirToClean,
            bool isHls = true, double expectedSeconds = 0)
        {
            EnsureFfmpegExists();

            if (!File.Exists(inputPath))
            {
                Log($"[Remux] Không tìm thấy đầu vào: {inputPath}");
                return false;
            }

            PrepareOutputFile(outputMp4Path);

            string mp4Args = isHls
                ? $"-y -live_start_index 0 -protocol_whitelist \"file,crypto,data\" -allowed_extensions ALL -i \"{inputPath}\" -c copy -avoid_negative_ts make_zero -bsf:a aac_adtstoasc -movflags +faststart \"{outputMp4Path}\""
                : $"-y -i \"{inputPath}\" -c copy -avoid_negative_ts make_zero -movflags +faststart \"{outputMp4Path}\"";

            var (success, errorLog) = await RunFfmpegAsync(mp4Args);
            success = success && File.Exists(outputMp4Path) && new FileInfo(outputMp4Path).Length > 0;

            // File tải trực tiếp có codec không hợp với đuôi .mp4 (Opus/VP9/AC3...) -> đóng gói sang .mkv hoặc chuyển âm thanh sang AAC.
            if (!success && !isHls && File.Exists(inputPath))
            {
                if (File.Exists(outputMp4Path)) File.Delete(outputMp4Path);

                string aacMp4Args = $"-y -i \"{inputPath}\" -c:v copy -c:a aac -b:a 256k -movflags +faststart \"{outputMp4Path}\"";
                var (aacOk, _) = await RunFfmpegAsync(aacMp4Args);
                success = aacOk && File.Exists(outputMp4Path) && new FileInfo(outputMp4Path).Length > 0;

                if (!success)
                {
                    if (File.Exists(outputMp4Path)) File.Delete(outputMp4Path);
                    string outputMkvPath = Path.ChangeExtension(outputMp4Path, ".mkv");
                    if (File.Exists(outputMkvPath)) File.Delete(outputMkvPath);

                    string mkvArgs = $"-y -fflags +genpts -i \"{inputPath}\" -c copy \"{outputMkvPath}\"";
                    var (mkvOk, mkvLog) = await RunFfmpegAsync(mkvArgs);

                    success = mkvOk && File.Exists(outputMkvPath) && new FileInfo(outputMkvPath).Length > 0;
                    if (!success) errorLog = mkvLog;
                    else outputMp4Path = outputMkvPath;
                }
            }

            if (!success)
            {
                Log($"[Lỗi FFmpeg] {errorLog}");
                return false;
            }

            if (!await ValidateExpectedDurationAsync(outputMp4Path, expectedSeconds))
                return false;

            CleanTempDir(tempDirToClean);
            return true;
        }

        /// <summary>Ghép luồng hình ảnh (1080p/2K/4K) và luồng âm thanh rời (HLS #EXT-X-MEDIA:TYPE=AUDIO) thành một tệp MP4 duy nhất.</summary>
        public async Task<bool> MuxVideoAndAudioAsync(
            string videoInputPath,
            string audioInputPath,
            string outputMp4Path,
            string tempDirToClean,
            bool isHls = true,
            double expectedSeconds = 0)
        {
            EnsureFfmpegExists();
            if (!File.Exists(videoInputPath) || !File.Exists(audioInputPath))
            {
                Log($"[Mux] Thiếu tệp đầu vào video/audio: {videoInputPath} | {audioInputPath}");
                return false;
            }

            PrepareOutputFile(outputMp4Path);

            string inPrefix = isHls
                ? "-live_start_index 0 -protocol_whitelist \"file,crypto,data\" -allowed_extensions ALL"
                : string.Empty;

            string muxArgs = $"-y {inPrefix} -i \"{videoInputPath}\" {inPrefix} -i \"{audioInputPath}\" -map 0:v:0 -map 1:a:0 -c:v copy -c:a aac -b:a 256k -avoid_negative_ts make_zero -movflags +faststart \"{outputMp4Path}\"";
            var (ok, err) = await RunFfmpegAsync(muxArgs);
            ok = ok && File.Exists(outputMp4Path) && new FileInfo(outputMp4Path).Length > 0;

            if (!ok)
            {
                Log($"[Lỗi Mux FFmpeg] {err}");
                return false;
            }

            if (!await ValidateExpectedDurationAsync(outputMp4Path, expectedSeconds))
                return false;

            CleanTempDir(tempDirToClean);
            return true;
        }

        /// <summary>Trích xuất âm thanh chất lượng cao (MP3 320kbps / M4A 256kbps) hoặc nhẹ (MP3 128kbps / M4A 64kbps).</summary>
        public async Task<bool> ExtractAudioAsync(
            string inputPath,
            string outputAudioPath,
            string audioFormat,
            int bitrateKbps,
            string tempDirToClean,
            bool isHls = false,
            CancellationToken ct = default)
        {
            EnsureFfmpegExists();
            if (!File.Exists(inputPath))
            {
                Log($"[ExtractAudio] Không tìm thấy đầu vào: {inputPath}");
                return false;
            }

            PrepareOutputFile(outputAudioPath);

            string inPrefix = isHls
                ? "-live_start_index 0 -protocol_whitelist \"file,crypto,data\" -allowed_extensions ALL"
                : string.Empty;

            bool isM4a = string.Equals(audioFormat, "m4a", StringComparison.OrdinalIgnoreCase);
            string codecArgs = isM4a
                ? $"-vn -c:a aac -b:a {bitrateKbps}k -movflags +faststart"
                : $"-vn -c:a libmp3lame -b:a {bitrateKbps}k";

            string args = $"-y {inPrefix} -i \"{inputPath}\" {codecArgs} \"{outputAudioPath}\"";
            var (ok, err) = await RunFfmpegAsync(args, ct);
            ok = ok && File.Exists(outputAudioPath) && new FileInfo(outputAudioPath).Length > 0;

            if (!ok)
            {
                Log($"[Lỗi ExtractAudio FFmpeg] {err}");
                return false;
            }

            CleanTempDir(tempDirToClean);
            return true;
        }

        private void EnsureFfmpegExists()
        {
            if (!File.Exists(_ffmpegPath))
                throw new FileNotFoundException($"Không tìm thấy ffmpeg.exe tại: {_ffmpegPath}");
        }

        private static void PrepareOutputFile(string outputPath)
        {
            string? outDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            if (File.Exists(outputPath)) File.Delete(outputPath);
        }

        private async Task<bool> ValidateExpectedDurationAsync(string outputPath, double expectedSeconds)
        {
            if (expectedSeconds <= 0) return true;
            double actual = await ProbeDurationAsync(outputPath);
            if (actual >= 0 && actual < expectedSeconds * 0.9 - 1)
            {
                Log($"[Thời lượng bất thường] dự kiến {expectedSeconds:F1}s, thực tế {actual:F1}s. File: {outputPath}");
                try { File.Delete(outputPath); } catch { }
                return false;
            }
            return true;
        }

        private static void CleanTempDir(string tempDirToClean)
        {
            if (!string.IsNullOrEmpty(tempDirToClean) && Directory.Exists(tempDirToClean))
            {
                try { Directory.Delete(tempDirToClean, recursive: true); }
                catch (Exception ex) { Log($"[Cảnh báo xóa cache] {ex.Message}"); }
            }
        }

        private async Task<(bool success, string errorLog)> RunFfmpegAsync(string arguments, CancellationToken ct = default)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };

            using var process = new Process { StartInfo = startInfo };
            process.Start();

            using var reg = ct.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            });

            string errorLog = await process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);

            return (process.ExitCode == 0, errorLog);
        }

        private async Task<double> ProbeDurationAsync(string file)
        {
            if (!File.Exists(_ffprobePath)) return -1;

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = _ffprobePath,
                    Arguments = $"-v error -show_entries format=duration -of csv=p=0 \"{file}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };

                using var process = Process.Start(startInfo);
                if (process == null) return -1;

                string output = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();

                return double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    ? d
                    : -1;
            }
            catch
            {
                return -1;
            }
        }

        public static void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
            catch { }
            Debug.WriteLine(message);
        }
    }
}
