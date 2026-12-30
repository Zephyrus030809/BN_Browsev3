#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using LocalMediaBrowser.Core.Configuration;

namespace LocalMediaBrowser
{
    /// <summary>
    /// Hot-switches between Dark (Liquid Glass) and Light (White-Orange Gradient Blur) themes:
    /// - Replaces only the previous theme ResourceDictionary in <c>Application.Current.Resources.MergedDictionaries</c>.
    /// - Uses a lightweight 20-byte <c>theme.pref</c> mirror at startup so <c>App.OnStartup</c> avoids loading
    ///   <c>Microsoft.Data.Sqlite</c> / <c>e_sqlite3.dll</c> synchronously on the UI Thread, while verifying against
    ///   SQLite asynchronously in the background after the first frame renders.
    /// </summary>
    public static class ThemeManager
    {
        private static readonly Uri DarkThemeUri = new("pack://application:,,,/Themes/Theme.Dark.xaml", UriKind.Absolute);
        private static readonly Uri LightOrangeThemeUri = new("pack://application:,,,/Themes/Theme.LightOrange.xaml", UriKind.Absolute);

        private static string FastThemePrefPath => AureliusPaths.ThemePrefFilePath;

        private static ResourceDictionary? _activeThemeDictionary;

        public static AppThemeMode CurrentTheme { get; private set; } = AppThemeMode.DarkLiquidGlass;

        public static event Action<AppThemeMode>? ThemeChanged;

        /// <summary>
        /// Zero-SQLite fast startup path (&lt;0.1 ms): reads the tiny <c>theme.pref</c> cache if present
        /// and applies the ResourceDictionary before <c>MainWindow</c> constructs.
        /// </summary>
        public static void InitializeFastAtStartup()
        {
            AppThemeMode initial = AppThemeMode.DarkLiquidGlass;
            try
            {
                if (File.Exists(FastThemePrefPath))
                {
                    string raw = File.ReadAllText(FastThemePrefPath).Trim();
                    if (Enum.TryParse<AppThemeMode>(raw, ignoreCase: true, out var parsed))
                        initial = parsed;
                }
            }
            catch
            {
                initial = AppThemeMode.DarkLiquidGlass;
            }

            ApplyThemeCore(initial, persistPrefFile: false);
        }

        /// <summary>
        /// Asynchronously reconciles the startup theme with SQLite <c>app_settings</c> off the UI Thread.
        /// </summary>
        public static async Task SyncWithDatabaseInBackgroundAsync(DatabaseManager db)
        {
            try
            {
                AppThemeMode dbMode = await db.GetThemeModeAsync().ConfigureAwait(false);
                QueueWriteFastPref(dbMode);

                if (dbMode != CurrentTheme)
                {
                    Application.Current?.Dispatcher.BeginInvoke(
                        DispatcherPriority.Background,
                        new Action(() => ApplyThemeCore(dbMode, persistPrefFile: false)));
                }
            }
            catch
            {
                // Keep active theme untouched if DB is unavailable
            }
        }

        public static void InitializeFromDatabase(DatabaseManager db)
        {
            AppThemeMode saved = AppThemeMode.DarkLiquidGlass;
            try
            {
                saved = db.GetThemeModeSync();
            }
            catch
            {
                saved = AppThemeMode.DarkLiquidGlass;
            }

            ApplyTheme(saved);
        }

        public static void ApplyTheme(AppThemeMode mode) => ApplyThemeCore(mode, persistPrefFile: true);

        private static void ApplyThemeCore(AppThemeMode mode, bool persistPrefFile)
        {
            CurrentTheme = mode;
            if (persistPrefFile)
                QueueWriteFastPref(mode);

            var app = Application.Current;
            if (app != null)
            {
                Uri targetUri = mode == AppThemeMode.LightSunriseOrange ? LightOrangeThemeUri : DarkThemeUri;

                if (_activeThemeDictionary != null && _activeThemeDictionary.Source == targetUri)
                {
                    GlassManager.Instance.ApplyAppTheme(mode);
                    ThemeChanged?.Invoke(mode);
                    return;
                }

                var newDict = new ResourceDictionary { Source = targetUri };
                var merged = app.Resources.MergedDictionaries;

                for (int i = merged.Count - 1; i >= 0; i--)
                {
                    var d = merged[i];
                    if (ReferenceEquals(d, _activeThemeDictionary) || IsThemeDictionaryUri(d.Source))
                    {
                        merged.RemoveAt(i);
                    }
                }

                merged.Insert(0, newDict);
                _activeThemeDictionary = newDict;
            }

            GlassManager.Instance.ApplyAppTheme(mode);
            ThemeChanged?.Invoke(mode);
        }

        public static AppThemeMode ToggleTheme()
        {
            AppThemeMode next = CurrentTheme == AppThemeMode.DarkLiquidGlass
                ? AppThemeMode.LightSunriseOrange
                : AppThemeMode.DarkLiquidGlass;
            ApplyTheme(next);
            return next;
        }

        public static string GetMenuToggleLabel(AppThemeMode current) =>
            current == AppThemeMode.LightSunriseOrange
                ? "Theme: Light (White-Orange Blur)  •  Switch to Dark"
                : "Theme: Dark (Liquid Glass)  •  Switch to Light";

        private static void QueueWriteFastPref(AppThemeMode mode)
        {
            string val = mode.ToString();
            ThreadPool.QueueUserWorkItem(static state =>
            {
                try
                {
                    string? dir = Path.GetDirectoryName(FastThemePrefPath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    File.WriteAllText(FastThemePrefPath, (string)state!);
                }
                catch { }
            }, val);
        }

        private static bool IsThemeDictionaryUri(Uri? uri)
        {
            if (uri == null) return false;
            string s = uri.OriginalString;
            return s.EndsWith("Themes/Theme.Dark.xaml", StringComparison.OrdinalIgnoreCase) ||
                   s.EndsWith("Themes/Theme.LightOrange.xaml", StringComparison.OrdinalIgnoreCase);
        }
    }
}
