#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalMediaBrowser.Core.Configuration;

namespace LocalMediaBrowser
{
    public partial class MainWindow
    {
        // ════════════════════════ TRANG THẺ MỚI THUẦN XAML (0 MB WEBVIEW2) ════════════════════════
        //
        // Trước đây mỗi Thẻ Mới đều khởi tạo sẵn một WebView2CompositionControl + tiến trình renderer Chromium
        // chỉ để vẽ đồng hồ, ô tìm kiếm và 4 nút tắt qua NavigateToString().
        // Nay Trang Thẻ Mới được dựng 100% bằng WPF XAML nhẹ (NewTabXamlRoot): WebView2 chỉ được khởi tạo
        // khi người dùng thực sự điều hướng tới một địa chỉ web.

        private string? _customNtpBgPath;
        private DispatcherTimer? _ntpClockTimer;
        private SpringScalar? _ntpParallaxX;
        private SpringScalar? _ntpParallaxY;
        private bool _ntpMotionInitialized;

        private static string AssetsDir => AureliusPaths.AssetsDir;

        private static bool IsNewTabUrl(string? url) => AureliusPaths.IsNewTabUri(url);

        private async System.Threading.Tasks.Task LoadCustomNtpBackgroundAsync()
        {
            var (resolvedPath, frozenBmp) = await System.Threading.Tasks.Task.Run(() =>
            {
                string? found = null;
                try
                {
                    if (Directory.Exists(AssetsDir))
                        found = Directory.EnumerateFiles(AssetsDir, "ntp-bg.*").FirstOrDefault();
                }
                catch
                {
                    found = null;
                }

                if (string.IsNullOrEmpty(found) || !File.Exists(found))
                    return ((string?)null, (BitmapImage?)null);

                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                    bmp.UriSource = new Uri(found, UriKind.Absolute);
                    bmp.EndInit();
                    bmp.Freeze();
                    return ((string?)found, (BitmapImage?)bmp);
                }
                catch
                {
                    return ((string?)null, (BitmapImage?)null);
                }
            });

            _customNtpBgPath = resolvedPath;
            if (frozenBmp != null)
            {
                NtpWallpaperImage.Source = frozenBmp;
                NtpWallpaperImage.Visibility = Visibility.Visible;
            }
            else
            {
                NtpWallpaperImage.Source = null;
                NtpWallpaperImage.Visibility = Visibility.Collapsed;
            }
        }

        private void LoadCustomNtpBackground()
        {
            try
            {
                if (Directory.Exists(AssetsDir))
                {
                    _customNtpBgPath = Directory.EnumerateFiles(AssetsDir, "ntp-bg.*").FirstOrDefault();
                }
            }
            catch
            {
                _customNtpBgPath = null;
            }

            ApplyCustomNtpBackgroundToXaml();
        }

        private void SetCustomNtpBackground(string sourcePath)
        {
            Directory.CreateDirectory(AssetsDir);

            foreach (var old in Directory.EnumerateFiles(AssetsDir, "ntp-bg.*"))
            {
                try { File.Delete(old); } catch { }
            }

            string name = "ntp-bg" + Path.GetExtension(sourcePath).ToLowerInvariant();
            string dest = Path.Combine(AssetsDir, name);
            File.Copy(sourcePath, dest, overwrite: true);
            _customNtpBgPath = dest;

            ApplyCustomNtpBackgroundToXaml();
        }

