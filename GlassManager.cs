#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Microsoft.Win32;

namespace LocalMediaBrowser
{
    /// <summary>Quality tiers for Liquid Glass surfaces, from lightest to fullest optical fidelity.</summary>
    public enum GlassTier
    {
        Opaque = 0,   // High Contrast / OS Transparency disabled
        Tint = 1,     // Battery Saver / Tier-0 software rendering: semi-transparent tint only
        Blur = 2,     // One-shot off-thread blurred backdrop + DynamicResource translucent glass tint
        Lite = 3,     // Blurred backdrop + lightweight single-channel squircle refraction shader
        Full = 4      // Blurred backdrop + 3-channel squircle edge refraction & 1px directional Fresnel rim
    }

    /// <summary>
    /// Coordinates Liquid Glass material tiers, accessibility/battery state, theme synchronization,
    /// and Split View resize suspension — with ZERO idle <see cref="CompositionTarget.Rendering"/> loops
    /// and ZERO UI-thread Registry / HLSL compilation blocking during startup.
    /// </summary>
    public sealed class GlassManager
    {
        public static GlassManager Instance { get; } = new();

        public AppleMotionEngine Motion { get; } = new();

        public Window? Window { get; private set; }
        public FrameworkElement? BackdropSource { get; private set; }
        public GlassTier Tier { get; private set; } = GlassTier.Blur;
        public bool HighContrast { get; private set; }
        public bool MotionReduced { get; private set; }
        public bool PointerInside { get; private set; }

        /// <summary>True while dragging the Split View splitter or rapidly resizing the web host.</summary>
        public bool IsSuspended => _manualSuspendCount > 0 || _resizeSuspendActive;

        public event Action? TierChanged;
        public event Action<bool>? SuspensionChanged;

        public double Mode => _mode?.Current ?? (_appTheme == AppThemeMode.LightSunriseOrange ? 1.0 : 0.0);
        public Point PointerWindow => new(_px?.Current ?? 0, _py?.Current ?? 0);
        public AppThemeMode CurrentAppTheme => _appTheme;

        // ───────── Material Palette Constants ─────────
        private static readonly Color DarkTint = Color.FromRgb(0x13, 0x1B, 0x2B);
        private static readonly Color LightCoolTint = Color.FromRgb(0xF6, 0xF9, 0xFE);
        private static readonly Color SunriseMilkyTint = Color.FromRgb(0xFF, 0xFC, 0xF8);
        private static readonly Color DarkFg = Color.FromRgb(0xF8, 0xFA, 0xFC);
        private static readonly Color DarkMutedFg = Color.FromRgb(0xB6, 0xC2, 0xD2);
        private static readonly Color LightFg = Color.FromRgb(0x1F, 0x18, 0x14);
        private static readonly Color SunriseMutedFg = Color.FromRgb(0x5C, 0x4B, 0x40);
        private static readonly Color DarkEdgeColor = Color.FromArgb(0x2C, 0xFF, 0xFF, 0xFF);
        private static readonly Color SunriseEdgeColor = Color.FromArgb(0x34, 0xFF, 0x8A, 0x3D);
        private const double DarkAlpha = 0.50;
        private const double LightCoolAlpha = 0.58;
        private const double SunriseMilkyAlpha = 0.68;

        private AppThemeMode _appTheme = AppThemeMode.DarkLiquidGlass;
        private readonly List<GlassSurface> _surfaces = new();
        private SpringScalar? _mode;
        private SpringScalar? _px;
        private SpringScalar? _py;
        private Color _lastAvg = Color.FromRgb(0x12, 0x19, 0x28);
        private ResourceDictionary? _resources;

        private DispatcherTimer? _powerTimer;
        private DispatcherTimer? _resizeResumeTimer;
        private int _manualSuspendCount;
        private bool _resizeSuspendActive;
        private bool _initialized;
        private int _deferredProbeStarted;
        private volatile bool _cachedTransparencyEnabled = true;
        private volatile bool _cachedBatterySaver;

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
            public int BatteryLifeTime, BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        private GlassManager() { }

        // ════════════════════════ FAST NON-BLOCKING ATTACH & DEFERRED PROBE ════════════════════════

