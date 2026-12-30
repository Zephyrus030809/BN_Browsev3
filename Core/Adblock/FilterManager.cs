#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalMediaBrowser.Core.Configuration;

namespace LocalMediaBrowser.Core.Adblock
{
    /// <summary>
    /// Controls how Aurelius avoids duplicate filtering when an MV3 ad-blocking extension
    /// (such as uBlock Origin Lite) is enabled in <c>Tools/Extensions/</c> or the WebView2 profile.
    /// </summary>
    public enum Mv3ConflictMode
    {
        /// <summary>Show a warning badge in Shield settings while keeping native filtering active.</summary>
        WarnAndPreferNative = 0,

        /// <summary>Automatically switch to Extension Mode (yield network/cosmetic filtering to MV3 extension).</summary>
        AutoSwitchToExtension = 1,

        /// <summary>Keep both Native Rust and MV3 Extension running without warning suppression.</summary>
        RunBoth = 2
    }

    /// <summary>
    /// Persisted configuration for Aurelius's 6-Layer AdBlock Architecture.
    /// </summary>
    public sealed class AdblockLayerConfig
    {
        /// <summary>Layer 1: Default (EasyList, uBlock Origin Filters, Brave Specific).</summary>
        public bool DefaultEnabled { get; set; } = true;

        /// <summary>Layer 2: Privacy (EasyPrivacy, uBO Privacy, AdGuard URL Tracking / $removeparam).</summary>
        public bool PrivacyEnabled { get; set; } = true;

        /// <summary>Layer 3: First-Party (regional first-party rules &amp; YouTube endpoints).</summary>
        public bool FirstPartyEnabled { get; set; } = true;

        /// <summary>
        /// Layer 4: Unbreak &amp; SugarCoat — ALWAYS effectively enabled alongside Default to avoid breaking sites.
        /// </summary>
        public bool UnbreakEnabled { get; set; } = true;

        /// <summary>Layer 5a: Annoyances — Fanboy's Annoyances (independently toggleable).</summary>
        public bool FanboyAnnoyancesEnabled { get; set; } = true;

        /// <summary>Layer 5b: Annoyances — EasyList Cookie Notices (independently toggleable).</summary>
        public bool CookieAnnoyancesEnabled { get; set; } = false;

        /// <summary>Layer 6: Custom (ABPVN, hostsVN, gambling_blocklist.txt + user-added rules &amp; URLs).</summary>
        public bool CustomEnabled { get; set; } = true;

        /// <summary>User-added custom Adblock/uBO/Hosts rules (one per line).</summary>
        public string UserCustomRules { get; set; } = string.Empty;

        /// <summary>User-added remote filter list subscription URLs (one URL per line).</summary>
        public string CustomFilterUrls { get; set; } = string.Empty;

        /// <summary>Deduplication policy when an MV3 ad-blocking extension is active.</summary>
        public Mv3ConflictMode Mv3Mode { get; set; } = Mv3ConflictMode.WarnAndPreferNative;

        /// <summary>Layer 4 is forced ON whenever Layer 1 (Default) is enabled.</summary>
        public bool IsUnbreakEffective => DefaultEnabled || UnbreakEnabled;

        public AdblockLayerConfig Clone() => new()
        {
            DefaultEnabled = DefaultEnabled,
            PrivacyEnabled = PrivacyEnabled,
            FirstPartyEnabled = FirstPartyEnabled,
            UnbreakEnabled = IsUnbreakEffective,
            FanboyAnnoyancesEnabled = FanboyAnnoyancesEnabled,
            CookieAnnoyancesEnabled = CookieAnnoyancesEnabled,
            CustomEnabled = CustomEnabled,
            UserCustomRules = UserCustomRules ?? string.Empty,
            CustomFilterUrls = CustomFilterUrls ?? string.Empty,
            Mv3Mode = Mv3Mode
        };
    }

    public sealed class CompiledBlobManifest
    {
        public uint AbiVersion { get; set; } = NativeAdBlockInterop.ExpectedAbiVersion;
        public string ConfigFingerprintSha256 { get; set; } = string.Empty;
        public long BlobSizeBytes { get; set; }
        public string BlobSha256Hex { get; set; } = string.Empty;
        public int ApproxNetworkRules { get; set; }
        public int ApproxCosmeticRules { get; set; }
        public DateTime CompiledAtUtc { get; set; }
    }

