#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalMediaBrowser.Core.Adblock;
using LocalMediaBrowser.Core.Configuration;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;

namespace LocalMediaBrowser
{
    public partial class MainWindow
    {
        // ════════════════════════ EXTENSION MANAGER ════════════════════════

        private static string ExtensionsRoot => AureliusPaths.ExtensionsDir;

        private static string BundledExtensionsDir => Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "Tools", "Extensions");

        private static string ExtensionRegistryPath => Path.Combine(ExtensionsRoot, "registry.json");

        private static readonly HashSet<string> s_autoLoadedExtensionProfiles = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Tự động quét và nạp các tiện ích mở rộng Manifest V3 dạng giải nén nằm trong thư mục Tools/Extensions/
        /// (ví dụ: uBlock Origin Lite) vào Profile của WebView2 thông qua Profile.AddBrowserExtensionAsync().
        /// Chỉ chạy 1 lần cho mỗi Profile trong suốt vòng đời phiên làm việc.
        /// </summary>
        private async Task AutoLoadBundledExtensionsAsync(CoreWebView2 core)
        {
            if (!s_sharedExtensionsAvailable) return;

            string profileKey = GetProfileFilterKey(core);
            lock (s_autoLoadedExtensionProfiles)
            {
                if (!s_autoLoadedExtensionProfiles.Add(profileKey)) return;
            }

            try
            {
                if (!Directory.Exists(BundledExtensionsDir)) return;

                var manifestFiles = Directory.EnumerateFiles(BundledExtensionsDir, "manifest.json", SearchOption.AllDirectories)
                    .Where(p => !p.Contains(Path.DirectorySeparatorChar + "node_modules" + Path.DirectorySeparatorChar))
                    .ToList();

                if (manifestFiles.Count == 0) return;

                var profile = core.Profile;
                var installed = await profile.GetBrowserExtensionsAsync();
                var reg = LoadExtensionRegistry();
                var registeredDirs = new HashSet<string>(reg.Values, StringComparer.OrdinalIgnoreCase);
                bool registryChanged = false;

                foreach (var manifestPath in manifestFiles)
                {
                    string? extDir = Path.GetDirectoryName(manifestPath);
                    if (string.IsNullOrEmpty(extDir)) continue;

                    // Nếu thư mục này đã từng được đăng ký và vẫn còn trong danh sách tiện ích đã cài của Profile -> bỏ qua
                    bool alreadyLoaded = registeredDirs.Contains(extDir) &&
                                         installed.Any(i => reg.TryGetValue(i.Id, out var d) &&
                                                            string.Equals(d, extDir, StringComparison.OrdinalIgnoreCase));
                    if (alreadyLoaded) continue;

                    try
                    {
                        var added = await profile.AddBrowserExtensionAsync(extDir);
                        reg[added.Id] = extDir;
                        registryChanged = true;
                    }
                    catch { }
                }

                if (registryChanged)
                    SaveExtensionRegistry(reg);

                var finalInstalled = await profile.GetBrowserExtensionsAsync();
                FilterManager.Instance.NotifyInstalledProfileExtensions(
                    finalInstalled.Select(i => (i.Name, i.IsEnabled)));
            }
            catch { }
        }

