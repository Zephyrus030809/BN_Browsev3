#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LocalMediaBrowser.Core.Bookmarks;

namespace LocalMediaBrowser
{
    /// <summary>
    /// UI controller for Aurelius's "multi-compartment box" Bookmarks system:
    /// - Two-way Star button &amp; <c>Ctrl+D</c> synchronization across all tabs and windows.
    /// - Compact Apple Liquid Glass Star flyout (<c>BookmarkPopupRoot</c>) for editing Display Name,
    ///   switching destination Folder, creating a new Folder inline, or removing the bookmark.
    /// - Collapsible multi-folder compartment list in the Main Menu (<c>...</c>) with Left-click open,
    ///   Middle-click open in new tab, and hover quick-delete/unstar.
    /// - Full <c>Bookmark Manager</c> Liquid Glass overlay with folder CRUD, safe non-empty folder deletion prompt,
    ///   instant search, inline site rename, folder dropdown move, and 1-click Unstar.
    /// </summary>
    public partial class MainWindow
    {
        private BookmarkItem? _activePopupBookmark;
        private bool _suppressBookmarkPopupEvents;

        // Bookmark Manager state (-1 = "All Bookmarks", > 0 = specific FolderId)
        private long _bmSelectedFolderId = -1;
        private BookmarkFolder? _bmFolderBeingRenamed;

        private string CurrentBookmarkTargetUrl
        {
            get
            {
                var tab = ActiveTabItem;
                if (tab != null && IsNewTabUrl(tab.Url))
                    return tab.Url;

                var core = ActiveCore;
                if (core != null)
                {
                    try
                    {
                        if (!core.IsSuspended && !string.IsNullOrWhiteSpace(core.Source))
                            return core.Source;
                    }
                    catch { }
                }

                return tab?.Url ?? TxtUrl?.Text?.Trim() ?? string.Empty;
            }
        }

        private string CurrentBookmarkTargetTitle
        {
            get
            {
                var core = ActiveCore;
                if (core != null)
                {
                    try
                    {
                        if (!core.IsSuspended && !string.IsNullOrWhiteSpace(core.DocumentTitle))
                            return core.DocumentTitle.Trim();
                    }
                    catch { }
                }

                var tab = ActiveTabItem;
                if (tab != null && !string.IsNullOrWhiteSpace(tab.Title) && !IsNewTabUrl(tab.Url))
                    return tab.Title.Trim();

                return CurrentBookmarkTargetUrl;
            }
        }

        private void WireBookmarksSystemUI()
        {
            var mgr = BookmarkManager.Instance;
            MenuBookmarkFoldersControl.ItemsSource = mgr.Folders;
            CmbBookmarkPopupFolder.ItemsSource = mgr.Folders;
            LstBmFolders.ItemsSource = mgr.Folders;

            mgr.BookmarksChanged += OnGlobalBookmarksChanged;
        }

        private void UnwireBookmarksSystemUI()
        {
            BookmarkManager.Instance.BookmarksChanged -= OnGlobalBookmarksChanged;
        }

        /// <summary>
        /// Fires automatically whenever any bookmark or folder is added, edited, moved, or removed
        /// (including from another tab, another window, the Main Menu, or Bookmark Manager).
        /// </summary>
        private void OnGlobalBookmarksChanged()
        {
            UpdateBookmarkIconState(CurrentBookmarkTargetUrl);

            if (BookmarkManagerOverlay.Visibility == Visibility.Visible)
            {
                RefreshBookmarkManagerView();
            }
        }

        // ════════════════════════ STAR BUTTON & CTRL+D POPUP ════════════════════════

        private async void BtnBookmarkPage_Click(object sender, RoutedEventArgs e)
        {
            await OpenOrCreateBookmarkViaStarAsync();
        }

