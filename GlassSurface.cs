#nullable enable
using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace LocalMediaBrowser
{
    public enum GlassMaterial
    {
        /// <summary>Adaptive translucent Liquid Glass used for menus, flyouts, dialogs, and sidebars.</summary>
        Regular,

        /// <summary>Slightly lighter translucent tint for media-rich panels.</summary>
        Clear
    }

    /// <summary>
    /// Apple-style Liquid Glass container ("Applying Liquid Glass to custom views"):
    /// - Eliminates the legacy 24px white/purple inner neon glow and opaque black center.
    /// - Combines a soft diffused outer drop shadow, a one-shot off-thread blurred backdrop snapshot
    ///   (solving WebView2 HWND / DirectComposition airspace) with subtle optical edge refraction,
    ///   a balanced translucent <c>DynamicResource</c> depth tint, and an ultra-thin (~1px) directional
    ///   reflective border brightest at the top-left corner and fading smoothly around the perimeter.
    /// - Event-driven with ZERO background <see cref="CompositionTarget.Rendering"/> loops when idle.
    /// </summary>
    public class GlassSurface : Grid
    {
        public static readonly DependencyProperty MaterialProperty = DependencyProperty.Register(
            nameof(Material),
            typeof(GlassMaterial),
            typeof(GlassSurface),
            new PropertyMetadata(GlassMaterial.Regular, (d, _) => ((GlassSurface)d).UpdateTintResourceBinding()));

        public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
            nameof(CornerRadius),
            typeof(double),
            typeof(GlassSurface),
            new PropertyMetadata(22.0, (d, _) => ((GlassSurface)d).ApplyGeometry()));

        public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
            nameof(Thickness),
            typeof(double),
            typeof(GlassSurface),
            new PropertyMetadata(1.0, (d, _) => ((GlassSurface)d).ApplyGeometry()));

        public GlassMaterial Material
        {
            get => (GlassMaterial)GetValue(MaterialProperty);
            set => SetValue(MaterialProperty, value);
        }

        public double CornerRadius
        {
            get => (double)GetValue(CornerRadiusProperty);
            set => SetValue(CornerRadiusProperty, value);
        }

        public double Thickness
        {
            get => (double)GetValue(ThicknessProperty);
            set => SetValue(ThicknessProperty, value);
        }

        // Layer 1: Soft outer drop shadow (uses ultra-low-alpha GlassShadowFillBrush so interior stays translucent)
        private readonly SquircleBorder _outerShadow = new()
        {
            IsHitTestVisible = false,
            BorderThickness = new Thickness(0)
        };

        // Layer 2: One-shot pre-blurred WebView2 / XAML backdrop snapshot (clipped cleanly to squircle corners)
        private readonly Border _backdropHost = new()
        {
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };

        private readonly ImageBrush _capturedBackdropBrush = new()
        {
            ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
            ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
            Viewport = new Rect(0, 0, 1, 1),
            Stretch = Stretch.Fill,
            TileMode = TileMode.None
        };

        // Layer 3: Translucent glass depth tint (GlassMenuTintBrush / GlassClearTintBrush when snapshot active;
        //          smoothly falls back to semi-transparent GlassFallbackSurfaceBrush otherwise)
        private readonly SquircleBorder _tintLayer = new()
        {
            IsHitTestVisible = false,
            BorderThickness = new Thickness(0)
        };

        // Layer 4: Ultra-thin (~1px) top-left directional reflective rim + delicate top surface catchlight
        private readonly SquircleBorder _specularRimLayer = new()
        {
            IsHitTestVisible = false,
            BorderThickness = new Thickness(1.0)
        };

        private LiquidGlassEffect? _opticalLensEffect;
        private bool _effectHighQuality;
        private bool _hasCapturedBackdrop;
        private bool _registeredWithManager;
        private CancellationTokenSource? _captureCts;

        public GlassSurface()
        {
            Background = Brushes.Transparent; // Capture pointer events so clicks don't pass through to the webpage

            _outerShadow.SetResourceReference(Border.BackgroundProperty, "GlassShadowFillBrush");
            _backdropHost.Background = _capturedBackdropBrush;

            _specularRimLayer.SetResourceReference(Border.BackgroundProperty, "GlassInnerTopSheenBrush");
            _specularRimLayer.SetResourceReference(Border.BorderBrushProperty, "GlassSpecularBorderBrush");

            UpdateTintResourceBinding();

            Children.Add(_outerShadow);
            Children.Add(_backdropHost);
            Children.Add(_tintLayer);
            Children.Add(_specularRimLayer);

            Loaded += OnSurfaceLoaded;
            Unloaded += OnSurfaceUnloaded;
            IsVisibleChanged += OnSurfaceIsVisibleChanged;
            SizeChanged += OnSurfaceSizeChanged;
        }

        private void OnSurfaceLoaded(object sender, RoutedEventArgs e)
        {
            GlassManager.Instance.TierChanged += OnTierChanged;
            GlassManager.Instance.SuspensionChanged += OnSuspensionChanged;
            ApplyTierAndShaderState();
            UpdateRegistrationState();
        }

        private void OnSurfaceUnloaded(object sender, RoutedEventArgs e)
        {
            GlassManager.Instance.TierChanged -= OnTierChanged;
            GlassManager.Instance.SuspensionChanged -= OnSuspensionChanged;
            SetRegistered(false);
            ReleaseCapturedBackdrop();
        }

        private void OnSurfaceIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            UpdateRegistrationState();
            if (!IsVisible)
            {
                ReleaseCapturedBackdrop();
            }
        }

        private void OnSurfaceSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!GlassManager.Instance.IsSuspended)
            {
                ApplyGeometry();
            }
        }

        // ════════════════════════ ONE-SHOT BACKDROP LIFECYCLE ════════════════════════

        internal CancellationToken BeginNewBackdropCaptureCycle()
        {
            CancelPendingCapture();
            _captureCts = new CancellationTokenSource();
            return _captureCts.Token;
        }

        internal void CancelPendingCapture()
        {
            var cts = Interlocked.Exchange(ref _captureCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// Attaches a frozen, pre-blurred one-shot backdrop image captured at the moment the menu opened.
        /// </summary>
        public void SetCapturedBackdrop(BitmapSource frozenBlurredBitmap, Rect normalizedViewbox)
        {
            if (!IsVisible || GlassManager.Instance.Tier <= GlassTier.Opaque)
            {
                ReleaseCapturedBackdrop();
                return;
            }

            // Clamp Viewbox safely within [0..1] while preserving non-degenerate dimensions
            double vx = Math.Clamp(normalizedViewbox.X, 0.0, 0.98);
            double vy = Math.Clamp(normalizedViewbox.Y, 0.0, 0.98);
            double vw = Math.Clamp(normalizedViewbox.Width, 0.02, 1.0 - vx);
            double vh = Math.Clamp(normalizedViewbox.Height, 0.02, 1.0 - vy);

            _capturedBackdropBrush.ImageSource = frozenBlurredBitmap;
            _capturedBackdropBrush.Viewbox = new Rect(vx, vy, vw, vh);

            _hasCapturedBackdrop = true;
            _backdropHost.Visibility = Visibility.Visible;
            UpdateTintResourceBinding();
            ApplyGeometry();
        }

        /// <summary>
        /// Releases all captured image references when the menu/flyout/sidebar closes.
        /// </summary>
        public void ReleaseCapturedBackdrop()
        {
            CancelPendingCapture();
            _hasCapturedBackdrop = false;
            _capturedBackdropBrush.ImageSource = null;
            _backdropHost.Visibility = Visibility.Collapsed;
            UpdateTintResourceBinding();
        }

        private void UpdateTintResourceBinding()
        {
            if (GlassManager.Instance.HighContrast)
            {
                _tintLayer.Background = SystemColors.WindowBrush;
                return;
            }

            if (_hasCapturedBackdrop && GlassManager.Instance.Tier >= GlassTier.Blur)
            {
                string key = Material == GlassMaterial.Clear ? "GlassClearTintBrush" : "GlassMenuTintBrush";
                _tintLayer.SetResourceReference(Border.BackgroundProperty, key);
            }
            else
            {
                _tintLayer.SetResourceReference(Border.BackgroundProperty, "GlassFallbackSurfaceBrush");
            }
        }

        // ════════════════════════ TIER, GEOMETRY & SUBTLE OPTICAL EDGE REFRACTION ════════════════════════

        private void OnTierChanged() => Dispatcher.BeginInvoke(ApplyTierAndShaderState);

        private void OnSuspensionChanged(bool suspended)
        {
            if (!suspended && _registeredWithManager)
            {
                ApplyGeometry();
            }
        }

        private void ApplyTierAndShaderState()
        {
            var mgr = GlassManager.Instance;
            GlassTier tier = mgr.Tier;

            if (tier >= GlassTier.Lite && LiquidGlassEffect.IsBytecodeReady(tier == GlassTier.Full))
            {
                bool wantHigh = tier == GlassTier.Full;
                try
                {
                    if (_opticalLensEffect == null || _effectHighQuality != wantHigh)
                    {
                        _opticalLensEffect = new LiquidGlassEffect(wantHigh);
                        _effectHighQuality = wantHigh;
                    }
                    _backdropHost.Effect = _opticalLensEffect;
                }
                catch
                {
                    _opticalLensEffect = null;
                    _backdropHost.Effect = null;
                }
            }
            else
            {
                _opticalLensEffect = null;
                _backdropHost.Effect = null;
            }

            if (tier <= GlassTier.Opaque && _hasCapturedBackdrop)
            {
                ReleaseCapturedBackdrop();
            }

            UpdateTintResourceBinding();
            ApplyGeometry();
        }

        private void ApplyGeometry()
        {
            double w = ActualWidth;
            double h = ActualHeight;
            double r = Math.Max(0, CornerRadius);
            double t = Math.Clamp(Thickness, 0.6, 2.0);

            var mgr = GlassManager.Instance;
            var cr = new CornerRadius(r);

            _outerShadow.CornerRadius = cr;
            _tintLayer.CornerRadius = cr;
            _specularRimLayer.CornerRadius = cr;
            _backdropHost.CornerRadius = cr;

            // Soft, airy Apple-style outer drop shadow (single light shadow, never stacked)
            bool sunrise = mgr.CurrentAppTheme == AppThemeMode.LightSunriseOrange;
            _outerShadow.Effect = new DropShadowEffect
            {
                Color = mgr.ShadowToneColor,
                BlurRadius = 22 + 6 * t,
                ShadowDepth = 6 + 2 * t,
                Direction = 270,
                Opacity = sunrise ? 0.15 : 0.28,
                RenderingBias = RenderingBias.Performance
            };

            if (w <= 1 || h <= 1)
                return;

            if (_opticalLensEffect != null && ReferenceEquals(_backdropHost.Effect, _opticalLensEffect))
            {
                _backdropHost.Clip = null;
                PushShaderConstants(mgr, w, h, r, t, sunrise);
            }
            else if (_hasCapturedBackdrop)
            {
                double effR = Math.Min(r, Math.Min(w, h) * 0.5);
                var clip = new RectangleGeometry(new Rect(0, 0, w, h), effR, effR);
                clip.Freeze();
                _backdropHost.Clip = clip;
            }
        }

        private void PushShaderConstants(GlassManager mgr, double w, double h, double r, double t, bool sunrise)
        {
            if (_opticalLensEffect == null) return;

            double radius = Math.Min(r, Math.Min(w, h) * 0.5);
            double bezel = Math.Min(4.5 + 1.5 * t, Math.Min(w, h) * 0.25);
            double refract = mgr.MotionReduced ? 0.0 : (Material == GlassMaterial.Clear ? 3.6 : 2.8);
            double dispersion = mgr.MotionReduced ? 0.0 : 0.012;
            Color bc = mgr.BaseFallback();

            _opticalLensEffect.Geo = new Point4D(w * 0.5, h * 0.5, radius, 0.0);
            _opticalLensEffect.Size = new Point4D(w, h, bezel, 4.0);
            _opticalLensEffect.Opt = new Point4D(refract, dispersion, 0.0, 1.04);
            // Tint is applied cleanly via DynamicResource _tintLayer above, so keep shader internal tint subtle
            _opticalLensEffect.TintDark = new Point4D(0.08, 0.11, 0.18, 0.08);
            _opticalLensEffect.TintLight = new Point4D(1.0, 0.99, 0.97, 0.10);
            // Top-left light direction (-2.356 rad = -135 deg -> (-0.707, -0.707))
            _opticalLensEffect.Light = new Point4D(0.0, 0.0, 0.0, -2.3561945);
            _opticalLensEffect.Adapt = new Point4D(sunrise ? 1.0 : 0.0, sunrise ? 0.55 : 0.42, 0.0, 0.0);
            _opticalLensEffect.BaseCol = new Point4D(bc.R / 255.0, bc.G / 255.0, bc.B / 255.0, t);
            _opticalLensEffect.SpecularCol = mgr.SpecularSheenVec;
        }

        private void UpdateRegistrationState() => SetRegistered(IsLoaded && IsVisible);

        private void SetRegistered(bool active)
        {
            if (active == _registeredWithManager) return;
            _registeredWithManager = active;

            if (active)
                GlassManager.Instance.Register(this);
            else
                GlassManager.Instance.Unregister(this);
        }

        public bool TryGetBackdropRegion(FrameworkElement source, out Rect region)
        {
            region = Rect.Empty;
            try
            {
                region = TransformToVisual(source).TransformBounds(new Rect(0, 0, ActualWidth, ActualHeight));
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
