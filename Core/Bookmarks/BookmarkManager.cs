#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using LocalMediaBrowser.Core.Configuration;
using LocalMediaBrowser.Core.Diagnostics;

namespace LocalMediaBrowser.Core.Bookmarks
{
    /// <summary>
    /// Single source of truth for Aurelius's "multi-compartment box" Bookmarks architecture:
    /// - Loads <c>BookmarkFolders</c> and <c>Bookmarks</c> asynchronously from <c>%LOCALAPPDATA%\Aurelius\aurelius.db</c>.
    /// - Commits every mutation to SQLite via parameterized SQL BEFORE updating in-memory observable collections.
    /// - Maintains an O(1) concurrent lookup table keyed by <see cref="NormalizeUrl"/> so tab switches and
    ///   navigation checks never block the UI Thread.
    /// - Broadcasts <see cref="BookmarksChanged"/> across all open tabs and windows for instant two-way Star sync.
    /// </summary>
    public sealed class BookmarkManager
    {
        private static readonly Lazy<BookmarkManager> s_instance =
            new(() => new BookmarkManager(), LazyThreadSafetyMode.ExecutionAndPublication);

        public static BookmarkManager Instance => s_instance.Value;

        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly ConcurrentDictionary<string, BookmarkItem> _byNormalizedUrl = new(StringComparer.Ordinal);

        private DatabaseManager? _db;
        private bool _isInitialized;
        private long _defaultFolderId;
        private long _lastSelectedFolderId;

        private BookmarkManager() { }

        /// <summary>UI-bound collection of bookmark compartments/folders.</summary>
        public ObservableCollection<BookmarkFolder> Folders { get; } = new();

        public long DefaultFolderId => Interlocked.Read(ref _defaultFolderId);

        public long LastSelectedFolderId
        {
            get
            {
                long last = Interlocked.Read(ref _lastSelectedFolderId);
                return last > 0 ? last : DefaultFolderId;
            }
            set => Interlocked.Exchange(ref _lastSelectedFolderId, value);
        }

        public bool IsInitialized => Volatile.Read(ref _isInitialized);

        /// <summary>Raised on the WPF UI Dispatcher whenever any bookmark or folder changes.</summary>
        public event Action? BookmarksChanged;

        // ════════════════════════ URL NORMALIZATION (SHARED ACROSS ALL OPERATIONS) ════════════════════════

        /// <summary>
        /// Returns false for blank or internal pages (<c>aurelius://newtab</c>, <c>bn://newtab</c>, <c>about:blank</c>,
        /// <c>data:</c>, <c>javascript:</c>) so the Star button never lights up on empty internal tabs.
        /// </summary>
        public static bool IsBookmarkableUrl(string? rawUrl) =>
            !string.IsNullOrEmpty(NormalizeUrl(rawUrl));

        /// <summary>
        /// Canonicalizes a URL for duplicate-free bookmark matching:
        /// - Rejects blank / internal pages (<c>aurelius://newtab</c>, <c>bn://newtab</c>, <c>about:blank</c>).
        /// - Lowercases scheme and host, omits default ports (80/443).
        /// - Strips trailing <c>/</c> on the root path (and redundant trailing slashes on path-only URLs).
        /// - Removes <c>#fragment</c> anchors while preserving case-sensitive query strings verbatim.
        /// </summary>
        public static string NormalizeUrl(string? rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl))
                return string.Empty;

            string trimmed = rawUrl.Trim();

