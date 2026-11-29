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
        // ════════════════════════ DOWNLOADS & LIVE ACTIVITY ════════════════════════

        private async void BtnDownloadNow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not DetectedMediaItem item) return;

            _mediaSheet.Close();
            string targetUrl = item.SelectedQuality?.StreamUrl ?? item.RawUrl;

            string safeTitle = string.Join("_", item.PageTitle.Split(Path.GetInvalidFileNameChars())).Trim();
            if (safeTitle.Length > 80) safeTitle = safeTitle[..80].Trim();
            if (string.IsNullOrEmpty(safeTitle)) safeTitle = "Video";

            string downloadsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            string outputMp4 = Path.Combine(downloadsFolder, $"{safeTitle}_{DateTime.Now:HHmmss}.mp4");
            string taskId = Guid.NewGuid().ToString("N");

            string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BN_Browse");
            string tempDir = Path.Combine(appDataDir, "Cache", taskId);

            _activeTask = new DownloadTaskRecord
            {
                TaskId = taskId,
                Title = item.PageTitle,
                Url = targetUrl,
                OutputPath = outputMp4,
                TempDir = tempDir,
                IsHls = item.IsHls,
                Status = DownloadStatus.QUEUED,
                Headers = item.RequestHeaders
            };

            await ExecuteTaskDownloadAsync(_activeTask);
        }

        private async Task ExecuteTaskDownloadAsync(DownloadTaskRecord task)
        {
            _activeDownloadCts?.Cancel();
            var cts = new CancellationTokenSource();
            _activeDownloadCts = cts;
            _isPaused = false;
            _isDownloadingActive = true;
            _currentDownloadPercent = 0;
            _islandProgress.Snap(0);

            SetPausePlayIcon(false);
            SetDynamicIsland(DynamicIslandMode.Downloading);

            var progress = new Progress<(double percentage, string statusText)>(report =>
            {
                if (!ReferenceEquals(cts, _activeDownloadCts)) return;
                _currentDownloadPercent = report.percentage;
                _islandProgress.SetTarget(report.percentage, SpringParameters.Smooth);
                TxtDownloadStatus.Text = report.statusText;
            });

            try
            {
                await _downloader.StartOrResumeDownloadAsync(task, progress, cts.Token);
                if (ReferenceEquals(cts, _activeDownloadCts) && !_isPaused)
                {
                    _isDownloadingActive = false;
                    ShowIslandToast("Tải video hoàn tất 100%", 3200);
                }
            }
            catch (OperationCanceledException)
            {
                if (ReferenceEquals(cts, _activeDownloadCts) && _isPaused)
                    TxtDownloadStatus.Text = "Đã tạm dừng";
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(cts, _activeDownloadCts))
                {
                    _isDownloadingActive = false;
                    ShowIslandToast($"Lỗi tải: {ex.Message}", 3800);
                }
            }
        }


        private async void BtnPauseResume_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (_activeTask == null) return;

            if (!_isPaused)
            {
                _isPaused = true;
                _activeDownloadCts?.Cancel();
                SetPausePlayIcon(true);
            }
            else
            {
                await ExecuteTaskDownloadAsync(_activeTask);
            }
        }

    }
}