    /// <summary>
    /// 6-Layer Filter Manager:
    /// - Organizes local &amp; subscribed filter lists across the 6 layers (Default, Privacy, First-Party,
    ///   Unbreak &amp; SugarCoat, Annoyances [Fanboy + Cookie], Custom [ABPVN, hostsVN, gambling_blocklist, user rules/URLs]).
    /// - Compiles enabled layers into <c>Filters/compiled/engine_v1.bnab</c>, verifies SHA-256 + byte size on load,
    ///   and performs atomic temp-file swap (<c>File.Move(..., overwrite: true)</c>) on updates.
    /// - Detects MV3 ad-blocking extensions in <c>Tools/Extensions/</c> or active WebView2 profiles to prevent duplicate filtering.
    /// </summary>
    public sealed class FilterManager
    {
        public const string DbSettingKey = "AdblockLayerConfigV1";
        private const string BlobFileName = "engine_v1.bnab";
        private const string ManifestFileName = "engine_v1.manifest.json";

        private static readonly Lazy<FilterManager> s_instance =
            new(() => new FilterManager(), LazyThreadSafetyMode.ExecutionAndPublication);

        public static FilterManager Instance => s_instance.Value;

        private static readonly HttpClient s_httpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        private static readonly string[] KnownAdblockExtensionKeywords =
        {
            "ublock", "ubol", "adguard", "adblock", "ghostery", "privacy badger"
        };

        private readonly SemaphoreSlim _compileGate = new(1, 1);
        private AdblockLayerConfig _config = new();
        private string _detectedMv3ExtensionName = string.Empty;
        private bool _hasActiveMv3Adblocker;
        private int _mv3DiskScanStarted;

        private FilterManager()
        {
            // Zero disk I/O in constructor so UI-thread access to FilterManager.Instance never stalls startup.
        }

        public void EnsureBundledMv3ExtensionsScanned()
        {
            if (Interlocked.Exchange(ref _mv3DiskScanStarted, 1) != 0) return;
            DetectBundledMv3ExtensionsOnDisk();
        }

        public AdblockLayerConfig CurrentConfig => Volatile.Read(ref _config);

        public bool HasActiveMv3Adblocker => Volatile.Read(ref _hasActiveMv3Adblocker);

        public string DetectedMv3ExtensionName => Volatile.Read(ref _detectedMv3ExtensionName);

        /// <summary>
        /// True when an MV3 adblocker extension is active AND the user selected <see cref="Mv3ConflictMode.AutoSwitchToExtension"/>,
        /// telling <see cref="AdBlockEngine"/> to yield network/cosmetic filtering so rules aren't evaluated twice.
        /// </summary>
        public bool ShouldYieldToMv3Extension =>
            HasActiveMv3Adblocker && CurrentConfig.Mv3Mode == Mv3ConflictMode.AutoSwitchToExtension;

        public string BundledFiltersDir => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Filters");

        public string UserFiltersDir => AureliusPaths.UserFiltersDir;

        public string CompiledCacheDir
        {
            get
            {
                string localCompiled = Path.Combine(BundledFiltersDir, "compiled");
                try
                {
                    Directory.CreateDirectory(localCompiled);
                    return localCompiled;
                }
                catch
                {
                    string fallback = Path.Combine(UserFiltersDir, "compiled");
                    Directory.CreateDirectory(fallback);
                    return fallback;
                }
            }
        }

        public async Task LoadPersistedConfigAsync(DatabaseManager? db)
        {
            if (db == null) return;
            try
            {
                string? json = await db.GetAppSettingAsync(DbSettingKey).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var loaded = JsonSerializer.Deserialize<AdblockLayerConfig>(json);
                    if (loaded != null)
                    {
                        loaded.UnbreakEnabled = loaded.IsUnbreakEffective;
                        Volatile.Write(ref _config, loaded);
                    }
                }
            }
            catch
            {
                // Keep safe defaults if DB setting is absent or malformed
            }
        }

