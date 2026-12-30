#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using LocalMediaBrowser.Core.Bookmarks;
using LocalMediaBrowser.Core.UI;

namespace LocalMediaBrowser
{
    /// <summary>
    /// Toàn bộ hệ thống chuyển động kiểu Apple HIG: spring, matched geometry, fluid morphing,
    /// material/depth, micro-interaction (bounce / pulse / replace / draw-on) và cử chỉ ngắt được.
    /// </summary>
    public partial class MainWindow
    {
        private enum DynamicIslandMode { Hidden, MediaReady, Downloading, Toast, Error, NoStream }

        private readonly AppleMotionEngine _motion = new();

        // ───────── ánh sáng phản chiếu / giới thiệu ─────────
        private SpringScalar _pointerX = null!;
        private SpringScalar _pointerY = null!;
        private SpringScalar _intro = null!;

        // ───────── matched geometry ─────────
        private SpringScalar _tabPillX = null!;
        private SpringScalar _tabPillWidth = null!;
        private bool _hasInitialTabPill;
        private SpringScalar _vPillY = null!;
        private SpringScalar _vPillHeight = null!;
        private bool _hasInitialVPill;
        private readonly HashSet<BrowserTabItem> _removingTabs = new();

        // ───────── micro-interaction ─────────
        private SpringScalar _omniboxFocus = null!;
        private SpringScalar _backNudgeX = null!;
        private SpringScalar _forwardNudgeX = null!;
        private SpringScalar _reloadAngle = null!;
        private SpringScalar _bookmarkScale = null!;
        private SpringScalar _bookmarkDraw = null!;
        private SpringScalar _shieldScale = null!;
        private SpringScalar _shieldPulse = null!;
        private SpringScalar _pausePlayScale = null!;
        private SpringScalar _pausePlayAngle = null!;
        private SpringScalar _mediaCountY = null!;
        private SpringScalar _mediaCountO = null!;
        private SpringScalar _shieldCountY = null!;
        private SpringScalar _shieldCountO = null!;

        // ───────── Dynamic Island ─────────
        private SpringScalar _islandWidth = null!;
        private SpringScalar _islandScale = null!;
        private SpringScalar _islandTouch = null!;
        private SpringScalar _islandOpacity = null!;
        private SpringScalar _islandProgress = null!;
        private SpringScalar _islandArrowY = null!;
        private IslandPanel _panelMedia = null!;
        private IslandPanel _panelDownload = null!;
        private IslandPanel _panelToast = null!;
        private IslandPanel _panelError = null!;
        private IslandPanel _panelNoStream = null!;
        private DynamicIslandMode _islandMode = DynamicIslandMode.Hidden;
        private bool _hasActiveDownloadError;
        private bool _hasNoStreamPrompt;
        private CancellationTokenSource? _toastCts;
        private int _lastMediaCount;

        private static readonly LinearGradientBrush IslandNormalBorderBrush = CreateFrozenVerticalGradient(
            Color.FromArgb(0x80, 0x34, 0xD3, 0x99),
            Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));

