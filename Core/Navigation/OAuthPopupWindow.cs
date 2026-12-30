#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LocalMediaBrowser.Core.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LocalMediaBrowser.Core.Navigation
{
    /// <summary>
    /// Lightweight resizable pop-up window dedicated to OAuth / SSO sign-in flows and <c>window.open</c> pop-ups.
    /// - Shares the exact same <see cref="CoreWebView2Environment"/> and user profile as <see cref="MainWindow"/> so cookies,
    ///   storage, and <c>window.opener</c> postMessage sessions work seamlessly.
    /// - Preserves genuine Chromium User-Agent and Referer headers for Google / Apple / Microsoft / GitHub / X authentication.
    /// - When <see cref="CoreWebView2.WindowCloseRequested"/> fires, closes ONLY this child window (never <see cref="MainWindow"/>)
    ///   and defers <see cref="WebView2CompositionControl.Dispose"/> safely on the background Dispatcher queue.
    /// </summary>
    public sealed class OAuthPopupWindow : Window
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private readonly Grid _webHostGrid;
        private readonly TextBlock _txtSecurityBadge;
        private readonly TextBlock _txtAddressUrl;
        private readonly ProgressBar _loadingBar;
        private readonly Func<string, bool>? _delegateExternalTabOpen;

        private WebView2CompositionControl? _webView;
        private CoreWebView2? _core;
        private bool _isClosingOrClosed;

        private EventHandler<CoreWebView2SourceChangedEventArgs>? _sourceChangedHandler;
        private EventHandler<object>? _titleChangedHandler;
        private EventHandler<CoreWebView2NavigationStartingEventArgs>? _navStartingHandler;
        private EventHandler<CoreWebView2NavigationCompletedEventArgs>? _navCompletedHandler;
        private EventHandler<CoreWebView2NewWindowRequestedEventArgs>? _newWindowHandler;
        private EventHandler<object>? _windowCloseHandler;

        public OAuthPopupWindow(
            Window owner,
            CoreWebView2WindowFeatures? features,
            string? initialUri,
            Func<string, bool>? delegateExternalTabOpen = null)
        {
            _delegateExternalTabOpen = delegateExternalTabOpen;

            Owner = owner;
            AllowsTransparency = false;
            ResizeMode = ResizeMode.CanResize;
            ShowInTaskbar = false;
            UseLayoutRounding = true;
            MinWidth = 360;
            MinHeight = 420;
            Title = "Sign in — Aurelius";

            ConfigureInitialGeometry(owner, features);

            SetResourceReference(BackgroundProperty, "WindowBaseBackgroundBrush");
            SetResourceReference(ForegroundProperty, "GlassFg");

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Compact read-only HTTPS origin bar (prevents phishing while keeping popup lightweight)
            var headerBorder = new Border
            {
                Padding = new Thickness(12, 7, 12, 7),
                BorderThickness = new Thickness(0, 0, 0, 1)
            };
            headerBorder.SetResourceReference(Border.BackgroundProperty, "ChromeSurfaceBrush");
            headerBorder.SetResourceReference(Border.BorderBrushProperty, "ChromeBottomBorderBrush");

            var headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var badgeBorder = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            badgeBorder.SetResourceReference(Border.BackgroundProperty, "SuccessBadgeBgBrush");

            _txtSecurityBadge = new TextBlock
            {
                Text = "HTTPS • AUTH",
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center
            };
            _txtSecurityBadge.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBadgeFgBrush");
            badgeBorder.Child = _txtSecurityBadge;
            Grid.SetColumn(badgeBorder, 0);

            _txtAddressUrl = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(initialUri) ? "Connecting..." : initialUri,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _txtAddressUrl.SetResourceReference(TextBlock.ForegroundProperty, "GlassFgMuted");
            Grid.SetColumn(_txtAddressUrl, 1);

            headerGrid.Children.Add(badgeBorder);
            headerGrid.Children.Add(_txtAddressUrl);
            headerBorder.Child = headerGrid;
            Grid.SetRow(headerBorder, 0);

            _loadingBar = new ProgressBar
            {
                Height = 2,
                IsIndeterminate = true,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Visibility = Visibility.Visible
            };
            _loadingBar.SetResourceReference(Control.ForegroundProperty, "PrimaryAccentBrush");
            Grid.SetRow(_loadingBar, 1);

            _webHostGrid = new Grid();
            _webHostGrid.SetResourceReference(Panel.BackgroundProperty, "WebHostBackgroundBrush");
            Grid.SetRow(_webHostGrid, 2);

            root.Children.Add(headerBorder);
            root.Children.Add(_loadingBar);
            root.Children.Add(_webHostGrid);
            Content = root;

            SourceInitialized += OnPopupSourceInitialized;
            ThemeManager.ThemeChanged += OnAppThemeChanged;
            Closed += OnPopupWindowClosed;
        }

        private void ConfigureInitialGeometry(Window owner, CoreWebView2WindowFeatures? features)
        {
            double w = 520;
            double h = 680;

            try
            {
                if (features != null && features.HasSize)
                {
                    if (features.Width > 0) w = Math.Clamp(features.Width, 380, 1180);
                    if (features.Height > 0) h = Math.Clamp(features.Height + 36, 440, 920);
                }
            }
            catch { }

            Width = w;
            Height = h;

            try
            {
                if (features != null && features.HasPosition)
                {
                    double left = features.Left;
                    double top = features.Top;
                    if (left >= SystemParameters.VirtualScreenLeft &&
                        top >= SystemParameters.VirtualScreenTop &&
                        left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 120 &&
                        top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 120)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual;
                        Left = left;
                        Top = top;
                        return;
                    }
                }
            }
            catch { }

            WindowStartupLocation = owner != null && owner.IsVisible
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen;
        }

        private void OnPopupSourceInitialized(object? sender, EventArgs e)
        {
            ApplyDwmFrameTheme(ThemeManager.CurrentTheme);
        }

        private void OnAppThemeChanged(AppThemeMode mode)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosingOrClosed) return;
                ApplyDwmFrameTheme(mode);
                ApplyWebViewTheme(mode);
            });
        }

        private void ApplyDwmFrameTheme(AppThemeMode mode)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;
                int dark = mode == AppThemeMode.LightSunriseOrange ? 0 : 1;
                DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            }
            catch { }
        }

        private void ApplyWebViewTheme(AppThemeMode mode)
        {
            if (_webView != null)
            {
                try
                {
                    _webView.DefaultBackgroundColor = mode == AppThemeMode.LightSunriseOrange
                        ? System.Drawing.Color.FromArgb(255, 0xFF, 0xF9, 0xF5)
                        : System.Drawing.Color.FromArgb(255, 0x07, 0x0A, 0x12);
                }
                catch { }
            }
        }

        /// <summary>
        /// Initializes the child <see cref="CoreWebView2"/> using the shared environment and same user profile as <see cref="MainWindow"/>.
        /// Must be called after <see cref="Window.Show"/> so the window HWND exists for controller creation.
        /// </summary>
        public async Task<CoreWebView2?> InitializeSharedCoreAsync(
            CoreWebView2Environment sharedEnv,
            CoreWebView2ControllerOptions? privateOptions)
        {
            if (_isClosingOrClosed) return null;

            try
            {
                _webView = new WebView2CompositionControl
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                ApplyWebViewTheme(ThemeManager.CurrentTheme);
                _webHostGrid.Children.Add(_webView);

                if (privateOptions != null)
                {
                    await _webView.EnsureCoreWebView2Async(sharedEnv, privateOptions);
                }
                else
                {
                    await _webView.EnsureCoreWebView2Async(sharedEnv);
                }

                if (_isClosingOrClosed || _webView == null || _webView.CoreWebView2 == null)
                    return null;

                _core = _webView.CoreWebView2;

                // Keep standard browser defaults for OAuth/SSO compatibility (never spoof User-Agent or strip Referer)
                try
                {
                    _core.Settings.IsScriptEnabled = true;
                    _core.Settings.AreDefaultScriptDialogsEnabled = true;
                    _core.Settings.IsWebMessageEnabled = true;
                }
                catch { }

                WireCoreEvents(_core);
                BrowserDiagnosticsLogger.LogInfo("OAuthPopupWindow", "Initialized shared CoreWebView2 successfully.");
                return _core;
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("OAuthPopupWindow.InitializeSharedCoreAsync", ex);
                return null;
            }
        }

        private void WireCoreEvents(CoreWebView2 core)
        {
            _sourceChangedHandler = (_, _) =>
            {
                if (_isClosingOrClosed || _core == null) return;
                try
                {
                    UpdateAddressHeader(_core.Source);
                }
                catch { }
            };
            core.SourceChanged += _sourceChangedHandler;

            _titleChangedHandler = (_, _) =>
            {
                if (_isClosingOrClosed || _core == null) return;
                try
                {
                    string docTitle = _core.DocumentTitle ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(docTitle))
                        Title = $"{docTitle} — Aurelius";
                }
                catch { }
            };
            core.DocumentTitleChanged += _titleChangedHandler;

            _navStartingHandler = (_, e) =>
            {
                if (_isClosingOrClosed) return;
                _loadingBar.Visibility = Visibility.Visible;
                UpdateAddressHeader(e.Uri);
            };
            core.NavigationStarting += _navStartingHandler;

            _navCompletedHandler = (_, _) =>
            {
                if (_isClosingOrClosed) return;
                _loadingBar.Visibility = Visibility.Collapsed;
                if (_core != null)
                {
                    try { UpdateAddressHeader(_core.Source); } catch { }
                }
            };
            core.NavigationCompleted += _navCompletedHandler;

            _newWindowHandler = (_, e) =>
            {
                if (_isClosingOrClosed) return;
                try
                {
                    string target = e.Uri ?? string.Empty;
                    e.Handled = true;
                    if (string.IsNullOrWhiteSpace(target)) return;

                    // Keep chained OAuth/SSO steps inside this popup; open external help/terms links in a main browser tab
                    if (AdBlockEngine.IsAuthenticationOrOAuthUrl(target) || _delegateExternalTabOpen == null)
                    {
                        _core?.Navigate(target);
                    }
                    else
                    {
                        _delegateExternalTabOpen(target);
                    }
                }
                catch (Exception ex)
                {
                    BrowserDiagnosticsLogger.LogError("OAuthPopupWindow.NewWindowRequested", ex);
                }
            };
            core.NewWindowRequested += _newWindowHandler;

            // CRITICAL: When OAuth finishes and executes window.close(), close ONLY this child popup window—never MainWindow!
            _windowCloseHandler = (_, _) =>
            {
                if (_isClosingOrClosed) return;
                BrowserDiagnosticsLogger.LogInfo("OAuthPopupWindow", "WindowCloseRequested received from OAuth flow; closing child popup only.");
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(SafeClosePopupOnly));
            };
            core.WindowCloseRequested += _windowCloseHandler;
        }

        private void UpdateAddressHeader(string? rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return;
            _txtAddressUrl.Text = rawUrl;

            if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            {
                bool https = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
                _txtSecurityBadge.Text = https ? $"🔒 {uri.IdnHost}" : uri.Scheme.ToUpperInvariant();
            }
        }

        public void SafeClosePopupOnly()
        {
            if (_isClosingOrClosed) return;
            try
            {
                Close();
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogWarning("OAuthPopupWindow.SafeClosePopupOnly", "Close() threw benign exception", ex);
            }
        }

        private void OnPopupWindowClosed(object? sender, EventArgs e)
        {
            if (_isClosingOrClosed) return;
            _isClosingOrClosed = true;

            ThemeManager.ThemeChanged -= OnAppThemeChanged;
            SourceInitialized -= OnPopupSourceInitialized;
            Closed -= OnPopupWindowClosed;

            UnwireCoreEvents();

            var viewToDispose = _webView;
            _webView = null;
            _core = null;

            if (viewToDispose != null)
            {
                try { _webHostGrid.Children.Remove(viewToDispose); } catch { }

                // Defer native WebView2 controller disposal until queued COM/postMessage continuations unwind
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    try
                    {
                        viewToDispose.Dispose();
                    }
                    catch (Exception ex)
                    {
                        BrowserDiagnosticsLogger.LogWarning("OAuthPopupWindow.Dispose", "Deferred WebView2 Dispose exception suppressed", ex);
                    }
                }));
            }
        }

        private void UnwireCoreEvents()
        {
            var core = _core;
            if (core != null)
            {
                try { if (_sourceChangedHandler != null) core.SourceChanged -= _sourceChangedHandler; } catch { }
                try { if (_titleChangedHandler != null) core.DocumentTitleChanged -= _titleChangedHandler; } catch { }
                try { if (_navStartingHandler != null) core.NavigationStarting -= _navStartingHandler; } catch { }
                try { if (_navCompletedHandler != null) core.NavigationCompleted -= _navCompletedHandler; } catch { }
                try { if (_newWindowHandler != null) core.NewWindowRequested -= _newWindowHandler; } catch { }
                try { if (_windowCloseHandler != null) core.WindowCloseRequested -= _windowCloseHandler; } catch { }
            }

            _sourceChangedHandler = null;
            _titleChangedHandler = null;
            _navStartingHandler = null;
            _navCompletedHandler = null;
            _newWindowHandler = null;
            _windowCloseHandler = null;
        }
    }
}