        /// <summary>
        /// Fast startup attachment: sets up springs and initial theme tier without touching Registry or
        /// running <c>D3DCompile</c> synchronously before <c>MainWindow</c>'s first rendered frame.
        /// </summary>
        public void Attach(Window window, FrameworkElement backdropSource, ResourceDictionary resources)
        {
            Window = window;
            BackdropSource = backdropSource;
            _resources = resources;

            HighContrast = SystemParameters.HighContrast;
            MotionReduced = !SystemParameters.ClientAreaAnimation;
            Tier = HighContrast ? GlassTier.Opaque : ((RenderCapability.Tier >> 16) < 1 ? GlassTier.Tint : GlassTier.Blur);

            if (!_initialized)
            {
                _initialized = true;

                _px = Motion.CreateSpring(0, SpringParameters.Gentle, _ => { });
                _py = Motion.CreateSpring(0, SpringParameters.Gentle, _ => { });
                _mode = Motion.CreateSpring(
                    _appTheme == AppThemeMode.LightSunriseOrange ? 1.0 : 0.0,
                    new SpringParameters(0.2, 1.0),
                    _ => { },
                    precision: 0.005);

                SystemEvents.UserPreferenceChanged += (_, _) => StartDeferredHardwareProbe();
                SystemEvents.PowerModeChanged += (_, _) => StartDeferredHardwareProbe();

                _powerTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
                _powerTimer.Tick += (_, _) => RefreshPowerStateOffThread();
                _powerTimer.Start();
            }

            window.PreviewMouseMove += (_, e) =>
            {
                if (_surfaces.Count == 0) return; // Zero work when no glass menu/sidebar is open
                if (!ReferenceEquals(Window, window)) Window = window;
                Point p = e.GetPosition(window);
                if (!PointerInside)
                {
                    PointerInside = true;
                    _px?.Snap(p.X);
                    _py?.Snap(p.Y);
                }
                _px?.SetTarget(p.X, SpringParameters.Gentle);
                _py?.SetTarget(p.Y, SpringParameters.Gentle);
            };

            window.MouseLeave += (_, _) =>
            {
                if (ReferenceEquals(Window, window)) PointerInside = false;
            };

            PublishPalette();
        }

        /// <summary>
        /// Reads OS transparency/battery settings and warms up cached PS 3.0 HLSL bytecode on a background thread
        /// after <c>MainWindow</c>'s first frame has already rendered.
        /// </summary>
        public void StartDeferredHardwareProbe()
        {
            if (Interlocked.Exchange(ref _deferredProbeStarted, 1) != 0)
            {
                RefreshPowerStateOffThread();
                return;
            }

            _ = Task.Run(() =>
            {
                _cachedTransparencyEnabled = ReadTransparencyEnabled();
                _cachedBatterySaver = ReadBatterySaver();
                LiquidGlassEffect.WarmupBytecodeCacheInBackground();

                Application.Current?.Dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(ApplyProbedCapabilitiesOnUiThread));
            });
        }

        private void RefreshPowerStateOffThread()
        {
            _ = Task.Run(() =>
            {
                bool trans = ReadTransparencyEnabled();
                bool saver = ReadBatterySaver();
                if (trans != _cachedTransparencyEnabled || saver != _cachedBatterySaver)
                {
                    _cachedTransparencyEnabled = trans;
                    _cachedBatterySaver = saver;
                    Application.Current?.Dispatcher.BeginInvoke(
                        DispatcherPriority.Background,
                        new Action(ApplyProbedCapabilitiesOnUiThread));
                }
            });
        }

        private void ApplyProbedCapabilitiesOnUiThread()
        {
            HighContrast = SystemParameters.HighContrast;
            MotionReduced = !SystemParameters.ClientAreaAnimation;

            GlassTier next;
            if (HighContrast || !_cachedTransparencyEnabled)
                next = GlassTier.Opaque;
            else if ((RenderCapability.Tier >> 16) < 1 || _cachedBatterySaver)
                next = GlassTier.Tint;
            else if (LiquidGlassEffect.IsBytecodeReady(true) && LiquidGlassEffect.IsAvailable(true))
                next = GlassTier.Full;
            else if (LiquidGlassEffect.IsBytecodeReady(false) && LiquidGlassEffect.IsAvailable(false))
                next = GlassTier.Lite;
            else
                next = GlassTier.Blur;

            bool changed = next != Tier;
            Tier = next;
            PublishPalette();
            if (changed) TierChanged?.Invoke();
        }

        public void Recompute() => StartDeferredHardwareProbe();

        public void SetBackdropSource(FrameworkElement? backdropSource)
        {
            if (ReferenceEquals(BackdropSource, backdropSource)) return;
            BackdropSource = backdropSource;
            LocalMediaBrowser.Core.UI.GlassBackdropCapturer.ClearShortCache();
        }

        public void ActivateWindow(Window window, FrameworkElement? backdropSource, ResourceDictionary resources)
        {
            Window = window;
            if (backdropSource != null) BackdropSource = backdropSource;
            _resources = resources;
            PublishPalette();
        }

