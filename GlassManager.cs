using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace LocalMediaBrowser
{
    /// <summary>Mức chất lượng của vật liệu kính, từ rẻ nhất đến đắt nhất.</summary>
    public enum GlassTier
    {
        Opaque = 0,   // Giảm trong suốt / High Contrast: bề mặt đặc, màu thích ứng
        Tint = 1,     // Pin yếu / GPU yếu: chỉ phủ màu bán trong suốt, không lấy mẫu nền
        Blur = 2,     // BlurEffect có sẵn trên nền sống (không HLSL)
        Lite = 3,     // HLSL, 1 kênh màu, 8 mẫu
        Full = 4      // HLSL đầy đủ: khúc xạ + tán sắc + blur biến thiên
    }

    /// <summary>
    /// Điều phối toàn bộ vật liệu Liquid Glass: chọn tier theo trợ năng/pin/hiệu năng, lấy mẫu độ sáng nền
    /// (lưới 16x16, 15–30Hz khi có hoạt động, tạm dừng khi rảnh), nội suy tint 150–250ms và ép tương phản WCAG AA.
    /// </summary>
    public sealed class GlassManager
    {
        public static GlassManager Instance { get; } = new();

        public AppleMotionEngine Motion { get; } = new();

        // ───────── trạng thái công khai ─────────
        public Window? Window { get; private set; }
        public FrameworkElement? BackdropSource { get; private set; }
        public GlassTier Tier { get; private set; } = GlassTier.Full;
        public bool HighContrast { get; private set; }
        public bool MotionReduced { get; private set; }
        public bool PointerInside { get; private set; }

        /// <summary>True khi người dùng đang kéo thanh chia Split View hoặc thay đổi kích thước vùng web: tạm ngưng lấy mẫu &amp; cập nhật shader để tránh nghẽn Dispatcher.</summary>
        public bool IsSuspended => _manualSuspendCount > 0 || _resizeSuspendActive;

        public event Action? TierChanged;
        public event Action<bool>? SuspensionChanged;

        /// <summary>0 = kính tối, 1 = kính sáng (đã làm mượt).</summary>
        public double Mode => _mode?.Current ?? 0.0;
        public Point PointerWindow => new(_px.Current, _py.Current);

        // ───────── bảng màu ─────────
        private static readonly Color DarkTint = Color.FromRgb(0x0D, 0x14, 0x24);
        private static readonly Color LightTint = Color.FromRgb(0xF4, 0xF7, 0xFC);
        private static readonly Color DarkFg = Color.FromRgb(0xF8, 0xFA, 0xFC);
        private static readonly Color LightFg = Color.FromRgb(0x0B, 0x12, 0x20);
        private const double DarkAlpha = 0.42;
        private const double LightAlpha = 0.55;

        // ───────── nội bộ ─────────
        private readonly List<GlassSurface> _surfaces = new();
        private SpringScalar? _mode;
        private SpringScalar _boost = null!;
        private SpringScalar _px = null!;
        private SpringScalar _py = null!;
        private bool _lightMode;
        private Color _lastAvg = Color.FromRgb(0x0A, 0x0E, 0x17);
        private Color _bgEstimate = DarkTint;
        private ResourceDictionary? _resources;

        private DispatcherTimer? _sampleTimer;
        private long _activeUntilTick;
        private DispatcherTimer? _powerTimer;
        private DispatcherTimer? _resizeResumeTimer;
        private int _manualSuspendCount;
        private bool _resizeSuspendActive;

        private GlassTier _perfCap = GlassTier.Full;
        private TimeSpan _lastRenderTime;
        private double _avgFrameMs = 16.7;
        private int _badFrames;

        private readonly RenderTargetBitmap _rtb = new(16, 16, 96, 96, PixelFormats.Pbgra32);
        private readonly byte[] _buf = new byte[16 * 16 * 4];
        private readonly VisualBrush _sampleBrush = new() { ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
            public int BatteryLifeTime, BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        private GlassManager() { }

        private bool _initialized;

        // ════════════════════════ KẾT NỐI ════════════════════════

        public void Attach(Window window, FrameworkElement backdropSource, ResourceDictionary resources)
        {
            Window = window;
            BackdropSource = backdropSource;
            _resources = resources;

            if (!_initialized)
            {
                _initialized = true;

                _px = Motion.CreateSpring(0, SpringParameters.Gentle, _ => { });
                _py = Motion.CreateSpring(0, SpringParameters.Gentle, _ => { });

                // Làm mượt chế độ sáng/tối ~200ms (response 0.2, tới hạn)
                _mode = Motion.CreateSpring(0, new SpringParameters(0.2, 1.0), _ => PublishPalette(), precision: 0.002);
                _boost = Motion.CreateSpring(0, new SpringParameters(0.2, 1.0), _ => PublishPalette(), precision: 0.002);

                SystemEvents.UserPreferenceChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(Recompute);
                SystemEvents.PowerModeChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(Recompute);

                _powerTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
                _powerTimer.Tick += (_, _) => Recompute();
                _powerTimer.Start();

                CompositionTarget.Rendering += OnRendering;
            }

            window.PreviewMouseMove += (_, e) =>
            {
                if (!ReferenceEquals(Window, window)) Window = window;
                Point p = e.GetPosition(window);
                if (!PointerInside)
                {
                    PointerInside = true;
                    _px.Snap(p.X); _py.Snap(p.Y);
                }
                _px.SetTarget(p.X, SpringParameters.Gentle);
                _py.SetTarget(p.Y, SpringParameters.Gentle);
            };
            window.MouseLeave += (_, _) =>
            {
                if (ReferenceEquals(Window, window)) PointerInside = false;
            };

            Recompute();
            PublishPalette();
            Poke();
        }

        /// <summary>Cập nhật nguồn lấy mẫu nền khi người dùng chuyển thẻ (trỏ tới WebView2CompositionControl đang hiển thị).</summary>
        public void SetBackdropSource(FrameworkElement? backdropSource)
        {
            if (ReferenceEquals(BackdropSource, backdropSource)) return;
            BackdropSource = backdropSource;
            Poke();
        }

        /// <summary>Đồng bộ lại cửa sổ, nguồn nền và bảng màu khi chuyển tiêu điểm giữa cửa sổ chính và cửa sổ riêng tư.</summary>
        public void ActivateWindow(Window window, FrameworkElement? backdropSource, ResourceDictionary resources)
        {
            Window = window;
            if (backdropSource != null) BackdropSource = backdropSource;
            _resources = resources;
            PublishPalette();
            Poke();
        }

        public void Register(GlassSurface s)
        {
            if (!_surfaces.Contains(s)) _surfaces.Add(s);
            Poke();
        }

        public void Unregister(GlassSurface s) => _surfaces.Remove(s);

        /// <summary>Tạm ngưng / khôi phục toàn bộ lấy mẫu nền &amp; cập nhật GlassSurface (dùng khi kéo splitter hoặc khởi tạo Split View).</summary>
        public void SetSuspended(bool suspended)
        {
            bool before = IsSuspended;
            _manualSuspendCount = suspended ? _manualSuspendCount + 1 : Math.Max(0, _manualSuspendCount - 1);
            ApplySuspensionChange(before);
        }

        /// <summary>Tạm ngưng ngắn hạn trong lúc sự kiện SizeChanged dồn dập (tự khôi phục sau 120ms ngừng kéo).</summary>
        public void NotifyLayoutResizing()
        {
            bool before = IsSuspended;
            _resizeSuspendActive = true;
            if (_resizeResumeTimer == null)
            {
                _resizeResumeTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(120)
                };
                _resizeResumeTimer.Tick += (_, _) =>
                {
                    _resizeResumeTimer.Stop();
                    bool prev = IsSuspended;
                    _resizeSuspendActive = false;
                    ApplySuspensionChange(prev);
                };
            }
            _resizeResumeTimer.Stop();
            _resizeResumeTimer.Start();
            ApplySuspensionChange(before);
        }

        private void ApplySuspensionChange(bool wasSuspended)
        {
            bool now = IsSuspended;
            if (now == wasSuspended) return;

            if (now)
            {
                _sampleTimer?.Stop();
            }
            else
            {
                Poke();
            }

            SuspensionChanged?.Invoke(now);
        }

        /// <summary>Báo có chuyển động/cuộn/hoạt ảnh: bật lấy mẫu độ sáng trong ~1.2s kế tiếp.</summary>
        public void Poke()
        {
            _activeUntilTick = Environment.TickCount64 + 1200;
            if (IsSuspended) return;
            if (_sampleTimer == null)
            {
                _sampleTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };   // 20 Hz
                _sampleTimer.Tick += (_, _) => SampleTick();
            }
            if (!_sampleTimer.IsEnabled) _sampleTimer.Start();
        }

        // ════════════════════════ TIER: TRỢ NĂNG / PIN / HIỆU NĂNG ════════════════════════

        private static bool ReadTransparencyEnabled()
        {
            try
            {
                object? v = Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "EnableTransparency", 1);
                return v is not int i || i != 0;
            }
            catch { return true; }
        }

        private static bool ReadBatterySaver()
        {
            try { return GetSystemPowerStatus(out var s) && (s.SystemStatusFlag & 1) != 0; }
            catch { return false; }
        }

        public void Recompute()
        {
            HighContrast = SystemParameters.HighContrast;
            MotionReduced = !SystemParameters.ClientAreaAnimation;

            GlassTier t;
            if (HighContrast || !ReadTransparencyEnabled()) t = GlassTier.Opaque;
            else if ((RenderCapability.Tier >> 16) < 1 || ReadBatterySaver()) t = GlassTier.Tint;
            else if (LiquidGlassEffect.IsAvailable(true)) t = GlassTier.Full;
            else if (LiquidGlassEffect.IsAvailable(false)) t = GlassTier.Lite;
            else t = GlassTier.Blur;

            if (t > _perfCap) t = _perfCap;
            if (t == GlassTier.Lite && !LiquidGlassEffect.IsAvailable(false)) t = GlassTier.Blur;

            bool changed = t != Tier;
            Tier = t;
            PublishPalette();
            if (changed) TierChanged?.Invoke();
        }

        /// <summary>Bộ giám sát hiệu năng: kéo tier xuống nếu khung hình kéo dài quá ngân sách khi kính đang hiển thị.</summary>
        private void OnRendering(object? sender, EventArgs e)
        {
            if (e is not RenderingEventArgs ra) return;

            double dt = (ra.RenderingTime - _lastRenderTime).TotalMilliseconds;
            _lastRenderTime = ra.RenderingTime;

            if (IsSuspended || _surfaces.Count == 0 || Tier < GlassTier.Lite || dt <= 0 || dt > 120) { _badFrames = 0; return; }

            _avgFrameMs = _avgFrameMs * 0.95 + dt * 0.05;
            _badFrames = _avgFrameMs > 22.0 ? _badFrames + 1 : Math.Max(0, _badFrames - 1);

            if (_badFrames > 120)
            {
                _badFrames = 0;
                _perfCap = Tier == GlassTier.Full ? GlassTier.Lite : GlassTier.Blur;
                Recompute();
            }
        }

        // ════════════════════════ LẤY MẪU ĐỘ SÁNG NỀN ════════════════════════

        private void SampleTick()
        {
            if (IsSuspended || Environment.TickCount64 > _activeUntilTick || Tier < GlassTier.Blur)
            {
                _sampleTimer?.Stop();           // rảnh hoặc đang tạm ngưng -> dừng timer
                return;
            }

            var src = BackdropSource;
            if (src == null || src.ActualWidth < 2 || src.ActualHeight < 2) return;

            double sumR = 0, sumG = 0, sumB = 0, sumArea = 0;
            foreach (var s in _surfaces.Where(s => s.IsVisible && s.ActualWidth > 4))
            {
                if (!s.TryGetBackdropRegion(src, out Rect region)) continue;
                if (!TrySample(src, region, out Color c)) continue;

                double area = Math.Max(1, region.Width * region.Height);
                sumR += c.R * area; sumG += c.G * area; sumB += c.B * area; sumArea += area;
            }
            if (sumArea <= 0) return;

            Evaluate(Color.FromRgb((byte)(sumR / sumArea), (byte)(sumG / sumArea), (byte)(sumB / sumArea)));
        }

        private bool TrySample(FrameworkElement src, Rect region, out Color avg)
        {
            avg = default;
            region.Intersect(new Rect(0, 0, src.ActualWidth, src.ActualHeight));
            if (region.IsEmpty || region.Width < 2 || region.Height < 2) return false;

            try
            {
                _sampleBrush.Visual = src;
                _sampleBrush.Viewbox = region;

                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                    dc.DrawRectangle(_sampleBrush, null, new Rect(0, 0, 16, 16));

                _rtb.Clear();
                _rtb.Render(dv);
                _rtb.CopyPixels(_buf, 16 * 4, 0);
            }
            catch { return false; }

            const int n = 16 * 16;
            double r = 0, g = 0, b = 0, a = 0;
            for (int i = 0; i < _buf.Length; i += 4)
            {
                b += _buf[i]; g += _buf[i + 1]; r += _buf[i + 2]; a += _buf[i + 3];
            }

            if (a < n * 255 * 0.25) return false;     // chưa có nội dung hợp lệ (ví dụ trang chưa vẽ)

            double miss = (n * 255.0 - a) / 255.0;     // phần điểm ảnh trống -> coi như nền tối
            r = (r + 0x0A * miss) / n; g = (g + 0x0E * miss) / n; b = (b + 0x17 * miss) / n;
            avg = Color.FromRgb((byte)Math.Clamp(r, 0, 255), (byte)Math.Clamp(g, 0, 255), (byte)Math.Clamp(b, 0, 255));
            return true;
        }

        // ════════════════════════ THÍCH ỨNG + TƯƠNG PHẢN WCAG ════════════════════════

        private static double Lin(double c)
        {
            c /= 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        public static double RelativeLuminance(Color c) => 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);

        public static double ContrastRatio(Color a, Color b)
        {
            double la = RelativeLuminance(a), lb = RelativeLuminance(b);
            double hi = Math.Max(la, lb), lo = Math.Min(la, lb);
            return (hi + 0.05) / (lo + 0.05);
        }

        private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));

        private void Evaluate(Color avg)
        {
            _lastAvg = avg;
            double L = RelativeLuminance(avg);

            // Trễ (hysteresis) để không nhấp nháy sáng/tối quanh ngưỡng
            _lightMode = _lightMode ? L > 0.40 : L > 0.60;

            Color tint = _lightMode ? LightTint : DarkTint;
            Color fg = _lightMode ? LightFg : DarkFg;
            double baseA = _lightMode ? LightAlpha : DarkAlpha;
            double a = baseA;

            // Ép chữ >= 4.5:1: tăng độ đục của tint cho tới khi đạt (tối đa 0.92)
            Color bg = Mix(avg, tint, a);
            while (ContrastRatio(fg, bg) < 4.5 && a < 0.92)
            {
                a += 0.05;
                bg = Mix(avg, tint, a);
            }
            _bgEstimate = bg;

            _mode!.SetTarget(_lightMode ? 1.0 : 0.0, new SpringParameters(0.2, 1.0));
            _boost.SetTarget(a - baseA, new SpringParameters(0.2, 1.0));
        }

        // ════════════════════════ TRUY VẤN CHO GlassSurface ════════════════════════

        public Point4D TintDarkVec
        {
            get
            {
                double boost = _boost.Current * (1.0 - Math.Clamp(Mode, 0, 1));
                return new Point4D(DarkTint.R / 255.0, DarkTint.G / 255.0, DarkTint.B / 255.0, DarkAlpha + boost);
            }
        }

        public Point4D TintLightVec
        {
            get
            {
                double boost = _boost.Current * Math.Clamp(Mode, 0, 1);
                return new Point4D(LightTint.R / 255.0, LightTint.G / 255.0, LightTint.B / 255.0, LightAlpha + boost);
            }
        }

        public Color SolidColor()
        {
            if (HighContrast) return SystemColors.WindowColor;
            return Mix(Color.FromRgb(0x10, 0x18, 0x27), Color.FromRgb(0xF1, 0xF5, 0xFA), Math.Clamp(Mode, 0, 1));
        }

        public Color BaseFallback() => Mix(Color.FromRgb(0x0A, 0x0E, 0x17), _lastAvg, 0.35);

        // ════════════════════════ BẢNG MÀU CHỮ (DynamicResource) ════════════════════════

        private void PublishPalette()
        {
            if (_resources == null) return;

            Color fg, muted, border;
            if (HighContrast)
            {
                fg = SystemColors.WindowTextColor;
                muted = SystemColors.GrayTextColor;
                border = SystemColors.WindowTextColor;
            }
            else
            {
                // Hai đầu mút đều đạt AA nên chỉ đổi màu theo ngưỡng, lerp rất nhanh để không có khung "xám giữa".
                bool light = Mode > 0.5;
                fg = light ? LightFg : DarkFg;
                Color bg = Tier <= GlassTier.Tint ? SolidColor() : _bgEstimate;

                muted = Mix(fg, bg, 0.28);
                if (ContrastRatio(muted, bg) < 4.5) muted = Mix(fg, bg, 0.14);
                if (ContrastRatio(muted, bg) < 3.0) muted = fg;

                border = light ? Color.FromArgb(0x55, 0x00, 0x00, 0x00) : Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF);
            }

            _resources["GlassFg"] = new SolidColorBrush(fg);
            _resources["GlassFgMuted"] = new SolidColorBrush(muted);
            _resources["GlassEdge"] = new SolidColorBrush(border);
        }
    }
}