        private async void BtnExtensions_Click(object sender, RoutedEventArgs e)
        {
            _menuSheet.Close();

            var env = await GetOrCreateSharedEnvironmentAsync();
            if (env == null)
            {
                MessageBox.Show("Trình duyệt chưa khởi tạo xong, hãy thử lại sau vài giây.",
                    "Tiện ích mở rộng", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!s_sharedExtensionsAvailable)
            {
                MessageBox.Show("WebView2 Runtime trên máy này chưa hỗ trợ tiện ích mở rộng.\nHãy cập nhật Microsoft Edge WebView2 Runtime rồi mở lại ứng dụng.",
                    "Tiện ích mở rộng", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Nếu toàn bộ các tab hiện tại đều là Thẻ Mới thuần XAML (chưa có WebView2 nào sống),
            // tạo một WebView2 tạm ẩn trên cùng CoreWebView2Environment để quản lý Profile rồi Dispose ngay khi đóng hộp thoại.
            WebView2CompositionControl? tempProfileView = null;
            try
            {
                CoreWebView2? core = ProfileCore;
                if (core == null)
                {
                    tempProfileView = new WebView2CompositionControl { Visibility = Visibility.Collapsed, Width = 1, Height = 1 };
                    WebViewsHost.Children.Add(tempProfileView);
                    await EnsureWebViewWithWindowProfileAsync(tempProfileView, env);
                    core = tempProfileView.CoreWebView2;
                }

                if (core == null) return;
                await AutoLoadBundledExtensionsAsync(core);
                await ShowExtensionManagerAsync(core.Profile, tempProfileView);
            }
            catch (Exception ex)
            {
                if (tempProfileView != null)
                {
                    WebViewsHost.Children.Remove(tempProfileView);
                    try { tempProfileView.Dispose(); } catch { }
                }
                MessageBox.Show($"Không mở được trình quản lý tiện ích: {ex.Message}",
                    "Tiện ích mở rộng", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task ShowExtensionManagerAsync(CoreWebView2Profile profile, WebView2CompositionControl? tempViewToDispose = null)
        {
            var win = new Window
            {
                Title = "Tiện ích mở rộng",
                Width = 620,
                Height = 480,
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            win.SetResourceReference(Control.BackgroundProperty, "WindowBaseBackgroundBrush");
            win.SetResourceReference(Control.ForegroundProperty, "GlassFg");

            if (tempViewToDispose != null)
            {
                win.Closed += (_, _) =>
                {
                    WebViewsHost.Children.Remove(tempViewToDispose);
                    try { tempViewToDispose.Dispose(); } catch { }
                };
            }

            var list = new ListBox
            {
                Margin = new Thickness(12),
                Background = Brushes.Transparent
            };
            list.SetResourceReference(Control.ForegroundProperty, "GlassFg");
            list.SetResourceReference(Control.BorderBrushProperty, "GlassEdge");

            var status = new TextBlock
            {
                Margin = new Thickness(14, 0, 14, 8),
                TextWrapping = TextWrapping.Wrap
            };
            status.SetResourceReference(TextBlock.ForegroundProperty, "GlassFgMuted");
            var buttons = new WrapPanel { Margin = new Thickness(12, 0, 12, 12) };

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(list, 0);
            Grid.SetRow(status, 1);
            Grid.SetRow(buttons, 2);
            grid.Children.Add(list);
            grid.Children.Add(status);
            grid.Children.Add(buttons);
            win.Content = grid;

            CoreWebView2BrowserExtension? Selected() =>
                (list.SelectedItem as ListBoxItem)?.Tag as CoreWebView2BrowserExtension;

            async Task RefreshAsync()
            {
                var items = await profile.GetBrowserExtensionsAsync();
                FilterManager.Instance.NotifyInstalledProfileExtensions(
                    items.Select(i => (i.Name, i.IsEnabled)));
                RefreshShieldSettingsPanelUI();
                _ = ApplyCosmeticShieldAsync();

                list.Items.Clear();
                foreach (var ext in items)
                {
                    list.Items.Add(new ListBoxItem
                    {
                        Content = $"{(ext.IsEnabled ? "●" : "○")}  {ext.Name}   [{ext.Id}]",
                        Tag = ext
                    });
                }
                if (list.Items.Count == 0)
                    status.Text = "Chưa có tiện ích nào. Hãy thêm thư mục đã giải nén hoặc tệp .crx / .zip.";
            }

            async Task InstallAsync(string path)
            {
                try
                {
                    status.Text = "Đang cài đặt...";
                    var ext = await InstallExtensionAsync(profile, path);
                    await RefreshAsync();
                    status.Text = $"✔ Đã cài: {ext.Name}. Hãy tải lại trang (F5) để tiện ích có hiệu lực.";
                    ShowIslandToast($"Đã cài: {ext.Name}");
                }
                catch (Exception ex)
                {
                    status.Text = $"✖ Không cài được: {ex.Message}";
                }
            }

            void AddButton(string text, RoutedEventHandler handler)
            {
                var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(12, 6, 12, 6) };
                b.Click += handler;
                buttons.Children.Add(b);
            }

            AddButton("➕ Thư mục", async (s, e) =>
            {
                var dlg = new OpenFolderDialog { Title = "Chọn thư mục tiện ích đã giải nén (chứa manifest.json)" };
                if (dlg.ShowDialog(win) == true) await InstallAsync(dlg.FolderName);
            });

            AddButton("📦 Tệp .crx/.zip", async (s, e) =>
            {
                var dlg = new OpenFileDialog { Filter = "Gói tiện ích (*.crx;*.zip)|*.crx;*.zip" };
                if (dlg.ShowDialog(win) == true) await InstallAsync(dlg.FileName);
            });

            AddButton("🔗 Mở giao diện", (s, e) =>
            {
                var ext = Selected();
                if (ext == null) { status.Text = "Hãy chọn một tiện ích trong danh sách."; return; }

                string? page = LoadExtensionRegistry().TryGetValue(ext.Id, out var dir) ? FindExtensionPage(dir) : null;
                if (page == null)
                {
                    status.Text = "Tiện ích này không khai báo trang popup/tùy chọn (hoặc không xác định được).";
                    return;
                }

                CreateNewTab($"chrome-extension://{ext.Id}/{page.TrimStart('/')}", switchToTab: true);
            });

            AddButton("⏻ Bật/Tắt", async (s, e) =>
            {
                var ext = Selected();
                if (ext == null) { status.Text = "Hãy chọn một tiện ích trong danh sách."; return; }
                try
                {
                    await ext.EnableAsync(!ext.IsEnabled);
                    await RefreshAsync();
                    status.Text = "Đã đổi trạng thái. Hãy tải lại trang (F5).";
                }
                catch (Exception ex) { status.Text = $"✖ Lỗi: {ex.Message}"; }
            });

            AddButton("🗑 Gỡ", async (s, e) =>
            {
                var ext = Selected();
                if (ext == null) { status.Text = "Hãy chọn một tiện ích trong danh sách."; return; }
                if (MessageBox.Show($"Gỡ tiện ích \"{ext.Name}\"?", "Xác nhận", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                try
                {
                    string id = ext.Id;
                    await ext.RemoveAsync();

                    var map = LoadExtensionRegistry();
                    if (map.Remove(id, out var dir))
                    {
                        SaveExtensionRegistry(map);
                        TryDeleteExtensionDir(dir);
                    }

                    await RefreshAsync();
                    status.Text = "Đã gỡ tiện ích.";
                }
                catch (Exception ex) { status.Text = $"✖ Lỗi: {ex.Message}"; }
            });

            AddButton("Đóng", (s, e) => win.Close());

            await RefreshAsync();
            win.Show();
        }

        private async Task<CoreWebView2BrowserExtension> InstallExtensionAsync(CoreWebView2Profile profile, string sourcePath)
        {
            Directory.CreateDirectory(ExtensionsRoot);
            string workDir = Path.Combine(ExtensionsRoot, Guid.NewGuid().ToString("N"));

            try
            {
                if (Directory.Exists(sourcePath)) CopyDirectory(sourcePath, workDir);
                else ExtractExtensionPackage(sourcePath, workDir);

                string? manifestPath = Directory.EnumerateFiles(workDir, "manifest.json", SearchOption.AllDirectories)
                    .Where(p => !p.Contains(Path.DirectorySeparatorChar + "node_modules" + Path.DirectorySeparatorChar))
                    .OrderBy(p => p.Length)
                    .FirstOrDefault();

                if (manifestPath == null)
                    throw new FileNotFoundException("Không tìm thấy manifest.json trong thư mục/tệp đã chọn.");

                string manifestDir = Path.GetDirectoryName(manifestPath)!;
                var ext = await profile.AddBrowserExtensionAsync(manifestDir);

                var map = LoadExtensionRegistry();
                map[ext.Id] = manifestDir;
                SaveExtensionRegistry(map);
                return ext;
            }
            catch
            {
                try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch { }
                throw;
            }
        }

        private static void CopyDirectory(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(src))
                File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);

            foreach (var d in Directory.GetDirectories(src))
            {
                string name = Path.GetFileName(d);
                if (name is ".git" or "node_modules") continue;
                CopyDirectory(d, Path.Combine(dst, name));
            }
        }

        private static void ExtractExtensionPackage(string file, string dst)
        {
            Directory.CreateDirectory(dst);
            byte[] data = File.ReadAllBytes(file);
            int zipStart = 0;

            if (data.Length > 16 && data[0] == 'C' && data[1] == 'r' && data[2] == '2' && data[3] == '4')
            {
                uint version = BitConverter.ToUInt32(data, 4);
                if (version == 3)
                    zipStart = 12 + (int)BitConverter.ToUInt32(data, 8);
                else if (version == 2)
                    zipStart = 16 + (int)BitConverter.ToUInt32(data, 8) + (int)BitConverter.ToUInt32(data, 12);
                else
                    throw new NotSupportedException($"Tệp CRX phiên bản {version} chưa được hỗ trợ.");
            }

            using var ms = new MemoryStream(data, zipStart, data.Length - zipStart);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            zip.ExtractToDirectory(dst);
        }

        private static string? FindExtensionPage(string manifestDir)
        {
            try
            {
                string json = File.ReadAllText(Path.Combine(manifestDir, "manifest.json"));
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                var root = doc.RootElement;

                foreach (var key in new[] { "action", "browser_action", "page_action" })
                {
                    if (root.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Object &&
                        a.TryGetProperty("default_popup", out var p) && p.ValueKind == JsonValueKind.String)
                        return p.GetString();
                }

                if (root.TryGetProperty("options_ui", out var o) && o.ValueKind == JsonValueKind.Object &&
                    o.TryGetProperty("page", out var op) && op.ValueKind == JsonValueKind.String)
                    return op.GetString();

                if (root.TryGetProperty("options_page", out var op2) && op2.ValueKind == JsonValueKind.String)
                    return op2.GetString();
            }
            catch { }
            return null;
        }

        private static Dictionary<string, string> LoadExtensionRegistry()
        {
            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ExtensionRegistryPath))
                       ?? new Dictionary<string, string>();
            }
            catch { return new Dictionary<string, string>(); }
        }

        private static void SaveExtensionRegistry(Dictionary<string, string> map)
        {
            try
            {
                Directory.CreateDirectory(ExtensionsRoot);
                File.WriteAllText(ExtensionRegistryPath, JsonSerializer.Serialize(map));
            }
            catch { }
        }

        private static void TryDeleteExtensionDir(string manifestDir)
        {
            try
            {
                string root = Path.GetFullPath(ExtensionsRoot).TrimEnd(Path.DirectorySeparatorChar);
                string d = Path.GetFullPath(manifestDir).TrimEnd(Path.DirectorySeparatorChar);
                if (!d.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;

                while (true)
                {
                    string? parent = Path.GetDirectoryName(d);
                    if (parent == null || string.Equals(parent, root, StringComparison.OrdinalIgnoreCase)) break;
                    d = parent;
                }
                Directory.Delete(d, true);
            }
            catch { }
        }

    }
}