            if (AureliusPaths.IsNewTabUri(trimmed) ||
                AureliusPaths.TryNormalizeInternalUri(trimmed, out _) ||
                trimmed.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("edge:", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
                return string.Empty;

            string scheme = uri.Scheme.ToLowerInvariant();
            if (scheme is not ("http" or "https" or "file" or "ftp"))
                return string.Empty;

            if (scheme == "file")
            {
                return uri.AbsoluteUri.Split('#')[0];
            }

            string host = uri.Host.ToLowerInvariant();
            if (string.IsNullOrEmpty(host))
                return string.Empty;

            var sb = new StringBuilder(trimmed.Length);
            sb.Append(scheme).Append("://").Append(host);

            if (!uri.IsDefaultPort && uri.Port > 0)
            {
                sb.Append(':').Append(uri.Port);
            }

            // Strip trailing '/' on root path ("/" -> "") and normalize redundant trailing '/' on non-root paths
            string path = uri.AbsolutePath;
            if (string.IsNullOrEmpty(path) || path == "/")
            {
                path = string.Empty;
            }
            else if (path.Length > 1 && path.EndsWith('/'))
            {
                path = path.TrimEnd('/');
            }

            sb.Append(path);

            // Preserve important query parameters verbatim; omit #fragment
            if (!string.IsNullOrEmpty(uri.Query) && uri.Query != "?")
            {
                sb.Append(uri.Query);
            }

            return sb.ToString();
        }

        // ════════════════════════ INITIALIZATION & O(1) QUERIES ════════════════════════

        public async Task InitializeAsync(DatabaseManager db)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                _db = db;
                if (_isInitialized) return;

                var (folderRecords, itemRecords, defaultFid) =
                    await db.InitializeAndLoadBookmarksAsync(NormalizeUrl).ConfigureAwait(false);

                Interlocked.Exchange(ref _defaultFolderId, defaultFid);
                if (Interlocked.Read(ref _lastSelectedFolderId) <= 0)
                    Interlocked.Exchange(ref _lastSelectedFolderId, defaultFid);

                await RunOnUiAsync(() =>
                {
                    Folders.Clear();
                    _byNormalizedUrl.Clear();

                    var folderMap = new Dictionary<long, BookmarkFolder>(folderRecords.Count);
                    foreach (var fr in folderRecords)
                    {
                        var folder = new BookmarkFolder
                        {
                            Id = fr.Id,
                            Name = fr.Name,
                            SortOrder = fr.SortOrder,
                            IsSystemDefault = fr.Id == defaultFid,
                            CreatedAt = fr.CreatedAt,
                            IsExpanded = true
                        };
                        Folders.Add(folder);
                        folderMap[fr.Id] = folder;
                    }

                    foreach (var ir in itemRecords)
                    {
                        if (string.IsNullOrEmpty(ir.NormalizedUrl)) continue;

                        if (!folderMap.TryGetValue(ir.FolderId, out var targetFolder))
                        {
                            if (!folderMap.TryGetValue(defaultFid, out targetFolder) && Folders.Count > 0)
                                targetFolder = Folders[0];
                        }
                        if (targetFolder == null) continue;

                        var item = new BookmarkItem
                        {
                            Id = ir.Id,
                            Title = ir.Title,
                            Url = ir.Url,
                            NormalizedUrl = ir.NormalizedUrl,
                            FolderId = targetFolder.Id,
                            FolderName = targetFolder.Name,
                            SortOrder = ir.SortOrder,
                            CreatedAt = ir.CreatedAt,
                            UpdatedAt = ir.UpdatedAt
                        };

                        targetFolder.Items.Add(item);
                        _byNormalizedUrl[item.NormalizedUrl] = item;
                    }

                    Volatile.Write(ref _isInitialized, true);
                    BookmarksChanged?.Invoke();
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("BookmarkManager.InitializeAsync", ex);
            }
            finally
            {
                _gate.Release();
            }
        }

        public bool IsBookmarked(string? url)
        {
            string norm = NormalizeUrl(url);
            return !string.IsNullOrEmpty(norm) && _byNormalizedUrl.ContainsKey(norm);
        }

        public BookmarkItem? FindByUrl(string? url)
        {
            string norm = NormalizeUrl(url);
            if (string.IsNullOrEmpty(norm)) return null;
            return _byNormalizedUrl.TryGetValue(norm, out var item) ? item : null;
        }

        public BookmarkFolder? GetFolderById(long folderId) =>
            Folders.FirstOrDefault(f => f.Id == folderId);

        public BookmarkFolder? GetPreferredTargetFolder()
        {
            long preferredId = LastSelectedFolderId;
            return Folders.FirstOrDefault(f => f.Id == preferredId)
                   ?? Folders.FirstOrDefault(f => f.Id == DefaultFolderId)
                   ?? Folders.FirstOrDefault();
        }

        public int TotalBookmarkCount => _byNormalizedUrl.Count;

        // ════════════════════════ PARAMETERIZED SQLITE-FIRST MUTATIONS ════════════════════════

        public async Task<BookmarkItem?> AddOrUpdateAsync(string? title, string? url, long? folderId = null)
        {
            string norm = NormalizeUrl(url);
            if (string.IsNullOrEmpty(norm)) return null;

            string cleanUrl = url!.Trim();
            int hashIdx = cleanUrl.IndexOf('#');
            if (hashIdx > 0) cleanUrl = cleanUrl[..hashIdx];

            string cleanTitle = string.IsNullOrWhiteSpace(title) ? cleanUrl : title.Trim();

            await EnsureReadyAsync().ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_db == null) return null;

                long resolvedFolderId = ResolveValidFolderId(folderId);
                BookmarkRowRecord saved = await _db
                    .UpsertBookmarkRecordAsync(cleanTitle, cleanUrl, norm, resolvedFolderId)
                    .ConfigureAwait(false);

                LastSelectedFolderId = saved.FolderId;

                BookmarkItem? resultItem = null;
                await RunOnUiAsync(() =>
                {
                    var targetFolder = Folders.FirstOrDefault(f => f.Id == saved.FolderId)
                                       ?? Folders.FirstOrDefault();
                    if (targetFolder == null) return;

                    if (_byNormalizedUrl.TryGetValue(norm, out var existing))
                    {
                        if (existing.FolderId != targetFolder.Id)
                        {
                            var oldFolder = Folders.FirstOrDefault(f => f.Id == existing.FolderId);
                            oldFolder?.Items.Remove(existing);
                            existing.FolderId = targetFolder.Id;
                            existing.FolderName = targetFolder.Name;
                            targetFolder.Items.Add(existing);
                        }

                        existing.Id = saved.Id;
                        existing.Title = saved.Title;
                        existing.Url = saved.Url;
                        existing.UpdatedAt = saved.UpdatedAt;
                        resultItem = existing;
                    }
                    else
                    {
                        var created = new BookmarkItem
                        {
                            Id = saved.Id,
                            Title = saved.Title,
                            Url = saved.Url,
                            NormalizedUrl = saved.NormalizedUrl,
                            FolderId = targetFolder.Id,
                            FolderName = targetFolder.Name,
                            SortOrder = saved.SortOrder,
                            CreatedAt = saved.CreatedAt,
                            UpdatedAt = saved.UpdatedAt
                        };
                        targetFolder.Items.Add(created);
                        _byNormalizedUrl[norm] = created;
                        resultItem = created;
                    }

                    BookmarksChanged?.Invoke();
                }).ConfigureAwait(false);

                return resultItem;
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("BookmarkManager.AddOrUpdateAsync", ex, $"url={url}");
                return null;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<bool> RenameBookmarkAsync(long bookmarkId, string? newTitle)
        {
            string cleanTitle = (newTitle ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanTitle)) return false;

            await EnsureReadyAsync().ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_db == null) return false;
                bool ok = await _db.UpdateBookmarkTitleRecordAsync(bookmarkId, cleanTitle).ConfigureAwait(false);
                if (!ok) return false;