        private async Task OpenOrCreateBookmarkViaStarAsync()
        {
            if (_bookmarkSheet.IsOpen)
            {
                await CommitBookmarkPopupNameAndCloseAsync();
                return;
            }

            string targetUrl = CurrentBookmarkTargetUrl;
            if (!BookmarkManager.IsBookmarkableUrl(targetUrl))
            {
                UpdateBookmarkIconState(targetUrl);
                ShowIslandToast("Hãy mở một trang web trước khi lưu Dấu trang", 2400);
                return;
            }

            var mgr = BookmarkManager.Instance;
            if (!mgr.IsInitialized)
            {
                await mgr.InitializeAsync(_dbManager);
            }

            BookmarkItem? existing = mgr.FindByUrl(targetUrl);
            bool justCreated = false;

            if (existing == null)
            {
                var targetFolder = mgr.GetPreferredTargetFolder();
                existing = await mgr.AddOrUpdateAsync(
                    CurrentBookmarkTargetTitle,
                    targetUrl,
                    targetFolder?.Id);

                if (existing == null)
                {
                    ShowIslandToast("Không thể lưu Dấu trang lúc này", 2400);
                    return;
                }

                justCreated = true;
                UpdateBookmarkIconState(targetUrl, animate: true);
            }

            PopulateAndOpenBookmarkPopup(existing, justCreated);
        }

        private void PopulateAndOpenBookmarkPopup(BookmarkItem item, bool newlyAdded)
        {
            _suppressBookmarkPopupEvents = true;
            try
            {
                _activePopupBookmark = item;
                TxtBookmarkPopupHeading.Text = newlyAdded ? "BOOKMARK SAVED" : "EDIT BOOKMARK";
                TxtBookmarkPopupName.Text = item.DisplayTitle;

                BookmarkPopupNewFolderPanel.Visibility = Visibility.Collapsed;
                TxtBookmarkPopupNewFolder.Text = string.Empty;

                var folder = BookmarkManager.Instance.GetFolderById(item.FolderId)
                             ?? BookmarkManager.Instance.GetPreferredTargetFolder();
                CmbBookmarkPopupFolder.SelectedItem = folder;
            }
            finally
            {
                _suppressBookmarkPopupEvents = false;
            }

            _bookmarkSheet.Open();
        }

        private async Task CommitBookmarkPopupNameAndCloseAsync()
        {
            var item = _activePopupBookmark;
            if (item != null)
            {
                string editedName = TxtBookmarkPopupName.Text.Trim();
                if (!string.IsNullOrEmpty(editedName) && !string.Equals(editedName, item.Title, StringComparison.Ordinal))
                {
                    await BookmarkManager.Instance.RenameBookmarkAsync(item.Id, editedName);
                }
            }

            _bookmarkSheet.Close();
        }

        private async void BtnBookmarkPopupDone_Click(object sender, RoutedEventArgs e)
        {
            await CommitBookmarkPopupNameAndCloseAsync();
        }

