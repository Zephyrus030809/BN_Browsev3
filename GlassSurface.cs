using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace LocalMediaBrowser
{
    public enum GlassMaterial
    {
        /// <summary>Tự thích ứng, dùng cho phần lớn điều khiển và điều hướng.</summary>
        Regular,
        /// <summary>Trong suốt hơn, kèm scrim làm tối nhẹ; chỉ dùng cho bề mặt giàu media.</summary>
        Clear
    }

    /// <summary>
    /// Bề mặt Liquid Glass. Là một Grid: các phần tử con khai báo trong XAML nằm TRÊN lớp kính.
    /// Bên dưới nội dung gồm: bóng đổ -> lớp đặc/tint (khi tier thấp) -> "thấu kính" lấy mẫu trang web đang chạy.
    /// </summary>
    public class GlassSurface : Grid
    {
        public static readonly DependencyProperty MaterialProperty = DependencyProperty.Register(
            nameof(Material), typeof(GlassMaterial), typeof(GlassSurface), new PropertyMetadata(GlassMaterial.Regular));

        public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
            nameof(CornerRadius), typeof(double), typeof(GlassSurface),
            new PropertyMetadata(22.0, (d, _) => ((GlassSurface)d).ApplyGeometry()));

        /// <summary>Độ dày cảm nhận: menu/sidebar lớn dùng giá trị cao -> khúc xạ rõ hơn, bóng sâu hơn.</summary>
        public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
            nameof(Thickness), typeof(double), typeof(GlassSurface),
            new PropertyMetadata(1.0, (d, _) => ((GlassSurface)d).ApplyGeometry()));

        public GlassMaterial Material { get => (GlassMaterial)GetValue(MaterialProperty); set => SetValue(MaterialProperty, value); }
        public double CornerRadius { get => (double)GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }
        public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }

        private const double Pad = 28.0;

        private readonly SquircleBorder _shadow = new() { Background = Brushes.Black, IsHitTestVisible = false };
        private readonly SquircleBorder _solid = new() { IsHitTestVisible = false, BorderThickness = new Thickness(1) };
        private readonly Rectangle _lens = new() { IsHitTestVisible = false, Margin = new Thickness(-Pad) };
        private readonly SolidColorBrush _solidBrush = new(Colors.Black);
        private readonly VisualBrush _brush = new()
        {
            ViewboxUnits = BrushMappingMode.Absolute,
            ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
            Viewport = new Rect(0, 0, 1, 1),
            Stretch = Stretch.Fill,
            TileMode = TileMode.None
        };

        private readonly BlurEffect _blur = new() { Radius = 16, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };
        private LiquidGlassEffect? _effect;
        private bool _effectHigh;
        private Rect _lastViewbox;
        private bool _active;
        private readonly SpringScalar _glow;
        private readonly Stopwatch _renderThrottle = Stopwatch.StartNew();
        private long _lastRenderMs;
        private const long MinFrameIntervalMs = 16;   // giới hạn tối đa ~60 FPS trên màn hình tần số quét cao

        public GlassSurface()
        {
            Background = Brushes.Transparent;   // nhận chuột trên toàn bề mặt (không để click xuyên xuống trang web)

            _lens.Fill = _brush;
            _solid.Background = _solidBrush;
            _solid.SetResourceReference(Border.BorderBrushProperty, "GlassEdge");

            Children.Add(_shadow);
            Children.Add(_solid);
            Children.Add(_lens);

            _glow = GlassManager.Instance.Motion.CreateSpring(0, SpringParameters.Snappy, _ => { });

            Loaded += (_, _) =>
            {
                GlassManager.Instance.TierChanged += OnTierChanged;
                GlassManager.Instance.SuspensionChanged += OnSuspensionChanged;
                ApplyTier();
                UpdateActive();
            };
            Unloaded += (_, _) =>
            {
                GlassManager.Instance.TierChanged -= OnTierChanged;
                GlassManager.Instance.SuspensionChanged -= OnSuspensionChanged;
                SetActive(false);
            };
            IsVisibleChanged += (_, _) => UpdateActive();
            SizeChanged += (_, _) =>
            {
                if (!GlassManager.Instance.IsSuspended) ApplyGeometry();
            };

            // "Sáng lên khi chạm": nhấn tăng độ phát sáng viền + điểm sáng, thả ra thì lò xo kéo về.
            PreviewMouseLeftButtonDown += (_, _) => _glow.SetTarget(1.0, SpringParameters.Snappy);
            PreviewMouseLeftButtonUp += (_, _) => _glow.SetTarget(0.0, SpringParameters.Playful);
            MouseLeave += (_, _) => _glow.SetTarget(0.0, SpringParameters.Smooth);
        }

        // ════════════════════════ TIER ════════════════════════

        private void OnTierChanged() => Dispatcher.BeginInvoke(ApplyTier);

        private void ApplyTier()
        {
            var mgr = GlassManager.Instance;
            GlassTier tier = mgr.Tier;
            bool canSample = tier >= GlassTier.Blur && mgr.BackdropSource != null;

            _lens.Visibility = canSample ? Visibility.Visible : Visibility.Collapsed;

            if (canSample && tier >= GlassTier.Lite)
            {
                bool high = tier == GlassTier.Full;
                try
                {
                    if (_effect == null || _effectHigh != high)
                    {
                        _effect = new LiquidGlassEffect(high);
                        _effectHigh = high;
                    }
                    _lens.Margin = new Thickness(-Pad);
                    _lens.Effect = _effect;
                    _lens.Clip = null;
                    _solid.Visibility = Visibility.Collapsed;
                }
                catch
                {
                    tier = GlassTier.Blur;      // shader không dùng được: rơi xuống blur có sẵn
                }
            }

            if (canSample && tier == GlassTier.Blur)
            {
                _effect = null;
                _lens.Margin = new Thickness(0);
                _lens.Effect = _blur;
                _solid.Visibility = Visibility.Visible;     // lớp tint phủ lên blur
            }

            if (!canSample)
            {
                _lens.Effect = null;
                _solid.Visibility = Visibility.Visible;
            }

            ApplyGeometry();
        }

        // ════════════════════════ HÌNH HỌC / BÓNG ════════════════════════

        private void ApplyGeometry()
        {
            double w = ActualWidth, h = ActualHeight;
            double r = CornerRadius;
            double t = Math.Max(0.5, Thickness);

            _shadow.CornerRadius = new CornerRadius(r);
            _solid.CornerRadius = new CornerRadius(r);

            bool opaque = GlassManager.Instance.Tier == GlassTier.Opaque;
            _shadow.Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 16 + 16 * t,
                ShadowDepth = 4 + 5 * t,
                Direction = 270,
                Opacity = opaque ? 0.28 : 0.40,
                RenderingBias = RenderingBias.Performance
            };

            if (_lens.Effect == _blur && w > 0 && h > 0)
                _lens.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        }

        // ════════════════════════ VÒNG LẶP MỖI KHUNG HÌNH ════════════════════════

        private void UpdateActive() => SetActive(IsLoaded && IsVisible);

        private void SetActive(bool on)
        {
            if (on == _active) return;
            _active = on;

            if (on)
            {
                GlassManager.Instance.Register(this);
                CompositionTarget.Rendering += OnRendering;
            }
            else
            {
                GlassManager.Instance.Unregister(this);
                CompositionTarget.Rendering -= OnRendering;
            }
        }

        public bool TryGetBackdropRegion(FrameworkElement source, out Rect region)
        {
            region = Rect.Empty;
            try
            {
                region = TransformToVisual(source).TransformBounds(new Rect(0, 0, ActualWidth, ActualHeight));
                return true;
            }
            catch { return false; }
        }

        private void OnSuspensionChanged(bool suspended)
        {
            if (!suspended && _active)
            {
                _lastViewbox = Rect.Empty;
                ApplyGeometry();
            }
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            if (ActualWidth <= 0 || ActualHeight <= 0) return;
            var mgr = GlassManager.Instance;
            if (mgr.IsSuspended) return;

            long nowMs = _renderThrottle.ElapsedMilliseconds;
            if (nowMs - _lastRenderMs < MinFrameIntervalMs) return;
            _lastRenderMs = nowMs;

            // Cập nhật màu lớp đặc / tint theo chế độ sáng-tối đã làm mượt
            if (_solid.Visibility == Visibility.Visible)
            {
                Color c = mgr.SolidColor();
                byte alpha = mgr.Tier switch
                {
                    GlassTier.Opaque => 255,
                    GlassTier.Tint => 224,
                    _ => (byte)(255 * Math.Clamp(0.30 + 0.18 * mgr.Mode, 0, 1))
                };
                _solidBrush.Color = Color.FromArgb(alpha, c.R, c.G, c.B);
            }

            if (_lens.Visibility != Visibility.Visible) return;

            UpdateViewbox(mgr);
            if (_effect != null && _lens.Effect == _effect) PushShader(mgr);
        }

        private void UpdateViewbox(GlassManager mgr)
        {
            var src = mgr.BackdropSource;
            if (src == null || src.ActualWidth <= 0) return;

            if (!ReferenceEquals(_brush.Visual, src))
            {
                _brush.Visual = src;
                _lastViewbox = Rect.Empty;
            }

            Rect r;
            try { r = _lens.TransformToVisual(src).TransformBounds(new Rect(0, 0, _lens.ActualWidth, _lens.ActualHeight)); }
            catch { return; }

            if (r.IsEmpty || r.Width < 1 || r.Height < 1) return;

            // Viền ngoài web: phần nằm ngoài nguồn sẽ trong suốt và được shader trộn với màu nền dự phòng.
            if (Math.Abs(r.X - _lastViewbox.X) > 0.05 || Math.Abs(r.Y - _lastViewbox.Y) > 0.05 ||
                Math.Abs(r.Width - _lastViewbox.Width) > 0.05 || Math.Abs(r.Height - _lastViewbox.Height) > 0.05)
            {
                _brush.Viewbox = r;
                _lastViewbox = r;
                mgr.Poke();     // kính đang di chuyển / co giãn -> nội dung phía sau thay đổi
            }
        }

        private void PushShader(GlassManager mgr)
        {
            if (_effect == null) return;

            double w = ActualWidth, h = ActualHeight;
            double t = Math.Max(0.5, Thickness);
            bool clear = Material == GlassMaterial.Clear;
            bool reduced = mgr.MotionReduced;

            double radius = Math.Min(CornerRadius, Math.Min(w, h) / 2.0);
            double bezel = Math.Min(10 + 8 * t, Math.Min(w, h) / 2.0);

            // Reduced Motion: tắt lệch khúc xạ & tán sắc (không còn "trượt" theo chuyển động)
            double refract = reduced ? 0 : (clear ? 14.0 : 11.0);
            double dispersion = reduced ? 0 : (clear ? 0.05 : 0.035);
            double blur = clear ? 3.0 : 14.0;
            double saturation = clear ? 1.15 : 1.5;

            // Con trỏ trong toạ độ của vùng vẽ (đã gồm lề đệm)
            Point pl = new(-10000, -10000);
            bool near = false;
            if (mgr.PointerInside && mgr.Window != null)
            {
                try
                {
                    var inv = _lens.TransformToVisual(mgr.Window).Inverse;
                    if (inv != null)
                    {
                        pl = inv.Transform(mgr.PointerWindow);
                        near = pl.X > -40 && pl.Y > -40 && pl.X < _lens.ActualWidth + 40 && pl.Y < _lens.ActualHeight + 40;
                    }
                }
                catch { }
            }

            double glow = _glow.Current;
            double specular = (near ? 0.85 : 0.15) + 0.6 * glow;
            Color bc = mgr.BaseFallback();

            _effect.Geo = new Point4D(w / 2.0, h / 2.0, radius, Pad);
            _effect.Size = new Point4D(w + 2 * Pad, h + 2 * Pad, bezel, 4.0);
            _effect.Opt = new Point4D(refract, dispersion, blur, saturation);
            _effect.TintDark = mgr.TintDarkVec;
            _effect.TintLight = mgr.TintLightVec;
            _effect.Light = new Point4D(pl.X, pl.Y, specular, -2.356);
            _effect.Adapt = new Point4D(mgr.Mode, 1.0 + 0.5 * glow, 0.0, clear ? 0.20 : 0.0);
            _effect.BaseCol = new Point4D(bc.R / 255.0, bc.G / 255.0, bc.B / 255.0, t);
        }
    }
}
