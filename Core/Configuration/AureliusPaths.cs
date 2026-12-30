#nullable enable
using System;
using System.IO;
using System.Threading;

namespace LocalMediaBrowser.Core.Configuration
{
    /// <summary>
    /// Centralized branding, <c>%LOCALAPPDATA%\Aurelius</c> storage layout, safe non-destructive one-time
    /// legacy data migration, and <c>aurelius://</c> internal URI routing (with backward-compatible <c>bn://</c> support).
    /// Note: Aurelius is completely independent from AureliusX.
    /// </summary>
    public static class AureliusPaths
    {
        public const string ProductName = "Aurelius";
        public const string InternalScheme = "aurelius";
        public const string NewTabUri = "aurelius://newtab";

        // ───────── Intentional Legacy Migration & Backward-Compatibility Constants ─────────
        // Retained strictly so upgrading users keep their existing WebView2 login sessions, SQLite settings,
        // and saved bookmarks without data loss.
        public const string LegacyInternalScheme = "bn";
        public const string LegacyNewTabUri = "bn://newtab";
        private static readonly string[] LegacyAppDataFolderNames = { "BN_Browse", "BNBrowser" };
        private const string LegacySqliteFileName = "local_downloads.db";

        private static int s_migrationExecuted;

        private static string LocalAppDataRoot =>
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        public static string AppDataDir => Path.Combine(LocalAppDataRoot, ProductName);
        public static string BrowserDataDir => Path.Combine(AppDataDir, "BrowserData");
        public static string DatabaseFilePath => Path.Combine(AppDataDir, "aurelius.db");
        public static string LogsDir => Path.Combine(AppDataDir, "Logs");
        public static string CacheDir => Path.Combine(AppDataDir, "Cache");
        public static string ShaderCacheDir => Path.Combine(AppDataDir, "ShaderCache");
        public static string AssetsDir => Path.Combine(AppDataDir, "Assets");
        public static string UserFiltersDir => Path.Combine(AppDataDir, "Filters");
        public static string ExtensionsDir => Path.Combine(AppDataDir, "Extensions");
        public static string ToolsAppDataDir => Path.Combine(AppDataDir, "Tools");
        public static string ThemePrefFilePath => Path.Combine(AppDataDir, "theme.pref");
        public static string CleanViewDomainsFilePath => Path.Combine(AppDataDir, "clean_view_domains.json");
        public static string FfmpegErrorLogFilePath => Path.Combine(AppDataDir, "ffmpeg_errors.log");

        // ════════════════════════ ONE-TIME NON-DESTRUCTIVE LEGACY DATA MIGRATION ════════════════════════

        /// <summary>
        /// Safely copies legacy user profile data (WebView2 cookies/sessions, theme, custom rules, extensions,
        /// NTP wallpaper) and SQLite database to <c>%LOCALAPPDATA%\Aurelius</c> on first launch.
        /// Copies ONLY when the destination does NOT yet exist and a legacy source DOES exist.
        /// Never deletes legacy folders or database files so a complete backup is preserved.
        /// </summary>
        public static void EnsureLegacyUserDataMigratedOnce()
        {
            if (Interlocked.Exchange(ref s_migrationExecuted, 1) != 0)
                return;

            try
            {
                string destRoot = AppDataDir;

                // 1. Migrate %LOCALAPPDATA%\{BN_Browse|BNBrowser} -> %LOCALAPPDATA%\Aurelius ONLY if Aurelius dir does not exist yet
                if (!Directory.Exists(destRoot))
                {
                    string? legacySourceDir = FindExistingLegacyAppDataDirectory();
                    if (!string.IsNullOrEmpty(legacySourceDir))
                    {
                        CopyDirectoryNonDestructive(legacySourceDir, destRoot);
                    }
                }

                // 2. Migrate legacy SQLite database -> %LOCALAPPDATA%\Aurelius\aurelius.db ONLY if aurelius.db does not exist yet
                string destDb = DatabaseFilePath;
                if (!File.Exists(destDb))
                {
                    string? legacyDbPath = FindExistingLegacyDatabaseFile();
                    if (!string.IsNullOrEmpty(legacyDbPath))
                    {
                        Directory.CreateDirectory(destRoot);
                        CopySqliteFileWithSidecarsNonDestructive(legacyDbPath, destDb);
                    }
                }
            }
            catch
            {
                // Migration must never crash or prevent Aurelius from starting
            }
        }

