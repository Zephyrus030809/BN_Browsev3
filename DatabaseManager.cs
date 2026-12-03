using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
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

    public class DatabaseManager
    {
        private readonly string _connectionString;

        public DatabaseManager()
        {
            string dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "local_downloads.db");
            _connectionString = $"Data Source={dbPath}";
        }

        public async Task InitializeAsync()
        {
            using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            string sql = @"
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
                );";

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
    }
}