                await RunOnUiAsync(() =>
                {
                    var item = FindByIdOnUi(bookmarkId);
                    if (item != null)
                    {
                        item.Title = cleanTitle;
                        item.UpdatedAt = DateTime.UtcNow;
                        item.IsEditingTitle = false;
                    }
                    BookmarksChanged?.Invoke();
                }).ConfigureAwait(false);

                return true;
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("BookmarkManager.RenameBookmarkAsync", ex);
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<bool> RemoveByUrlAsync(string? url)
        {
            string norm = NormalizeUrl(url);
            if (string.IsNullOrEmpty(norm)) return false;

            await EnsureReadyAsync().ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_db == null) return false;
                bool deleted = await _db.DeleteBookmarkByNormalizedUrlRecordAsync(norm).ConfigureAwait(false);
                if (!deleted) return false;

                await RunOnUiAsync(() =>
                {
                    if (_byNormalizedUrl.TryRemove(norm, out var removed))
                    {
                        foreach (var folder in Folders)
                            folder.Items.Remove(removed);
                    }
                    BookmarksChanged?.Invoke();
                }).ConfigureAwait(false);

                return true;
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("BookmarkManager.RemoveByUrlAsync", ex, $"url={url}");
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<bool> RemoveByIdAsync(long bookmarkId)
        {
            await EnsureReadyAsync().ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_db == null) return false;
                bool deleted = await _db.DeleteBookmarkByIdRecordAsync(bookmarkId).ConfigureAwait(false);
                if (!deleted) return false;