        private static string? FindExistingLegacyAppDataDirectory()
        {
            string localRoot = LocalAppDataRoot;
            foreach (string folderName in LegacyAppDataFolderNames)
            {
                string candidate = Path.Combine(localRoot, folderName);
                if (Directory.Exists(candidate))
                    return candidate;
            }
            return null;
        }

        private static string? FindExistingLegacyDatabaseFile()
        {
            // Check inside migrated AppData directory first (if a legacy .db was copied from %LOCALAPPDATA%)
            string migratedLegacyName = Path.Combine(AppDataDir, LegacySqliteFileName);
            if (File.Exists(migratedLegacyName))
                return migratedLegacyName;

            string localRoot = LocalAppDataRoot;
            foreach (string folderName in LegacyAppDataFolderNames)
            {
                string candidate = Path.Combine(localRoot, folderName, LegacySqliteFileName);
                if (File.Exists(candidate))
                    return candidate;
            }

            // Legacy builds stored local_downloads.db in BaseDirectory next to the executable
            string baseDirDb = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, LegacySqliteFileName);
            if (File.Exists(baseDirDb))
                return baseDirDb;

            return null;
        }

        private static void CopyDirectoryNonDestructive(string sourceDir, string destinationDir)
        {
            Directory.CreateDirectory(destinationDir);

            foreach (string filePath in Directory.EnumerateFiles(sourceDir))
            {
                try
                {
                    string fileName = Path.GetFileName(filePath);
                    // Skip WebView2 singleton lock markers if any stale file remained
                    if (fileName.Equals("lockfile", StringComparison.OrdinalIgnoreCase) ||
                        fileName.StartsWith("Singleton", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string destFile = Path.Combine(destinationDir, fileName);
                    if (!File.Exists(destFile))
                    {
                        File.Copy(filePath, destFile, overwrite: false);
                    }
                }
                catch
                {
                    // Continue copying remaining profile files if an individual lock/temp file is busy
                }
            }

            foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
            {
                try
                {
                    string dirName = Path.GetFileName(subDir);
                    // Skip transient partial download chunk cache directory
                    if (dirName.Equals("Cache", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string destSubDir = Path.Combine(destinationDir, dirName);
                    CopyDirectoryNonDestructive(subDir, destSubDir);
                }
                catch
                {
                }
            }
        }

        private static void CopySqliteFileWithSidecarsNonDestructive(string sourceDbPath, string destDbPath)
        {
            try
            {
                if (!File.Exists(destDbPath))
                    File.Copy(sourceDbPath, destDbPath, overwrite: false);

                foreach (string suffix in new[] { "-wal", "-shm" })
                {
                    string srcSidecar = sourceDbPath + suffix;
                    string dstSidecar = destDbPath + suffix;
                    if (File.Exists(srcSidecar) && !File.Exists(dstSidecar))
                    {
                        try { File.Copy(srcSidecar, dstSidecar, overwrite: false); } catch { }
                    }
                }
            }
            catch
            {
            }
        }

        // ════════════════════════ INTERNAL URI PROTOCOL & LEGACY REDIRECT ════════════════════════

        /// <summary>
        /// Returns true if <paramref name="url"/> represents the internal New Tab page, accepting both
        /// <c>aurelius://newtab</c> and legacy <c>bn://newtab</c> bookmarks/addresses.
        /// </summary>
        public static bool IsNewTabUri(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return true;

            if (!TryNormalizeInternalUri(url, out string canonical))
                return false;

            return string.Equals(canonical, NewTabUri, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Checks whether <paramref name="raw"/> uses <c>aurelius://</c> or legacy <c>bn://</c> and rewrites it
        /// to its canonical <c>aurelius://...</c> target (e.g., <c>bn://newtab</c> -&gt; <c>aurelius://newtab</c>).
        /// </summary>
        public static bool TryNormalizeInternalUri(string? raw, out string canonicalUri)
        {
            canonicalUri = string.Empty;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            ReadOnlySpan<char> span = raw.AsSpan().Trim();
            ReadOnlySpan<char> route;

            const string currentPrefix = InternalScheme + "://";
            const string legacyPrefix = LegacyInternalScheme + "://";

            if (span.StartsWith(currentPrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                route = span[currentPrefix.Length..].Trim('/');
            }
            else if (span.StartsWith(legacyPrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                route = span[legacyPrefix.Length..].Trim('/');
            }
            else
            {
                return false;
            }

            if (route.IsEmpty ||
                route.Equals("newtab".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                route.Equals("home".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                canonicalUri = NewTabUri;
                return true;
            }

            canonicalUri = $"{InternalScheme}://{route.ToString().ToLowerInvariant()}";
            return true;
        }
    }
}
