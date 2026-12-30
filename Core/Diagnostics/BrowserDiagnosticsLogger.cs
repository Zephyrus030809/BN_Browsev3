#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using LocalMediaBrowser.Core.Configuration;

namespace LocalMediaBrowser.Core.Diagnostics
{
    /// <summary>
    /// Lightweight thread-safe diagnostic logger writing to <c>%LOCALAPPDATA%\Aurelius\Logs\browser_diag.log</c>.
    /// Never throws and never blocks UI rendering.
    /// </summary>
    public static class BrowserDiagnosticsLogger
    {
        private static readonly object s_sync = new();
        private const long MaxLogFileBytes = 2 * 1024 * 1024; // 2 MB cap

        private static string LogDirectory => AureliusPaths.LogsDir;

        public static string LogFilePath => Path.Combine(LogDirectory, "browser_diag.log");

        public static void LogInfo(string area, string message)
        {
            WriteEntry("INFO", area, message, null);
        }

        public static void LogWarning(string area, string message, Exception? ex = null)
        {
            WriteEntry("WARN", area, message, ex);
        }

        public static void LogError(string area, Exception ex, string? context = null)
        {
            string msg = string.IsNullOrWhiteSpace(context) ? ex.Message : $"{context} | {ex.Message}";
            WriteEntry("ERROR", area, msg, ex);
        }

        private static void WriteEntry(string level, string area, string message, Exception? ex)
        {
            try
            {
                string line = ex == null
                    ? $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{area}] {message}{Environment.NewLine}"
                    : $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{area}] {message}{Environment.NewLine}{ex}{Environment.NewLine}";

                Debug.Write(line);

                lock (s_sync)
                {
                    Directory.CreateDirectory(LogDirectory);
                    string path = LogFilePath;
                    if (File.Exists(path))
                    {
                        var fi = new FileInfo(path);
                        if (fi.Length > MaxLogFileBytes)
                        {
                            string archive = path + ".old";
                            File.Move(path, archive, overwrite: true);
                        }
                    }

                    File.AppendAllText(path, line, Encoding.UTF8);
                }
            }
            catch
            {
                // Diagnostic logging must never throw back into callers
            }
        }
    }
}
