#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using LocalMediaBrowser.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace LocalMediaBrowser
{
    public enum DownloadStatus
    {
        QUEUED,
        DOWNLOADING,
        PAUSED,
        REMUXING,
        COMPLETED,
        FAILED
    }

    public class DownloadTaskRecord
    {
        public string TaskId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string PageUrl { get; set; } = string.Empty;
        public string OutputPath { get; set; } = string.Empty;
        public string TempDir { get; set; } = string.Empty;
        public bool IsHls { get; set; }
        public bool IsMpd { get; set; }
        public bool UseYtDlp { get; set; }
        public bool IsRawFileDownload { get; set; }
        public bool NoPlaylist { get; set; } = true;
        public string? CookiesFilePath { get; set; }
        public string? SecondaryAudioUrl { get; set; }
        public DownloadQualitySelection Quality { get; set; } = new();
        public DownloadStatus Status { get; set; }
        public Dictionary<string, string> Headers { get; set; } = new();
    }

    public class DownloadSegmentRecord
    {
        public long Id { get; set; }
        public string TaskId { get; set; } = string.Empty;
        public int SegmentIndex { get; set; }
        public string SegmentUrl { get; set; } = string.Empty;
        public string LocalFilePath { get; set; } = string.Empty;
        public long StartByte { get; set; }
        public long EndByte { get; set; }
        public long DownloadedBytes { get; set; }
        public bool IsCompleted { get; set; }
    }

    public sealed class BookmarkFolderRecord
    {
        public long Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public int SortOrder { get; init; }
        public DateTime CreatedAt { get; init; }
    }

    public sealed class BookmarkRowRecord
    {
        public long Id { get; init; }
        public string Title { get; init; } = string.Empty;
        public string Url { get; init; } = string.Empty;
        public string NormalizedUrl { get; init; } = string.Empty;
        public long FolderId { get; init; }
        public int SortOrder { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }
    }

    public class DatabaseManager
    {
        public const string DefaultBookmarkFolderName = "Saved Bookmarks";
        public const string BookmarksSeededSettingKey = "BookmarksSeeded";

        private readonly string _dbFilePath;
        private readonly string _connectionString;

        public string DatabaseFilePath => _dbFilePath;

        public DatabaseManager()
        {
            AureliusPaths.EnsureLegacyUserDataMigratedOnce();
            _dbFilePath = AureliusPaths.DatabaseFilePath;
            string? dbDir = Path.GetDirectoryName(_dbFilePath);
            if (!string.IsNullOrEmpty(dbDir))
            {
                try { Directory.CreateDirectory(dbDir); } catch { }
            }
            _connectionString = $"Data Source={_dbFilePath}";
        }

        public async Task InitializeAsync()
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            string sql = @"
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS download_tasks (
                    task_id TEXT PRIMARY KEY,
                    title TEXT,
                    url TEXT,
                    output_path TEXT,
                    temp_dir TEXT,
                    is_hls INTEGER,
                    status TEXT,
                    headers_json TEXT,
                    created_at DATETIME DEFAULT CURRENT_TIMESTAMP
                );

                CREATE TABLE IF NOT EXISTS download_segments (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    task_id TEXT,
                    segment_index INTEGER,
                    segment_url TEXT,
                    local_file_path TEXT,
                    start_byte INTEGER,
                    end_byte INTEGER,
                    downloaded_bytes INTEGER,
                    is_completed INTEGER,
                    FOREIGN KEY(task_id) REFERENCES download_tasks(task_id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS app_settings (
                    setting_key TEXT PRIMARY KEY,
                    setting_value TEXT NOT NULL,
                    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
                );

                CREATE TABLE IF NOT EXISTS BookmarkFolders (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL,
                    SortOrder INTEGER NOT NULL DEFAULT 0,
                    CreatedAt TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );

                CREATE TABLE IF NOT EXISTS Bookmarks (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title TEXT NOT NULL,
                    Url TEXT NOT NULL,
                    NormalizedUrl TEXT NOT NULL UNIQUE,
                    FolderId INTEGER NOT NULL,
                    SortOrder INTEGER NOT NULL DEFAULT 0,
                    CreatedAt TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    UpdatedAt TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    FOREIGN KEY (FolderId) REFERENCES BookmarkFolders(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_Bookmarks_FolderId_SortOrder
                ON Bookmarks(FolderId, SortOrder);";

            using var cmd = new SqliteCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task CreateTaskAsync(DownloadTaskRecord task)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            string sql = @"
                INSERT OR REPLACE INTO download_tasks 
                (task_id, title, url, output_path, temp_dir, is_hls, status, headers_json)
                VALUES ($id, $title, $url, $out, $temp, $hls, $status, $headers);";

            using var cmd = new SqliteCommand(sql, conn);
            cmd.Parameters.AddWithValue("$id", task.TaskId);
            cmd.Parameters.AddWithValue("$title", task.Title);
            cmd.Parameters.AddWithValue("$url", task.Url);
            cmd.Parameters.AddWithValue("$out", task.OutputPath);
            cmd.Parameters.AddWithValue("$temp", task.TempDir);
            cmd.Parameters.AddWithValue("$hls", task.IsHls ? 1 : 0);
            cmd.Parameters.AddWithValue("$status", task.Status.ToString());
            cmd.Parameters.AddWithValue("$headers", JsonSerializer.Serialize(task.Headers));

            await cmd.ExecuteNonQueryAsync();
        }

        public async Task InsertSegmentsBatchAsync(IEnumerable<DownloadSegmentRecord> segments)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            using var transaction = await conn.BeginTransactionAsync();

            string sql = @"
                INSERT INTO download_segments 
                (task_id, segment_index, segment_url, local_file_path, start_byte, end_byte, downloaded_bytes, is_completed)
                VALUES ($tid, $idx, $url, $path, $start, $end, $dl, $done);";

            foreach (var seg in segments)
            {
                using var cmd = new SqliteCommand(sql, conn, (SqliteTransaction)transaction);
                cmd.Parameters.AddWithValue("$tid", seg.TaskId);
                cmd.Parameters.AddWithValue("$idx", seg.SegmentIndex);
                cmd.Parameters.AddWithValue("$url", seg.SegmentUrl);
                cmd.Parameters.AddWithValue("$path", seg.LocalFilePath);
                cmd.Parameters.AddWithValue("$start", seg.StartByte);
                cmd.Parameters.AddWithValue("$end", seg.EndByte);
                cmd.Parameters.AddWithValue("$dl", seg.DownloadedBytes);
                cmd.Parameters.AddWithValue("$done", seg.IsCompleted ? 1 : 0);
                await cmd.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
        }

        public async Task UpdateTaskStatusAsync(string taskId, DownloadStatus status)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            string sql = "UPDATE download_tasks SET status = $status WHERE task_id = $id;";
            using var cmd = new SqliteCommand(sql, conn);
            cmd.Parameters.AddWithValue("$status", status.ToString());
            cmd.Parameters.AddWithValue("$id", taskId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task UpdateSegmentProgressAsync(string taskId, int segmentIndex, long downloadedBytes, bool isCompleted)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            string sql = @"
                UPDATE download_segments 
                SET downloaded_bytes = $dl, is_completed = $done 
                WHERE task_id = $tid AND segment_index = $idx;";

            using var cmd = new SqliteCommand(sql, conn);
            cmd.Parameters.AddWithValue("$dl", downloadedBytes);
            cmd.Parameters.AddWithValue("$done", isCompleted ? 1 : 0);
            cmd.Parameters.AddWithValue("$tid", taskId);
            cmd.Parameters.AddWithValue("$idx", segmentIndex);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<List<DownloadSegmentRecord>> GetSegmentsByTaskAsync(string taskId)
        {
            var result = new List<DownloadSegmentRecord>();
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            string sql = @"
                SELECT id, task_id, segment_index, segment_url, local_file_path, start_byte, end_byte, downloaded_bytes, is_completed
                FROM download_segments
                WHERE task_id = $tid
                ORDER BY segment_index ASC;";

            using var cmd = new SqliteCommand(sql, conn);
            cmd.Parameters.AddWithValue("$tid", taskId);

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                result.Add(new DownloadSegmentRecord
                {
                    Id = reader.GetInt64(0),
                    TaskId = reader.GetString(1),
                    SegmentIndex = reader.GetInt32(2),
                    SegmentUrl = reader.GetString(3),
                    LocalFilePath = reader.GetString(4),
                    StartByte = reader.GetInt64(5),
                    EndByte = reader.GetInt64(6),
                    DownloadedBytes = reader.GetInt64(7),
                    IsCompleted = reader.GetInt32(8) == 1
                });
            }
            return result;
        }

        public async Task<List<DownloadTaskRecord>> GetUnfinishedTasksAsync()
        {
            var tasks = new List<DownloadTaskRecord>();
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            string sql = @"
                SELECT task_id, title, url, output_path, temp_dir, is_hls, status, headers_json
                FROM download_tasks
                WHERE status != 'COMPLETED';";

            using var cmd = new SqliteCommand(sql, conn);
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tasks.Add(new DownloadTaskRecord
                {
                    TaskId = reader.GetString(0),
                    Title = reader.GetString(1),
                    Url = reader.GetString(2),
                    OutputPath = reader.GetString(3),
                    TempDir = reader.GetString(4),
                    IsHls = reader.GetInt32(5) == 1,
                    Status = Enum.Parse<DownloadStatus>(reader.GetString(6)),
                    Headers = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(7)) ?? new()
                });
            }
            return tasks;
        }

        public async Task<AppThemeMode> GetThemeModeAsync()
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            using (var ensureCmd = new SqliteCommand(@"
                CREATE TABLE IF NOT EXISTS app_settings (
                    setting_key TEXT PRIMARY KEY,
                    setting_value TEXT NOT NULL,
                    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
                );", conn))
            {
                await ensureCmd.ExecuteNonQueryAsync();
            }

            using var cmd = new SqliteCommand(
                "SELECT setting_value FROM app_settings WHERE setting_key = 'ThemeMode' LIMIT 1;",
                conn);
            object? raw = await cmd.ExecuteScalarAsync();
            if (raw is string str && Enum.TryParse<AppThemeMode>(str, ignoreCase: true, out var parsed))
                return parsed;

            return AppThemeMode.DarkLiquidGlass;
        }

        public AppThemeMode GetThemeModeSync()
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using (var ensureCmd = new SqliteCommand(@"
                CREATE TABLE IF NOT EXISTS app_settings (
                    setting_key TEXT PRIMARY KEY,
                    setting_value TEXT NOT NULL,
                    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
                );", conn))
            {
                ensureCmd.ExecuteNonQuery();
            }

            using var cmd = new SqliteCommand(
                "SELECT setting_value FROM app_settings WHERE setting_key = 'ThemeMode' LIMIT 1;",
                conn);
            object? raw = cmd.ExecuteScalar();
            if (raw is string str && Enum.TryParse<AppThemeMode>(str, ignoreCase: true, out var parsed))
                return parsed;

            return AppThemeMode.DarkLiquidGlass;
        }

        public async Task SaveThemeModeAsync(AppThemeMode mode)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            const string sql = @"
                CREATE TABLE IF NOT EXISTS app_settings (
                    setting_key TEXT PRIMARY KEY,
                    setting_value TEXT NOT NULL,
                    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
                );
                INSERT OR REPLACE INTO app_settings (setting_key, setting_value, updated_at)
                VALUES ('ThemeMode', $val, CURRENT_TIMESTAMP);";

            using var cmd = new SqliteCommand(sql, conn);
            cmd.Parameters.AddWithValue("$val", mode.ToString());
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<string?> GetAppSettingAsync(string key)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            using (var ensureCmd = new SqliteCommand(@"
                CREATE TABLE IF NOT EXISTS app_settings (
                    setting_key TEXT PRIMARY KEY,
                    setting_value TEXT NOT NULL,
                    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
                );", conn))
            {
                await ensureCmd.ExecuteNonQueryAsync();
            }

            using var cmd = new SqliteCommand(
                "SELECT setting_value FROM app_settings WHERE setting_key = $key LIMIT 1;",
                conn);
            cmd.Parameters.AddWithValue("$key", key);
            return await cmd.ExecuteScalarAsync() as string;
        }

        public string? GetAppSettingSync(string key)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using (var ensureCmd = new SqliteCommand(@"
                CREATE TABLE IF NOT EXISTS app_settings (
                    setting_key TEXT PRIMARY KEY,
                    setting_value TEXT NOT NULL,
                    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
                );", conn))
            {
                ensureCmd.ExecuteNonQuery();
            }

            using var cmd = new SqliteCommand(
                "SELECT setting_value FROM app_settings WHERE setting_key = $key LIMIT 1;",
                conn);
            cmd.Parameters.AddWithValue("$key", key);
            return cmd.ExecuteScalar() as string;
        }

        public async Task SaveAppSettingAsync(string key, string jsonOrValue)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            const string sql = @"
                CREATE TABLE IF NOT EXISTS app_settings (
                    setting_key TEXT PRIMARY KEY,
                    setting_value TEXT NOT NULL,
                    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
                );
                INSERT OR REPLACE INTO app_settings (setting_key, setting_value, updated_at)
                VALUES ($key, $val, CURRENT_TIMESTAMP);";

            using var cmd = new SqliteCommand(sql, conn);
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$val", jsonOrValue);
            await cmd.ExecuteNonQueryAsync();
        }

        // ════════════════════════ MULTI-COMPARTMENT BOOKMARKS SQLITE STORAGE ════════════════════════

        public async Task<(List<BookmarkFolderRecord> Folders, List<BookmarkRowRecord> Items, long DefaultFolderId)> InitializeAndLoadBookmarksAsync(
            Func<string?, string> normalizeUrl)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            using (var schemaCmd = new SqliteCommand(@"
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS app_settings (
                    setting_key TEXT PRIMARY KEY,
                    setting_value TEXT NOT NULL,
                    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
                );

                CREATE TABLE IF NOT EXISTS BookmarkFolders (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL,
                    SortOrder INTEGER NOT NULL DEFAULT 0,
                    CreatedAt TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );

                CREATE TABLE IF NOT EXISTS Bookmarks (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title TEXT NOT NULL,
                    Url TEXT NOT NULL,
                    NormalizedUrl TEXT NOT NULL UNIQUE,
                    FolderId INTEGER NOT NULL,
                    SortOrder INTEGER NOT NULL DEFAULT 0,
                    CreatedAt TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    UpdatedAt TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    FOREIGN KEY (FolderId) REFERENCES BookmarkFolders(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_Bookmarks_FolderId_SortOrder
                ON Bookmarks(FolderId, SortOrder);", conn))
            {
                await schemaCmd.ExecuteNonQueryAsync();
            }

            long defaultFolderId;
            using (var tx = (SqliteTransaction)await conn.BeginTransactionAsync())
            {
                defaultFolderId = await EnsureDefaultBookmarkFolderInTxAsync(conn, tx);
                await MigrateLegacyBookmarkTablesInTxAsync(conn, tx, defaultFolderId, normalizeUrl);
                await SeedInitialBookmarksOnceInTxAsync(conn, tx, defaultFolderId, normalizeUrl);
                await tx.CommitAsync();
            }

            var folders = new List<BookmarkFolderRecord>();
            using (var fCmd = new SqliteCommand(
                "SELECT Id, Name, SortOrder, CreatedAt FROM BookmarkFolders ORDER BY SortOrder ASC, Id ASC;",
                conn))
            using (var reader = await fCmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    folders.Add(new BookmarkFolderRecord
                    {
                        Id = reader.GetInt64(0),
                        Name = reader.GetString(1),
                        SortOrder = reader.GetInt32(2),
                        CreatedAt = ParseSqliteUtc(reader.IsDBNull(3) ? null : reader.GetString(3))
                    });
                }
            }

            var items = new List<BookmarkRowRecord>();
            using (var bCmd = new SqliteCommand(
                "SELECT Id, Title, Url, NormalizedUrl, FolderId, SortOrder, CreatedAt, UpdatedAt FROM Bookmarks ORDER BY FolderId ASC, SortOrder ASC, Id ASC;",
                conn))
            using (var reader = await bCmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    items.Add(new BookmarkRowRecord
                    {
                        Id = reader.GetInt64(0),
                        Title = reader.GetString(1),
                        Url = reader.GetString(2),
                        NormalizedUrl = reader.GetString(3),
                        FolderId = reader.GetInt64(4),
                        SortOrder = reader.GetInt32(5),
                        CreatedAt = ParseSqliteUtc(reader.IsDBNull(6) ? null : reader.GetString(6)),
                        UpdatedAt = ParseSqliteUtc(reader.IsDBNull(7) ? null : reader.GetString(7))
                    });
                }
            }

            return (folders, items, defaultFolderId);
        }

        private static async Task<long> EnsureDefaultBookmarkFolderInTxAsync(SqliteConnection conn, SqliteTransaction tx)
        {
            using (var findCmd = new SqliteCommand(
                "SELECT Id FROM BookmarkFolders ORDER BY SortOrder ASC, Id ASC LIMIT 1;",
                conn, tx))
            {
                object? existing = await findCmd.ExecuteScalarAsync();
                if (existing is long id && id > 0)
                    return id;
            }

            using var insertCmd = new SqliteCommand(@"
                INSERT INTO BookmarkFolders (Name, SortOrder, CreatedAt)
                VALUES ($name, 0, CURRENT_TIMESTAMP);
                SELECT last_insert_rowid();", conn, tx);
            insertCmd.Parameters.AddWithValue("$name", DefaultBookmarkFolderName);
            object? inserted = await insertCmd.ExecuteScalarAsync();
            return inserted is long newId ? newId : Convert.ToInt64(inserted);
        }

        private static async Task MigrateLegacyBookmarkTablesInTxAsync(
            SqliteConnection conn,
            SqliteTransaction tx,
            long defaultFolderId,
            Func<string?, string> normalizeUrl)
        {
            // Inspect sqlite_master for any legacy flat bookmark table (e.g. saved_bookmarks or bookmark_shortcuts)
            var legacyTables = new List<string>();
            using (var tblCmd = new SqliteCommand(
                "SELECT name FROM sqlite_master WHERE type = 'table' AND lower(name) IN ('saved_bookmarks', 'bookmark_shortcuts', 'bookmarks_legacy');",
                conn, tx))
            using (var r = await tblCmd.ExecuteReaderAsync())
            {
                while (await r.ReadAsync())
                    legacyTables.Add(r.GetString(0));
            }

            foreach (string table in legacyTables)
            {
                try
                {
                    var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using (var pragmaCmd = new SqliteCommand($"PRAGMA table_info(\"{table.Replace("\"", "")}\");", conn, tx))
                    using (var cr = await pragmaCmd.ExecuteReaderAsync())
                    {
                        while (await cr.ReadAsync())
                            cols.Add(cr.GetString(1));
                    }

                    string? titleCol = cols.Contains("Title") ? "Title" : (cols.Contains("Name") ? "Name" : null);
                    string? urlCol = cols.Contains("Url") ? "Url" : null;
                    if (urlCol == null) continue;

                    string selectSql = titleCol != null
                        ? $"SELECT \"{titleCol}\", \"{urlCol}\" FROM \"{table.Replace("\"", "")}\";"
                        : $"SELECT '', \"{urlCol}\" FROM \"{table.Replace("\"", "")}\";";

                    var rows = new List<(string Title, string Url)>();
                    using (var readCmd = new SqliteCommand(selectSql, conn, tx))
                    using (var lr = await readCmd.ExecuteReaderAsync())
                    {
                        while (await lr.ReadAsync())
                        {
                            string t = lr.IsDBNull(0) ? string.Empty : lr.GetString(0);
                            string u = lr.IsDBNull(1) ? string.Empty : lr.GetString(1);
                            rows.Add((t, u));
                        }
                    }

                    int order = 0;
                    foreach (var (rawTitle, rawUrl) in rows)
                    {
                        string norm = normalizeUrl(rawUrl);
                        if (string.IsNullOrEmpty(norm)) continue;

                        using var ins = new SqliteCommand(@"
                            INSERT OR IGNORE INTO Bookmarks (Title, Url, NormalizedUrl, FolderId, SortOrder, CreatedAt, UpdatedAt)
                            VALUES ($title, $url, $norm, $fid, $ord, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);", conn, tx);
                        ins.Parameters.AddWithValue("$title", string.IsNullOrWhiteSpace(rawTitle) ? rawUrl.Trim() : rawTitle.Trim());
                        ins.Parameters.AddWithValue("$url", rawUrl.Trim());
                        ins.Parameters.AddWithValue("$norm", norm);
                        ins.Parameters.AddWithValue("$fid", defaultFolderId);
                        ins.Parameters.AddWithValue("$ord", order++);
                        await ins.ExecuteNonQueryAsync();
                    }
                }
                catch
                {
                    // Keep migration non-fatal if an unknown legacy table has incompatible columns
                }
            }
        }

        private static async Task SeedInitialBookmarksOnceInTxAsync(
            SqliteConnection conn,
            SqliteTransaction tx,
            long defaultFolderId,
            Func<string?, string> normalizeUrl)
        {
            using (var checkCmd = new SqliteCommand(
                "SELECT setting_value FROM app_settings WHERE setting_key = $key LIMIT 1;",
                conn, tx))
            {
                checkCmd.Parameters.AddWithValue("$key", BookmarksSeededSettingKey);
                object? val = await checkCmd.ExecuteScalarAsync();
                if (val is string s && s == "1")
                    return; // Already seeded previously — NEVER regenerate sample bookmarks if user deleted them!
            }

            long existingCount = 0;
            using (var countCmd = new SqliteCommand("SELECT COUNT(*) FROM Bookmarks;", conn, tx))
            {
                object? rawCount = await countCmd.ExecuteScalarAsync();
                existingCount = rawCount is long c ? c : Convert.ToInt64(rawCount ?? 0);
            }

            if (existingCount == 0)
            {
                var starterItems = new (string Title, string Url)[]
                {
                    ("Google", "https://www.google.com"),
                    ("YouTube", "https://www.youtube.com"),
                    ("PikPak Cloud", "https://mypikpak.com"),
                    ("Stream Test (HLS)", "https://bitmovin.com/demos/stream-test")
                };

                int sortOrder = 0;
                foreach (var (title, url) in starterItems)
                {
                    string norm = normalizeUrl(url);
                    if (string.IsNullOrEmpty(norm)) continue;

                    using var ins = new SqliteCommand(@"
                        INSERT OR IGNORE INTO Bookmarks (Title, Url, NormalizedUrl, FolderId, SortOrder, CreatedAt, UpdatedAt)
                        VALUES ($title, $url, $norm, $fid, $ord, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);", conn, tx);
                    ins.Parameters.AddWithValue("$title", title);
                    ins.Parameters.AddWithValue("$url", url);
                    ins.Parameters.AddWithValue("$norm", norm);
                    ins.Parameters.AddWithValue("$fid", defaultFolderId);
                    ins.Parameters.AddWithValue("$ord", sortOrder++);
                    await ins.ExecuteNonQueryAsync();
                }
            }

            using (var markCmd = new SqliteCommand(@"
                INSERT OR REPLACE INTO app_settings (setting_key, setting_value, updated_at)
                VALUES ($key, '1', CURRENT_TIMESTAMP);", conn, tx))
            {
                markCmd.Parameters.AddWithValue("$key", BookmarksSeededSettingKey);
                await markCmd.ExecuteNonQueryAsync();
            }
        }

        public async Task<BookmarkRowRecord> UpsertBookmarkRecordAsync(
            string title,
            string url,
            string normalizedUrl,
            long folderId)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            using (var fk = new SqliteCommand("PRAGMA foreign_keys = ON;", conn))
                await fk.ExecuteNonQueryAsync();

            using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

            long existingId = 0;
            using (var findCmd = new SqliteCommand(
                "SELECT Id FROM Bookmarks WHERE NormalizedUrl = $norm LIMIT 1;",
                conn, tx))
            {
                findCmd.Parameters.AddWithValue("$norm", normalizedUrl);
                object? found = await findCmd.ExecuteScalarAsync();
                if (found != null && found != DBNull.Value)
                    existingId = Convert.ToInt64(found);
            }

            long finalId;
            if (existingId > 0)
            {
                using var updCmd = new SqliteCommand(@"
                    UPDATE Bookmarks
                    SET Title = $title,
                        Url = $url,
                        FolderId = $fid,
                        UpdatedAt = CURRENT_TIMESTAMP
                    WHERE Id = $id;", conn, tx);
                updCmd.Parameters.AddWithValue("$title", title);
                updCmd.Parameters.AddWithValue("$url", url);
                updCmd.Parameters.AddWithValue("$fid", folderId);
                updCmd.Parameters.AddWithValue("$id", existingId);
                await updCmd.ExecuteNonQueryAsync();
                finalId = existingId;
            }
            else
            {
                int nextSort = 0;
                using (var sortCmd = new SqliteCommand(
                    "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Bookmarks WHERE FolderId = $fid;",
                    conn, tx))
                {
                    sortCmd.Parameters.AddWithValue("$fid", folderId);
                    object? rawSort = await sortCmd.ExecuteScalarAsync();
                    nextSort = Convert.ToInt32(rawSort ?? 0);
                }

                using var insCmd = new SqliteCommand(@"
                    INSERT INTO Bookmarks (Title, Url, NormalizedUrl, FolderId, SortOrder, CreatedAt, UpdatedAt)
                    VALUES ($title, $url, $norm, $fid, $ord, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);
                    SELECT last_insert_rowid();", conn, tx);
                insCmd.Parameters.AddWithValue("$title", title);
                insCmd.Parameters.AddWithValue("$url", url);
                insCmd.Parameters.AddWithValue("$norm", normalizedUrl);
                insCmd.Parameters.AddWithValue("$fid", folderId);
                insCmd.Parameters.AddWithValue("$ord", nextSort);
                object? inserted = await insCmd.ExecuteScalarAsync();
                finalId = Convert.ToInt64(inserted);
            }

            BookmarkRowRecord? row = null;
            using (var readCmd = new SqliteCommand(
                "SELECT Id, Title, Url, NormalizedUrl, FolderId, SortOrder, CreatedAt, UpdatedAt FROM Bookmarks WHERE Id = $id LIMIT 1;",
                conn, tx))
            {
                readCmd.Parameters.AddWithValue("$id", finalId);
                using var r = await readCmd.ExecuteReaderAsync();
                if (await r.ReadAsync())
                {
                    row = new BookmarkRowRecord
                    {
                        Id = r.GetInt64(0),
                        Title = r.GetString(1),
                        Url = r.GetString(2),
                        NormalizedUrl = r.GetString(3),
                        FolderId = r.GetInt64(4),
                        SortOrder = r.GetInt32(5),
                        CreatedAt = ParseSqliteUtc(r.IsDBNull(6) ? null : r.GetString(6)),
                        UpdatedAt = ParseSqliteUtc(r.IsDBNull(7) ? null : r.GetString(7))
                    };
                }
            }

            await tx.CommitAsync();
            return row ?? new BookmarkRowRecord
            {
                Id = finalId,
                Title = title,
                Url = url,
                NormalizedUrl = normalizedUrl,
                FolderId = folderId
            };
        }

        public async Task<bool> UpdateBookmarkTitleRecordAsync(long bookmarkId, string newTitle)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            using var cmd = new SqliteCommand(@"
                UPDATE Bookmarks
                SET Title = $title, UpdatedAt = CURRENT_TIMESTAMP
                WHERE Id = $id;", conn);
            cmd.Parameters.AddWithValue("$title", newTitle);
            cmd.Parameters.AddWithValue("$id", bookmarkId);
            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task<bool> MoveBookmarkFolderRecordAsync(long bookmarkId, long targetFolderId)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            using (var fk = new SqliteCommand("PRAGMA foreign_keys = ON;", conn))
                await fk.ExecuteNonQueryAsync();

            using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

            int nextSort = 0;
            using (var sortCmd = new SqliteCommand(
                "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Bookmarks WHERE FolderId = $fid;",
                conn, tx))
            {
                sortCmd.Parameters.AddWithValue("$fid", targetFolderId);
                nextSort = Convert.ToInt32(await sortCmd.ExecuteScalarAsync() ?? 0);
            }

            using var updCmd = new SqliteCommand(@"
                UPDATE Bookmarks
                SET FolderId = $fid, SortOrder = $ord, UpdatedAt = CURRENT_TIMESTAMP
                WHERE Id = $id;", conn, tx);
            updCmd.Parameters.AddWithValue("$fid", targetFolderId);
            updCmd.Parameters.AddWithValue("$ord", nextSort);
            updCmd.Parameters.AddWithValue("$id", bookmarkId);
            int rows = await updCmd.ExecuteNonQueryAsync();

            await tx.CommitAsync();
            return rows > 0;
        }

        public async Task<bool> DeleteBookmarkByNormalizedUrlRecordAsync(string normalizedUrl)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            using var cmd = new SqliteCommand("DELETE FROM Bookmarks WHERE NormalizedUrl = $norm;", conn);
            cmd.Parameters.AddWithValue("$norm", normalizedUrl);
            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task<bool> DeleteBookmarkByIdRecordAsync(long bookmarkId)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            using var cmd = new SqliteCommand("DELETE FROM Bookmarks WHERE Id = $id;", conn);
            cmd.Parameters.AddWithValue("$id", bookmarkId);
            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task<BookmarkFolderRecord> InsertBookmarkFolderRecordAsync(string name)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

            int nextSort = 1;
            using (var sortCmd = new SqliteCommand(
                "SELECT COALESCE(MAX(SortOrder), 0) + 1 FROM BookmarkFolders;",
                conn, tx))
            {
                nextSort = Convert.ToInt32(await sortCmd.ExecuteScalarAsync() ?? 1);
            }

            using var insCmd = new SqliteCommand(@"
                INSERT INTO BookmarkFolders (Name, SortOrder, CreatedAt)
                VALUES ($name, $ord, CURRENT_TIMESTAMP);
                SELECT last_insert_rowid();", conn, tx);
            insCmd.Parameters.AddWithValue("$name", name);
            insCmd.Parameters.AddWithValue("$ord", nextSort);
            long newId = Convert.ToInt64(await insCmd.ExecuteScalarAsync());

            await tx.CommitAsync();
            return new BookmarkFolderRecord
            {
                Id = newId,
                Name = name,
                SortOrder = nextSort,
                CreatedAt = DateTime.UtcNow
            };
        }

        public async Task<bool> RenameBookmarkFolderRecordAsync(long folderId, string newName)
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            using var cmd = new SqliteCommand(
                "UPDATE BookmarkFolders SET Name = $name WHERE Id = $id;",
                conn);
            cmd.Parameters.AddWithValue("$name", newName);
            cmd.Parameters.AddWithValue("$id", folderId);
            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task<bool> DeleteBookmarkFolderRecordAsync(long folderId, long defaultFolderId, bool moveItemsToDefault)
        {
            if (folderId == defaultFolderId) return false;

            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            using (var fk = new SqliteCommand("PRAGMA foreign_keys = ON;", conn))
                await fk.ExecuteNonQueryAsync();

            using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

            if (moveItemsToDefault)
            {
                int baseSort = 0;
                using (var sortCmd = new SqliteCommand(
                    "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Bookmarks WHERE FolderId = $defFid;",
                    conn, tx))
                {
                    sortCmd.Parameters.AddWithValue("$defFid", defaultFolderId);
                    baseSort = Convert.ToInt32(await sortCmd.ExecuteScalarAsync() ?? 0);
                }

                using var moveCmd = new SqliteCommand(@"
                    UPDATE Bookmarks
                    SET FolderId = $defFid,
                        SortOrder = $baseSort + SortOrder,
                        UpdatedAt = CURRENT_TIMESTAMP
                    WHERE FolderId = $fid;", conn, tx);
                moveCmd.Parameters.AddWithValue("$defFid", defaultFolderId);
                moveCmd.Parameters.AddWithValue("$baseSort", baseSort);
                moveCmd.Parameters.AddWithValue("$fid", folderId);
                await moveCmd.ExecuteNonQueryAsync();
            }
            else
            {
                using var delItemsCmd = new SqliteCommand("DELETE FROM Bookmarks WHERE FolderId = $fid;", conn, tx);
                delItemsCmd.Parameters.AddWithValue("$fid", folderId);
                await delItemsCmd.ExecuteNonQueryAsync();
            }

            using var delFolderCmd = new SqliteCommand("DELETE FROM BookmarkFolders WHERE Id = $fid;", conn, tx);
            delFolderCmd.Parameters.AddWithValue("$fid", folderId);
            int affected = await delFolderCmd.ExecuteNonQueryAsync();

            await tx.CommitAsync();
            return affected > 0;
        }

        private static DateTime ParseSqliteUtc(string? raw)
        {
            if (!string.IsNullOrWhiteSpace(raw) &&
                DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var dt))
            {
                return dt;
            }
            return DateTime.UtcNow;
        }
    }
}