#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LocalMediaBrowser
{
    public partial class MainWindow
    {
        // ════════════════════════ HỘP THOẠI CHỌN CHẤT LƯỢNG & ĐIỀU PHỐI TẢI XUỐNG ════════════════════════

        private DetectedMediaItem? _pendingDownloadItem;
        private DownloadQualityTier _selectedQualityTier = DownloadQualityTier.HighVideo;

        private static readonly Brush SelectedCardBg = FreezeBrush(Color.FromArgb(0x28, 0x38, 0xBD, 0xF8));
        private static readonly Brush SelectedCardBorder = FreezeBrush(Color.FromArgb(0xB0, 0x38, 0xBD, 0xF8));
        private static readonly Brush UnselectedCardBg = FreezeBrush(Color.FromArgb(0x14, 0x80, 0x80, 0x80));
        private static readonly Brush UnselectedCardBorder = FreezeBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF));

        private static SolidColorBrush FreezeBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private void BtnDownloadNow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not DetectedMediaItem item) return;
            _mediaSheet.Close();
            OpenQualitySelectionDialog(item);
        }

        /// <summary>Cho phép tải trực tiếp URL trang hiện tại qua yt-dlp ngay cả khi trang chưa phát luồng video.</summary>
        private async void BtnDownloadCurrentPage_Click(object sender, RoutedEventArgs e)
        {
            _mediaSheet.Close();
            _menuSheet.Close();

            var core = ActiveCore;
            string currentUrl = core?.Source ?? TxtUrl.Text.Trim();
            if (!IsHttpUrl(currentUrl))
            {
                ShowIslandToast("Hãy mở một trang web có video trước khi tải", 2800);
                return;
            }

            // Nếu thẻ hiện tại đã phát hiện sẵn mục media, ưu tiên mở mục đầu tiên
            if (_tabMediaMap.TryGetValue(_currentTabId, out var existingList) && existingList.Count > 0)
            {
                OpenQualitySelectionDialog(existingList[0]);
                return;
            }

            var headers = core != null
                ? await BuildDownloadHeadersAsync(core, currentUrl, Array.Empty<KeyValuePair<string, string>>())
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string title = core?.DocumentTitle ?? ActiveHost?.Tab.Title ?? "Video";
            var adhocItem = new DetectedMediaItem
            {
                RawUrl = CanonicalizeStreamingUrl(currentUrl),
                CleanUrl = GetNormalizedUrlKey(currentUrl),
                PageUrl = currentUrl,
                PageTitle = string.IsNullOrWhiteSpace(title) ? "Video" : title,
                SourceBadge = "YT-DLP",
                RequiresYtDlp = true,
                RequestHeaders = headers
            };
            adhocItem.RefreshMetaSummary();
            OpenQualitySelectionDialog(adhocItem);
        }

        private void OpenQualitySelectionDialog(DetectedMediaItem item)
        {
            _pendingDownloadItem = item;
            TxtQualitySourceBadge.Text = $"{item.SourceBadge} • FFMPEG";
            TxtQualityDialogTitle.Text = item.PageTitle;
            TxtQualityDialogUrl.Text = item.CleanUrl;

            SelectQualityTierCard(DownloadQualityTier.HighVideo);
            QualityDialogOverlay.Visibility = Visibility.Visible;
            GlassManager.Instance.Poke();
        }

        private void SelectQualityTierCard(DownloadQualityTier tier)
        {
            _selectedQualityTier = tier;

            ApplyCardVisual(CardHighVideo, tier == DownloadQualityTier.HighVideo);
            ApplyCardVisual(CardLowVideo, tier == DownloadQualityTier.LowVideo);
            ApplyCardVisual(CardHighAudio, tier == DownloadQualityTier.HighAudio);
            ApplyCardVisual(CardLowAudio, tier == DownloadQualityTier.LowAudio);
        }

        private static void ApplyCardVisual(SquircleBorder card, bool selected)
        {
            card.Background = selected ? SelectedCardBg : UnselectedCardBg;
            card.BorderBrush = selected ? SelectedCardBorder : UnselectedCardBorder;
            card.BorderThickness = new Thickness(selected ? 1.5 : 1.0);
        }

        private void QualityOptionCard_Click(object sender, MouseButtonEventArgs e)
        {
            if (sender is not SquircleBorder card || card.Tag is not string tagStr) return;

            if (Enum.TryParse<DownloadQualityTier>(tagStr, out var tier))
            {
                SelectQualityTierCard(tier);
                if (e.ClickCount == 2 && !(e.OriginalSource is ComboBox || IsDescendantOfComboBox(e.OriginalSource as DependencyObject)))
                {
                    e.Handled = true;
                    _ = StartPendingQualityDownloadAsync();
                }
            }
        }

        private static bool IsDescendantOfComboBox(DependencyObject? node)
        {
            while (node != null)
            {
                if (node is ComboBox || node is ComboBoxItem) return true;
                node = (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
                    ? VisualTreeHelper.GetParent(node)
                    : LogicalTreeHelper.GetParent(node);
            }
            return false;
        }

        private void QualityDialogBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            QualityDialogOverlay.Visibility = Visibility.Collapsed;
            _pendingDownloadItem = null;
        }

        private void QualityDialogCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;   // chặn sự kiện click lan ra nền tối phía sau
        }

        private void BtnCancelQualityDialog_Click(object sender, RoutedEventArgs e)
        {
            QualityDialogOverlay.Visibility = Visibility.Collapsed;
            _pendingDownloadItem = null;
        }

        private async void BtnConfirmQualityDownload_Click(object sender, RoutedEventArgs e)
        {
            await StartPendingQualityDownloadAsync();
        }

        private DownloadQualitySelection BuildCurrentQualitySelection()
        {
            var sel = new DownloadQualitySelection { Tier = _selectedQualityTier };

            switch (_selectedQualityTier)
            {
                case DownloadQualityTier.HighVideo:
                {
                    string tag = (CmbHighVideoCap.SelectedItem as ComboBoxItem)?.Tag as string ?? "2160";
                    sel.MaxHeight = int.TryParse(tag, out var h) ? h : 2160;
                    break;
                }

                case DownloadQualityTier.LowVideo:
                {
                    string tag = (CmbLowVideoCap.SelectedItem as ComboBoxItem)?.Tag as string ?? "720";
                    sel.MaxHeight = int.TryParse(tag, out var h) ? h : 720;
                    break;
                }

                case DownloadQualityTier.HighAudio:
                {
                    string tag = (CmbHighAudioFmt.SelectedItem as ComboBoxItem)?.Tag as string ?? "mp3:320";
                    ParseAudioTag(tag, defaultFmt: "mp3", defaultBr: 320, out var fmt, out var br);
                    sel.MaxHeight = 0;
                    sel.AudioFormat = fmt;
                    sel.AudioBitrateKbps = br;
                    break;
                }

                case DownloadQualityTier.LowAudio:
                {
                    string tag = (CmbLowAudioFmt.SelectedItem as ComboBoxItem)?.Tag as string ?? "mp3:128";
                    ParseAudioTag(tag, defaultFmt: "mp3", defaultBr: 128, out var fmt, out var br);
                    sel.MaxHeight = 0;
                    sel.AudioFormat = fmt;
                    sel.AudioBitrateKbps = br;
                    break;
                }
            }

            return sel;
        }

        private static void ParseAudioTag(string tag, string defaultFmt, int defaultBr, out string fmt, out int bitrate)
        {
            var parts = tag.Split(':', 2);
            fmt = parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]) ? parts[0].ToLowerInvariant() : defaultFmt;
            bitrate = parts.Length == 2 && int.TryParse(parts[1], out var b) ? b : defaultBr;
        }

        private static VideoQualityOption? PickBestMatchingHlsVariant(DetectedMediaItem item, DownloadQualitySelection selection)
        {
            if (item.Qualities.Count == 0) return null;

            if (selection.IsAudioOnly)
                return item.Qualities.OrderBy(q => q.Height > 0 ? q.Height : int.MaxValue).ThenBy(q => q.Bandwidth).FirstOrDefault();

            int cap = selection.MaxHeight > 0 ? selection.MaxHeight : 2160;
            var under = item.Qualities
                .Where(q => q.Height == 0 || q.Height <= cap)
                .OrderByDescending(q => q.Height)
                .ThenByDescending(q => q.Bandwidth)
                .FirstOrDefault();

            return under ?? item.Qualities.OrderBy(q => q.Height).ThenBy(q => q.Bandwidth).FirstOrDefault();
        }

        private async Task StartPendingQualityDownloadAsync()
        {
            var item = _pendingDownloadItem;
            if (item == null) return;

            var selection = BuildCurrentQualitySelection();
            QualityDialogOverlay.Visibility = Visibility.Collapsed;
            _pendingDownloadItem = null;

            string targetUrl = item.RawUrl;
            string? secondaryAudioUrl = null;

            if (item.IsHls && !item.RequiresYtDlp)
            {
                var picked = PickBestMatchingHlsVariant(item, selection);
                if (picked != null && !string.IsNullOrEmpty(picked.StreamUrl))
                {
                    targetUrl = picked.StreamUrl;
                    secondaryAudioUrl = picked.AudioStreamUrl;
                }
            }

            string safeTitle = string.Join("_", item.PageTitle.Split(Path.GetInvalidFileNameChars())).Trim();
            if (safeTitle.Length > 80) safeTitle = safeTitle[..80].Trim();
            if (string.IsNullOrEmpty(safeTitle)) safeTitle = "Media";

            string qualitySuffix = selection.IsAudioOnly
                ? $"{selection.AudioFormat.ToUpperInvariant()}_{selection.AudioBitrateKbps}k"
                : $"{selection.MaxHeight}p";

            string downloadsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            string outputPath = Path.Combine(downloadsFolder, $"{safeTitle}_{qualitySuffix}_{DateTime.Now:HHmmss}{selection.OutputExtension}");
            string taskId = Guid.NewGuid().ToString("N");

            string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BN_Browse");
            string tempDir = Path.Combine(appDataDir, "Cache", taskId);
            Directory.CreateDirectory(tempDir);

            bool useYtDlp = item.RequiresYtDlp || item.IsMpd || IsYtDlpDomain(targetUrl);
            string? cookiePath = null;
            if (useYtDlp)
            {
                string destCookie = Path.Combine(tempDir, "cookies.txt");
                cookiePath = await ExportNetscapeCookiesAsync(targetUrl, item.PageUrl, destCookie);
            }

            _activeTask = new DownloadTaskRecord
            {
                TaskId = taskId,
                Title = item.PageTitle,
                Url = targetUrl,
                PageUrl = item.PageUrl,
                OutputPath = outputPath,
                TempDir = tempDir,
                IsHls = item.IsHls,
                IsMpd = item.IsMpd,
                UseYtDlp = useYtDlp,
                CookiesFilePath = cookiePath,
                SecondaryAudioUrl = secondaryAudioUrl,
                Quality = selection,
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

            // Khi tiếp tục lại tác vụ yt-dlp đã tạm dừng, xuất lại tệp cookie tạm từ phiên WebView2 hiện tại
            if (task.UseYtDlp)
            {
                string destCookie = Path.Combine(task.TempDir, "cookies.txt");
                task.CookiesFilePath = await ExportNetscapeCookiesAsync(task.Url, task.PageUrl, destCookie);
            }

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
                    string doneLabel = task.Quality.IsAudioOnly ? "Tải âm thanh hoàn tất 100%" : "Tải video hoàn tất 100%";
                    ShowIslandToast(doneLabel, 3400);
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
                    ShowIslandToast($"Lỗi tải: {ex.Message}", 4000);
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