                await RunOnUiAsync(() =>
                {
                    var item = FindByIdOnUi(bookmarkId);
                    if (item != null)
                    {
                        _byNormalizedUrl.TryRemove(item.NormalizedUrl, out _);
                        foreach (var folder in Folders)
                            folder.Items.Remove(item);
                    }
                    BookmarksChanged?.Invoke();
                }).ConfigureAwait(false);

                return true;
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("BookmarkManager.RemoveByIdAsync", ex);
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<bool> MoveToFolderAsync(long bookmarkId, long targetFolderId)
        {
            await EnsureReadyAsync().ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_db == null) return false;
                long validTargetId = ResolveValidFolderId(targetFolderId);
                bool moved = await _db.MoveBookmarkFolderRecordAsync(bookmarkId, validTargetId).ConfigureAwait(false);
                if (!moved) return false;

                LastSelectedFolderId = validTargetId;

                await RunOnUiAsync(() =>
                {
                    var item = FindByIdOnUi(bookmarkId);
                    var targetFolder = Folders.FirstOrDefault(f => f.Id == validTargetId);
                    if (item != null && targetFolder != null && item.FolderId != targetFolder.Id)
                    {
                        var oldFolder = Folders.FirstOrDefault(f => f.Id == item.FolderId);
                        oldFolder?.Items.Remove(item);
                        item.FolderId = targetFolder.Id;
                        item.FolderName = targetFolder.Name;
                        item.UpdatedAt = DateTime.UtcNow;
                        targetFolder.Items.Add(item);
                    }
                    BookmarksChanged?.Invoke();
                }).ConfigureAwait(false);

                return true;
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("BookmarkManager.MoveToFolderAsync", ex);
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<BookmarkFolder?> CreateFolderAsync(string? name)
        {
            string cleanName = (name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanName)) return null;

