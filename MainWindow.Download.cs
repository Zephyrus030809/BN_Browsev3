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
using LocalMediaBrowser.Core.Configuration;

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

        private static readonly Brush DangerBannerBg = FreezeBrush(Color.FromArgb(0x38, 0xEF, 0x44, 0x44));
        private static readonly Brush DangerBannerBorder = FreezeBrush(Color.FromArgb(0xD9, 0xEF, 0x44, 0x44));
        private static readonly Brush DangerTitleFg = FreezeBrush(Color.FromRgb(0xFE, 0xCA, 0xCA));
        private static readonly Brush DangerConfirmBtnBg = FreezeBrush(Color.FromArgb(0xDC, 0xE1, 0x1D, 0x48));

        private static readonly Brush CrossDomainBannerBg = FreezeBrush(Color.FromArgb(0x32, 0xF5, 0x9E, 0x0B));
        private static readonly Brush CrossDomainBannerBorder = FreezeBrush(Color.FromArgb(0xD0, 0xF5, 0x9E, 0x0B));
        private static readonly Brush CrossDomainTitleFg = FreezeBrush(Color.FromRgb(0xFD, 0xE6, 0x8A));
        private static readonly Brush CrossDomainConfirmBtnBg = FreezeBrush(Color.FromArgb(0xD8, 0xD9, 0x77, 0x06));

        private static readonly Brush NormalConfirmBtnBg = FreezeBrush(Color.FromArgb(0xCC, 0x10, 0xB9, 0x81));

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

        private async void BtnOneClickFullStream_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is not FrameworkElement fe || fe.Tag is not DetectedMediaItem item)
                return;

            _mediaSheet.Close();
            CloseQualitySelectionDialog();

            await StartOneClickDirectStreamDownloadAsync(item);
        }

        private async Task StartOneClickDirectStreamDownloadAsync(DetectedMediaItem item)
        {
            await RefreshItemSessionHeadersAsync(ActiveCore, item);

            string downloadsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            string ext = !string.IsNullOrWhiteSpace(item.DetectedExtension) ? item.DetectedExtension : ".mp4";
            string outputPath = BuildRawFileOutputPath(downloadsFolder, item.FileNameHint, item.DisplayTitle, ext);

            string taskId = Guid.NewGuid().ToString("N");
            string tempDir = Path.Combine(AureliusPaths.CacheDir, taskId);
            Directory.CreateDirectory(tempDir);

            _hasActiveDownloadError = false;
            _hasNoStreamPrompt = false;
            _activeDownloadTabId = _currentTabId;
            _activeTask = new DownloadTaskRecord
            {
                TaskId = taskId,
                Title = item.DisplayTitle,
                Url = item.RawUrl,
                PageUrl = !string.IsNullOrWhiteSpace(item.PageUrl) ? item.PageUrl : CurrentSiteTargetUrl,
                OutputPath = outputPath,
                TempDir = tempDir,
                IsHls = item.IsHls,
                IsMpd = item.IsMpd,
                UseYtDlp = false,
                IsRawFileDownload = !item.IsHls && !item.IsMpd,
                NoPlaylist = true,
                Quality = new DownloadQualitySelection { Tier = DownloadQualityTier.HighVideo, MaxHeight = 2160 },
                Status = DownloadStatus.QUEUED,
                Headers = new Dictionary<string, string>(item.RequestHeaders, StringComparer.OrdinalIgnoreCase)
            };

            await ExecuteTaskDownloadAsync(_activeTask, allowTier3Fallback: false);
        }

        /// <summary>
        /// Bộ định tuyến tải thông minh 3 tầng (Smart Download Router) khi bấm từ thanh địa chỉ / nút bắt link nhanh:
        /// - Tier 1: Kiểm tra mục đã bắt từ WebResourceResponseReceived hoặc đuôi URL / Content-Type (.m3u8, .mpd, .mp4, .mkv, .webm, .mp3, .pdf, .docx, .zip, .rar, .7z, .epub)
        ///           để đi thẳng qua HlsAndMultiThreadDownloader.cs kèm đủ Cookie + Referer + User-Agent.
        /// - Tier 2: Trang web cần trích xuất qua yt-dlp sẽ đính kèm cookie Netscape tạm + --referer + --user-agent.
        /// - Tier 3: Nếu yt-dlp báo "Unsupported URL", tự động chuyển sang luồng mạng đã bắt hoặc quét DOM.
        /// </summary>
        private async void BtnDownloadCurrentPage_Click(object sender, RoutedEventArgs e)
        {
            _mediaSheet.Close();
            _menuSheet.Close();

            var core = ActiveCore;
            string omniboxUrl = TxtUrl.Text.Trim();
            string rawCurrentUrl = IsHttpUrl(omniboxUrl) ? omniboxUrl : (core?.Source ?? omniboxUrl);
            if (!IsHttpUrl(rawCurrentUrl))
            {
                ShowIslandToast("Hãy mở một trang web trước khi tải", 2600);
                return;
            }

            string singleVideoUrl = CanonicalizeStreamingUrl(rawCurrentUrl);
            string normalizedKey = GetNormalizedUrlKey(singleVideoUrl);
            string originPageUrl = core?.Source ?? rawCurrentUrl;

            // Kiểm tra danh sách tài nguyên đã ghi nhận từ WebResourceResponseReceived trên thẻ hiện tại
            if (_tabMediaMap.TryGetValue(_currentTabId, out var existingList) && existingList.Count > 0)
            {
                var exactMatch = existingList.FirstOrDefault(m =>
                    string.Equals(m.CleanUrl, normalizedKey, StringComparison.OrdinalIgnoreCase));

                // Ưu tiên các nguồn Tier 1 thực sự (.m3u8, .mpd, .mp4, tệp trực tiếp) trên các trang không thuộc danh sách yt-dlp chính thức
                var tier1Captured = GetPrioritizedTier3CapturedSources(_currentTabId, excludeUrl: null);
                if (!IsYtDlpDomain(rawCurrentUrl) && tier1Captured.Count > 0)
                {
                    if (exactMatch != null && !exactMatch.RequiresYtDlp)
                    {
                        await RefreshItemSessionHeadersAsync(core, exactMatch);
                        OpenQualitySelectionDialog(exactMatch);
                        return;
                    }

                    if (tier1Captured.Count == 1)
                    {
                        await RefreshItemSessionHeadersAsync(core, tier1Captured[0]);
                        OpenQualitySelectionDialog(tier1Captured[0]);
                        return;
                    }

                    // Nếu trang có nhiều luồng / tệp khác nhau, mở ngay bảng chọn nhanh (Quick Picker)
                    PrioritizeTabMediaListInPlace(_currentTabId);
                    ApplyInspectorFilterToActiveTab();
                    _mediaSheet.Open();
                    ShowIslandToast($"Đã phát hiện {tier1Captured.Count} nguồn tải trên trang — hãy chọn tệp cần tải", 2800);
                    return;
                }

                if (exactMatch != null)
                {
                    if (exactMatch.RequiresYtDlp || IsYtDlpDomain(exactMatch.RawUrl))
                        exactMatch.RawUrl = singleVideoUrl;
                    await RefreshItemSessionHeadersAsync(core, exactMatch);
                    OpenQualitySelectionDialog(exactMatch);
                    return;
                }
            }

            var headers = core != null
                ? await BuildDownloadHeadersAsync(core, singleVideoUrl, Array.Empty<KeyValuePair<string, string>>(), originPageUrl)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string urlFileHint = TryExtractUrlFileName(singleVideoUrl);

            // Tier 1: Kiểm tra đuôi URL (.m3u8, .mpd, .mp4, .mkv, .webm, .mp3, .pdf, .docx, .zip, .rar, .7z, .epub...) để bỏ qua yt-dlp
            if (!IsYtDlpDomain(singleVideoUrl) &&
                TryClassifyTier1DirectResource(singleVideoUrl, recordedMimeType: null, urlFileHint,
                    out bool t1Hls, out bool t1Mpd, out bool t1RawFile,
                    out var t1Cat, out string t1Ext, out string t1Badge, out string t1Mime))
            {
                bool showDirectCard = t1Cat != NetworkResourceCategory.Media || t1Ext == ".mp3";
                string titleHint = !string.IsNullOrEmpty(urlFileHint)
                    ? urlFileHint
                    : (core?.DocumentTitle ?? ActiveHost?.Tab.Title ?? "Media");

                var tier1Item = new DetectedMediaItem
                {
                    RawUrl = singleVideoUrl,
                    CleanUrl = normalizedKey,
                    PageUrl = originPageUrl,
                    PageTitle = string.IsNullOrWhiteSpace(titleHint) ? "Resource" : titleHint,
                    FileNameHint = urlFileHint,
                    SourceBadge = t1Badge,
                    Category = t1Cat,
                    ContentType = t1Mime,
                    DetectedExtension = t1Ext,
                    IsHls = t1Hls,
                    IsMpd = t1Mpd,
                    IsDirectFileResource = showDirectCard,
                    IsDangerousExecutable = t1Cat == NetworkResourceCategory.ExecutableOrOther,
                    IsCrossDomainResource = IsUnfamiliarCrossDomainResource(singleVideoUrl, originPageUrl, out _, out _),
                    RequiresYtDlp = false,
                    RequestHeaders = headers
                };
                tier1Item.RefreshMetaSummary();
                OpenQualitySelectionDialog(tier1Item);
                return;
            }

            // Tier 2: Trang web chung -> định tuyến qua yt-dlp kèm phiên WebView2 (Cookie + Referer + User-Agent), có Tier 3 dự phòng
            string title = core?.DocumentTitle ?? ActiveHost?.Tab.Title ?? "Video";
            var adhocItem = new DetectedMediaItem
            {
                RawUrl = singleVideoUrl,
                CleanUrl = normalizedKey,
                PageUrl = originPageUrl,
                PageTitle = string.IsNullOrWhiteSpace(title) ? "Video" : title,
                FileNameHint = urlFileHint,
                SourceBadge = "YT-DLP",
                ContentType = "video/streaming",
                RequiresYtDlp = true,
                IsCrossDomainResource = IsUnfamiliarCrossDomainResource(singleVideoUrl, originPageUrl, out _, out _),
                RequestHeaders = headers
            };
            adhocItem.RefreshMetaSummary();
            OpenQualitySelectionDialog(adhocItem);
        }

        private void OpenQualitySelectionDialog(DetectedMediaItem item)
        {
            _pendingDownloadItem = item;
            TxtQualitySourceBadge.Text = item.IsDirectFileResource
                ? $"{item.SourceBadge} • MULTI-THREAD"
                : $"{item.SourceBadge} • FFMPEG";
            TxtQualityDialogTitle.Text = item.DisplayTitle;
            TxtQualityDialogUrl.Text = item.RawUrl;

            if (item.IsDirectFileResource)
            {
                VideoAudioCardsPanel.Visibility = Visibility.Collapsed;
                DirectFileInfoCard.Visibility = Visibility.Visible;

                string mimeLabel = string.IsNullOrWhiteSpace(item.ContentType) ? "application/octet-stream" : item.ContentType;
                string extLabel = string.IsNullOrWhiteSpace(item.DetectedExtension) ? "Original" : item.DetectedExtension.ToUpperInvariant();
                TxtDirectFileMeta.Text = $"Định dạng: {extLabel}  •  Content-Type: {mimeLabel}  •  Dung lượng: {item.FormattedSize}";

                bool hasCookie = item.RequestHeaders.TryGetValue("Cookie", out var ck) && !string.IsNullOrEmpty(ck);
                bool hasReferer = item.RequestHeaders.TryGetValue("Referer", out var rf) && !string.IsNullOrEmpty(rf);
                bool hasUa = item.RequestHeaders.TryGetValue("User-Agent", out var ua) && !string.IsNullOrEmpty(ua);
                TxtDirectFileHeaders.Text =
                    $"Session Headers: Cookie {(hasCookie ? "✓" : "–")}  •  Referer {(hasReferer ? "✓" : "–")}  •  User-Agent {(hasUa ? "✓" : "–")}";
            }
            else
            {
                DirectFileInfoCard.Visibility = Visibility.Collapsed;
                VideoAudioCardsPanel.Visibility = Visibility.Visible;
                SelectQualityTierCard(DownloadQualityTier.HighVideo);
            }

            ConfigurePreviewWarningBanner(item);
            ConfigureDownloadSecurityBanner(item);

            QualityDialogOverlay.Visibility = Visibility.Visible;
            QualityDialogOverlay.UpdateLayout();
            CaptureQualityDialogBackdrop();
        }

        private void CaptureQualityDialogBackdrop()
        {
            try
            {
                if (QualityDialogCard.ActualWidth <= 4 || QualityDialogCard.ActualHeight <= 4) return;
                Rect settled = QualityDialogCard.TransformToVisual(ContentRoot)
                    .TransformBounds(new Rect(0, 0, QualityDialogCard.ActualWidth, QualityDialogCard.ActualHeight));
                RequestSurfaceBackdropCapture(QualityDialogCard, settled);
            }
            catch { }
        }

        private void CloseQualitySelectionDialog()
        {
            QualityDialogCard.CancelPendingCapture();
            QualityDialogOverlay.Visibility = Visibility.Collapsed;
            QualityDialogCard.ReleaseCapturedBackdrop();
            _pendingDownloadItem = null;
        }

        private void ConfigurePreviewWarningBanner(DetectedMediaItem item)
        {
            if (item.LengthStatus is MediaLengthStatus.ConfirmedPreview or MediaLengthStatus.LikelyPreview)
            {
                PreviewDialogBanner.Visibility = Visibility.Visible;
                TxtPreviewDialogTitle.Text = $"⚠ {item.PreviewBadgeText} — The server only returned a preview, not the full stream";
                TxtPreviewDialogDetail.Text = !string.IsNullOrWhiteSpace(item.PreviewReason)
                    ? $"{item.PreviewReason}  •  You may still download this preview if needed."
                    : "Short bounded preview stream detected. You may still proceed with downloading.";
            }
            else
            {
                PreviewDialogBanner.Visibility = Visibility.Collapsed;
            }
        }

        private void ConfigureDownloadSecurityBanner(DetectedMediaItem item)
        {
            bool isDangerousExec = HasDangerousExecutableExtension(
                item.RawUrl, item.FileNameHint, item.DetectedExtension, out string dangerExt);

            string referencePageUrl = !string.IsNullOrWhiteSpace(item.PageUrl) ? item.PageUrl : CurrentSiteTargetUrl;
            bool isCrossDomain = IsUnfamiliarCrossDomainResource(
                item.RawUrl, referencePageUrl, out string resHost, out string pageHost);

            item.IsDangerousExecutable = isDangerousExec;
            item.IsCrossDomainResource = isCrossDomain;

            if (!isDangerousExec && !isCrossDomain)
            {
                SecurityWarningBanner.Visibility = Visibility.Collapsed;
                BtnConfirmQualityDownload.SetResourceReference(
                    Control.BackgroundProperty,
                    item.IsDirectFileResource ? "SecondaryCtaBgBrush" : "PrimaryCtaBgBrush");
                BtnConfirmQualityDownload.Content = item.IsDirectFileResource ? "Tải xuống đa luồng" : "Bắt đầu tải xuống";
                return;
            }

            SecurityWarningBanner.Visibility = Visibility.Visible;

            if (isDangerousExec)
            {
                SecurityWarningBanner.SetResourceReference(SquircleBorder.BackgroundProperty, "ErrorBadgeBgBrush");
                SecurityWarningBanner.SetResourceReference(SquircleBorder.BorderBrushProperty, "ErrorBadgeBorderBrush");
                TxtSecurityWarningTitle.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBadgeFgBrush");

                if (isCrossDomain)
                {
                    TxtSecurityWarningTitle.Text =
                        $"⚠ CẢNH BÁO NGUY HIỂM: TỆP THỰC THI ({dangerExt.ToUpperInvariant()}) TỪ TÊN MIỀN LẠ";
                    TxtSecurityWarningDetail.Text =
                        $"Tệp này có phần mở rộng thực thi ({dangerExt}) có thể chạy mã lệnh trực tiếp trên Windows VÀ trỏ tới tên miền lạ \"{resHost}\" (khác hoàn toàn so với trang gốc \"{pageHost}\"). Tuyệt đối không tải hoặc mở nếu chưa xác thực nguồn phát hành.";
                }
                else
                {
                    TxtSecurityWarningTitle.Text =
                        $"⚠ CẢNH BÁO BẢO MẬT: TỆP THỰC THI NGUY HIỂM ({dangerExt.ToUpperInvariant()})";
                    TxtSecurityWarningDetail.Text =
                        $"Tệp có định dạng thực thi ({dangerExt} — nhóm .exe, .bat, .ps1, .scr, .lnk) có thể can thiệp trực tiếp vào hệ điều hành. Chỉ tiếp tục nếu bạn hoàn toàn tin tưởng tệp này.";
                }

                BtnConfirmQualityDownload.Background = DangerConfirmBtnBg;
                BtnConfirmQualityDownload.Content = "Vẫn tải xuống (Rủi ro)";
            }
            else
            {
                SecurityWarningBanner.SetResourceReference(SquircleBorder.BackgroundProperty, "PreviewBadgeBgBrush");
                SecurityWarningBanner.SetResourceReference(SquircleBorder.BorderBrushProperty, "PreviewBadgeBorderBrush");
                TxtSecurityWarningTitle.SetResourceReference(TextBlock.ForegroundProperty, "PreviewBadgeFgBrush");
                TxtSecurityWarningTitle.Text = "⚠ CẢNH BÁO TÊN MIỀN LẠ / KHÁC TRANG GỐC";
                TxtSecurityWarningDetail.Text =
                    $"Liên kết tải trỏ tới tên miền \"{resHost}\", khác hoàn toàn so với trang gốc \"{pageHost}\". Hãy kiểm tra kỹ địa chỉ máy chủ đích trước khi bắt đầu tải.";

                BtnConfirmQualityDownload.Background = CrossDomainConfirmBtnBg;
                BtnConfirmQualityDownload.Content = "Xác nhận tải từ miền này";
            }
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
            card.SetResourceReference(SquircleBorder.BackgroundProperty, selected ? "PrimaryAccentCardBgBrush" : "CardUnselectedBgBrush");
            card.SetResourceReference(SquircleBorder.BorderBrushProperty, selected ? "PrimaryAccentBorderBrush" : "GlassEdge");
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
            CloseQualitySelectionDialog();
        }

        private void QualityDialogCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;   // chặn sự kiện click lan ra nền tối phía sau
        }

        private void BtnCancelQualityDialog_Click(object sender, RoutedEventArgs e)
        {
            CloseQualitySelectionDialog();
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
            CloseQualitySelectionDialog();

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

            // Tier 1 Smart Router: Kiểm tra lại đuôi URL & Content-Type đã lưu từ WebResourceResponseReceived
            // để đảm bảo .m3u8, .mpd, .mp4, .mkv, .webm, .mp3, .pdf, .docx, .zip, .rar, .7z, .epub đi thẳng qua HlsAndMultiThreadDownloader.cs!
            bool t1Hls = false;
            bool t1Mpd = false;
            bool t1RawContainer = false;
            string t1Ext = string.Empty;
            bool classifiedAsTier1 = !IsYtDlpDomain(targetUrl) &&
                TryClassifyTier1DirectResource(
                    targetUrl,
                    item.ContentType,
                    item.FileNameHint,
                    out t1Hls,
                    out t1Mpd,
                    out t1RawContainer,
                    out _,
                    out t1Ext,
                    out _,
                    out _);

            bool finalIsHls = item.IsHls || (classifiedAsTier1 && t1Hls);
            bool finalIsMpd = !finalIsHls && (item.IsMpd || (classifiedAsTier1 && t1Mpd));
            bool useYtDlp = !finalIsHls &&
                            !finalIsMpd &&
                            !item.IsDirectFileResource &&
                            !classifiedAsTier1 &&
                            (item.RequiresYtDlp || IsYtDlpDomain(targetUrl));

            string resolvedExt = !string.IsNullOrWhiteSpace(item.DetectedExtension)
                ? item.DetectedExtension
                : (classifiedAsTier1 ? t1Ext : string.Empty);

            bool isRawDirectFile = item.IsDirectFileResource;
            string outputPath;

            if (item.IsDirectFileResource)
            {
                outputPath = BuildRawFileOutputPath(downloadsFolder, item.FileNameHint, item.DisplayTitle, resolvedExt);
            }
            else if (!useYtDlp && !finalIsHls && !finalIsMpd && !selection.IsAudioOnly &&
                     (t1RawContainer || resolvedExt is ".webm" or ".mkv" or ".mp3"))
            {
                // .webm / .mkv / .mp3 trực tiếp khi không trích xuất audio khác định dạng: ghép thẳng đa luồng giữ nguyên container gốc
                isRawDirectFile = true;
                string rawExt = string.IsNullOrWhiteSpace(resolvedExt) ? ".mp4" : resolvedExt;
                outputPath = Path.Combine(downloadsFolder, $"{safeTitle}_{DateTime.Now:HHmmss}{rawExt}");
            }
            else
            {
                outputPath = Path.Combine(downloadsFolder, $"{safeTitle}_{qualitySuffix}_{DateTime.Now:HHmmss}{selection.OutputExtension}");
            }

            string taskId = Guid.NewGuid().ToString("N");

            string tempDir = Path.Combine(AureliusPaths.CacheDir, taskId);
            Directory.CreateDirectory(tempDir);

            // Bổ sung đầy đủ Cookie, Referer và User-Agent mới nhất từ CoreWebView2 hiện tại cho cả Tier 1 và Tier 2
            await RefreshItemSessionHeadersAsync(ActiveCore, item, targetUrl);

            if (useYtDlp)
            {
                targetUrl = CanonicalizeStreamingUrl(targetUrl);
            }

            _hasActiveDownloadError = false;
            _hasNoStreamPrompt = false;
            _activeDownloadTabId = _currentTabId;
            _activeTask = new DownloadTaskRecord
            {
                TaskId = taskId,
                Title = item.DisplayTitle,
                Url = targetUrl,
                PageUrl = !string.IsNullOrWhiteSpace(item.PageUrl) ? item.PageUrl : CurrentSiteTargetUrl,
                OutputPath = outputPath,
                TempDir = tempDir,
                IsHls = finalIsHls,
                IsMpd = finalIsMpd,
                UseYtDlp = useYtDlp,
                IsRawFileDownload = isRawDirectFile,
                NoPlaylist = true,
                CookiesFilePath = null,
                SecondaryAudioUrl = secondaryAudioUrl,
                Quality = selection,
                Status = DownloadStatus.QUEUED,
                Headers = new Dictionary<string, string>(item.RequestHeaders, StringComparer.OrdinalIgnoreCase)
            };

            await ExecuteTaskDownloadAsync(_activeTask, allowTier3Fallback: true);
        }

        private async Task ExecuteTaskDownloadAsync(DownloadTaskRecord task, bool allowTier3Fallback = true)
        {
            _toastCts?.Cancel();
            _activeDownloadCts?.Cancel();
            var cts = new CancellationTokenSource();
            _activeDownloadCts = cts;
            _isPaused = false;
            _hasActiveDownloadError = false;
            _hasNoStreamPrompt = false;
            _isDownloadingActive = true;
            _currentDownloadPercent = 0;
            _islandProgress.Snap(0);

            int ownerTabId = _activeDownloadTabId > 0 ? _activeDownloadTabId : _currentTabId;
            var ownerCore = (_tabHosts.TryGetValue(ownerTabId, out var ownerHost) ? ownerHost.Core : null) ?? ActiveCore;

            // Tier 1 & Tier 2: Đảm bảo luôn đính kèm đủ Cookie, Referer, User-Agent mới nhất từ CoreWebView2
            await PopulateTaskSessionContextAsync(ownerCore, task);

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
                    _activeDownloadTabId = -1;
                    string doneLabel = task.IsRawFileDownload
                        ? "Tải tệp đa luồng hoàn tất 100%"
                        : (task.Quality.IsAudioOnly ? "Tải âm thanh hoàn tất 100%" : "Tải video hoàn tất 100%");
                    ShowIslandToast(doneLabel, 3400);
                }
            }
            catch (OperationCanceledException)
            {
                if (ReferenceEquals(cts, _activeDownloadCts) && _isPaused)
                    TxtDownloadStatus.Text = "Đã tạm dừng";
            }
            catch (YtDlpDownloadException yex) when (yex.IsUnsupportedUrl && ReferenceEquals(cts, _activeDownloadCts))
            {
                if (allowTier3Fallback)
                {
                    await ExecuteTier3UnsupportedUrlFallbackAsync(task, ownerTabId, ownerCore, cts);
                }
                else
                {
                    // Cả 3 tầng đều chưa tìm thấy nguồn luồng thực sự -> hiển thị hướng dẫn thân thiện + nút Rescan
                    _isDownloadingActive = false;
                    ShowIslandNoStreamPrompt();
                }
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(cts, _activeDownloadCts))
                {
                    _isDownloadingActive = false;
                    _activeDownloadTabId = -1;
                    var (shortLabel, fullLog, suggestsUpdate) = HlsAndMultiThreadDownloader.ClassifyExceptionForToolbar(ex);
                    ShowIslandDownloadError(shortLabel, fullLog, suggestsUpdate);
                }
            }
            finally
            {
                // Tier 2: Đảm bảo xoá sạch tệp cookie tạm trong khối finally
                if (!string.IsNullOrEmpty(task.CookiesFilePath) && File.Exists(task.CookiesFilePath))
                {
                    try { File.Delete(task.CookiesFilePath); } catch { }
                }
            }
        }

        // ════════════════════════ TIER 2 & TIER 3 SMART ROUTER HELPERS ════════════════════════

        private static string BuildRawFileOutputPath(string downloadsFolder, string? fileNameHint, string? fallbackTitle, string? detectedExt)
        {
            string rawName = !string.IsNullOrWhiteSpace(fileNameHint) ? fileNameHint! : (fallbackTitle ?? "Resource");
            string baseName = Path.GetFileNameWithoutExtension(rawName);
            string safeBase = string.Join("_", baseName.Split(Path.GetInvalidFileNameChars())).Trim();
            if (safeBase.Length > 80) safeBase = safeBase[..80].Trim();
            if (string.IsNullOrEmpty(safeBase)) safeBase = "Resource";

            string ext = !string.IsNullOrWhiteSpace(detectedExt)
                ? detectedExt!
                : Path.GetExtension(rawName);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".bin";
            if (!ext.StartsWith('.')) ext = "." + ext;

            return Path.Combine(downloadsFolder, $"{safeBase}_{DateTime.Now:HHmmss}{ext}");
        }

        private async Task RefreshItemSessionHeadersAsync(Microsoft.Web.WebView2.Core.CoreWebView2? core, DetectedMediaItem item, string? overrideUrl = null)
        {
            if (core == null) return;
            string targetUrl = overrideUrl ?? item.RawUrl;
            string refererUrl = !string.IsNullOrWhiteSpace(item.PageUrl) ? item.PageUrl : CurrentSiteTargetUrl;
            var fresh = await BuildDownloadHeadersAsync(core, targetUrl, item.RequestHeaders, refererUrl);
            foreach (var kv in fresh)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value))
                    item.RequestHeaders[kv.Key] = kv.Value;
            }
            item.RefreshMetaSummary();
        }

        private async Task PopulateTaskSessionContextAsync(Microsoft.Web.WebView2.Core.CoreWebView2? core, DownloadTaskRecord task)
        {
            Directory.CreateDirectory(task.TempDir);
            string refererPage = !string.IsNullOrWhiteSpace(task.PageUrl) ? task.PageUrl : CurrentSiteTargetUrl;

            if (core != null)
            {
                var freshHeaders = await BuildDownloadHeadersAsync(core, task.Url, task.Headers, refererPage);
                foreach (var kv in freshHeaders)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                        task.Headers[kv.Key] = kv.Value;
                }
            }
            else if (!task.Headers.ContainsKey("Referer") && IsHttpUrl(refererPage))
            {
                task.Headers["Referer"] = refererPage;
            }

            if (task.UseYtDlp)
            {
                string destCookie = Path.Combine(task.TempDir, $"cookies_{Guid.NewGuid():N}.txt");
                task.CookiesFilePath = await ExportNetscapeCookiesAsync(task.Url, refererPage, destCookie);
            }
        }

        /// <summary>
        /// Sắp xếp ưu tiên danh sách tài nguyên mạng đã bắt của thẻ hiện tại cho Tier 3 (a):
        /// Ưu tiên .m3u8 -> .mpd -> .mp4 -> các tệp có dung lượng lớn nhất.
        /// </summary>
        private List<DetectedMediaItem> GetPrioritizedTier3CapturedSources(int tabId, string? excludeUrl)
        {
            if (!_tabMediaMap.TryGetValue(tabId, out var list) || list.Count == 0)
                return new List<DetectedMediaItem>();

            string? excludedKey = !string.IsNullOrWhiteSpace(excludeUrl) ? GetNormalizedUrlKey(excludeUrl!) : null;

            return list
                .Where(m => !m.RequiresYtDlp &&
                            IsHttpUrl(m.RawUrl) &&
                            (excludedKey == null || !string.Equals(m.CleanUrl, excludedKey, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(GetTier3SourceRank)
                .ThenByDescending(m => m.ContentLengthBytes)
                .ThenByDescending(m => m.Height)
                .ToList();
        }

        private static int GetTier3SourceRank(DetectedMediaItem m)
        {
            string ext = m.DetectedExtension.ToLowerInvariant();
            if (m.IsHls || ext == ".m3u8") return 500;
            if (m.IsMpd || ext == ".mpd") return 450;
            if (ext == ".mp4" || m.ContentType.Contains("video/mp4", StringComparison.OrdinalIgnoreCase)) return 400;
            if (m.Category == NetworkResourceCategory.Media) return 320;
            if (m.Category == NetworkResourceCategory.Document) return 240;
            return 100;
        }

        private void PrioritizeTabMediaListInPlace(int tabId)
        {
            if (!_tabMediaMap.TryGetValue(tabId, out var list) || list.Count <= 1) return;
            var sorted = list
                .OrderByDescending(m => !m.RequiresYtDlp)
                .ThenByDescending(GetTier3SourceRank)
                .ThenByDescending(m => m.ContentLengthBytes)
                .ToList();

            list.Clear();
            foreach (var item in sorted)
                list.Add(item);
        }

        private async Task ExecuteTier3UnsupportedUrlFallbackAsync(
            DownloadTaskRecord originalTask,
            int tabId,
            Microsoft.Web.WebView2.Core.CoreWebView2? core,
            CancellationTokenSource activeCts)
        {
            if (!ReferenceEquals(activeCts, _activeDownloadCts)) return;

            string mainPageUrl = !string.IsNullOrWhiteSpace(originalTask.PageUrl)
                ? originalTask.PageUrl
                : originalTask.Url;

            // ── Bước (a): Kiểm tra danh sách luồng / tệp đã bắt từ WebResourceResponseReceived của thẻ hiện tại ──
            var captured = GetPrioritizedTier3CapturedSources(tabId, excludeUrl: originalTask.Url);

            // Nếu người dùng đang yêu cầu tải Video/Audio và trang có cả 1 luồng media + các tài liệu rời, ưu tiên luồng media
            var mediaOnlyCaptured = captured.Where(c => c.Category == NetworkResourceCategory.Media).ToList();
            var effectiveCaptured = mediaOnlyCaptured.Count > 0 ? mediaOnlyCaptured : captured;

            if (effectiveCaptured.Count == 1)
            {
                TxtDownloadStatus.Text = "Đã bắt được luồng trực tiếp — đang tải...";
                var fallbackTask = BuildTier1FallbackTaskFromItem(originalTask, effectiveCaptured[0], mainPageUrl);
                _activeTask = fallbackTask;
                await ExecuteTaskDownloadAsync(fallbackTask, allowTier3Fallback: false);
                return;
            }

            if (effectiveCaptured.Count > 1)
            {
                _isDownloadingActive = false;
                PrioritizeTabMediaListInPlace(tabId);
                if (tabId == _currentTabId)
                {
                    ApplyInspectorFilterToActiveTab();
                    RefreshDynamicIslandState();
                    _mediaSheet.Open();
                }
                ShowIslandToast($"Đã tìm thấy {effectiveCaptured.Count} nguồn trên trang — hãy chọn mục cần tải", 3200);
                return;
            }

            // ── Bước (b): Chưa có luồng mạng -> gọi ExecuteScriptAsync quét nhanh video, audio, source, iframe (bỏ qua blob:) ──
            if (core != null)
            {
                TxtDownloadStatus.Text = "Đang quét DOM (video/audio/source/iframe)...";
                var domSources = await ScanDomMediaSourcesAsync(core, mainPageUrl);
                if (!ReferenceEquals(activeCts, _activeDownloadCts)) return;

                if (domSources.Count > 0)
                {
                    var bestDom = domSources[0];
                    var fallbackTask = BuildFallbackTaskFromDomSource(originalTask, bestDom, mainPageUrl);
                    _activeTask = fallbackTask;
                    await ExecuteTaskDownloadAsync(fallbackTask, allowTier3Fallback: false);
                    return;
                }
            }

            // ── Bước (c): Cả 3 tầng đều chưa tìm thấy nguồn -> hiển thị thông báo thân thiện + nút Rescan ──
            _isDownloadingActive = false;
            ShowIslandNoStreamPrompt();
        }

        private static DownloadTaskRecord BuildTier1FallbackTaskFromItem(
            DownloadTaskRecord template,
            DetectedMediaItem pickedItem,
            string mainPageUrl)
        {
            string downloadsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            string targetUrl = pickedItem.RawUrl;
            string? secondaryAudioUrl = null;

            if (pickedItem.IsHls)
            {
                var variant = PickBestMatchingHlsVariant(pickedItem, template.Quality);
                if (variant != null && !string.IsNullOrEmpty(variant.StreamUrl))
                {
                    targetUrl = variant.StreamUrl;
                    secondaryAudioUrl = variant.AudioStreamUrl;
                }
            }

            string ext = pickedItem.DetectedExtension.ToLowerInvariant();
            bool isRawDirect = pickedItem.IsDirectFileResource ||
                               (!pickedItem.IsHls && !pickedItem.IsMpd && !template.Quality.IsAudioOnly &&
                                ext is ".webm" or ".mkv" or ".mp3");

            string newTaskId = Guid.NewGuid().ToString("N");
            string newTempDir = Path.Combine(AureliusPaths.CacheDir, newTaskId);

            string outputPath;
            if (isRawDirect)
            {
                outputPath = BuildRawFileOutputPath(downloadsFolder, pickedItem.FileNameHint, pickedItem.DisplayTitle, ext);
            }
            else
            {
                string safeTitle = string.Join("_", pickedItem.DisplayTitle.Split(Path.GetInvalidFileNameChars())).Trim();
                if (safeTitle.Length > 80) safeTitle = safeTitle[..80].Trim();
                if (string.IsNullOrEmpty(safeTitle)) safeTitle = "Media";
                string suffix = template.Quality.IsAudioOnly
                    ? $"{template.Quality.AudioFormat.ToUpperInvariant()}_{template.Quality.AudioBitrateKbps}k"
                    : "Stream";
                outputPath = Path.Combine(downloadsFolder, $"{safeTitle}_{suffix}_{DateTime.Now:HHmmss}{template.Quality.OutputExtension}");
            }

            var headers = new Dictionary<string, string>(pickedItem.RequestHeaders, StringComparer.OrdinalIgnoreCase);
            if (!headers.ContainsKey("Referer") && IsHttpUrl(mainPageUrl))
                headers["Referer"] = mainPageUrl;

            return new DownloadTaskRecord
            {
                TaskId = newTaskId,
                Title = pickedItem.DisplayTitle,
                Url = targetUrl,
                PageUrl = mainPageUrl,
                OutputPath = outputPath,
                TempDir = newTempDir,
                IsHls = pickedItem.IsHls,
                IsMpd = pickedItem.IsMpd,
                UseYtDlp = false,
                IsRawFileDownload = isRawDirect,
                NoPlaylist = true,
                SecondaryAudioUrl = secondaryAudioUrl,
                Quality = template.Quality,
                Status = DownloadStatus.QUEUED,
                Headers = headers
            };
        }

        private DownloadTaskRecord BuildFallbackTaskFromDomSource(
            DownloadTaskRecord template,
            DiscoveredDomSource domSource,
            string mainPageUrl)
        {
            string domUrl = !string.IsNullOrEmpty(domSource.Url) ? domSource.Url : template.Url;

            string downloadsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            string newTaskId = Guid.NewGuid().ToString("N");
            string newTempDir = Path.Combine(AureliusPaths.CacheDir, newTaskId);

            bool isTier1 = TryClassifyTier1DirectResource(
                domUrl, recordedMimeType: null, fileNameHint: TryExtractUrlFileName(domUrl),
                out bool isHls, out bool isMpd, out bool isRawContainer,
                out var cat, out string ext, out _, out _);

            bool useYtDlp = !isTier1;
            bool isRawFile = isTier1 && (cat != NetworkResourceCategory.Media ||
                                         ext == ".mp3" ||
                                         (!isHls && !isMpd && !template.Quality.IsAudioOnly && isRawContainer));

            string outputPath = isRawFile
                ? BuildRawFileOutputPath(downloadsFolder, TryExtractUrlFileName(domUrl), template.Title, ext)
                : template.OutputPath;

            var headers = new Dictionary<string, string>(template.Headers, StringComparer.OrdinalIgnoreCase)
            {
                ["Referer"] = mainPageUrl
            };

            return new DownloadTaskRecord
            {
                TaskId = newTaskId,
                Title = template.Title,
                Url = domUrl,
                PageUrl = mainPageUrl,
                OutputPath = outputPath,
                TempDir = newTempDir,
                IsHls = isHls,
                IsMpd = isMpd,
                UseYtDlp = useYtDlp,
                IsRawFileDownload = isRawFile,
                NoPlaylist = true,
                Quality = template.Quality,
                Status = DownloadStatus.QUEUED,
                Headers = headers
            };
        }

        private void ShowIslandNoStreamPrompt()
        {
            _toastCts?.Cancel();
            _hasActiveDownloadError = false;
            _hasNoStreamPrompt = true;
            TxtNoStreamHint.Text = "No stream detected yet — play the video for a few seconds and try again";
            SetDynamicIsland(DynamicIslandMode.NoStream);
        }

        private async void BtnRescanStreams_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            _hasNoStreamPrompt = false;

            int tabId = _currentTabId;
            var core = ActiveCore;
            string mainPageUrl = CurrentSiteTargetUrl;

            // 1. Kiểm tra lại các luồng mạng vừa mới nạp sau khi người dùng bấm Play
            var captured = GetPrioritizedTier3CapturedSources(tabId, excludeUrl: null);
            if (captured.Count == 1)
            {
                if (_activeTask != null)
                {
                    _activeDownloadTabId = tabId;
                    var task = BuildTier1FallbackTaskFromItem(_activeTask, captured[0], mainPageUrl);
                    _activeTask = task;
                    await ExecuteTaskDownloadAsync(task, allowTier3Fallback: false);
                }
                else
                {
                    await RefreshItemSessionHeadersAsync(core, captured[0]);
                    OpenQualitySelectionDialog(captured[0]);
                }
                return;
            }

            if (captured.Count > 1)
            {
                RefreshDynamicIslandState();
                PrioritizeTabMediaListInPlace(tabId);
                ApplyInspectorFilterToActiveTab();
                _mediaSheet.Open();
                return;
            }

            // 2. Quét lại DOM (video / audio / source / iframe)
            if (core != null && IsHttpUrl(mainPageUrl))
            {
                var domSources = await ScanDomMediaSourcesAsync(core, mainPageUrl);
                if (domSources.Count > 0)
                {
                    if (_activeTask != null)
                    {
                        _activeDownloadTabId = tabId;
                        var task = BuildFallbackTaskFromDomSource(_activeTask, domSources[0], mainPageUrl);
                        _activeTask = task;
                        await ExecuteTaskDownloadAsync(task, allowTier3Fallback: false);
                        return;
                    }

                    var headers = await BuildDownloadHeadersAsync(core, domSources[0].Url, Array.Empty<KeyValuePair<string, string>>(), mainPageUrl);
                    var discoveredItem = new DetectedMediaItem
                    {
                        RawUrl = domSources[0].Url,
                        CleanUrl = GetNormalizedUrlKey(domSources[0].Url),
                        PageUrl = mainPageUrl,
                        PageTitle = core.DocumentTitle ?? "Media",
                        SourceBadge = domSources[0].IsTier1Direct ? "DOM • DIRECT" : "DOM • STREAM",
                        RequiresYtDlp = !domSources[0].IsTier1Direct,
                        RequestHeaders = headers
                    };
                    discoveredItem.RefreshMetaSummary();
                    OpenQualitySelectionDialog(discoveredItem);
                    return;
                }
            }

            // 3. Nếu vẫn chưa có luồng nào phát sinh, giữ lời nhắc thân thiện và nhún nhẹ thanh trạng thái
            ShowIslandNoStreamPrompt();
            _islandTouch.Impulse(1.2, SpringParameters.Playful);
        }

        private void ShowIslandDownloadError(string shortLabel, string fullErrorLog, bool suggestsUpdate)
        {
            _toastCts?.Cancel();
            _hasActiveDownloadError = true;
            TxtDownloadErrorShort.Text = shortLabel;

            BtnIslandUpdateYtDlp.SetResourceReference(
                Control.BackgroundProperty,
                suggestsUpdate ? "PrimaryAccentSoftBgBrush" : "SegmentedIdleBgBrush");

            var tipTitle = new TextBlock
            {
                Text = $"{shortLabel} — Full Error Log",
                FontWeight = FontWeights.SemiBold,
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 6)
            };
            tipTitle.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBadgeFgBrush");

            var tipBody = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(fullErrorLog) ? shortLabel : fullErrorLog.Trim(),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap
            };
            tipBody.SetResourceReference(TextBlock.ForegroundProperty, "ToolTipFgBrush");

            var tipContent = new StackPanel { MaxWidth = 540 };
            tipContent.Children.Add(tipTitle);
            tipContent.Children.Add(tipBody);

            var styledTip = new ToolTip
            {
                Content = tipContent,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 9, 12, 9)
            };
            styledTip.SetResourceReference(Control.BackgroundProperty, "ToolTipBgBrush");
            styledTip.SetResourceReference(Control.BorderBrushProperty, "ErrorBadgeBorderBrush");

            ToolTipService.SetInitialShowDelay(DynamicIslandBorder, 150);
            ToolTipService.SetShowDuration(DynamicIslandBorder, 60000);
            DynamicIslandBorder.ToolTip = styledTip;
            IslandErrorPanel.ToolTip = styledTip;

            SetDynamicIsland(DynamicIslandMode.Error);
        }

        private async void BtnRetryDownload_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            _hasActiveDownloadError = false;
            if (_activeTask == null)
            {
                RefreshDynamicIslandState();
                return;
            }

            await ExecuteTaskDownloadAsync(_activeTask);
        }

        private async void BtnUpdateYtDlp_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (!BtnIslandUpdateYtDlp.IsEnabled) return;

            BtnIslandUpdateYtDlp.IsEnabled = false;
            BtnIslandRetry.IsEnabled = false;
            _hasActiveDownloadError = false;

            try
            {
                TxtDownloadStatus.Text = "Running yt-dlp -U...";
                _currentDownloadPercent = 25;
                SetDynamicIsland(DynamicIslandMode.Downloading);

                var (success, shortMsg, fullLog) = await _downloader.UpdateYtDlpAsync();
                if (!success)
                {
                    ShowIslandDownloadError(shortMsg, fullLog, suggestsUpdate: false);
                    return;
                }

                // Nếu vừa có tác vụ tải bị lỗi trước đó và yt-dlp vừa cập nhật bản mới, tự động thử tải lại;
                // nếu đã ở bản mới nhất thì hiển thị thông báo rõ ràng kèm kết quả cập nhật.
                bool updatedToNewBinary = !shortMsg.Contains("up to date", StringComparison.OrdinalIgnoreCase);
                if (updatedToNewBinary && _activeTask != null && _activeTask.Status == DownloadStatus.FAILED)
                {
                    TxtDownloadStatus.Text = $"{shortMsg} • Retrying...";
                    await ExecuteTaskDownloadAsync(_activeTask);
                }
                else
                {
                    ShowIslandToast(shortMsg, 3200);
                }
            }
            catch (Exception ex)
            {
                ShowIslandDownloadError("yt-dlp -U failed", ex.ToString(), suggestsUpdate: false);
            }
            finally
            {
                BtnIslandUpdateYtDlp.IsEnabled = true;
                BtnIslandRetry.IsEnabled = true;
            }
        }

        private void BtnDismissDownloadError_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            _hasActiveDownloadError = false;
            _hasNoStreamPrompt = false;
            DynamicIslandBorder.ToolTip = null;
            RefreshDynamicIslandState();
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