        public void ApplyAppTheme(AppThemeMode theme)
        {
            _appTheme = theme;
            LocalMediaBrowser.Core.UI.GlassBackdropCapturer.ClearShortCache();

            if (_appTheme == AppThemeMode.LightSunriseOrange)
            {
                _lastAvg = Color.FromRgb(0xFF, 0xF9, 0xF5);
                _mode?.SetTarget(1.0, new SpringParameters(0.18, 1.0));
            }
            else
            {
                _lastAvg = Color.FromRgb(0x12, 0x19, 0x28);
                _mode?.SetTarget(0.0, new SpringParameters(0.18, 1.0));
            }

            PublishPalette();
            TierChanged?.Invoke();
        }

        public void Register(GlassSurface s)
        {
            if (!_surfaces.Contains(s)) _surfaces.Add(s);
        }

        public void Unregister(GlassSurface s)
        {
            _surfaces.Remove(s);
            if (_surfaces.Count == 0)
            {
                LocalMediaBrowser.Core.UI.GlassBackdropCapturer.ClearShortCache();
            }
        }

        /// <summary>Suspends / resumes GlassSurface layout &amp; geometry recalculations during Split View drag.</summary>
        public void SetSuspended(bool suspended)
        {
            bool before = IsSuspended;
            _manualSuspendCount = suspended ? _manualSuspendCount + 1 : Math.Max(0, _manualSuspendCount - 1);
            ApplySuspensionChange(before);
        }

        /// <summary>Short-lived suspension while rapid SizeChanged events stream in (auto-resumes 120ms after drag ends).</summary>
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
            SuspensionChanged?.Invoke(now);
        }

        public void Poke()
        {
            // No continuous background sampling timer needed: backdrop snapshots are captured one-shot on menu open.
        }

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

        // ════════════════════════ WCAG UTILITIES & MATERIAL QUERIES ════════════════════════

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

        public Point4D TintDarkVec =>
            new(DarkTint.R / 255.0, DarkTint.G / 255.0, DarkTint.B / 255.0, DarkAlpha);

        public Point4D TintLightVec
        {
            get
            {
                bool sunrise = _appTheme == AppThemeMode.LightSunriseOrange;
                Color c = sunrise ? SunriseMilkyTint : LightCoolTint;
                double a = sunrise ? SunriseMilkyAlpha : LightCoolAlpha;
                return new Point4D(c.R / 255.0, c.G / 255.0, c.B / 255.0, a);
            }
        }

        public Point4D SpecularSheenVec => _appTheme == AppThemeMode.LightSunriseOrange
            ? new Point4D(1.0, 0.92, 0.85, 1.0)
            : new Point4D(0.96, 0.98, 1.0, 1.0);

        public Color ShadowToneColor => _appTheme == AppThemeMode.LightSunriseOrange
            ? Color.FromRgb(0x5A, 0x2E, 0x0E)
            : Colors.Black;

        public double ShadowOpacityScale => _appTheme == AppThemeMode.LightSunriseOrange ? 0.34 : 1.0;

        public Color SolidColor()
        {
            if (HighContrast) return SystemColors.WindowColor;
            if (_appTheme == AppThemeMode.LightSunriseOrange)
                return Color.FromRgb(0xFF, 0xFB, 0xF7);
            return Color.FromRgb(0x14, 0x1C, 0x2D);
        }

        public Color BaseFallback() => _appTheme == AppThemeMode.LightSunriseOrange
            ? Mix(Color.FromRgb(0xFF, 0xF9, 0xF5), _lastAvg, 0.25)
            : Mix(Color.FromRgb(0x12, 0x19, 0x28), _lastAvg, 0.35);

        private static SolidColorBrush CreateFrozenBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private void PublishPalette()
        {
            var targetDict = Application.Current?.Resources ?? _resources;
            if (targetDict == null) return;

            Color fg, muted, border;
            if (HighContrast)
            {
                fg = SystemColors.WindowTextColor;
                muted = SystemColors.GrayTextColor;
                border = SystemColors.WindowTextColor;
            }
            else if (_appTheme == AppThemeMode.LightSunriseOrange)
            {
                fg = LightFg;
                muted = SunriseMutedFg;
                border = SunriseEdgeColor;
            }
            else
            {
                fg = DarkFg;
                muted = DarkMutedFg;
                border = DarkEdgeColor;
            }

            var fgBrush = CreateFrozenBrush(fg);
            var mutedBrush = CreateFrozenBrush(muted);
            var edgeBrush = CreateFrozenBrush(border);

            targetDict["GlassFg"] = fgBrush;
            targetDict["GlassFgMuted"] = mutedBrush;
            targetDict["GlassEdge"] = edgeBrush;

            if (_resources != null && !ReferenceEquals(_resources, targetDict))
            {
                _resources["GlassFg"] = fgBrush;
                _resources["GlassFgMuted"] = mutedBrush;
                _resources["GlassEdge"] = edgeBrush;
            }
        }
    }
}