        private void ApplyCustomNtpBackgroundToXaml()
        {
            try
            {
                if (string.IsNullOrEmpty(_customNtpBgPath) || !File.Exists(_customNtpBgPath))
                {
                    NtpWallpaperImage.Source = null;
                    NtpWallpaperImage.Visibility = Visibility.Collapsed;
                    return;
                }

                // CacheOption.OnLoad đọc hết tệp vào bộ nhớ rồi đóng handle ngay -> không khoá tệp khi người dùng đổi ảnh lần sau.
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bmp.UriSource = new Uri(_customNtpBgPath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();

                NtpWallpaperImage.Source = bmp;
                NtpWallpaperImage.Visibility = Visibility.Visible;
            }
            catch
            {
                NtpWallpaperImage.Source = null;
                NtpWallpaperImage.Visibility = Visibility.Collapsed;
            }

            if (NewTabXamlRoot.Visibility == Visibility.Visible)
                GlassManager.Instance.Poke();
        }

        private void EnsureNewTabXamlInitialized()
        {
            if (_ntpMotionInitialized) return;
            _ntpMotionInitialized = true;

            NtpPrivateBadge.Visibility = _isPrivateWindow ? Visibility.Visible : Visibility.Collapsed;

            _ntpParallaxX = _motion.CreateSpring(0, new SpringParameters(0.55, 0.88), x =>
            {
                NtpBackdropTranslate.X = -x * 14.0;
                NtpForegroundTranslate.X = x * 5.0;
            }, precision: 0.002);

            _ntpParallaxY = _motion.CreateSpring(0, new SpringParameters(0.55, 0.88), y =>
            {
                NtpBackdropTranslate.Y = -y * 10.0;
                NtpForegroundTranslate.Y = y * 4.0;
            }, precision: 0.002);

            _motion.AttachTactileSpring(BtnNtpSearchGo, 1.04, 0.94);
            _motion.AttachTactileSpring(NtpTileGoogle, 1.04, 0.94);
            _motion.AttachTactileSpring(NtpTileYouTube, 1.04, 0.94);
            _motion.AttachTactileSpring(NtpTilePikPak, 1.04, 0.94);
            _motion.AttachTactileSpring(NtpTileStreamTest, 1.04, 0.94);
        }

        private void ShowNewTabXaml(bool resetSearchInput = false)
        {
            EnsureNewTabXamlInitialized();

            if (resetSearchInput)
                TxtNtpSearch.Text = string.Empty;

            UpdateNewTabClockText();
            RefreshNewTabStatsUI();

            NewTabXamlRoot.Visibility = Visibility.Visible;
            StartNewTabClockTimer();
        }

        private void HideNewTabXaml()
        {
            StopNewTabClockTimer();
            if (NewTabXamlRoot.Visibility != Visibility.Collapsed)
                NewTabXamlRoot.Visibility = Visibility.Collapsed;
        }

        private void StartNewTabClockTimer()
        {
            if (_ntpClockTimer == null)
            {
                _ntpClockTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromSeconds(1)
                };
                _ntpClockTimer.Tick += (_, _) => UpdateNewTabClockText();
            }
            if (!_ntpClockTimer.IsEnabled) _ntpClockTimer.Start();
        }

        private void StopNewTabClockTimer() => _ntpClockTimer?.Stop();

        private void UpdateNewTabClockText()
        {
            TxtNtpClock.Text = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        private void RefreshNewTabStatsUI()
        {
            long ads = System.Threading.Interlocked.Read(ref _adsBlockedCount);
            double mbSaved = Math.Round(ads * 0.05, 1);
            TxtNtpAdsCount.Text = ads.ToString(CultureInfo.InvariantCulture);
            TxtNtpMbSaved.Text = $"{mbSaved.ToString("0.#", CultureInfo.InvariantCulture)} MB";
        }

        private void NewTabXamlRoot_MouseMove(object sender, MouseEventArgs e)
        {
            if (GlassManager.Instance.MotionReduced || _ntpParallaxX == null || _ntpParallaxY == null) return;
            double w = NewTabXamlRoot.ActualWidth, h = NewTabXamlRoot.ActualHeight;
            if (w <= 1 || h <= 1) return;

            Point p = e.GetPosition(NewTabXamlRoot);
            double nx = Math.Clamp((p.X / w - 0.5) * 2.0, -1.0, 1.0);
            double ny = Math.Clamp((p.Y / h - 0.5) * 2.0, -1.0, 1.0);
            _ntpParallaxX.SetTarget(nx);
            _ntpParallaxY.SetTarget(ny);
        }

        private void TxtNtpSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            TxtNtpSearchWatermark.Visibility = string.IsNullOrEmpty(TxtNtpSearch.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void TxtNtpSearch_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            SubmitNewTabSearch();
            e.Handled = true;
        }

        private void BtnNtpSearchGo_Click(object sender, RoutedEventArgs e) => SubmitNewTabSearch();

        private void SubmitNewTabSearch()
        {
            string query = TxtNtpSearch.Text.Trim();
            if (string.IsNullOrEmpty(query)) return;
            TxtNtpSearch.Text = string.Empty;
            NavigateToTarget(query);
        }

        private void NtpShortcutTile_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not string url || string.IsNullOrWhiteSpace(url))
                return;

            if (e.ChangedButton == MouseButton.Middle)
            {
                CreateNewTab(url, switchToTab: false, openedFromPage: true);
                e.Handled = true;
            }
            else if (e.ChangedButton == MouseButton.Left)
            {
                bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                if (ctrl)
                    CreateNewTab(url, switchToTab: shift, openedFromPage: true);
                else
                    NavigateToTarget(url);
                e.Handled = true;
            }
        }
    }
}