        private async void TxtBookmarkPopupName_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await CommitBookmarkPopupNameAndCloseAsync();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _bookmarkSheet.Close();
            }
        }

        private async void CmbBookmarkPopupFolder_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressBookmarkPopupEvents) return;
            if (_activePopupBookmark == null || CmbBookmarkPopupFolder.SelectedItem is not BookmarkFolder folder)
                return;
            if (_activePopupBookmark.FolderId == folder.Id)
                return;

            await BookmarkManager.Instance.MoveToFolderAsync(_activePopupBookmark.Id, folder.Id);
        }

        private void BtnBookmarkPopupShowNewFolder_Click(object sender, RoutedEventArgs e)
        {
            bool show = BookmarkPopupNewFolderPanel.Visibility != Visibility.Visible;
            BookmarkPopupNewFolderPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
            {
                TxtBookmarkPopupNewFolder.Text = string.Empty;
                Dispatcher.BeginInvoke(() => TxtBookmarkPopupNewFolder.Focus(), DispatcherPriority.Input);
            }
        }

        private async void BtnBookmarkPopupCreateFolder_Click(object sender, RoutedEventArgs e)
        {
            await CreateFolderInlineFromStarPopupAsync();
        }

        private async void TxtBookmarkPopupNewFolder_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await CreateFolderInlineFromStarPopupAsync();
            }
        }

        private async Task CreateFolderInlineFromStarPopupAsync()
        {
            string folderName = TxtBookmarkPopupNewFolder.Text.Trim();
            if (string.IsNullOrEmpty(folderName)) return;

            var created = await BookmarkManager.Instance.CreateFolderAsync(folderName);
            if (created == null) return;

            BookmarkPopupNewFolderPanel.Visibility = Visibility.Collapsed;
            TxtBookmarkPopupNewFolder.Text = string.Empty;

            if (_activePopupBookmark != null)
            {
                await BookmarkManager.Instance.MoveToFolderAsync(_activePopupBookmark.Id, created.Id);
            }

            _suppressBookmarkPopupEvents = true;
            try
            {
                CmbBookmarkPopupFolder.SelectedItem = created;
            }
            finally
            {
                _suppressBookmarkPopupEvents = false;
            }
        }

        private async void BtnBookmarkPopupRemove_Click(object sender, RoutedEventArgs e)
        {
            var item = _activePopupBookmark;
            _activePopupBookmark = null;
            _bookmarkSheet.Close();

            bool removed = false;
            if (item != null)
                removed = await BookmarkManager.Instance.RemoveByIdAsync(item.Id);
            else
                removed = await BookmarkManager.Instance.RemoveByUrlAsync(CurrentBookmarkTargetUrl);

            if (removed)
            {
                _bookmarkScale.Impulse(-3.0, SpringParameters.Playful);
                UpdateBookmarkIconState(CurrentBookmarkTargetUrl);
                ShowIslandToast("Đã xoá khỏi Dấu trang", 2000);
            }
        }

        // ════════════════════════ MAIN MENU ("...") MULTI-COMPARTMENT BOX ════════════════════════

        private void BtnMenuFolderHeader_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is BookmarkFolder folder)
            {
                folder.IsExpanded = !folder.IsExpanded;
            }
        }

        private void MenuBookmarkItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not BookmarkItem item)
                return;

            _menuSheet.Close();
            NavigateToTarget(item.Url);
        }

        private void MenuBookmarkItem_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Middle)
                return;

            if (sender is FrameworkElement fe && fe.Tag is BookmarkItem item)
            {
                e.Handled = true;
                CreateNewTab(item.Url, switchToTab: false, openedFromPage: true);
                ShowIslandToast($"Đã mở \"{item.DisplayTitle}\" trong thẻ mới", 2000);
            }
        }

        private async void BtnMenuQuickUnstar_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is not FrameworkElement fe || fe.Tag is not BookmarkItem item)
                return;

            bool ok = await BookmarkManager.Instance.RemoveByIdAsync(item.Id);
            if (ok)
            {
                UpdateBookmarkIconState(CurrentBookmarkTargetUrl);
                ShowIslandToast($"Đã gỡ \"{item.DisplayTitle}\"", 1800);
            }
        }

        // ════════════════════════ FULL BOOKMARK MANAGER OVERLAY ════════════════════════

        private async void BtnOpenBookmarkManager_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();
            _bookmarkSheet.Close();

            if (!BookmarkManager.Instance.IsInitialized)
            {
                await BookmarkManager.Instance.InitializeAsync(_dbManager);
            }

            _bmFolderBeingRenamed = null;
            BmRenameFolderPanel.Visibility = Visibility.Collapsed;
            RefreshBookmarkManagerView();

            BookmarkManagerOverlay.Visibility = Visibility.Visible;
            BookmarkManagerOverlay.UpdateLayout();
            CaptureBookmarkManagerBackdrop();
        }

        private void CaptureBookmarkManagerBackdrop()
        {
            try
            {
                if (BookmarkManagerCard.ActualWidth <= 4 || BookmarkManagerCard.ActualHeight <= 4) return;
                Rect settled = BookmarkManagerCard.TransformToVisual(ContentRoot)
                    .TransformBounds(new Rect(0, 0, BookmarkManagerCard.ActualWidth, BookmarkManagerCard.ActualHeight));
                RequestSurfaceBackdropCapture(BookmarkManagerCard, settled);
            }
            catch { }
        }

        private void CloseBookmarkManagerOverlay()
        {
            BookmarkManagerCard.CancelPendingCapture();
            BookmarkManagerOverlay.Visibility = Visibility.Collapsed;
            BookmarkManagerCard.ReleaseCapturedBackdrop();
            _bmFolderBeingRenamed = null;
            BmRenameFolderPanel.Visibility = Visibility.Collapsed;
        }

        private void BtnCloseBookmarkManager_Click(object sender, RoutedEventArgs e) =>
            CloseBookmarkManagerOverlay();

        private void BookmarkManagerBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
            CloseBookmarkManagerOverlay();

        private void BookmarkManagerCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
            e.Handled = true;

        private void RefreshBookmarkManagerView()
        {
            var mgr = BookmarkManager.Instance;

            // Fall back to "All Bookmarks" if the selected folder was deleted
            if (_bmSelectedFolderId > 0 && !mgr.Folders.Any(f => f.Id == _bmSelectedFolderId))
            {
                _bmSelectedFolderId = -1;
            }

            int totalCount = 0;
            foreach (var f in mgr.Folders)
            {
                totalCount += f.Items.Count;
                f.IsManagerSelected = (_bmSelectedFolderId == f.Id);
            }

            TxtBmAllFoldersCount.Text = totalCount.ToString();
            TxtBmHeaderSubtitle.Text = $"{mgr.Folders.Count} folders • {totalCount} saved sites";

            BtnBmSelectAllFolders.SetResourceReference(
                Control.BackgroundProperty,
                _bmSelectedFolderId < 0 ? "PrimaryAccentSoftBgBrush" : "CardUnselectedBgBrush");

            BookmarkFolder? activeFolder = _bmSelectedFolderId > 0
                ? mgr.Folders.FirstOrDefault(f => f.Id == _bmSelectedFolderId)
                : null;

            TxtBmCurrentFolderHeading.Text = activeFolder != null
                ? $"{activeFolder.Name} ({activeFolder.Count})"
                : $"All Bookmarks ({totalCount})";

            IEnumerable<BookmarkItem> sourceItems = activeFolder != null
                ? activeFolder.Items
                : mgr.Folders.SelectMany(f => f.Items);

            string query = (TxtBmSearchInput?.Text ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(query))
            {
                sourceItems = sourceItems.Where(b =>
                    b.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    b.Url.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    b.FolderName.Contains(query, StringComparison.OrdinalIgnoreCase));
            }

            var filtered = sourceItems.ToList();
            LstBmSites.ItemsSource = filtered;
            TxtBmEmptyState.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            TxtBmEmptyState.Text = !string.IsNullOrEmpty(query)
                ? $"No bookmarks matching \"{query}\"."
                : "This folder has no saved bookmarks yet.";
        }

        private void BtnBmSelectAllFolders_Click(object sender, RoutedEventArgs e)
        {
            _bmSelectedFolderId = -1;
            RefreshBookmarkManagerView();
        }

        private void BtnBmSelectFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is BookmarkFolder folder)
            {
                _bmSelectedFolderId = folder.Id;
                RefreshBookmarkManagerView();
            }
        }

        private void TxtBmSearchInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (BookmarkManagerOverlay?.Visibility == Visibility.Visible)
                RefreshBookmarkManagerView();
        }

        private async void BtnBmCreateFolder_Click(object sender, RoutedEventArgs e)
        {
            await CreateFolderFromManagerAsync();
        }

        private async void TxtBmNewFolderInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await CreateFolderFromManagerAsync();
            }
        }

        private async Task CreateFolderFromManagerAsync()
        {
            string name = TxtBmNewFolderInput.Text.Trim();
            if (string.IsNullOrEmpty(name)) return;

            var created = await BookmarkManager.Instance.CreateFolderAsync(name);
            if (created != null)
            {
                TxtBmNewFolderInput.Text = string.Empty;
                _bmSelectedFolderId = created.Id;
                RefreshBookmarkManagerView();
            }
        }

        private void BtnBmStartRenameFolder_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is not FrameworkElement fe || fe.Tag is not BookmarkFolder folder)
                return;

            _bmFolderBeingRenamed = folder;
            TxtBmRenameFolderInput.Text = folder.Name;
            BmRenameFolderPanel.Visibility = Visibility.Visible;
            Dispatcher.BeginInvoke(() =>
            {
                TxtBmRenameFolderInput.Focus();
                TxtBmRenameFolderInput.SelectAll();
            }, DispatcherPriority.Input);
        }

        private async void BtnBmConfirmRenameFolder_Click(object sender, RoutedEventArgs e)
        {
            await CommitFolderRenameInManagerAsync();
        }

        private void BtnBmCancelRenameFolder_Click(object sender, RoutedEventArgs e)
        {
            _bmFolderBeingRenamed = null;
            BmRenameFolderPanel.Visibility = Visibility.Collapsed;
        }

        private async void TxtBmRenameFolderInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await CommitFolderRenameInManagerAsync();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _bmFolderBeingRenamed = null;
                BmRenameFolderPanel.Visibility = Visibility.Collapsed;
            }
        }

        private async Task CommitFolderRenameInManagerAsync()
        {
            var folder = _bmFolderBeingRenamed;
            string nextName = TxtBmRenameFolderInput.Text.Trim();
            _bmFolderBeingRenamed = null;
            BmRenameFolderPanel.Visibility = Visibility.Collapsed;

            if (folder == null || string.IsNullOrEmpty(nextName))
                return;

            await BookmarkManager.Instance.RenameFolderAsync(folder.Id, nextName);
        }

        private async void BtnBmDeleteFolder_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is not FrameworkElement fe || fe.Tag is not BookmarkFolder folder || folder.IsSystemDefault)
                return;

            bool moveItemsToDefault = true;

            if (folder.Items.Count > 0)
            {
                var defFolder = BookmarkManager.Instance.GetFolderById(BookmarkManager.Instance.DefaultFolderId);
                string defName = defFolder?.Name ?? DatabaseManager.DefaultBookmarkFolderName;

                MessageBoxResult choice = MessageBox.Show(
                    this,
                    $"Folder \"{folder.Name}\" still contains {folder.Items.Count} bookmark(s).\n\n" +
                    $"• Click YES to move those bookmarks into \"{defName}\" and delete the folder.\n" +
                    $"• Click NO to permanently delete the folder AND all bookmarks inside it.\n" +
                    $"• Click CANCEL to abort.",
                    "Delete Bookmark Folder — Aurelius",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);

                if (choice == MessageBoxResult.Cancel)
                    return;

                moveItemsToDefault = (choice == MessageBoxResult.Yes);
            }

            await BookmarkManager.Instance.DeleteFolderAsync(folder.Id, moveItemsToDefault);
        }

        private void BmSiteOpen_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not BookmarkItem item)
                return;

            CloseBookmarkManagerOverlay();
            NavigateToTarget(item.Url);
        }

        private void BmSiteOpen_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Middle)
                return;

            if (sender is FrameworkElement fe && fe.Tag is BookmarkItem item)
            {
                e.Handled = true;
                CreateNewTab(item.Url, switchToTab: false, openedFromPage: true);
                ShowIslandToast($"Đã mở \"{item.DisplayTitle}\" trong thẻ mới", 2000);
            }
        }

        private void BtnBmOpenNewTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is BookmarkItem item)
            {
                CreateNewTab(item.Url, switchToTab: false, openedFromPage: true);
                ShowIslandToast($"Đã mở \"{item.DisplayTitle}\" trong thẻ mới", 2000);
            }
        }

        private void BtnBmToggleInlineRename_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is BookmarkItem item)
            {
                item.IsEditingTitle = !item.IsEditingTitle;
            }
        }

        private async void BtnBmSaveInlineRename_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is BookmarkItem item)
            {
                await BookmarkManager.Instance.RenameBookmarkAsync(item.Id, item.DraftTitle);
            }
        }

        private void BtnBmCancelInlineRename_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is BookmarkItem item)
            {
                item.IsEditingTitle = false;
            }
        }

        private async void TxtBmInlineTitle_KeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.DataContext is not BookmarkItem item)
                return;

            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await BookmarkManager.Instance.RenameBookmarkAsync(item.Id, item.DraftTitle);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                item.IsEditingTitle = false;
            }
        }

        private async void CmbBmRowFolder_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is not ComboBox cmb || !cmb.IsLoaded)
                return;
            // Only act on genuine user dropdown interaction, never initial virtualization/template binding
            if (!cmb.IsDropDownOpen && !cmb.IsKeyboardFocusWithin)
                return;
            if (cmb.DataContext is not BookmarkItem item || cmb.SelectedItem is not BookmarkFolder targetFolder)
                return;
            if (item.FolderId == targetFolder.Id)
                return;

            await BookmarkManager.Instance.MoveToFolderAsync(item.Id, targetFolder.Id);
        }

        private async void BtnBmUnstarSite_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not BookmarkItem item)
                return;

            bool ok = await BookmarkManager.Instance.RemoveByIdAsync(item.Id);
            if (ok)
            {
                UpdateBookmarkIconState(CurrentBookmarkTargetUrl);
            }
        }
    }
}