        private static readonly LinearGradientBrush IslandErrorBorderBrush = CreateFrozenVerticalGradient(
            Color.FromArgb(0xAA, 0xF8, 0x71, 0x71),
            Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));

        private static readonly LinearGradientBrush IslandNoStreamBorderBrush = CreateFrozenVerticalGradient(
            Color.FromArgb(0xAA, 0xFB, 0xBF, 0x24),
            Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));

        private static LinearGradientBrush CreateFrozenVerticalGradient(Color top, Color bottom)
        {
            var brush = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(0, 1));
            brush.Freeze();
            return brush;
        }

        // ───────── thanh thẻ dọc (cử chỉ) ─────────
        private const double SidebarFullWidth = 232.0;
        private SpringScalar _sidebarWidth = null!;
        private SpringScalar _sidebarParallaxX = null!;
        private readonly VelocityTracker _sidebarVelocity = new();
        private bool _isSidebarOpen;
        private bool _isDraggingSidebar;
        private bool _dragMoved;
        private double _dragStartX;
        private double _dragStartWidth;

        // ───────── split view & giới hạn tần số kéo (Stopwatch FPS limiter) ─────────
        private SpringScalar _splitFraction = null!;
        private bool _splitOpen;
        private double _splitRatio = 1.0;        // tỉ lệ chiều rộng cột phụ / cột chính (1.0 = 50/50)
        private bool _isDraggingSplit;
        private bool _splitSpringGlassSuspended;
        private readonly Stopwatch _splitThrottleClock = Stopwatch.StartNew();
        private long _lastSplitLayoutMs = -100;
        private long _lastWebAreaResizeMs = -100;
        private const long SplitLayoutMinIntervalMs = 20;   // tối đa ~50 FPS khi co giãn WebView2 để không nghẽn Dispatcher

        // ───────── popup kính ─────────
        private GlassSheet _tabSearchSheet = null!;
        private GlassSheet _mediaSheet = null!;
        private GlassSheet _shieldSheet = null!;
        private GlassSheet _siteMenuSheet = null!;
        private GlassSheet _bookmarkSheet = null!;
        private GlassSheet _menuSheet = null!;

        // ───────── biểu tượng ─────────
        private static SolidColorBrush FrozenBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        private static Geometry FrozenGeometry(string data) { var g = Geometry.Parse(data); g.Freeze(); return g; }

        private static readonly Color BookmarkedColor = Color.FromRgb(0x38, 0xBD, 0xF8);
        private static readonly SolidColorBrush BookmarkedBrush = FrozenBrush(BookmarkedColor);
        private static readonly SolidColorBrush MutedIconBrush = FrozenBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
        private static readonly Geometry PauseIconGeometry = FrozenGeometry("M 4.5,3 V 11 M 9.5,3 V 11");
        private static readonly Geometry PlayIconGeometry = FrozenGeometry("M 4.5,2.8 L 11,7 L 4.5,11.2 Z");

        private static readonly Point[] StarPoints =
        {
            new(7.5, 1.6), new(9.3, 5.2), new(13.3, 5.8), new(10.4, 8.6), new(11.1, 12.6),
            new(7.5, 10.7), new(3.9, 12.6), new(4.6, 8.6), new(1.7, 5.8), new(5.7, 5.2)
        };

        private readonly SolidColorBrush _starFill = new(BookmarkedColor) { Opacity = 0 };
        private DoubleCollection? _starDash;

        // ════════════════════════ KHỞI TẠO ════════════════════════

        private void InitializeMotionSystem()
        {
            InitializeChromeSprings();
            InitializeIconSprings();
            InitializeIslandSprings();
            InitializeSidebarSprings();
            InitializeSheets();
            AttachTactileSprings();

            // Trạng thái đầu của phần giới thiệu: chrome trượt xuống + hiện dần khi cửa sổ mở.
            ChromeIntroTranslate.Y = -16;
            TopGlassChrome.Opacity = 0;

            HorizontalTabsControl.ItemContainerGenerator.StatusChanged += (_, _) => ScheduleActiveTabGeometryUpdate();
            VerticalTabsControl.ItemContainerGenerator.StatusChanged += (_, _) => ScheduleActiveTabGeometryUpdate();
        }

        private void InitializeChromeSprings()
        {
            // Điểm sáng phản chiếu theo con trỏ (quán tính êm)
            _pointerX = _motion.CreateSpring(0.5, SpringParameters.Gentle, _ => UpdateSpecular());
            _pointerY = _motion.CreateSpring(0.5, SpringParameters.Gentle, _ => UpdateSpecular());
            TopGlassChrome.MouseLeave += (_, _) =>
            {
                _pointerX.SetTarget(0.5, SpringParameters.Gentle);
                _pointerY.SetTarget(0.5, SpringParameters.Gentle);
            };

            _intro = _motion.CreateSpring(0, SpringParameters.Gentle, p =>
            {
                ChromeIntroTranslate.Y = -16.0 * (1.0 - p);
                TopGlassChrome.Opacity = Math.Clamp(p * 1.6, 0, 1);
            }, precision: 0.002);

            // Viên thuốc thẻ ngang: trượt + giãn theo vận tốc (squash & stretch như chất lỏng)
            _tabPillX = _motion.CreateSpring(0, SpringParameters.Smooth, _ => ApplyHorizontalPill(), precision: 0.05);
            _tabPillWidth = _motion.CreateSpring(0, SpringParameters.Smooth, _ => ApplyHorizontalPill(), precision: 0.05);

            // Viên thuốc thẻ dọc
            _vPillY = _motion.CreateSpring(0, SpringParameters.Smooth, _ => ApplyVerticalPill(), precision: 0.05);
            _vPillHeight = _motion.CreateSpring(0, SpringParameters.Smooth, _ => ApplyVerticalPill(), precision: 0.05);

            // Omnibox nở ra + quầng sáng khi focus
            _omniboxFocus = _motion.CreateSpring(0, SpringParameters.Smooth, v =>
            {
                OmniboxScale.ScaleX = 1.0 + 0.012 * v;
                OmniboxScale.ScaleY = 1.0 + 0.028 * v;
                OmniboxFocusRing.Opacity = Math.Clamp(v, 0, 1);
            });

            TxtUrl.GotFocus += (_, _) =>
            {
                _omniboxFocus.SetTarget(1.0, SpringParameters.Smooth);
                Dispatcher.BeginInvoke(() => TxtUrl.SelectAll(), DispatcherPriority.Input);
            };
            TxtUrl.LostFocus += (_, _) => _omniboxFocus.SetTarget(0.0, SpringParameters.Smooth);
        }

        private void UpdateSpecular()
        {
            var p = new Point(_pointerX.Current, _pointerY.Current);
            PointerSpecularBrush.Center = p;
            PointerSpecularBrush.GradientOrigin = p;
        }

        private void InitializeIconSprings()
        {
            _backNudgeX = _motion.CreateSpring(0, SpringParameters.Playful, x => IconBackTranslate.X = x, precision: 0.02);
            _forwardNudgeX = _motion.CreateSpring(0, SpringParameters.Playful, x => IconForwardTranslate.X = x, precision: 0.02);
            _reloadAngle = _motion.CreateSpring(0, SpringParameters.Smooth, a => IconReloadRotate.Angle = a, precision: 0.1);

            _bookmarkScale = _motion.CreateSpring(1.0, SpringParameters.Playful, s =>
            {
                BookmarkStarScale.ScaleX = s;
                BookmarkStarScale.ScaleY = s;
            });

            // SF Symbols "Draw On": vẽ nét viền ngôi sao rồi tô màu dần
            double perimeter = 0;
            for (int i = 0; i < StarPoints.Length; i++)
                perimeter += (StarPoints[(i + 1) % StarPoints.Length] - StarPoints[i]).Length;
            double dashLen = perimeter / BookmarkStarPath.StrokeThickness;
            _starDash = new DoubleCollection { dashLen, dashLen + 2 };
            _starDash.Freeze();

            _bookmarkDraw = _motion.CreateSpring(1.0, SpringParameters.Smooth, p =>
            {
                double c = Math.Clamp(p, 0, 1);
                if (c >= 0.999)
                {
                    BookmarkStarPath.StrokeDashArray = null;
                    BookmarkStarPath.StrokeDashOffset = 0;
                }
                else
                {
                    BookmarkStarPath.StrokeDashArray = _starDash;
                    BookmarkStarPath.StrokeDashOffset = dashLen * (1.0 - c);
                }
                _starFill.Opacity = Math.Clamp((c - 0.55) * 2.2, 0, 1);
            }, precision: 0.002);

            _shieldScale = _motion.CreateSpring(1.0, SpringParameters.Playful, s =>
            {
                ShieldScale.ScaleX = s;
                ShieldScale.ScaleY = s;
            });

            // SF Symbols "Pulse": vòng sáng lan ra rồi tắt
            _shieldPulse = _motion.CreateSpring(0, SpringParameters.Smooth, p =>
            {
                double c = Math.Clamp(p, 0, 1);
                ShieldPulseScale.ScaleX = 1.0 + c * 0.85;
                ShieldPulseScale.ScaleY = 1.0 + c * 0.85;
                ShieldPulseRing.Opacity = c > 0.01 ? (1.0 - c) * 0.75 : 0;
            });

            // SF Symbols "Replace": đổi hình Tạm dừng ↔ Tiếp tục bằng xoay + phóng
            _pausePlayScale = _motion.CreateSpring(1.0, SpringParameters.Playful, s =>
            {
                PauseResumeScale.ScaleX = s;
                PauseResumeScale.ScaleY = s;
            });
            _pausePlayAngle = _motion.CreateSpring(0, SpringParameters.Smooth, a => PauseResumeRotate.Angle = a, precision: 0.05);

            // Số đếm "lăn" khi đổi giá trị
            _mediaCountY = _motion.CreateSpring(0, SpringParameters.Playful, y => MediaCountTranslate.Y = y, precision: 0.02);
            _mediaCountO = _motion.CreateSpring(1, SpringParameters.Snappy, o => TxtMediaCount.Opacity = Math.Clamp(o, 0, 1));
            _shieldCountY = _motion.CreateSpring(0, SpringParameters.Playful, y => ShieldCountTranslate.Y = y, precision: 0.02);
            _shieldCountO = _motion.CreateSpring(1, SpringParameters.Snappy, o => TxtShieldCount.Opacity = Math.Clamp(o, 0, 1));
        }

        private void AttachTactileSprings()
        {
            _motion.AttachTactileSpring(BtnNewTab);
            _motion.AttachTactileSpring(BtnTabSearch);
            _motion.AttachTactileSpring(BtnBack);
            _motion.AttachTactileSpring(BtnForward);
            _motion.AttachTactileSpring(BtnReload);
            _motion.AttachTactileSpring(BtnSplitView);
            _motion.AttachTactileSpring(BtnMainMenu);
            _motion.AttachTactileSpring(BtnPauseResume, 1.08, 0.86);
            _motion.AttachTactileSpring(BtnIslandFolder, 1.08, 0.86);
            _motion.AttachTactileSpring(BtnBookmark, 1.12, 0.84);
            _motion.AttachTactileSpring(BtnQuickCaptureUrl, 1.10, 0.86);
            _motion.AttachTactileSpring(BtnCleanView, 1.10, 0.86);
            _motion.AttachTactileSpring(BtnSiteMenu, 1.10, 0.86);
        }

        private void PlayIntro() => _intro.SetTarget(1.0, SpringParameters.Gentle);

        // ════════════════════════ MATCHED GEOMETRY ════════════════════════

        private void ScheduleActiveTabGeometryUpdate()
            => Dispatcher.BeginInvoke(UpdateActiveTabMatchedGeometry, DispatcherPriority.Loaded);

        private void ApplyHorizontalPill()
        {
            if (_tabPillX == null || _tabPillWidth == null) return;

            // Cạnh dẫn đầu "phóng" ra trước, cạnh sau bám theo: cảm giác chất lỏng.
            double vx = _tabPillX.Velocity;
            double stretch = Math.Min(26.0, Math.Abs(vx) * 0.014);

            ActiveTabPill.Width = Math.Max(0, _tabPillWidth.Current + stretch);
            ActiveTabPillTranslate.X = _tabPillX.Current - (vx < 0 ? stretch : 0.0);
        }

        private void ApplyVerticalPill()
        {
            if (_vPillY == null || _vPillHeight == null) return;

            double vy = _vPillY.Velocity;
            double stretch = Math.Min(18.0, Math.Abs(vy) * 0.010);

            VerticalActivePill.Height = Math.Max(0, _vPillHeight.Current + stretch);
            VerticalActivePillTranslate.Y = _vPillY.Current - (vy < 0 ? stretch : 0.0);
        }

        private void UpdateActiveTabMatchedGeometry()
        {
            var activeTab = _openTabs.FirstOrDefault(t => t.TabId == _currentTabId);
            if (activeTab == null) return;

            try
            {
                if (_isSidebarOpen) UpdateVerticalPill(activeTab);
                else UpdateHorizontalPill(activeTab);
            }
            catch { }
        }

        private void UpdateHorizontalPill(BrowserTabItem tab)
        {
            if (HorizontalTabsControl.ItemContainerGenerator.ContainerFromItem(tab) is not FrameworkElement c ||
                !c.IsLoaded || c.ActualWidth <= 0)
                return;

            Point rel = c.TranslatePoint(new Point(0, 0), HorizontalTabsHost);
            double x = rel.X + 2.0;
            double w = Math.Max(0, c.ActualWidth - 4.0);

            if (!_hasInitialTabPill)
            {
                _hasInitialTabPill = true;
                _tabPillX.Snap(x);
                _tabPillWidth.Snap(w);
            }
            else
            {
                _tabPillX.SetTarget(x, SpringParameters.Smooth);
                _tabPillWidth.SetTarget(w, SpringParameters.Smooth);
            }
        }

        private void UpdateVerticalPill(BrowserTabItem tab)
        {
            if (VerticalTabsControl.ItemContainerGenerator.ContainerFromItem(tab) is not FrameworkElement c ||
                !c.IsLoaded || c.ActualHeight <= 0)
                return;

            Point rel = c.TranslatePoint(new Point(0, 0), VerticalTabsHost);
            double y = rel.Y + 2.0;
            double h = Math.Max(0, c.ActualHeight - 4.0);

            if (!_hasInitialVPill)
            {
                _hasInitialVPill = true;
                _vPillY.Snap(y);
                _vPillHeight.Snap(h);
            }
            else
            {
                _vPillY.SetTarget(y, SpringParameters.Smooth);
                _vPillHeight.SetTarget(h, SpringParameters.Smooth);
            }
        }

        private void BringActiveTabIntoView()
        {
            Dispatcher.BeginInvoke(() =>
            {
                var tab = _openTabs.FirstOrDefault(t => t.TabId == _currentTabId);
                if (tab == null) return;
                var ic = _isSidebarOpen ? VerticalTabsControl : HorizontalTabsControl;
                (ic.ItemContainerGenerator.ContainerFromItem(tab) as FrameworkElement)?.BringIntoView();
            }, DispatcherPriority.Loaded);
        }

        // ════════════════════════ TAB: XUẤT HIỆN / BIẾN MẤT ════════════════════════

        private void TabCapsule_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is Border b) AnimateTabEntrance(b, vertical: false);
        }

        private void VTabCapsule_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is SquircleBorder b) AnimateTabEntrance(b, vertical: true);
        }

        private void AnimateTabEntrance(FrameworkElement capsule, bool vertical)
        {
            if (capsule.DataContext is not BrowserTabItem tab || !tab.IsEntering) return;
            // Hai ItemsControl (ngang & dọc) cùng trỏ tới _openTabs: chỉ thanh đang hiển thị mới được tiêu thụ IsEntering.
            if (vertical != _isSidebarOpen) return;
            tab.IsEntering = false;

            var slot = VisualTreeHelper.GetParent(capsule) as FrameworkElement;
            double full = slot == null ? 0 : (vertical ? slot.ActualHeight : slot.ActualWidth);
            // Luôn dùng ScaleTransform riêng: Freezable khai báo trong template có thể đã bị đóng băng (chỉ đọc).
            if (slot == null || full <= 1)
            {
                capsule.ClearValue(UIElement.OpacityProperty);
                return;
            }

            var scale = new ScaleTransform(0.6, 0.6);
            capsule.RenderTransform = scale;

            slot.ClipToBounds = true;
            capsule.Opacity = 0;

            var spring = _motion.CreateSpring(0, SpringParameters.FluidIsland, p =>
            {
                double size = Math.Max(0, full * Math.Min(p, 1.04));
                if (vertical) slot.Height = size; else slot.Width = size;

                capsule.Opacity = Math.Clamp(p, 0, 1);
                double sc = 0.6 + 0.4 * p;
                scale.ScaleX = sc;
                scale.ScaleY = sc;
                UpdateActiveTabMatchedGeometry();
            }, () =>
            {
                slot.ClearValue(vertical ? FrameworkElement.HeightProperty : FrameworkElement.WidthProperty);
                slot.ClipToBounds = false;
                capsule.ClearValue(UIElement.OpacityProperty);
                scale.ScaleX = 1; scale.ScaleY = 1;
                UpdateActiveTabMatchedGeometry();
            }, precision: 0.002);

            spring.SetTarget(1.0, SpringParameters.FluidIsland, initialVelocity: 1.5);
        }

        /// <summary>Thu nhỏ + mờ dần thẻ rồi mới gỡ khỏi danh sách để các thẻ bên cạnh trượt khít lại.</summary>
        private void AnimateTabRemoval(BrowserTabItem tab, Action finish)
        {
            if (!_removingTabs.Add(tab)) return;

            bool vertical = _isSidebarOpen;
            var ic = vertical ? VerticalTabsControl : HorizontalTabsControl;
            var slot = ic.ItemContainerGenerator.ContainerFromItem(tab) as FrameworkElement;
            double full = slot == null ? 0 : (vertical ? slot.ActualHeight : slot.ActualWidth);

            if (slot == null || full <= 1)
            {
                _removingTabs.Remove(tab);
                finish();
                return;
            }

            slot.ClipToBounds = true;

            var spring = _motion.CreateSpring(1.0, SpringParameters.Snappy, p =>
            {
                double c = Math.Clamp(p, 0, 1);
                if (vertical) slot.Height = full * c; else slot.Width = full * c;
                slot.Opacity = c;
                UpdateActiveTabMatchedGeometry();
            }, () =>
            {
                _removingTabs.Remove(tab);
                finish();
            }, precision: 0.01);

            spring.SetTarget(0, SpringParameters.Snappy);
        }

        // ════════════════════════ DYNAMIC ISLAND ════════════════════════

        private sealed class IslandPanel
        {
            public FrameworkElement Element { get; }
            public SpringScalar Spring { get; set; } = null!;
            public IslandPanel(FrameworkElement element) => Element = element;
        }

        private IslandPanel CreateIslandPanel(FrameworkElement el)
        {
            var scale = new ScaleTransform(0.86, 0.86);
            var blur = new BlurEffect { Radius = 0, RenderingBias = RenderingBias.Performance };

            el.RenderTransform = scale;
            el.RenderTransformOrigin = new Point(0.5, 0.5);
            el.Opacity = 0;
            el.Visibility = Visibility.Collapsed;

            var panel = new IslandPanel(el);
            panel.Spring = _motion.CreateSpring(0, SpringParameters.Snappy, p =>
            {
                double c = Math.Clamp(p, 0, 1);
                el.Opacity = c;

                double s = 0.86 + 0.14 * p;
                scale.ScaleX = s;
                scale.ScaleY = s;

                // Nội dung nhòe đi khi biến hình, rõ nét khi ổn định (như Dynamic Island thật)
                double r = (1.0 - c) * 7.0;
                if (r < 0.3)
                {
                    if (el.Effect != null) el.Effect = null;
                }
                else
                {
                    blur.Radius = r;
                    if (!ReferenceEquals(el.Effect, blur)) el.Effect = blur;
                }
            }, () =>
            {
                if (panel.Spring.Target <= 0.001) el.Visibility = Visibility.Collapsed;
            }, precision: 0.002);

            return panel;
        }

        private static void SetPanel(IslandPanel panel, bool show)
        {
            if (show)
            {
                panel.Element.Visibility = Visibility.Visible;
                panel.Spring.SetTarget(1.0, SpringParameters.FluidIsland);
            }
            else if (panel.Element.Visibility == Visibility.Visible)
            {
                panel.Spring.SetTarget(0, SpringParameters.Snappy);
            }
        }

        private void ApplyIslandScale()
        {
            double s = _islandScale.Current * _islandTouch.Current;
            IslandScale.ScaleX = s;
            IslandScale.ScaleY = s;
        }

        private void InitializeIslandSprings()
        {
            _panelMedia = CreateIslandPanel(IslandMediaPanel);
            _panelDownload = CreateIslandPanel(IslandDownloadPanel);
            _panelToast = CreateIslandPanel(IslandToastPanel);
            _panelError = CreateIslandPanel(IslandErrorPanel);
            _panelNoStream = CreateIslandPanel(IslandNoStreamPanel);

            _islandWidth = _motion.CreateSpring(0, SpringParameters.FluidIsland, w => DynamicIslandBorder.Width = Math.Max(0, w), () =>
            {
                if (_islandMode == DynamicIslandMode.Hidden && _islandWidth.Current < 1)
                    DynamicIslandBorder.Visibility = Visibility.Collapsed;
            }, precision: 0.15);

            _islandScale = _motion.CreateSpring(0.82, SpringParameters.FluidIsland, _ => ApplyIslandScale());
            _islandTouch = _motion.CreateSpring(1.0, SpringParameters.Playful, _ => ApplyIslandScale());
            _islandOpacity = _motion.CreateSpring(0, SpringParameters.Snappy, o => DynamicIslandBorder.Opacity = Math.Clamp(o, 0, 1));

            _islandProgress = _motion.CreateSpring(0, SpringParameters.Smooth, pct =>
            {
                double f = Math.Clamp(pct / 100.0, 0, 1);
                IslandProgressFillCol.Width = new GridLength(f, GridUnitType.Star);
                IslandProgressRestCol.Width = new GridLength(1.0 - f, GridUnitType.Star);
            }, precision: 0.05);

            _islandArrowY = _motion.CreateSpring(0, SpringParameters.Playful, y => IslandArrowTranslate.Y = y, precision: 0.02);

            // Hover / nhấn trực tiếp lên Island (nhân với scale của trạng thái)
            DynamicIslandBorder.MouseEnter += (_, _) => _islandTouch.SetTarget(1.04, SpringParameters.Smooth);
            DynamicIslandBorder.MouseLeave += (_, _) => _islandTouch.SetTarget(1.0, SpringParameters.Smooth);
            DynamicIslandBorder.PreviewMouseLeftButtonDown += (_, _) => _islandTouch.SetTarget(0.93, SpringParameters.Snappy);
            DynamicIslandBorder.PreviewMouseLeftButtonUp += (_, _) =>
                _islandTouch.SetTarget(DynamicIslandBorder.IsMouseOver ? 1.04 : 1.0, SpringParameters.Playful, 1.4);
        }

        private void RefreshDynamicIslandState()
        {
            if (_isDownloadingActive)
            {
                SetDynamicIsland(DynamicIslandMode.Downloading);
                return;
            }

            if (_hasActiveDownloadError)
            {
                SetDynamicIsland(DynamicIslandMode.Error);
                return;
            }

            if (_hasNoStreamPrompt)
            {
                SetDynamicIsland(DynamicIslandMode.NoStream);
                return;
            }

            int mediaCount = _tabMediaMap.TryGetValue(_currentTabId, out var list) ? list.Count : 0;
            if (mediaCount > 0 && list != null)
            {
                RollText(TxtMediaCount, mediaCount.ToString(), _mediaCountY, _mediaCountO, up: mediaCount > _lastMediaCount);
                if (mediaCount > _lastMediaCount) _islandArrowY.Impulse(55.0, SpringParameters.Playful);
                _lastMediaCount = mediaCount;
                UpdateIslandMediaSubBadges(list);
                SetDynamicIsland(DynamicIslandMode.MediaReady);
                return;
            }

            _lastMediaCount = 0;
            SetDynamicIsland(DynamicIslandMode.Hidden);
        }

        private void UpdateIslandMediaSubBadges(IReadOnlyList<DetectedMediaItem> list)
        {
            var previewItem = list.FirstOrDefault(m =>
                m.LengthStatus is MediaLengthStatus.ConfirmedPreview or MediaLengthStatus.LikelyPreview);
            var fullPartialItem = list.FirstOrDefault(m =>
                m.LengthStatus == MediaLengthStatus.PartialLargeSource);

            if (fullPartialItem != null)
            {
                IslandMediaPreviewChip.Visibility = Visibility.Collapsed;
                BtnIslandFullStreamQuick.Visibility = Visibility.Visible;
                BtnIslandFullStreamQuick.Content = $"⚡ {fullPartialItem.PartialLargeBadgeText}";
                BtnIslandFullStreamQuick.ToolTip = fullPartialItem.PreviewBadgeTooltip;
                BtnIslandFullStreamQuick.Tag = fullPartialItem;
            }
            else if (previewItem != null)
            {
                BtnIslandFullStreamQuick.Visibility = Visibility.Collapsed;
                IslandMediaPreviewChip.Visibility = Visibility.Visible;
                TxtIslandMediaPreviewChip.Text = previewItem.PreviewBadgeText;
                IslandMediaPreviewChip.ToolTip = previewItem.PreviewBadgeTooltip;
            }
            else
            {
                IslandMediaPreviewChip.Visibility = Visibility.Collapsed;
                BtnIslandFullStreamQuick.Visibility = Visibility.Collapsed;
            }
        }

        private void SetDynamicIsland(DynamicIslandMode mode, string? toastText = null)
        {
            _islandMode = mode;

            if (mode == DynamicIslandMode.Toast && toastText != null)
                TxtIslandToast.Text = toastText;

            if (mode == DynamicIslandMode.Error)
            {
                DynamicIslandBorder.SetResourceReference(Border.BorderBrushProperty, "IslandErrorBorderBrush");
            }
            else if (mode == DynamicIslandMode.NoStream)
            {
                DynamicIslandBorder.ToolTip = "No stream detected yet — play the video for a few seconds and try again";
                DynamicIslandBorder.SetResourceReference(Border.BorderBrushProperty, "IslandWarningBorderBrush");
            }
            else
            {
                DynamicIslandBorder.ToolTip = null;
                DynamicIslandBorder.SetResourceReference(Border.BorderBrushProperty, "IslandNormalBorderBrush");
            }

            if (mode != DynamicIslandMode.Hidden)
                DynamicIslandBorder.Visibility = Visibility.Visible;

            SetPanel(_panelMedia, mode == DynamicIslandMode.MediaReady);
            SetPanel(_panelDownload, mode == DynamicIslandMode.Downloading);
            SetPanel(_panelToast, mode == DynamicIslandMode.Toast);
            SetPanel(_panelError, mode == DynamicIslandMode.Error);
            SetPanel(_panelNoStream, mode == DynamicIslandMode.NoStream);

            switch (mode)
            {
                case DynamicIslandMode.Hidden:
                    _islandWidth.SetTarget(0, SpringParameters.Smooth);
                    _islandScale.SetTarget(0.78, SpringParameters.Smooth);
                    _islandOpacity.SetTarget(0, SpringParameters.Snappy);
                    break;

                case DynamicIslandMode.MediaReady:
                {
                    double targetMediaW = 96;
                    if (BtnIslandFullStreamQuick.Visibility == Visibility.Visible)
                    {
                        BtnIslandFullStreamQuick.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        targetMediaW = Math.Clamp(96 + BtnIslandFullStreamQuick.DesiredSize.Width + 10, 180, 290);
                    }
                    else if (IslandMediaPreviewChip.Visibility == Visibility.Visible)
                    {
                        IslandMediaPreviewChip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        targetMediaW = Math.Clamp(96 + IslandMediaPreviewChip.DesiredSize.Width + 10, 172, 276);
                    }
                    _islandWidth.SetTarget(targetMediaW, SpringParameters.FluidIsland);
                    _islandScale.SetTarget(1.0, SpringParameters.FluidIsland, initialVelocity: 0.9);
                    _islandOpacity.SetTarget(1.0, SpringParameters.Snappy);
                    break;
                }

                case DynamicIslandMode.Downloading:
                    _islandWidth.SetTarget(268, SpringParameters.FluidIsland);
                    _islandScale.SetTarget(1.0, SpringParameters.FluidIsland);
                    _islandOpacity.SetTarget(1.0, SpringParameters.Snappy);
                    _islandProgress.SetTarget(_currentDownloadPercent, SpringParameters.Smooth);
                    break;

                case DynamicIslandMode.Toast:
                    // Đo chính xác chiều rộng chữ (có dấu tiếng Việt) thay vì ước lượng theo số ký tự.
                    TxtIslandToast.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    double toastWidth = Math.Clamp(TxtIslandToast.DesiredSize.Width + 7 + 6 + 20 + 6, 148, 330);
                    _islandWidth.SetTarget(toastWidth, SpringParameters.FluidIsland);
                    _islandScale.SetTarget(1.0, SpringParameters.FluidIsland, initialVelocity: 1.1);
                    _islandOpacity.SetTarget(1.0, SpringParameters.Snappy);
                    break;

                case DynamicIslandMode.Error:
                    TxtDownloadErrorShort.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    double errorWidth = Math.Clamp(TxtDownloadErrorShort.DesiredSize.Width + 148, 256, 336);
                    _islandWidth.SetTarget(errorWidth, SpringParameters.FluidIsland);
                    _islandScale.SetTarget(1.0, SpringParameters.FluidIsland, initialVelocity: 0.9);
                    _islandOpacity.SetTarget(1.0, SpringParameters.Snappy);
                    break;

                case DynamicIslandMode.NoStream:
                    TxtNoStreamHint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    double maxAllowed = ActualWidth > 800 ? Math.Min(504, ActualWidth * 0.45) : 360;
                    double noStreamWidth = Math.Clamp(TxtNoStreamHint.DesiredSize.Width + 114, 320, Math.Max(336, maxAllowed));
                    _islandWidth.SetTarget(noStreamWidth, SpringParameters.FluidIsland);
                    _islandScale.SetTarget(1.0, SpringParameters.FluidIsland, initialVelocity: 0.9);
                    _islandOpacity.SetTarget(1.0, SpringParameters.Snappy);
                    break;
            }
        }

        private async void ShowIslandToast(string message, int durationMs = 2400)
        {
            _toastCts?.Cancel();
            var cts = new CancellationTokenSource();
            _toastCts = cts;

            SetDynamicIsland(DynamicIslandMode.Toast, message);

            try
            {
                await Task.Delay(durationMs, cts.Token);
                if (!cts.IsCancellationRequested) RefreshDynamicIslandState();
            }
            catch (TaskCanceledException) { }
        }

        private void DynamicIsland_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            bool hasMedia = _tabMediaMap.TryGetValue(_currentTabId, out var list) && list.Count > 0;

            if (_islandMode == DynamicIslandMode.MediaReady ||
                (_islandMode == DynamicIslandMode.Downloading && hasMedia))
            {
                _mediaSheet.Toggle();
            }
        }

        // ════════════════════════ MICRO-INTERACTION ════════════════════════

        private void RollText(TextBlock tb, string text, SpringScalar y, SpringScalar o, bool up)
        {
            if (tb.Text == text) return;
            tb.Text = text;

            y.Snap(up ? 9 : -9);
            o.Snap(0);
            y.SetTarget(0, SpringParameters.Playful);
            o.SetTarget(1, SpringParameters.Snappy);
        }

        /// <summary>Gọi từ luồng UI mỗi khi cập nhật số quảng cáo đã chặn (hiển thị bộ đếm theo thẻ đang mở + tổng phiên).</summary>
        private void OnAdsBlockedBatch(long activeTabCount, long sessionTotal)
        {
            RollText(TxtShieldCount, activeTabCount.ToString(), _shieldCountY, _shieldCountO, up: true);
            TxtShieldTotalHint.Text = sessionTotal > activeTabCount ? $"/{sessionTotal}" : string.Empty;
            BtnShieldToggle.ToolTip =
                $"{AdBlockEngine.Instance.BackendStatusSummary} — Thẻ này: {activeTabCount} đã chặn (Tổng phiên: {sessionTotal})\nChuột trái: Cấu hình 6 tầng • Chuột phải: Bật/Tắt nhanh";

            _shieldScale.Impulse(3.2, SpringParameters.Playful);
            _shieldPulse.Snap(0);
            _shieldPulse.SetTarget(1.0, SpringParameters.Smooth);

            if (NewTabXamlRoot.Visibility == Visibility.Visible)
                RefreshNewTabStatsUI();
        }

        private void SetPausePlayIcon(bool paused)
        {
            PauseResumePath.Data = paused ? PlayIconGeometry : PauseIconGeometry;

            _pausePlayScale.Snap(0.35);
            _pausePlayScale.SetTarget(1.0, SpringParameters.Playful);
            _pausePlayAngle.Snap(-70);
            _pausePlayAngle.SetTarget(0, SpringParameters.Smooth);
        }

        private void UpdateBookmarkIconState(string? url, bool animate = false)
        {
            if (BookmarkStarPath == null) return;

            // Blank internal pages (aurelius://newtab, bn://newtab, about:blank) never light up the Star
            bool saved = BookmarkManager.Instance.IsBookmarked(url);

            if (!saved)
            {
                BookmarkStarPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "IconMutedBrush");
                BookmarkStarPath.Fill = Brushes.Transparent;
                _bookmarkDraw.Snap(1.0);
                _starFill.Opacity = 0;
                if (BtnBookmark != null)
                    BtnBookmark.ToolTip = "Lưu dấu trang (Ctrl+D)";
                return;
            }

            _starFill.Color = ThemeManager.CurrentTheme == AppThemeMode.LightSunriseOrange
                ? Color.FromRgb(0xEA, 0x58, 0x0C)
                : BookmarkedColor;
            BookmarkStarPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "PrimaryAccentBrush");
            BookmarkStarPath.Fill = _starFill;

            var existing = BookmarkManager.Instance.FindByUrl(url);
            if (BtnBookmark != null)
            {
                BtnBookmark.ToolTip = existing != null
                    ? $"Đã lưu trong \"{existing.FolderName}\" — Bấm để sửa / bỏ lưu (Ctrl+D)"
                    : "Chỉnh sửa dấu trang (Ctrl+D)";
            }

            if (animate)
            {
                _bookmarkDraw.Snap(0);
                _bookmarkDraw.SetTarget(1.0, SpringParameters.Smooth);
                _bookmarkScale.Impulse(4.5, SpringParameters.Playful);
            }
            else
            {
                _bookmarkDraw.Snap(1.0);
                _starFill.Opacity = 1;
            }
        }

        // ════════════════════════ TẤM KÍNH NỔI (matched geometry + spring ngắt được) ════════════════════════

        /// <summary>
        /// Một tấm kính nằm TRONG cửa sổ (không còn Popup HWND) nên phủ lên được WebView2CompositionControl và
        /// lấy mẫu trang web phía sau. Mở bằng spring từ chính nút gọi nó, đóng bằng spring, ngắt giữa chừng được.
        /// </summary>
        private sealed class GlassSheet
        {
            private readonly FrameworkElement _layer;
            private readonly FrameworkElement _root;
            private readonly GlassSurface _surface;
            private readonly FrameworkElement _anchor;
            private readonly FrameworkElement? _content;
            private readonly Action<GlassSheet> _opening;
            private readonly Action _opened;
            private readonly Action<GlassSurface, Rect> _requestBackdrop;
            private readonly ScaleTransform _scale = new(1, 1);
            private readonly TranslateTransform _translate = new();
            private readonly SpringScalar _progress;

            private double _sx0 = 0.88, _sy0 = 0.88, _y0 = -6;
            private bool _closing;

            public FrameworkElement Root => _root;
            public GlassSurface Surface => _surface;
            public FrameworkElement Anchor => _anchor;
            public bool IsVisible => _root.Visibility == Visibility.Visible;
            public bool IsOpen => IsVisible && !_closing;

            public GlassSheet(AppleMotionEngine motion, FrameworkElement layer, FrameworkElement root, GlassSurface surface,
                              FrameworkElement anchor, FrameworkElement? content, Action<GlassSheet> opening, Action opened,
                              Action<GlassSurface, Rect> requestBackdrop)
            {
                _layer = layer; _root = root; _surface = surface; _anchor = anchor; _content = content;
                _opening = opening; _opened = opened; _requestBackdrop = requestBackdrop;

                _root.RenderTransform = new TransformGroup { Children = { _scale, _translate } };
                _root.Opacity = 0;
                _root.Visibility = Visibility.Collapsed;

                _progress = motion.CreateSpring(0, SpringParameters.FluidIsland, Apply, precision: 0.002);
            }

            private void Apply(double p)
            {
                bool reduced = GlassManager.Instance.MotionReduced;

                // Reduced Motion: không co giãn / trượt, chỉ chuyển độ mờ
                _scale.ScaleX = reduced ? 1.0 : _sx0 + (1.0 - _sx0) * p;
                _scale.ScaleY = reduced ? 1.0 : _sy0 + (1.0 - _sy0) * p;
                _translate.Y = reduced ? 0.0 : _y0 * (1.0 - p);

                _root.Opacity = Math.Clamp(p * 2.0, 0, 1);
                if (_content != null) _content.Opacity = Math.Clamp((p - 0.25) * 2.2, 0, 1);
            }

            public void Open()
            {
                if (IsVisible)
                {
                    if (_closing)
                    {
                        _closing = false;
                        _progress.SetTarget(1.0, SpringParameters.FluidIsland);
                        CaptureSettledBackdrop();
                    }
                    return;
                }

                _opening(this);                      // đóng các tấm khác: không xếp kính chồng kính
                _closing = false;

                _scale.ScaleX = 1; _scale.ScaleY = 1; _translate.Y = 0;
                _root.Visibility = Visibility.Visible;
                _root.UpdateLayout();
                Place();

                // Capture one-shot blurred backdrop at the exact settled bounds BEFORE applying initial spring scale
                CaptureSettledBackdrop();

                ComputeOrigin();

                _progress.Snap(0);
                if (GlassManager.Instance.MotionReduced)
                    _progress.SetTarget(1.0, SpringParameters.Snappy);
                else
                    _progress.SetTarget(1.0, SpringParameters.FluidIsland, initialVelocity: 1.8);

                _opened();
            }

            private void CaptureSettledBackdrop()
            {
                try
                {
                    if (_surface.ActualWidth <= 2 || _surface.ActualHeight <= 2) return;
                    Rect settled = _surface.TransformToVisual(_layer)
                        .TransformBounds(new Rect(0, 0, _surface.ActualWidth, _surface.ActualHeight));
                    _requestBackdrop(_surface, settled);
                }
                catch { }
            }

            public void Close()
            {
                if (!IsVisible || _closing) return;
                _closing = true;
                _surface.CancelPendingCapture();
                _progress.SetTarget(0, SpringParameters.Snappy, onSettledOnce: () =>
                {
                    if (!_closing) return;
                    _closing = false;
                    _root.Visibility = Visibility.Collapsed;
                    _surface.ReleaseCapturedBackdrop();
                });
            }

            public void Toggle()
            {
                if (IsVisible)
                {
                    if (_closing) Open(); else Close();
                }
                else Open();
            }

            /// <summary>Căn mép phải của tấm kính theo mép phải của nút gọi nó, kẹp trong vùng nội dung.</summary>
            private void Place()
            {
                try
                {
                    double w = _root.ActualWidth, h = _root.ActualHeight;
                    double left, top;

                    if (_anchor.IsVisible && _anchor.ActualWidth >= 2)
                    {
                        Rect a = _anchor.TransformToVisual(_layer).TransformBounds(new Rect(0, 0, _anchor.ActualWidth, _anchor.ActualHeight));
                        left = Math.Clamp(a.Right - w, 10, Math.Max(10, _layer.ActualWidth - w - 10));
                        top = Math.Max(10, a.Bottom + 8);
                    }
                    else
                    {
                        left = Math.Max(10, _layer.ActualWidth - w - 14);
                        top = 10;
                    }

                    top = Math.Min(top, Math.Max(10, _layer.ActualHeight - h - 10));

                    _root.Margin = new Thickness(left, top, 0, 0);
                    _root.UpdateLayout();
                }
                catch { }
            }

            private void ComputeOrigin()
            {
                _sx0 = 0.88; _sy0 = 0.88; _y0 = -6;
                _root.RenderTransformOrigin = new Point(0.5, 0.0);

                try
                {
                    if (_root.ActualWidth <= 0 || _root.ActualHeight <= 0) return;

                    // Tâm biến hình = tâm nút/đảo gọi tấm kính (nằm phía trên mép trên => oy âm)
                    Point c = _anchor.TransformToVisual(_root).Transform(new Point(_anchor.ActualWidth / 2, _anchor.ActualHeight / 2));
                    double ox = Math.Clamp(c.X / _root.ActualWidth, 0.0, 1.0);
                    double oy = Math.Clamp(c.Y / _root.ActualHeight, -0.35, 0.0);
                    _root.RenderTransformOrigin = new Point(ox, oy);

                    _sx0 = Math.Clamp(_anchor.ActualWidth / _root.ActualWidth, 0.34, 0.9);
                    _sy0 = Math.Clamp(_anchor.ActualHeight / _root.ActualHeight, 0.22, 0.9);
                    _y0 = -4;
                }
                catch { }
            }
        }

        private void InitializeSheets()
        {
            _tabSearchSheet = new GlassSheet(_motion, ContentRoot, TabSearchRoot, TabSearchGlass, BtnTabSearch, TabSearchContent,
                opening: CloseOtherSheets,
                opened: () => Dispatcher.BeginInvoke(() => TxtSearchTabInput.Focus(), DispatcherPriority.Input),
                requestBackdrop: RequestSurfaceBackdropCapture);

            _mediaSheet = new GlassSheet(_motion, ContentRoot, MediaRoot, MediaGlass, DynamicIslandBorder, MediaContent,
                opening: CloseOtherSheets,
                opened: ApplyInspectorFilterToActiveTab,
                requestBackdrop: RequestSurfaceBackdropCapture);

            _shieldSheet = new GlassSheet(_motion, ContentRoot, ShieldMenuRoot, ShieldMenuGlass, BtnShieldToggle, ShieldMenuContent,
                opening: CloseOtherSheets,
                opened: RefreshShieldSettingsPanelUI,
                requestBackdrop: RequestSurfaceBackdropCapture);

            _siteMenuSheet = new GlassSheet(_motion, ContentRoot, SiteMenuRoot, SiteMenuGlass, BtnSiteMenu, SiteMenuContent,
                opening: CloseOtherSheets,
                opened: () => { },
                requestBackdrop: RequestSurfaceBackdropCapture);

            _bookmarkSheet = new GlassSheet(_motion, ContentRoot, BookmarkPopupRoot, BookmarkPopupGlass, BtnBookmark, BookmarkPopupContent,
                opening: CloseOtherSheets,
                opened: () => Dispatcher.BeginInvoke(() =>
                {
                    TxtBookmarkPopupName.Focus();
                    TxtBookmarkPopupName.SelectAll();
                }, DispatcherPriority.Input),
                requestBackdrop: RequestSurfaceBackdropCapture);

            _menuSheet = new GlassSheet(_motion, ContentRoot, MainMenuRoot, MainMenuGlass, BtnMainMenu, MainMenuContent,
                opening: CloseOtherSheets,
                opened: () => { },
                requestBackdrop: RequestSurfaceBackdropCapture);
        }

        /// <summary>
        /// Captures a downscaled one-shot preview from the currently visible WebView2 (or pure XAML New Tab page),
        /// blurs and tones it off-thread, and maps it behind <paramref name="surface"/>.
        /// Smoothly falls back to semi-transparent glass without throwing if capture times out or is unavailable.
        /// </summary>
        private void RequestSurfaceBackdropCapture(GlassSurface surface, Rect settledBoundsInContentRoot)
        {
            try
            {
                bool onPureXamlNtp = NewTabXamlRoot.Visibility == Visibility.Visible;
                FrameworkElement? backdropEl = onPureXamlNtp
                    ? NewTabXamlRoot
                    : (ActiveHost?.View is { IsVisible: true } activeView ? activeView : null);

                if (backdropEl == null || backdropEl.ActualWidth < 16 || backdropEl.ActualHeight < 16)
                    return;

                Rect boundsInBackdrop = settledBoundsInContentRoot;
                try
                {
                    boundsInBackdrop = ContentRoot.TransformToVisual(backdropEl).TransformBounds(settledBoundsInContentRoot);
                }
                catch { }

                CancellationToken ct = surface.BeginNewBackdropCaptureCycle();
                _ = GlassBackdropCapturer.CaptureAndApplyAsync(
                    surface,
                    boundsInBackdrop,
                    onPureXamlNtp ? null : ActiveCore,
                    backdropEl,
                    onPureXamlNtp,
                    ThemeManager.CurrentTheme,
                    ct);
            }
            catch
            {
                // Keep crisp semi-transparent fallback surface on any unexpected layout error
            }
        }

        private void CloseOtherSheets(GlassSheet except)
        {
            foreach (var sheet in new[] { _tabSearchSheet, _mediaSheet, _shieldSheet, _siteMenuSheet, _bookmarkSheet, _menuSheet })
                if (!ReferenceEquals(sheet, except)) sheet.Close();
        }

        private void CloseAllSheets()
        {
            CloseOtherSheets(null!);
            if (QualityDialogOverlay.Visibility == Visibility.Visible)
                CloseQualitySelectionDialog();
            if (BookmarkManagerOverlay.Visibility == Visibility.Visible)
                CloseBookmarkManagerOverlay();
        }

        private bool AnySheetVisible =>
            _tabSearchSheet.IsVisible || _mediaSheet.IsVisible || _shieldSheet.IsVisible ||
            _siteMenuSheet.IsVisible || _bookmarkSheet.IsVisible || _menuSheet.IsVisible ||
            QualityDialogOverlay.Visibility == Visibility.Visible ||
            BookmarkManagerOverlay.Visibility == Visibility.Visible;

        /// <summary>Bấm ra ngoài tấm kính (kể cả lên trang web, vì web không còn là HWND riêng) thì đóng lại.</summary>
        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!AnySheetVisible) return;

            foreach (var sheet in new[] { _tabSearchSheet, _mediaSheet, _shieldSheet, _siteMenuSheet, _bookmarkSheet, _menuSheet })
            {
                if (!sheet.IsVisible) continue;
                if (IsInside(e.OriginalSource as DependencyObject, sheet.Root) ||
                    IsInside(e.OriginalSource as DependencyObject, sheet.Anchor))
                    continue;
                sheet.Close();
            }
        }

        private static bool IsInside(DependencyObject? node, DependencyObject container)
        {
            while (node != null)
            {
                if (ReferenceEquals(node, container)) return true;
                DependencyObject? visualParent = (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
                    ? VisualTreeHelper.GetParent(node)
                    : null;
                node = visualParent ?? LogicalTreeHelper.GetParent(node) ?? (node as FrameworkElement)?.TemplatedParent;
            }
            return false;
        }

        // ════════════════════════ THANH THẺ DỌC: CỬ CHỈ NGẮT ĐƯỢC ════════════════════════

        private void InitializeSidebarSprings()
        {
            // "Độ rộng lộ ra" 0..232 điều khiển độ trượt của tấm kính nổi (WebView không còn bị co mỗi khung hình)
            _sidebarWidth = _motion.CreateSpring(0, SpringParameters.Smooth, w =>
            {
                double c = Math.Max(0, w);
                SidebarSlide.X = Math.Min(c - (SidebarFullWidth + 18), 14);
                if (c > 0.5 && VerticalTabSidebar.Visibility != Visibility.Visible)
                {
                    VerticalTabSidebar.Visibility = Visibility.Visible;
                    CaptureVerticalSidebarBackdrop();
                }
            }, () =>
            {
                if (!_isSidebarOpen && !_isDraggingSidebar && _sidebarWidth.Current < 1)
                {
                    VerticalTabSidebar.Visibility = Visibility.Collapsed;
                    VerticalTabSidebar.ReleaseCapturedBackdrop();
                }
            }, precision: 0.15);

            _sidebarParallaxX = _motion.CreateSpring(-24, SpringParameters.Smooth, x => SidebarTranslate.X = x, precision: 0.05);

            // Split view: giới hạn tần số cập nhật GridLength bằng Stopwatch + tạm ngưng GlassManager trong lúc co giãn
            _splitFraction = _motion.CreateSpring(0, SpringParameters.Smooth, f =>
            {
                double c = Math.Clamp(f, 0, 1.2);
                if (c > 0.01)
                {
                    if (SplitViewContainer.Visibility != Visibility.Visible)
                        SplitViewContainer.Visibility = Visibility.Visible;
                    if (_splitOpen && SplitViewSplitter.Visibility != Visibility.Visible)
                        SplitViewSplitter.Visibility = Visibility.Visible;
                }

                long nowMs = _splitThrottleClock.ElapsedMilliseconds;
                bool nearTarget = Math.Abs(f - _splitFraction.Target) < 0.01;
                if (!nearTarget && nowMs - _lastSplitLayoutMs < SplitLayoutMinIntervalMs)
                    return;
                _lastSplitLayoutMs = nowMs;

                double targetRatio = _splitRatio * c;
                MainWebColumn.Width = new GridLength(1.0, GridUnitType.Star);
                SplitViewColumn.Width = new GridLength(Math.Max(0, targetRatio), GridUnitType.Star);
            }, () =>
            {
                if (_splitSpringGlassSuspended)
                {
                    _splitSpringGlassSuspended = false;
                    GlassManager.Instance.SetSuspended(false);
                }

                if (!_splitOpen && _splitFraction.Current < 0.01)
                {
                    SplitViewColumn.Width = new GridLength(0, GridUnitType.Star);
                    MainWebColumn.Width = new GridLength(1.0, GridUnitType.Star);
                    SplitViewSplitter.Visibility = Visibility.Collapsed;
                    SplitViewContainer.Visibility = Visibility.Collapsed;
                }
                else if (_splitOpen)
                {
                    MainWebColumn.Width = new GridLength(1.0, GridUnitType.Star);
                    SplitViewColumn.Width = new GridLength(Math.Max(0.2, _splitRatio), GridUnitType.Star);
                }
            }, precision: 0.004);
        }

        private void CaptureVerticalSidebarBackdrop()
        {
            double h = Math.Max(120, ContentRoot.ActualHeight - 20);
            var settledRect = new Rect(10, 10, SidebarFullWidth, h);
            RequestSurfaceBackdropCapture(VerticalTabSidebar, settledRect);
        }

        private void SetVerticalSidebarOpen(bool open, double? flickVelocity = null)
        {
            _isSidebarOpen = open;

            if (open)
            {
                _hasInitialVPill = false;           // bố cục đã thay đổi: lần cập nhật tới sẽ "snap" đúng chỗ
                HorizontalTabsScroll.Visibility = Visibility.Collapsed;
                if (VerticalTabSidebar.Visibility != Visibility.Visible)
                {
                    VerticalTabSidebar.Visibility = Visibility.Visible;
                    VerticalTabSidebar.UpdateLayout();
                }
                CaptureVerticalSidebarBackdrop();
            }
            else
            {
                _hasInitialTabPill = false;
                HorizontalTabsScroll.Visibility = Visibility.Visible;
                VerticalTabSidebar.CancelPendingCapture();
            }

            _sidebarWidth.SetTarget(open ? SidebarFullWidth : 0, SpringParameters.Smooth, flickVelocity);
            _sidebarParallaxX.SetTarget(open ? 0 : -24, SpringParameters.Smooth);

            ScheduleActiveTabGeometryUpdate();
            if (open) BringActiveTabIntoView();
        }

        private void BtnToggleVerticalTabs_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            SetVerticalSidebarOpen(!_isSidebarOpen);
        }

        private void SidebarDragGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _isDraggingSidebar = true;
            _dragMoved = false;

            // "Chộp" thanh đang bay: dừng spring tại chỗ rồi bám theo tay.
            _sidebarWidth.Stop();
            _sidebarParallaxX.Stop();

            _dragStartX = e.GetPosition(this).X;
            _dragStartWidth = _sidebarWidth.Current;
            _sidebarVelocity.Reset(_dragStartWidth);

            ((UIElement)sender).CaptureMouse();
            e.Handled = true;
        }

        private void SidebarDragGrip_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDraggingSidebar) return;

            double x = e.GetPosition(this).X;           // đơn vị DIP, đúng cả khi màn hình scale 125–200%
            double raw = _dragStartWidth + (x - _dragStartX);
            if (Math.Abs(x - _dragStartX) > 3) _dragMoved = true;

            double visual = Math.Max(0, MotionMath.Rubberband(raw, 0, SidebarFullWidth));

            _sidebarVelocity.AddSample(visual);
            _sidebarWidth.Snap(visual);

            double progress = Math.Clamp(visual / SidebarFullWidth, 0, 1);
            _sidebarParallaxX.Snap(-24.0 * (1.0 - progress));
        }

        private void SidebarDragGrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDraggingSidebar) return;
            _isDraggingSidebar = false;
            ((UIElement)sender).ReleaseMouseCapture();

            if (!_dragMoved)
            {
                // Chỉ bấm, không kéo: đổi trạng thái.
                SetVerticalSidebarOpen(!_isSidebarOpen);
                return;
            }

            double velocity = _sidebarVelocity.ComputeVelocity();
            double projected = MotionMath.Project(_sidebarWidth.Current, velocity);
            bool shouldOpen = projected > SidebarFullWidth * 0.5;

            SetVerticalSidebarOpen(shouldOpen, flickVelocity: velocity);
        }

        private void TopGlassChrome_MouseMove(object sender, MouseEventArgs e)
        {
            HandleTopBarDragTearOffMove(e);

            if (TopGlassChrome.ActualWidth <= 0 || TopGlassChrome.ActualHeight <= 0) return;
            Point pos = e.GetPosition(TopGlassChrome);
            _pointerX.SetTarget(pos.X / TopGlassChrome.ActualWidth, SpringParameters.Gentle);
            _pointerY.SetTarget(pos.Y / TopGlassChrome.ActualHeight, SpringParameters.Gentle);
        }

        // ════════════════════════ SPLIT VIEW & SPLITTER THROTTLING ════════════════════════

        private void SetSplitViewOpen(bool open)
        {
            _splitOpen = open;
            if (open)
            {
                SplitViewContainer.Visibility = Visibility.Visible;
                SplitViewSplitter.Visibility = Visibility.Visible;
            }
            else
            {
                SplitViewSplitter.Visibility = Visibility.Collapsed;
            }

            if (!_splitSpringGlassSuspended)
            {
                _splitSpringGlassSuspended = true;
                GlassManager.Instance.SetSuspended(true);
            }

            _lastSplitLayoutMs = -100;
            _splitFraction.SetTarget(open ? 1.0 : 0.0, SpringParameters.Smooth);
        }

        private void WebArea_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            long nowMs = _splitThrottleClock.ElapsedMilliseconds;
            if (nowMs - _lastWebAreaResizeMs < 16) return;
            _lastWebAreaResizeMs = nowMs;

            GlassManager.Instance.NotifyLayoutResizing();
        }

        private void SplitSplitter_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_splitOpen) return;

            _isDraggingSplit = true;
            _splitFraction.Stop();
            if (_splitSpringGlassSuspended)
            {
                _splitSpringGlassSuspended = false;
                GlassManager.Instance.SetSuspended(false);
            }

            GlassManager.Instance.SetSuspended(true);
            _lastSplitLayoutMs = -100;
            ((UIElement)sender).CaptureMouse();
            e.Handled = true;
        }

        private void SplitSplitter_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDraggingSplit || !_splitOpen) return;

            // Giới hạn tốc độ cập nhật bố cục (~50 FPS) bằng Stopwatch để chuột polling 1000Hz không làm nghẽn Dispatcher.
            long nowMs = _splitThrottleClock.ElapsedMilliseconds;
            if (nowMs - _lastSplitLayoutMs < SplitLayoutMinIntervalMs) return;
            _lastSplitLayoutMs = nowMs;

            double splitterW = SplitViewSplitter.ActualWidth > 0 ? SplitViewSplitter.ActualWidth : 8.0;
            double totalW = Math.Max(120.0, WebArea.ActualWidth - splitterW);
            double x = Math.Clamp(e.GetPosition(WebArea).X, totalW * 0.18, totalW * 0.82);

            double leftFrac = x / totalW;
            double rightFrac = Math.Max(0.05, 1.0 - leftFrac);
            _splitRatio = Math.Clamp(rightFrac / Math.Max(0.05, leftFrac), 0.22, 4.5);

            MainWebColumn.Width = new GridLength(1.0, GridUnitType.Star);
            SplitViewColumn.Width = new GridLength(_splitRatio, GridUnitType.Star);
        }

        private void SplitSplitter_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            EndSplitSplitterDrag(sender as UIElement);
            e.Handled = true;
        }

        private void SplitSplitter_LostMouseCapture(object sender, MouseEventArgs e)
        {
            EndSplitSplitterDrag(null);
        }

        private void EndSplitSplitterDrag(UIElement? captureOwner)
        {
            if (!_isDraggingSplit) return;
            _isDraggingSplit = false;
            captureOwner?.ReleaseMouseCapture();
            GlassManager.Instance.SetSuspended(false);
            ScheduleActiveTabGeometryUpdate();
        }
    }
}
