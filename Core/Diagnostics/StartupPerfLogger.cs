#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using LocalMediaBrowser.Core.Configuration;

namespace LocalMediaBrowser.Core.Diagnostics
{
    /// <summary>
    /// Lightweight, non-blocking Stopwatch milestone probes for startup and tab-opening latency.
    /// Emits to Debug Output (<see cref="Debug.WriteLine(string)"/>) and queues asynchronous background
    /// appends to <c>%LOCALAPPDATA%\Aurelius\Logs\startup_perf.log</c> with zero UI-thread disk I/O.
    /// </summary>
    public static class StartupPerfLogger
    {
        private static readonly Stopwatch ProcessStopwatch = Stopwatch.StartNew();
        private static readonly object FileSync = new();

        private static string PerfLogPath => Path.Combine(AureliusPaths.LogsDir, "startup_perf.log");

        private static int _processLaunchMarked;
        private static int _firstFrameMarked;
        private static int _webViewEnvReadyMarked;
        private static int _firstNavigationMarked;

        public static double ElapsedMilliseconds => ProcessStopwatch.Elapsed.TotalMilliseconds;

        public static void MarkProcessLaunch()
        {
            if (Interlocked.Exchange(ref _processLaunchMarked, 1) != 0) return;
            EmitMilestone("ProcessLaunch -> App.OnStartup entered", ProcessStopwatch.Elapsed.TotalMilliseconds, resetSessionHeader: true);
        }

        public static void MarkMainWindowFirstFrameRendered()
        {
            if (Interlocked.Exchange(ref _firstFrameMarked, 1) != 0) return;
            EmitMilestone("MainWindow First Frame Rendered (ContentRendered)", ProcessStopwatch.Elapsed.TotalMilliseconds);
        }

        public static void MarkWebViewEnvironmentReady(bool extensionsEnabled)
        {
            if (Interlocked.Exchange(ref _webViewEnvReadyMarked, 1) != 0) return;
            EmitMilestone(
                $"CoreWebView2Environment Ready (Shared, Extensions={extensionsEnabled})",
                ProcessStopwatch.Elapsed.TotalMilliseconds);
        }

        public static void MarkFirstNavigationStarted(string url)
        {
            if (Interlocked.Exchange(ref _firstNavigationMarked, 1) != 0) return;
            string safeHost = TryExtractHostLabel(url);
            EmitMilestone(
                $"First Web Navigation Started ({safeHost})",
                ProcessStopwatch.Elapsed.TotalMilliseconds);
        }

        public static void LogNewTabOpened(double tabCreateDurationMs, bool isPureXamlNewTab, int totalOpenTabs)
        {
            string mode = isPureXamlNewTab ? "PureXAML" : "WebView2Lazy";
            string msg = string.Create(
                CultureInfo.InvariantCulture,
                $"[Aurelius_Perf] +{ProcessStopwatch.Elapsed.TotalMilliseconds:F1} ms | OpenNewTab ({mode}, tabs={totalOpenTabs}) took {tabCreateDurationMs:F2} ms");

            Debug.WriteLine(msg);
            EnqueueFileAppend(msg, resetSessionHeader: false);
        }

        public static void LogCustomProbe(string label, double durationMs)
        {
            string msg = string.Create(
                CultureInfo.InvariantCulture,
                $"[Aurelius_Perf] +{ProcessStopwatch.Elapsed.TotalMilliseconds:F1} ms | {label}: {durationMs:F2} ms");

            Debug.WriteLine(msg);
            EnqueueFileAppend(msg, resetSessionHeader: false);
        }

        private static void EmitMilestone(string milestone, double elapsedMs, bool resetSessionHeader = false)
        {
            string msg = string.Create(
                CultureInfo.InvariantCulture,
                $"[Aurelius_Perf] +{elapsedMs:F1} ms | {milestone}");

            Debug.WriteLine(msg);
            EnqueueFileAppend(msg, resetSessionHeader);
        }

        private static void EnqueueFileAppend(string line, bool resetSessionHeader)
        {
            ThreadPool.QueueUserWorkItem(static state =>
            {
                var (text, header) = ((string, bool))state!;
                try
                {
                    string logFile = PerfLogPath;
                    string? dir = Path.GetDirectoryName(logFile);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    lock (FileSync)
                    {
                        if (header)
                        {
                            string banner = $"--- {AureliusPaths.ProductName} Session {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} (PID {Environment.ProcessId}) ---{Environment.NewLine}";
                            File.AppendAllText(logFile, banner);
                        }
                        File.AppendAllText(logFile, text + Environment.NewLine);
                    }
                }
                catch
                {
                    // Never allow diagnostics logging to throw
                }
            }, (line, resetSessionHeader));
        }

        private static string TryExtractHostLabel(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "empty";
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
                return $"{uri.Scheme}://{uri.Host}";
            return url.Length > 48 ? url[..48] : url;
        }
    }
}
