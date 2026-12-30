#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace LocalMediaBrowser.Core.UI
{
    /// <summary>
    /// Handles WebView2's HWND / DirectComposition airspace limitation for Apple-style Liquid Glass menus,
    /// flyouts, dialogs, and sidebars:
    /// - Captures a single downscaled JPEG snapshot via <see cref="CoreWebView2.CapturePreviewAsync"/>
    ///   (or a 1/4-scale XAML snapshot when on the pure XAML New Tab page) bounded by a strict 150 ms timeout.
    /// - Decodes and runs a 3-pass separable Gaussian-approximation blur + vibrancy &amp; contrast normalization
    ///   100% off the UI Thread (<see cref="Task.Run(Action)"/>) into a frozen <see cref="BitmapSource"/>.
    /// - Releases all bitmap buffers when menus close so zero background memory or rendering loops remain.
    /// </summary>
    internal static class GlassBackdropCapturer
    {
        private const int CaptureTimeoutMs = 150;
        private const long ShortReuseWindowMs = 260;

        private static readonly object CacheSync = new();
        private static BitmapSource? s_recentBlurredFrame;
        private static long s_recentFrameTick;
        private static int s_recentSourceHash;
        private static AppThemeMode s_recentTheme;

        public static void ClearShortCache()
        {
            lock (CacheSync)
            {
                s_recentBlurredFrame = null;
                s_recentFrameTick = 0;
                s_recentSourceHash = 0;
            }
        }

        /// <summary>
        /// Captures, blurs, and attaches a one-shot backdrop behind <paramref name="surface"/>.
        /// Never throws; smoothly leaves the surface on its semi-transparent fallback brush on timeout or failure.
        /// </summary>
        public static async Task CaptureAndApplyAsync(
            GlassSurface surface,
            Rect settledSurfaceBoundsInBackdrop,
            CoreWebView2? activeCore,
            FrameworkElement? backdropElement,
            bool isPureXamlBackdrop,
            AppThemeMode theme,
            CancellationToken ct)
        {
            if (ct.IsCancellationRequested || backdropElement == null)
                return;

            double srcW = backdropElement.ActualWidth;
            double srcH = backdropElement.ActualHeight;
            if (srcW < 16 || srcH < 16 || settledSurfaceBoundsInBackdrop.Width < 4 || settledSurfaceBoundsInBackdrop.Height < 4)
                return;

            // Compute normalized [0..1] Viewbox mapping the surface onto the full backdrop frame
            Rect normalizedViewbox = new(
                settledSurfaceBoundsInBackdrop.X / srcW,
                settledSurfaceBoundsInBackdrop.Y / srcH,
                settledSurfaceBoundsInBackdrop.Width / srcW,
                settledSurfaceBoundsInBackdrop.Height / srcH);

            int sourceKey = isPureXamlBackdrop
                ? backdropElement.GetHashCode()
                : (activeCore?.GetHashCode() ?? backdropElement.GetHashCode());

            // Reuse a fresh frame (<260 ms old) when user switches straight from one toolbar flyout to another
            BitmapSource? cached = TryGetRecentFrame(sourceKey, theme);
            if (cached != null)
            {
                if (!ct.IsCancellationRequested && surface.IsVisible)
                    surface.SetCapturedBackdrop(cached, normalizedViewbox);
                return;
            }

            int decodeWidth = Math.Clamp((int)Math.Round(srcW * 0.24), 180, 440);
            int decodeHeight = Math.Clamp((int)Math.Round(srcH * 0.24), 110, 300);

            BitmapSource? blurred = isPureXamlBackdrop
                ? await CaptureAndBlurXamlElementAsync(backdropElement, srcW, srcH, decodeWidth, decodeHeight, theme, ct)
                : await CaptureAndBlurWebViewAsync(activeCore, backdropElement, decodeWidth, theme, ct);

            if (blurred == null || ct.IsCancellationRequested || !surface.IsVisible)
                return;

            StoreRecentFrame(blurred, sourceKey, theme);
            surface.SetCapturedBackdrop(blurred, normalizedViewbox);
        }

        private static BitmapSource? TryGetRecentFrame(int sourceKey, AppThemeMode theme)
        {
            lock (CacheSync)
            {
                if (s_recentBlurredFrame != null &&
                    s_recentSourceHash == sourceKey &&
                    s_recentTheme == theme &&
                    Environment.TickCount64 - s_recentFrameTick <= ShortReuseWindowMs)
                {
                    return s_recentBlurredFrame;
                }
                return null;
            }
        }

        private static void StoreRecentFrame(BitmapSource bmp, int sourceKey, AppThemeMode theme)
        {
            lock (CacheSync)
            {
                s_recentBlurredFrame = bmp;
                s_recentSourceHash = sourceKey;
                s_recentTheme = theme;
                s_recentFrameTick = Environment.TickCount64;
            }
        }

        private static async Task<BitmapSource?> CaptureAndBlurWebViewAsync(
            CoreWebView2? core,
            FrameworkElement webViewElement,
            int decodeWidth,
            AppThemeMode theme,
            CancellationToken ct)
        {
            if (core == null || !webViewElement.IsVisible)
                return null;

            try
            {
                if (core.IsSuspended)
                    return null;
            }
            catch
            {
                return null;
            }

            byte[]? jpegBytes = null;
            var ms = new MemoryStream(32 * 1024);
            try
            {
                Task captureTask = core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, ms);
                Task winner = await Task.WhenAny(captureTask, Task.Delay(CaptureTimeoutMs, ct));
                if (!ReferenceEquals(winner, captureTask))
                {
                    // Observe late faults silently and keep stream alive until WebView2 finishes writing
                    _ = captureTask.ContinueWith(t =>
                    {
                        _ = t.Exception;
                        try { ms.Dispose(); } catch { }
                    }, TaskScheduler.Default);
                    return null;
                }

                await captureTask; // propagate COM failure into local catch if any
                if (ct.IsCancellationRequested || ms.Length < 32)
                {
                    ms.Dispose();
                    return null;
                }

                jpegBytes = ms.ToArray();
                ms.Dispose();
            }
            catch
            {
                try { ms.Dispose(); } catch { }
                return null;
            }

            if (jpegBytes == null || ct.IsCancellationRequested)
                return null;

            bool isLightTheme = theme == AppThemeMode.LightSunriseOrange;
            return await Task.Run(() => DecodeBlurAndFreezeJpeg(jpegBytes, decodeWidth, isLightTheme, ct), ct)
                .ConfigureAwait(true);
        }

        private static async Task<BitmapSource?> CaptureAndBlurXamlElementAsync(
            FrameworkElement xamlRoot,
            double srcW,
            double srcH,
            int targetW,
            int targetH,
            AppThemeMode theme,
            CancellationToken ct)
        {
            if (!xamlRoot.IsVisible || targetW < 16 || targetH < 16)
                return null;

            int stride = targetW * 4;
            byte[] rented = ArrayPool<byte>.Shared.Rent(stride * targetH);
            try
            {
                var dv = new DrawingVisual();
                using (DrawingContext dc = dv.RenderOpen())
                {
                    var vb = new VisualBrush(xamlRoot)
                    {
                        Stretch = Stretch.Fill,
                        ViewboxUnits = BrushMappingMode.Absolute,
                        Viewbox = new Rect(0, 0, srcW, srcH)
                    };
                    dc.DrawRectangle(vb, null, new Rect(0, 0, targetW, targetH));
                }

                var rtb = new RenderTargetBitmap(targetW, targetH, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dv);
                rtb.CopyPixels(rented, stride, 0);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(rented);
                return null;
            }

            bool isLightTheme = theme == AppThemeMode.LightSunriseOrange;
            return await Task.Run(() =>
            {
                try
                {
                    if (ct.IsCancellationRequested) return null;
                    return BlurToneAndCreateFrozenBitmap(rented, targetW, targetH, isLightTheme);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }, ct).ConfigureAwait(true);
        }

        private static BitmapSource? DecodeBlurAndFreezeJpeg(
            byte[] jpegBytes,
            int decodeWidth,
            bool isLightTheme,
            CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return null;

            int w, h, stride;
            byte[]? rented = null;
            try
            {
                BitmapSource decoded;
                using (var mem = new MemoryStream(jpegBytes, writable: false))
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.DecodePixelWidth = decodeWidth;
                    bi.StreamSource = mem;
                    bi.EndInit();
                    bi.Freeze();

                    decoded = bi.Format == PixelFormats.Pbgra32
                        ? bi
                        : new FormatConvertedBitmap(bi, PixelFormats.Pbgra32, null, 0);
                }

                w = decoded.PixelWidth;
                h = decoded.PixelHeight;
                if (w < 8 || h < 8 || ct.IsCancellationRequested)
                    return null;

                stride = w * 4;
                rented = ArrayPool<byte>.Shared.Rent(stride * h);
                decoded.CopyPixels(rented, stride, 0);

                return BlurToneAndCreateFrozenBitmap(rented, w, h, isLightTheme);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Runs a 3-pass separable O(1)-per-pixel box blur (radius 6 at ~1/4 resolution ≈ 24–28 px screen Gaussian sigma)
        /// followed by Apple vibrancy &amp; highlight/shadow normalization so background colors glow softly through
        /// the glass while text contrast remains sharp across both bright-white and pitch-dark pages.
        /// </summary>
        private static BitmapSource? BlurToneAndCreateFrozenBitmap(byte[] srcPixels, int w, int h, bool isLightTheme)
        {
            int byteLen = w * h * 4;
            byte[] scratch = ArrayPool<byte>.Shared.Rent(byteLen);
            try
            {
                const int radius = 6;
                // 3 separable horizontal + vertical passes closely approximate a true Gaussian kernel
                BoxBlurHorizontal(srcPixels, scratch, w, h, radius);
                BoxBlurVertical(scratch, srcPixels, w, h, radius);

                BoxBlurHorizontal(srcPixels, scratch, w, h, radius);
                BoxBlurVertical(scratch, srcPixels, w, h, radius);

                BoxBlurHorizontal(srcPixels, scratch, w, h, radius - 1);
                BoxBlurVertical(scratch, srcPixels, w, h, radius - 1);

                ApplyAppleVibrancyAndContrastCurve(srcPixels, byteLen, isLightTheme);

                var result = BitmapSource.Create(
                    w, h, 96, 96,
                    PixelFormats.Pbgra32,
                    palette: null,
                    pixels: srcPixels,
                    stride: w * 4);
                result.Freeze();
                return result;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int r)
        {
            int diam = r * 2 + 1;
            for (int y = 0; y < h; y++)
            {
                int rowOffset = y * w * 4;
                int sumB = 0, sumG = 0, sumR = 0;

                for (int ix = -r; ix <= r; ix++)
                {
                    int cx = ix < 0 ? 0 : (ix >= w ? w - 1 : ix);
                    int p = rowOffset + cx * 4;
                    sumB += src[p];
                    sumG += src[p + 1];
                    sumR += src[p + 2];
                }

                for (int x = 0; x < w; x++)
                {
                    int dp = rowOffset + x * 4;
                    dst[dp] = (byte)(sumB / diam);
                    dst[dp + 1] = (byte)(sumG / diam);
                    dst[dp + 2] = (byte)(sumR / diam);
                    dst[dp + 3] = 255;

                    int removeX = x - r;
                    if (removeX < 0) removeX = 0;
                    int addX = x + r + 1;
                    if (addX >= w) addX = w - 1;

                    int rp = rowOffset + removeX * 4;
                    int ap = rowOffset + addX * 4;

                    sumB += src[ap] - src[rp];
                    sumG += src[ap + 1] - src[rp + 1];
                    sumR += src[ap + 2] - src[rp + 2];
                }
            }
        }

        private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int r)
        {
            int diam = r * 2 + 1;
            int stride = w * 4;

            for (int x = 0; x < w; x++)
            {
                int colOffset = x * 4;
                int sumB = 0, sumG = 0, sumR = 0;

                for (int iy = -r; iy <= r; iy++)
                {
                    int cy = iy < 0 ? 0 : (iy >= h ? h - 1 : iy);
                    int p = cy * stride + colOffset;
                    sumB += src[p];
                    sumG += src[p + 1];
                    sumR += src[p + 2];
                }

                for (int y = 0; y < h; y++)
                {
                    int dp = y * stride + colOffset;
                    dst[dp] = (byte)(sumB / diam);
                    dst[dp + 1] = (byte)(sumG / diam);
                    dst[dp + 2] = (byte)(sumR / diam);
                    dst[dp + 3] = 255;

                    int removeY = y - r;
                    if (removeY < 0) removeY = 0;
                    int addY = y + r + 1;
                    if (addY >= h) addY = h - 1;

                    int rp = removeY * stride + colOffset;
                    int ap = addY * stride + colOffset;

                    sumB += src[ap] - src[rp];
                    sumG += src[ap + 1] - src[rp + 1];
                    sumR += src[ap + 2] - src[rp + 2];
                }
            }
        }

        private static void ApplyAppleVibrancyAndContrastCurve(byte[] pixels, int byteLen, bool isLightTheme)
        {
            const float satBoostDark = 1.24f;
            const float satBoostLight = 1.16f;
            float sat = isLightTheme ? satBoostLight : satBoostDark;

            for (int i = 0; i < byteLen; i += 4)
            {
                float b = pixels[i] / 255f;
                float g = pixels[i + 1] / 255f;
                float r = pixels[i + 2] / 255f;

                float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;

                // Vibrancy saturation boost so rich webpage hues glow gently through the glass
                r = luma + (r - luma) * sat;
                g = luma + (g - luma) * sat;
                b = luma + (b - luma) * sat;

                if (!isLightTheme)
                {
                    // Dark Liquid Glass: softly compress blinding pure-white highlights while lifting pitch-black
                    // so the glass is never an opaque black box AND white text stays razor-sharp >= 6.5:1 contrast.
                    r = 0.055f + r * 0.56f;
                    g = 0.068f + g * 0.56f;
                    b = 0.095f + b * 0.58f;
                }
                else
                {
                    // Light White-Orange Glass: softly lift deep shadows toward warm milky ivory so dark pages
                    // don't look muddy gray while keeping warm hue nuances visible.
                    r = 0.44f + r * 0.54f;
                    g = 0.42f + g * 0.54f;
                    b = 0.40f + b * 0.54f;
                }

                pixels[i] = (byte)Math.Clamp((int)(b * 255f + 0.5f), 0, 255);
                pixels[i + 1] = (byte)Math.Clamp((int)(g * 255f + 0.5f), 0, 255);
                pixels[i + 2] = (byte)Math.Clamp((int)(r * 255f + 0.5f), 0, 255);
                pixels[i + 3] = 255;
            }
        }
    }
}
