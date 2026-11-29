using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace LocalMediaBrowser
{
    public class MediaProcessor
    {
        private readonly string _ffmpegPath;
        private readonly string _ffprobePath;

        private static readonly string LogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BN_Browse", "ffmpeg_errors.log");

        public MediaProcessor()
        {
            string toolsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Tools");
            _ffmpegPath = Path.Combine(toolsDir, "ffmpeg.exe");
            _ffprobePath = Path.Combine(toolsDir, "ffprobe.exe");
        }

        /// <param name="expectedSeconds">Thời lượng dự kiến (tổng #EXTINF với HLS). 0 = không kiểm tra.</param>
        public async Task<bool> RemuxAndFixDurationAsync(
            string inputPath, string outputMp4Path, string tempDirToClean,
            bool isHls = true, double expectedSeconds = 0)
        {
            if (!File.Exists(_ffmpegPath))
            {
                throw new FileNotFoundException($"Không tìm thấy ffmpeg.exe tại: {_ffmpegPath}");
            }

            if (!File.Exists(inputPath))
            {
                Log($"[Remux] Không tìm thấy đầu vào: {inputPath}");
                return false;
            }

            string outDir = Path.GetDirectoryName(outputMp4Path);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            if (File.Exists(outputMp4Path)) File.Delete(outputMp4Path);

            // HLS: -live_start_index 0 buộc ffmpeg đọc từ đầu playlist thay vì "điểm live" (chỉ vài mảnh cuối).
            // Nguyên nhân thường gặp khiến video 8 phút chỉ còn ~7 giây.
            // Không dùng -fflags +genpts: với TS/HLS có thể tạo mốc thời gian sai.
            string mp4Args = isHls
                ? $"-y -live_start_index 0 -protocol_whitelist \"file,crypto,data\" -allowed_extensions ALL -i \"{inputPath}\" -c copy -avoid_negative_ts make_zero -bsf:a aac_adtstoasc -movflags +faststart \"{outputMp4Path}\""
                : $"-y -i \"{inputPath}\" -c copy -avoid_negative_ts make_zero -movflags +faststart \"{outputMp4Path}\"";

            var (success, errorLog) = await RunFfmpegAsync(mp4Args);
            success = success && File.Exists(outputMp4Path) && new FileInfo(outputMp4Path).Length > 0;

            // File tải trực tiếp có codec không hợp với đuôi .mp4 (Opus/VP9/AC3...) -> thử đóng gói sang .mkv.
            if (!success && !isHls && File.Exists(inputPath))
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

            if (!success)
            {
                Log($"[Lỗi FFmpeg] {errorLog}");
                return false;
            }

            // ffmpeg có thể thoát với mã 0 nhưng vẫn chỉ ghi một phần. Đối chiếu thời lượng để không báo "xong" sai.
            if (expectedSeconds > 0)
            {
                double actual = await ProbeDurationAsync(outputMp4Path);
                if (actual >= 0 && actual < expectedSeconds * 0.9 - 1)
                {
                    Log($"[Thời lượng bất thường] dự kiến {expectedSeconds:F1}s, thực tế {actual:F1}s. File: {outputMp4Path}");
                    try { File.Delete(outputMp4Path); } catch { }
                    return false; // giữ temp để lần sau tiếp tục, không tải lại từ đầu
                }
            }

            if (!string.IsNullOrEmpty(tempDirToClean) && Directory.Exists(tempDirToClean))
            {
                try
                {
                    Directory.Delete(tempDirToClean, recursive: true);
                }
                catch (Exception ex)
                {
                    Log($"[Cảnh báo xóa cache] {ex.Message}");
                }
            }

            return true;
        }

        private async Task<(bool success, string errorLog)> RunFfmpegAsync(string arguments)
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

            string errorLog = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            return (process.ExitCode == 0, errorLog);
        }

        /// <summary>Trả về thời lượng (giây) của file, hoặc -1 nếu không đọc được / không có ffprobe.</summary>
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

        private static void Log(string message)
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