            await EnsureReadyAsync().ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_db == null) return null;

                // Return existing folder if user entered an identical folder name (case-insensitive)
                BookmarkFolder? duplicate = null;
                await RunOnUiAsync(() =>
                {
                    duplicate = Folders.FirstOrDefault(f => string.Equals(f.Name, cleanName, StringComparison.OrdinalIgnoreCase));
                }).ConfigureAwait(false);
                if (duplicate != null)
                {
                    LastSelectedFolderId = duplicate.Id;
                    return duplicate;
                }

                BookmarkFolderRecord rec = await _db.InsertBookmarkFolderRecordAsync(cleanName).ConfigureAwait(false);
                LastSelectedFolderId = rec.Id;

                BookmarkFolder? createdFolder = null;
                await RunOnUiAsync(() =>
                {
                    createdFolder = new BookmarkFolder
                    {
                        Id = rec.Id,
                        Name = rec.Name,
                        SortOrder = rec.SortOrder,
                        IsSystemDefault = false,
                        CreatedAt = rec.CreatedAt,
                        IsExpanded = true
                    };
                    Folders.Add(createdFolder);
                    BookmarksChanged?.Invoke();
                }).ConfigureAwait(false);

                return createdFolder;
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("BookmarkManager.CreateFolderAsync", ex);
                return null;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<bool> RenameFolderAsync(long folderId, string? newName)
        {
            string cleanName = (newName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanName)) return false;

            await EnsureReadyAsync().ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_db == null) return false;
                bool ok = await _db.RenameBookmarkFolderRecordAsync(folderId, cleanName).ConfigureAwait(false);
                if (!ok) return false;

                await RunOnUiAsync(() =>
                {
                    var folder = Folders.FirstOrDefault(f => f.Id == folderId);
                    if (folder != null)
                    {
                        folder.Name = cleanName;
                        foreach (var item in folder.Items)
                            item.FolderName = cleanName;
                    }
                    BookmarksChanged?.Invoke();
                }).ConfigureAwait(false);

                return true;
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("BookmarkManager.RenameFolderAsync", ex);
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<bool> DeleteFolderAsync(long folderId, bool moveItemsToDefault)
        {
            long defaultFid = DefaultFolderId;
            if (folderId == defaultFid) return false;

            await EnsureReadyAsync().ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_db == null) return false;
                bool ok = await _db.DeleteBookmarkFolderRecordAsync(folderId, defaultFid, moveItemsToDefault).ConfigureAwait(false);
                if (!ok) return false;

                if (LastSelectedFolderId == folderId)
                    LastSelectedFolderId = defaultFid;

                await RunOnUiAsync(() =>
                {
                    var folderToRemove = Folders.FirstOrDefault(f => f.Id == folderId);
                    var defaultFolder = Folders.FirstOrDefault(f => f.Id == defaultFid) ?? Folders.FirstOrDefault();

                    if (folderToRemove != null)
                    {
                        var itemsCopy = folderToRemove.Items.ToList();
                        folderToRemove.Items.Clear();

                        if (moveItemsToDefault && defaultFolder != null && !ReferenceEquals(defaultFolder, folderToRemove))
                        {
                            foreach (var item in itemsCopy)
                            {
                                item.FolderId = defaultFolder.Id;
                                item.FolderName = defaultFolder.Name;
                                defaultFolder.Items.Add(item);
                            }
                        }
                        else
                        {
                            foreach (var item in itemsCopy)
                                _byNormalizedUrl.TryRemove(item.NormalizedUrl, out _);
                        }

                        Folders.Remove(folderToRemove);
                    }

                    BookmarksChanged?.Invoke();
                }).ConfigureAwait(false);

                return true;
            }
            catch (Exception ex)
            {
                BrowserDiagnosticsLogger.LogError("BookmarkManager.DeleteFolderAsync", ex);
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }

        // ════════════════════════ INTERNAL HELPERS ════════════════════════

        private async Task EnsureReadyAsync()
        {
            if (_isInitialized) return;
            var db = _db ?? new DatabaseManager();
            await InitializeAsync(db).ConfigureAwait(false);
        }

        private long ResolveValidFolderId(long? requestedId)
        {
            long defId = DefaultFolderId;
            if (requestedId is not > 0)
                requestedId = LastSelectedFolderId;

            long candidate = requestedId.Value;
            bool exists = false;

            var disp = Application.Current?.Dispatcher;
            if (disp != null && disp.CheckAccess())
            {
                exists = Folders.Any(f => f.Id == candidate);
                if (!exists && Folders.Count > 0)
                    defId = Folders[0].Id;
            }
            else if (disp != null)
            {
                disp.Invoke(() =>
                {
                    exists = Folders.Any(f => f.Id == candidate);
                    if (!exists && Folders.Count > 0)
                        defId = Folders[0].Id;
                });
            }

            return exists ? candidate : defId;
        }

        private BookmarkItem? FindByIdOnUi(long bookmarkId)
        {
            foreach (var folder in Folders)
            {
                var found = folder.Items.FirstOrDefault(i => i.Id == bookmarkId);
                if (found != null) return found;
            }
            return null;
        }

        private static Task RunOnUiAsync(Action action)
        {
            var disp = Application.Current?.Dispatcher;
            if (disp == null || disp.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }
            return disp.InvokeAsync(action, DispatcherPriority.Normal).Task;
        }
    }
}