        public void LoadPersistedConfig(DatabaseManager? db)
        {
            if (db == null) return;
            try
            {
                string? json = db.GetAppSettingSync(DbSettingKey);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var loaded = JsonSerializer.Deserialize<AdblockLayerConfig>(json);
                    if (loaded != null)
                    {
                        loaded.UnbreakEnabled = loaded.IsUnbreakEffective;
                        Volatile.Write(ref _config, loaded);
                    }
                }
            }
            catch
            {
                // Keep safe defaults if DB setting is absent or malformed
            }
        }

        public async Task SaveAndRebuildAsync(AdblockLayerConfig newConfig, DatabaseManager? db, bool fetchRemoteUrls = false)
        {
            var normalized = newConfig.Clone();
            normalized.UnbreakEnabled = normalized.IsUnbreakEffective;
            Volatile.Write(ref _config, normalized);

            if (db != null)
            {
                try
                {
                    string json = JsonSerializer.Serialize(normalized);
                    await db.SaveAppSettingAsync(DbSettingKey, json).ConfigureAwait(false);
                }
                catch { }
            }

            PersistUserCustomRulesFile(normalized.UserCustomRules);

            if (fetchRemoteUrls && !string.IsNullOrWhiteSpace(normalized.CustomFilterUrls))
            {
                await DownloadCustomSubscriptionUrlsAsync(normalized.CustomFilterUrls).ConfigureAwait(false);
            }

            await AdBlockEngine.Instance.ReloadFromFilterManagerAsync(forceRecompile: true).ConfigureAwait(false);
        }

        // ════════════════════════ MV3 EXTENSION DUPLICATE-FILTERING DETECTION ════════════════════════

        public void DetectBundledMv3ExtensionsOnDisk()
        {
            try
            {
                string extRoot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Tools", "Extensions");
                if (!Directory.Exists(extRoot)) return;

                foreach (string manifestPath in Directory.EnumerateFiles(extRoot, "manifest.json", SearchOption.AllDirectories))
                {
                    if (manifestPath.Contains(Path.DirectorySeparatorChar + "node_modules" + Path.DirectorySeparatorChar))
                        continue;

                    if (TryInspectManifestForAdblocker(manifestPath, out string extName))
                    {
                        Volatile.Write(ref _detectedMv3ExtensionName, extName);
                        Volatile.Write(ref _hasActiveMv3Adblocker, true);
                        return;
                    }
                }
            }
            catch { }
        }

        public void NotifyInstalledProfileExtensions(IEnumerable<(string Name, bool IsEnabled)> extensions)
        {
            try
            {
                foreach (var (name, isEnabled) in extensions)
                {
                    if (!isEnabled || string.IsNullOrWhiteSpace(name)) continue;
                    foreach (var kw in KnownAdblockExtensionKeywords)
                    {
                        if (name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                        {
                            Volatile.Write(ref _detectedMv3ExtensionName, name);
                            Volatile.Write(ref _hasActiveMv3Adblocker, true);
                            return;
                        }
                    }
                }

                // Re-check bundled Tools/Extensions folder before clearing
                Volatile.Write(ref _hasActiveMv3Adblocker, false);
                Volatile.Write(ref _detectedMv3ExtensionName, string.Empty);
                DetectBundledMv3ExtensionsOnDisk();
            }
            catch { }
        }

        private static bool TryInspectManifestForAdblocker(string manifestPath, out string detectedName)
        {
            detectedName = string.Empty;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                var root = doc.RootElement;
                string name = root.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? string.Empty) : string.Empty;

                bool hasDnrPermission = false;
                if (root.TryGetProperty("permissions", out var perms) && perms.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in perms.EnumerateArray())
                    {
                        string pv = p.GetString() ?? string.Empty;
                        if (pv.StartsWith("declarativeNetRequest", StringComparison.OrdinalIgnoreCase))
                        {
                            hasDnrPermission = true;
                            break;
                        }
                    }
                }

                bool matchesKeyword = KnownAdblockExtensionKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));
                if (hasDnrPermission || matchesKeyword)
                {
                    detectedName = string.IsNullOrWhiteSpace(name)
                        ? (Path.GetFileName(Path.GetDirectoryName(manifestPath)) ?? "MV3 Adblock Extension")
                        : name;
                    return true;
                }
            }
            catch { }
            return false;
        }

        // ════════════════════════ 6-LAYER SOURCE RESOLUTION ════════════════════════

        private sealed record LayerFileSpec(
            string FileName,
            NativeFilterListFormat Format,
            byte Permissions,
            bool IsGamblingList,
            bool AllowGlobalCosmeticFallback);

        private List<LayerFileSpec> GetEnabledFileSpecs(AdblockLayerConfig cfg)
        {
            var specs = new List<LayerFileSpec>(12);

            // 1. Default (EasyList + uBO Filters + Brave Specific)
            if (cfg.DefaultEnabled)
            {
                specs.Add(new LayerFileSpec("easylist.txt", NativeFilterListFormat.Standard, 0x00, false, false));
                specs.Add(new LayerFileSpec("ubo_filters_brave.txt", NativeFilterListFormat.Standard, 0xFF, false, false));
            }

            // 2. Privacy (EasyPrivacy, uBO Privacy, AdGuard URL Tracking / $removeparam)
            if (cfg.PrivacyEnabled)
            {
                specs.Add(new LayerFileSpec("privacy_tracking.txt", NativeFilterListFormat.Standard, 0xFF, false, false));
                specs.Add(new LayerFileSpec("easyprivacy.txt", NativeFilterListFormat.Standard, 0x00, false, false));
            }

            // 3. First-Party (regional first-party rules & YouTube)
            if (cfg.FirstPartyEnabled)
            {
                specs.Add(new LayerFileSpec("first_party_regional_yt.txt", NativeFilterListFormat.Standard, 0xFF, false, true));
            }

            // 4. Unbreak & SugarCoat (always enabled alongside Default)
            if (cfg.IsUnbreakEffective)
            {
                specs.Add(new LayerFileSpec("unbreak_sugarcoat.txt", NativeFilterListFormat.Standard, 0xFF, false, false));
            }

            // 5. Annoyances (Fanboy's Annoyances & EasyList Cookie — independently toggleable)
            if (cfg.FanboyAnnoyancesEnabled)
            {
                specs.Add(new LayerFileSpec("annoyances_fanboy.txt", NativeFilterListFormat.Standard, 0x00, false, true));
            }
            if (cfg.CookieAnnoyancesEnabled)
            {
                specs.Add(new LayerFileSpec("annoyances_cookie.txt", NativeFilterListFormat.Standard, 0x00, false, true));
            }

            // 6. Custom (ABPVN, hostsVN, gambling_blocklist.txt, user rules & downloaded remote lists)
            if (cfg.CustomEnabled)
            {
                specs.Add(new LayerFileSpec("abpvn.txt", NativeFilterListFormat.Standard, 0xFF, false, true));
                specs.Add(new LayerFileSpec("hostsvn.txt", NativeFilterListFormat.Hosts, 0x00, false, false));
                specs.Add(new LayerFileSpec("gambling_blocklist.txt", NativeFilterListFormat.Standard, 0xFF, true, true));
                specs.Add(new LayerFileSpec("user_custom_rules.txt", NativeFilterListFormat.Standard, 0xFF, false, true));

                foreach (string remoteFile in EnumerateDownloadedRemoteFiles())
                {
                    specs.Add(new LayerFileSpec(remoteFile, NativeFilterListFormat.Standard, 0x00, false, false));
                }
            }

            return specs;
        }

        private string? ResolveFilterFilePath(string fileName)
        {
            // Prefer user-updated copy in %LOCALAPPDATA%\Aurelius\Filters if newer/present, else bundled Filters\
            string userPath = Path.Combine(UserFiltersDir, fileName);
            if (File.Exists(userPath)) return userPath;

            string bundledPath = Path.Combine(BundledFiltersDir, fileName);
            if (File.Exists(bundledPath)) return bundledPath;

            return null;
        }

        private IEnumerable<string> EnumerateDownloadedRemoteFiles()
        {
            string remoteDir = Path.Combine(UserFiltersDir, "remote");
            if (!Directory.Exists(remoteDir)) yield break;

            foreach (string path in Directory.EnumerateFiles(remoteDir, "*.txt"))
            {
                yield return Path.Combine("remote", Path.GetFileName(path));
            }
        }

        /// <summary>
        /// Returns resolved file paths for the C# fallback engine so fallback respects the exact same 6-layer toggles!
        /// </summary>
        public IReadOnlyList<(string FilePath, bool IsGamblingList, bool AllowGlobalCosmetic)> GetEnabledFallbackFiles()
        {
            var cfg = CurrentConfig;
            var result = new List<(string, bool, bool)>();
            foreach (var spec in GetEnabledFileSpecs(cfg))
            {
                string? fullPath = ResolveFilterFilePath(spec.FileName);
                if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath))
                {
                    result.Add((fullPath, spec.IsGamblingList, spec.AllowGlobalCosmeticFallback));
                }
            }
            return result;
        }

        // ════════════════════════ BINARY BLOB CACHE, SHA-256 INTEGRITY & ATOMIC SWAP ════════════════════════

        public async Task<(SafeAdBlockEngineHandle? Handle, int NetworkRules, int CosmeticRules, bool LoadedFromCachedBlob)>
            LoadOrCompileNativeEngineAsync(bool forceRecompile = false)
        {
            if (!NativeAdBlockInterop.IsAvailable)
                return (null, 0, 0, false);

            await _compileGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var cfg = CurrentConfig;
                var specs = GetEnabledFileSpecs(cfg);
                string? extraResourcesJson = LoadOptionalUboResourcesJson();
                string fingerprint = ComputeConfigFingerprintSha256(cfg, specs, extraResourcesJson);

                string compiledDir = CompiledCacheDir;
                string blobPath = Path.Combine(compiledDir, BlobFileName);
                string manifestPath = Path.Combine(compiledDir, ManifestFileName);

                // 1. Fast path: verify manifest + SHA-256 + byte size and deserialize FlatBuffer blob directly (0 text parsing!)
                if (!forceRecompile &&
                    TryLoadVerifiedCachedBlob(blobPath, manifestPath, fingerprint, extraResourcesJson,
                        out var cachedHandle, out int cachedNet, out int cachedCos))
                {
                    return (cachedHandle, cachedNet, cachedCos, true);
                }

                // 2. Compile enabled 6-layer filter lists into binary blob and atomically swap into Filters/compiled/
                var compileEntries = new List<FilterListCompileEntry>(specs.Count + 1);
                foreach (var spec in specs)
                {
                    string? path = ResolveFilterFilePath(spec.FileName);
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;

                    try
                    {
                        string text = await File.ReadAllTextAsync(path, Encoding.UTF8).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            compileEntries.Add(new FilterListCompileEntry
                            {
                                Name = spec.FileName,
                                RulesText = text,
                                Format = spec.Format,
                                Permissions = spec.Permissions
                            });
                        }
                    }
                    catch { }
                }

                if (cfg.CustomEnabled && !string.IsNullOrWhiteSpace(cfg.UserCustomRules))
                {
                    compileEntries.Add(new FilterListCompileEntry
                    {
                        Name = "inline_user_rules",
                        RulesText = cfg.UserCustomRules,
                        Format = NativeFilterListFormat.Standard,
                        Permissions = 0xFF
                    });
                }

                if (compileEntries.Count == 0)
                {
                    compileEntries.Add(new FilterListCompileEntry
                    {
                        Name = "minimal_seed",
                        RulesText = "||doubleclick.net^\n",
                        Format = NativeFilterListFormat.Standard,
                        Permissions = 0
                    });
                }

                if (!NativeAdBlockInterop.TryCompileListsToBlob(compileEntries, extraResourcesJson, out byte[] blobBytes, out var stats))
                    return (null, 0, 0, false);

                // Verify the freshly compiled blob loads cleanly BEFORE touching the active file on disk
                var freshHandle = NativeAdBlockInterop.TryLoadEngineFromBlob(blobBytes, extraResourcesJson);
                if (freshHandle == null || freshHandle.IsInvalid)
                    return (null, 0, 0, false);

                AtomicWriteCompiledBlobAndManifest(
                    compiledDir,
                    blobPath,
                    manifestPath,
                    blobBytes,
                    fingerprint,
                    (int)stats.ApproxNetworkRules,
                    (int)stats.ApproxCosmeticRules);

                return (freshHandle, (int)stats.ApproxNetworkRules, (int)stats.ApproxCosmeticRules, false);
            }
            finally
            {
                _compileGate.Release();
            }
        }

        private static bool TryLoadVerifiedCachedBlob(
            string blobPath,
            string manifestPath,
            string expectedFingerprint,
            string? extraResourcesJson,
            out SafeAdBlockEngineHandle? handle,
            out int networkRules,
            out int cosmeticRules)
        {
            handle = null;
            networkRules = 0;
            cosmeticRules = 0;

            try
            {
                if (!File.Exists(manifestPath) || !File.Exists(blobPath))
                    return false;

                var manifest = JsonSerializer.Deserialize<CompiledBlobManifest>(File.ReadAllText(manifestPath, Encoding.UTF8));
                if (manifest == null ||
                    manifest.AbiVersion != NativeAdBlockInterop.ExpectedAbiVersion ||
                    manifest.BlobSizeBytes <= 32 ||
                    !string.Equals(manifest.ConfigFingerprintSha256, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var fi = new FileInfo(blobPath);
                if (fi.Length != manifest.BlobSizeBytes)
                    return false;

                byte[] blobBytes = File.ReadAllBytes(blobPath);
                if (blobBytes.LongLength != manifest.BlobSizeBytes)
                    return false;

                string actualSha256 = Convert.ToHexString(SHA256.HashData(blobBytes));
                if (!string.Equals(actualSha256, manifest.BlobSha256Hex, StringComparison.OrdinalIgnoreCase))
                    return false;

                var loaded = NativeAdBlockInterop.TryLoadEngineFromBlob(blobBytes, extraResourcesJson);
                if (loaded == null || loaded.IsInvalid)
                    return false;

                var (net, cos) = NativeAdBlockInterop.GetEngineRuleCounts(loaded);
                handle = loaded;
                networkRules = net > 0 ? net : manifest.ApproxNetworkRules;
                cosmeticRules = cos > 0 ? cos : manifest.ApproxCosmeticRules;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void AtomicWriteCompiledBlobAndManifest(
            string compiledDir,
            string finalBlobPath,
            string finalManifestPath,
            byte[] blobBytes,
            string fingerprint,
            int approxNet,
            int approxCos)
        {
            string tempToken = Guid.NewGuid().ToString("N");
            string tmpBlob = Path.Combine(compiledDir, $"{BlobFileName}.{tempToken}.tmp");
            string tmpManifest = Path.Combine(compiledDir, $"{ManifestFileName}.{tempToken}.tmp");

            try
            {
                Directory.CreateDirectory(compiledDir);

                string blobHash = Convert.ToHexString(SHA256.HashData(blobBytes));
                using (var fs = new FileStream(tmpBlob, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough))
                {
                    fs.Write(blobBytes, 0, blobBytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                var manifest = new CompiledBlobManifest
                {
                    AbiVersion = NativeAdBlockInterop.ExpectedAbiVersion,
                    ConfigFingerprintSha256 = fingerprint,
                    BlobSizeBytes = blobBytes.LongLength,
                    BlobSha256Hex = blobHash,
                    ApproxNetworkRules = approxNet,
                    ApproxCosmeticRules = approxCos,
                    CompiledAtUtc = DateTime.UtcNow
                };

                byte[] manifestJson = JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions { WriteIndented = true });
                using (var mfs = new FileStream(tmpManifest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    mfs.Write(manifestJson, 0, manifestJson.Length);
                    mfs.Flush(flushToDisk: true);
                }

                // Atomic swap on NTFS: replace binary blob first, then manifest
                File.Move(tmpBlob, finalBlobPath, overwrite: true);
                File.Move(tmpManifest, finalManifestPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpBlob)) File.Delete(tmpBlob); } catch { }
                try { if (File.Exists(tmpManifest)) File.Delete(tmpManifest); } catch { }
            }
        }

        private string ComputeConfigFingerprintSha256(
            AdblockLayerConfig cfg,
            IReadOnlyList<LayerFileSpec> specs,
            string? extraResourcesJson)
        {
            var sb = new StringBuilder(512);
            sb.Append("ABI=").Append(NativeAdBlockInterop.ExpectedAbiVersion).Append(';');
            sb.Append("L1=").Append(cfg.DefaultEnabled).Append(';');
            sb.Append("L2=").Append(cfg.PrivacyEnabled).Append(';');
            sb.Append("L3=").Append(cfg.FirstPartyEnabled).Append(';');
            sb.Append("L4=").Append(cfg.IsUnbreakEffective).Append(';');
            sb.Append("L5A=").Append(cfg.FanboyAnnoyancesEnabled).Append(';');
            sb.Append("L5B=").Append(cfg.CookieAnnoyancesEnabled).Append(';');
            sb.Append("L6=").Append(cfg.CustomEnabled).Append(';');

            foreach (var spec in specs)
            {
                string? path = ResolveFilterFilePath(spec.FileName);
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    sb.Append(spec.FileName).Append(':')
                      .Append(fi.Length.ToString(CultureInfo.InvariantCulture)).Append(':')
                      .Append(fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append(';');
                }
                else
                {
                    sb.Append(spec.FileName).Append(":missing;");
                }
            }

            if (!string.IsNullOrWhiteSpace(cfg.UserCustomRules))
            {
                sb.Append("INLINE=").Append(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cfg.UserCustomRules)))).Append(';');
            }

            if (!string.IsNullOrWhiteSpace(extraResourcesJson))
            {
                sb.Append("RES=").Append(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(extraResourcesJson)))).Append(';');
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        }

        private string? LoadOptionalUboResourcesJson()
        {
            try
            {
                foreach (string baseDir in new[] { UserFiltersDir, BundledFiltersDir })
                {
                    string jsonFile = Path.Combine(baseDir, "ubo_resources.json");
                    if (File.Exists(jsonFile))
                        return File.ReadAllText(jsonFile, Encoding.UTF8);

                    string warDir = Path.Combine(baseDir, "web_accessible_resources");
                    string mapFile = Path.Combine(baseDir, "redirect-resources.js");
                    if (Directory.Exists(warDir) && File.Exists(mapFile))
                    {
                        string? assembled = NativeAdBlockInterop.TryAssembleUboResourcesJson(warDir, mapFile);
                        if (!string.IsNullOrWhiteSpace(assembled))
                            return assembled;
                    }
                }
            }
            catch { }
            return null;
        }

        private void PersistUserCustomRulesFile(string? customRules)
        {
            try
            {
                Directory.CreateDirectory(UserFiltersDir);
                string targetPath = Path.Combine(UserFiltersDir, "user_custom_rules.txt");
                string tmpPath = targetPath + ".tmp";
                string content = "[Adblock Plus 2.0]\n! Title: Aurelius User Custom Rules\n" + (customRules ?? string.Empty).Trim() + "\n";
                File.WriteAllText(tmpPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmpPath, targetPath, overwrite: true);
            }
            catch { }
        }

        private async Task DownloadCustomSubscriptionUrlsAsync(string rawUrls)
        {
            string remoteDir = Path.Combine(UserFiltersDir, "remote");
            try { Directory.CreateDirectory(remoteDir); } catch { return; }

            var urls = rawUrls
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                            u.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToList();

            foreach (string url in urls)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.UserAgent.ParseAdd("Aurelius/4.0 (+adblock-rust)");
                    using var resp = await s_httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) continue;

                    string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(body) || body.Length > 24 * 1024 * 1024) continue;

                    string urlHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16].ToLowerInvariant();
                    string dest = Path.Combine(remoteDir, $"sub_{urlHash}.txt");
                    string tmp = dest + ".tmp";
                    await File.WriteAllTextAsync(tmp, body, new UTF8Encoding(false)).ConfigureAwait(false);
                    File.Move(tmp, dest, overwrite: true);
                }
                catch { }
            }
        }
    }
}
