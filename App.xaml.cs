#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using LocalMediaBrowser.Core.Configuration;
using LocalMediaBrowser.Core.Diagnostics;

namespace LocalMediaBrowser
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // Run non-destructive one-time legacy data migration before opening logs, theme prefs, SQLite, or WebView2
            try
            {
                AureliusPaths.EnsureLegacyUserDataMigratedOnce();
            }
            catch
            {
            }

            StartupPerfLogger.MarkProcessLaunch();

            // Ensure closing an OAuth child popup window never triggers application shutdown
            ShutdownMode = ShutdownMode.OnMainWindowClose;

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

            try
            {
                // Zero-SQLite fast theme initialization (<0.1 ms); reconciled with SQLite asynchronously after Frame #1
                ThemeManager.InitializeFastAtStartup();
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("App.OnStartup", ex);
            }

            // Pre-warm the single shared CoreWebView2Environment asynchronously on the STA Dispatcher right after startup begins
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(LocalMediaBrowser.MainWindow.PrewarmSharedEnvironmentOnSta));

            base.OnStartup(e);
        }

        private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            BrowserDiagnosticsLogger.LogError("App.DispatcherUnhandledException", e.Exception);

            // Prevent transient WebView2 COM / window teardown exceptions (e.g. after OAuth window.close()) from terminating Aurelius
            if (e.Exception is COMException or ObjectDisposedException or InvalidOperationException or TaskCanceledException)
            {
                e.Handled = true;
            }
        }

        private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            BrowserDiagnosticsLogger.LogError("App.UnobservedTaskException", e.Exception);
            e.SetObserved();
        }

        private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("App.DomainUnhandledException", ex, $"IsTerminating={e.IsTerminating}");
            }
        }
    }
}
