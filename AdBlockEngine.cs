#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LocalMediaBrowser.Core.Adblock;
using Microsoft.Web.WebView2.Core;

namespace LocalMediaBrowser
{
    public enum NetworkBlockDecision : byte
    {
        Allow = 0,
        Block204 = 1,
        Block403 = 2
    }

    /// <summary>
    /// Stack-only evaluation struct returned by <see cref="AdBlockEngine.EvaluateNetworkRequestDetailed"/>.
    /// Allocates 0 managed heap objects on the common Allowed path to preserve 1% low FPS on the UI Thread.
    /// </summary>
    public readonly struct NetworkFilterEvaluation
    {
        public NetworkBlockDecision Decision { get; init; }
        public bool HasRedirect { get; init; }
        public string? RedirectMimeType { get; init; }
        public byte[]? RedirectBody { get; init; }
        public string? RewrittenUrl { get; init; }
    }

    /// <summary>
    /// Open-addressed Span hash table supporting O(1) domain &amp; parent-domain suffix lookups
    /// on <see cref="ReadOnlySpan{T}"/> with 0 string allocations and 0 Regex on the UI Thread.
    /// Used by the safe C# fallback engine when <c>Tools\bn_adblock.dll</c> is absent.
    /// </summary>
    public sealed class SpanDomainSuffixSet
    {
        public static readonly SpanDomainSuffixSet Empty = new(Array.Empty<string>());

        private struct Slot
        {
            public uint Hash;
            public int Next;
            public string Domain;
        }

        private readonly int[] _buckets;
        private readonly Slot[] _slots;
        private readonly int _mask;
        public int Count => _slots.Length;

        public SpanDomainSuffixSet(IEnumerable<string>? domains)
        {
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (domains != null)
            {
                foreach (var raw in domains)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string d = NormalizeDomainString(raw);
                    if (d.Length >= 3 && d.Contains('.'))
                        unique.Add(d);
                }
            }

            if (unique.Count == 0)
            {
                _buckets = Array.Empty<int>();
                _slots = Array.Empty<Slot>();
                _mask = 0;
                return;
            }

            int bucketCount = 1;
            int target = Math.Max(16, unique.Count * 2);
            while (bucketCount < target) bucketCount <<= 1;

            _buckets = new int[bucketCount];
            Array.Fill(_buckets, -1);
            _slots = new Slot[unique.Count];
            _mask = bucketCount - 1;

            int idx = 0;
            foreach (var domain in unique)
            {
                uint h = HashSpanIgnoreCase(domain.AsSpan());
                int b = (int)(h & (uint)_mask);
                _slots[idx] = new Slot
                {
                    Hash = h,
                    Domain = domain,
                    Next = _buckets[b]
                };
                _buckets[b] = idx;
                idx++;
            }
        }

        public bool ContainsExact(ReadOnlySpan<char> host)
        {
            if (_slots.Length == 0 || host.IsEmpty) return false;
            host = TrimHostDots(host);
            if (host.IsEmpty) return false;

            uint h = HashSpanIgnoreCase(host);
            int i = _buckets[(int)(h & (uint)_mask)];
            while (i >= 0)
            {
                ref readonly Slot slot = ref _slots[i];
                if (slot.Hash == h && host.Equals(slot.Domain.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
                i = slot.Next;
            }
            return false;
        }

        public bool MatchesDomainOrParent(ReadOnlySpan<char> host)
        {
            if (_slots.Length == 0 || host.IsEmpty) return false;
            ReadOnlySpan<char> current = TrimHostDots(host);

            while (!current.IsEmpty)
            {
                if (ContainsExact(current)) return true;

                int dot = current.IndexOf('.');
                if (dot < 0) break;
                current = current[(dot + 1)..];
                if (current.IndexOf('.') < 0) break;
            }

            return false;
        }

        private static ReadOnlySpan<char> TrimHostDots(ReadOnlySpan<char> host)
        {
            while (!host.IsEmpty && host[0] == '.') host = host[1..];
            while (!host.IsEmpty && host[^1] == '.') host = host[..^1];
            return host;
        }

        internal static string NormalizeDomainString(string raw)
        {
            ReadOnlySpan<char> s = raw.AsSpan().Trim();
            while (!s.IsEmpty && s[0] == '.') s = s[1..];
            while (!s.IsEmpty && s[^1] == '.') s = s[..^1];
            return s.IsEmpty ? string.Empty : s.ToString().ToLowerInvariant();
        }

        internal static uint HashSpanIgnoreCase(ReadOnlySpan<char> span)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < span.Length; i++)
            {
                uint c = span[i];
                if ((uint)(c - 'A') <= ('Z' - 'A')) c |= 0x20u;
                hash ^= c;
                hash *= 16777619u;
            }
            return hash;
        }
    }

    /// <summary>
    /// Hybrid Native <c>brave/adblock-rust</c> + Safe C# Fallback AdBlock Engine:
    /// - Primary Backend: Native <c>Tools\bn_adblock.dll</c> loaded in-place from FlatBuffers binary blob
    ///   (<c>Filters/compiled/engine_v1.bnab</c>) supporting full Adblock/uBO syntax, <c>$redirect</c> surrogates,
    ///   <c>$removeparam</c> URL stripping, <c>##+js(...)</c> scriptlets, and <c>#?#</c> procedural cosmetics.
    /// - Safe Fallback Backend: O(1) <see cref="SpanDomainSuffixSet"/> + domain-matched cosmetic CSS when the native DLL is absent.
    /// - Retains <see cref="YouTubeAdShieldScript"/> specifically for <c>*.youtube.com</c> JSON player pruning.
    /// </summary>
    public sealed class AdBlockEngine
    {
        private sealed class FilterSnapshot
        {
            public SpanDomainSuffixSet UnconditionalBlocked { get; init; } = SpanDomainSuffixSet.Empty;
            public SpanDomainSuffixSet ThirdPartyBlocked { get; init; } = SpanDomainSuffixSet.Empty;
            public SpanDomainSuffixSet GamblingAndPopups { get; init; } = SpanDomainSuffixSet.Empty;
            public SpanDomainSuffixSet ExceptionDomains { get; init; } = SpanDomainSuffixSet.Empty;
            public string GlobalCosmeticCss { get; init; } = string.Empty;
            public Dictionary<string, string[]> DomainCosmeticRules { get; init; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, HashSet<string>> DomainCosmeticExceptions { get; init; } = new(StringComparer.OrdinalIgnoreCase);
            public int TotalNetworkRules { get; init; }
            public int TotalCosmeticRules { get; init; }
        }

        private FilterSnapshot _snapshot;
        private SafeAdBlockEngineHandle? _nativeEngine;
        private int _nativeNetworkRules;
        private int _nativeCosmeticRules;
        private volatile bool _loadedFromBinaryBlob;

        private readonly ConcurrentDictionary<string, string> _domainScriptCache = new(StringComparer.OrdinalIgnoreCase);
        private int _loadingStarted;

        public bool IsNativeEngineLoaded
        {
            get
            {
                var h = Volatile.Read(ref _nativeEngine);
                return h != null && !h.IsClosed && !h.IsInvalid;
            }
        }

        public bool IsLoadedFromBinaryBlob => _loadedFromBinaryBlob;

        public int LoadedNetworkRulesCount =>
            IsNativeEngineLoaded ? Volatile.Read(ref _nativeNetworkRules) : Volatile.Read(ref _snapshot).TotalNetworkRules;

        public int LoadedCosmeticRulesCount =>
            IsNativeEngineLoaded ? Volatile.Read(ref _nativeCosmeticRules) : Volatile.Read(ref _snapshot).TotalCosmeticRules;

        public string BackendStatusSummary
        {
            get
            {
                if (FilterManager.Instance.ShouldYieldToMv3Extension)
                {
                    string ext = FilterManager.Instance.DetectedMv3ExtensionName;
                    return string.IsNullOrEmpty(ext)
                        ? "MV3 Extension Mode (Native Yielded)"
                        : $"MV3 Extension Mode ({ext})";
                }

                if (IsNativeEngineLoaded)
                {
                    return _loadedFromBinaryBlob
                        ? "Native adblock-rust • FlatBuffer Blob"
                        : "Native adblock-rust • Freshly Compiled Blob";
                }

                return "C# SpanDomainSuffixSet Fallback";
            }
        }

        public event Action? FiltersReloaded;

        // Pre-interned static request type tokens for 0-allocation FFI calls
        private const string ReqTypeDocument = "document";
        private const string ReqTypeSubdocument = "subdocument";
        private const string ReqTypeStylesheet = "stylesheet";
        private const string ReqTypeImage = "image";
        private const string ReqTypeMedia = "media";
        private const string ReqTypeFont = "font";
        private const string ReqTypeScript = "script";
        private const string ReqTypeXhr = "xmlhttprequest";
        private const string ReqTypeFetch = "fetch";
        private const string ReqTypeWebsocket = "websocket";
        private const string ReqTypePing = "ping";
        private const string ReqTypePopup = "popup";
        private const string ReqTypeOther = "other";

        private static readonly string[] FastAdPathTokens =
        {
            "/pagead/", "/adsid/", "/adserver", "/banner_ad", "popunder",
            "/vast.xml", "/vmap.xml", "/ad_break", "/prebid",
            "analytics.google.com/g/collect", "/qc/banner", "/ads/popup_"
        };

        private static readonly string[] GamblingHostTokens =
        {
            "8xbet", "kubet", "jun88", "hi88", "new88", "789bet", "f8bet", "shbet",
            "mb66", "go88", "sunwin", "rikvip", "hitclub", "b52club", "iwin68",
            "188bet", "fun88", "fb88", "dafabet", "1xbet", "22bet", "melbet",
            "bong88", "sv388", "ae888", "qh88", "ee88", "tk88", "mu88", "s666",
            "thabet", "king88", "hello88", "kuwin", "789club", "popads", "popcash",
            "exoclick", "adsterra", "propellerads", "clickadu", "trafficjunky", "hilltopads"
        };

        private static readonly string[] RedirectPopupQueryTokens =
        {
            "popunder=", "clickid=", "adzone=", "zoneid=", "aff_id=", "subid=",
            "/out.php?", "/go.php?", "/redirect.php?", "/click.php?id="
        };

        private static readonly string[] LegitimateAuthPopupSuffixes =
        {
            "accounts.google.com", "accounts.youtube.com", "oauth2.googleapis.com",
            "apis.google.com", "content.googleapis.com",
            "login.microsoftonline.com", "login.live.com", "account.live.com",
            "appleid.apple.com", "github.com", "api.x.com", "x.com",
            "api.twitter.com", "twitter.com", "facebook.com", "discord.com",
            "id.zalo.me", "oauth.zaloapp.com", "auth0.com", "clerk.accounts.dev", "okta.com"
        };

        private static readonly string[] DedicatedAuthHostSuffixes =
        {
            "accounts.google.com",
            "accounts.youtube.com",
            "oauth2.googleapis.com",
            "appleid.apple.com",
            "login.microsoftonline.com",
            "login.live.com",
            "account.live.com",
            "id.zalo.me",
            "oauth.zaloapp.com",
            "auth0.com",
            "clerk.accounts.dev",
            "okta.com"
        };

        /// <summary>
        /// Zero-allocation check for common OAuth / SSO authentication endpoints
        /// (<c>accounts.google.com</c>, <c>accounts.youtube.com</c>, <c>oauth2.googleapis.com</c>,
        /// <c>appleid.apple.com</c>, <c>login.microsoftonline.com</c>, <c>github.com/login</c>,
        /// <c>api.x.com/oauth</c>, etc.) that must bypass adblocking, pop-up blocking, URL rewriting,
        /// and Referer / User-Agent overrides.
        /// </summary>
        public static bool IsAuthenticationOrOAuthUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!TryExtractHostAndPath(url.AsSpan(), out ReadOnlySpan<char> host, out ReadOnlySpan<char> pathAndQuery))
                return false;

            return IsAuthenticationHostOrPath(host, pathAndQuery);
        }

        private static bool IsAuthenticationHostOrPath(ReadOnlySpan<char> host, ReadOnlySpan<char> pathAndQuery)
        {
            for (int i = 0; i < DedicatedAuthHostSuffixes.Length; i++)
            {
                if (HostMatchesSuffix(host, DedicatedAuthHostSuffixes[i].AsSpan()))
                    return true;
            }

            // Google Identity Services & OAuth iframe bridges
            if (HostMatchesSuffix(host, "apis.google.com".AsSpan()) &&
                (pathAndQuery.StartsWith("/_/scs/apps-static/".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 pathAndQuery.IndexOf("oauth".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                 pathAndQuery.IndexOf("gsi".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }

            // github.com/login & github.com/sessions
            if (HostMatchesSuffix(host, "github.com".AsSpan()) &&
                (pathAndQuery.StartsWith("/login".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 pathAndQuery.StartsWith("/sessions".AsSpan(), StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            // api.x.com/oauth, x.com/i/flow/login, x.com/i/oauth2, api.twitter.com/oauth
            if ((HostMatchesSuffix(host, "api.x.com".AsSpan()) || HostMatchesSuffix(host, "api.twitter.com".AsSpan())) &&
                pathAndQuery.StartsWith("/oauth".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if ((HostMatchesSuffix(host, "x.com".AsSpan()) || HostMatchesSuffix(host, "twitter.com".AsSpan())) &&
                (pathAndQuery.StartsWith("/i/flow/login".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 pathAndQuery.StartsWith("/i/oauth".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 pathAndQuery.StartsWith("/oauth".AsSpan(), StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            // Facebook & Discord OAuth dialogs
            if (HostMatchesSuffix(host, "facebook.com".AsSpan()) &&
                pathAndQuery.IndexOf("/dialog/oauth".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (HostMatchesSuffix(host, "discord.com".AsSpan()) &&
                pathAndQuery.StartsWith("/oauth2".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static bool HostMatchesSuffix(ReadOnlySpan<char> host, ReadOnlySpan<char> suffix) =>
            host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
            (host.Length > suffix.Length &&
             host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
             host[host.Length - suffix.Length - 1] == '.');

        private static readonly string[] SeedAdDomains =
        {
            "doubleclick.net", "googlesyndication.com", "googleadservices.com", "adservice.google.com",
            "googletagservices.com", "adnxs.com", "taboola.com", "outbrain.com", "popads.net", "popcash.net",
            "criteo.com", "criteo.net", "adsrvr.org", "pubmatic.com", "rubiconproject.com", "openx.net",
            "mgid.com", "exoclick.com", "propellerads.com", "adsterra.com", "trafficjunky.net",
            "scorecardresearch.com", "zedo.com", "mc.yandex.ru", "hotjar.com", "clarity.ms",
            "google-analytics.com", "amazon-adsystem.com", "adform.net", "smartadserver.com",
            "casalemedia.com", "indexww.com", "moatads.com", "2mdn.net", "advertising.com",
            "bidswitch.net", "teads.tv", "sharethrough.com", "sovrn.com", "quantserve.com",
            "revcontent.com", "adskeeper.com", "yieldmo.com", "33across.com", "tapad.com",
            "adsafeprotected.com", "serving-sys.com", "everesttech.net", "demdex.net", "bluekai.com",
            "admicro.vn", "adtima.vn", "eclick.vn", "adsplay.net", "ambientplatform.vn",
            "ants.vn", "novanet.vn", "cleverads.vn", "urekamedia.com", "yomedia.vn", "blueserving.com"
        };

        private static readonly string[] SeedGamblingDomains =
        {
            "8xbet.com", "kubet.com", "jun88.com", "hi88.com", "new88.com", "789bet.com",
            "f8bet.com", "shbet.com", "mb66.com", "ok9.com", "go88.com", "sunwin.com",
            "rikvip.com", "hitclub.win", "b52club.win", "bet88.com", "188bet.com", "w88.com",
            "fun88.com", "fb88.com", "vn88.com", "dafabet.com", "1xbet.com", "bong88.com",
            "sv388.com", "ae888.com", "qh88.com", "ee88.com", "tk88.com", "mu88.com", "s666.com",
            "popads.net", "popcash.net", "propellerads.com", "adsterra.com", "exoclick.com",
            "clickadu.com", "hilltopads.net", "monetag.com", "onclickads.net", "onclkds.com"
        };

        private static readonly string[] BuiltinVietnameseCosmeticSelectors =
        {
            "ins.adsbygoogle", ".adsbygoogle", "[id^='google_ads_']", "[id^='div-gpt-ad']", "[id^='ad-slot']",
            "iframe[id^='google_ads_iframe']", "iframe[src*='doubleclick.net']", "iframe[src*='googlesyndication.com']",
            "iframe[src*='admicro.vn']", "iframe[src*='adtima.vn']", "iframe[src*='eclick.vn']",
            "[class*='ad-banner']", "[class~='adbanner']", "[class~='ad-slot']", ".ad-container", ".adsbox",
            "#catfish", ".catfish", ".catfish-banner", "#mobileCatfish", "#float_bottom_ads", ".float-ck",
            "[id^='bn_bottom_fixed_']", "#_AM_POPUP_FRAME", ".aanetwork-ads-box", ".quangcao", ".banner-quangcao",
            "#divAdLeft", "#divAdRight", ".ads-floating", ".sticky-ads-bottom", "#sticky-ad",
            "[id^='taboola-']", "[id^='outbrain']", ".OUTBRAIN", ".taboola",
            "a[href*='8xbet']", "a[href*='kubet']", "a[href*='jun88']", "a[href*='hi88']",
            "a[href*='new88']", "a[href*='789bet']", "a[href*='f8bet']", "a[href*='shbet']",
            "a[href*='mb66']", "a[href*='go88']", "a[href*='sunwin']", "a[href*='rikvip']",
            "a[href*='hitclub']", "a[href*='188bet']", "a[href*='fun88']", "a[href*='fb88']",
            "a[href*='1xbet']", "a[href*='bong88']", "a[href*='ae888']", "a[href*='qh88']",
            "a[href*='ee88']", "a[href*='tk88']", "a[href*='mu88']", "a[href*='s666']",
            "div:has(> a[href*='8xbet'])", "div:has(> a[href*='kubet'])", "div:has(> a[href*='jun88'])",
            "div:has(> a[href*='hi88'])", "div:has(> a[href*='789bet'])", "div:has(> a[href*='f8bet'])",
            "div:has(> a[href*='new88'])", "div:has(> a[href*='go88'])", "div:has(> a[href*='sunwin'])"
        };

        private static readonly string BuiltinVietnameseCosmeticCss =
            BuildIsolatedCssRules(BuiltinVietnameseCosmeticSelectors);

        // Lazy<AdBlockEngine> placed AFTER all static readonly arrays to prevent any static init order crash.
        private static readonly Lazy<AdBlockEngine> _instance =
            new(() => new AdBlockEngine(), LazyThreadSafetyMode.ExecutionAndPublication);

        public static AdBlockEngine Instance => _instance.Value;

        private AdBlockEngine()
        {
            _snapshot = BuildLightweightSeedSnapshot();
        }

        private static FilterSnapshot BuildLightweightSeedSnapshot()
        {
            try
            {
                string[] adSeed = SeedAdDomains ?? Array.Empty<string>();
                string[] gamblingSeed = SeedGamblingDomains ?? Array.Empty<string>();
                string[] cosmeticSeed = BuiltinVietnameseCosmeticSelectors ?? Array.Empty<string>();

                return new FilterSnapshot
                {
                    UnconditionalBlocked = new SpanDomainSuffixSet(adSeed.Concat(gamblingSeed)),
                    GamblingAndPopups = new SpanDomainSuffixSet(gamblingSeed),
                    GlobalCosmeticCss = BuildIsolatedCssRules(cosmeticSeed),
                    TotalNetworkRules = adSeed.Length + gamblingSeed.Length,
                    TotalCosmeticRules = cosmeticSeed.Length
                };
            }
            catch
            {
                return new FilterSnapshot();
            }
        }

        /// <summary>Starts loading the 6-layer binary blob (or C# fallback lists) asynchronously on a background thread.</summary>
        public void StartBackgroundLoad(DatabaseManager? db = null)
        {
            if (Interlocked.Exchange(ref _loadingStarted, 1) != 0) return;

            _ = Task.Run(async () =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    FilterManager.Instance.EnsureBundledMv3ExtensionsScanned();
                    if (db != null)
                    {
                        await FilterManager.Instance.LoadPersistedConfigAsync(db).ConfigureAwait(false);
                    }
                    await ReloadFromFilterManagerAsync(forceRecompile: false).ConfigureAwait(false);
                    sw.Stop();
                    LocalMediaBrowser.Core.Diagnostics.StartupPerfLogger.LogCustomProbe(
                        $"AdBlockEngine Async Load ({BackendStatusSummary})",
                        sw.Elapsed.TotalMilliseconds);
                }
                catch { }
            });
        }

        public async Task ReloadFromFilterManagerAsync(bool forceRecompile)
        {
            try
            {
                var (nativeHandle, netCount, cosCount, fromBlob) =
                    await FilterManager.Instance.LoadOrCompileNativeEngineAsync(forceRecompile).ConfigureAwait(false);

                if (nativeHandle != null && !nativeHandle.IsInvalid)
                {
                    Volatile.Write(ref _nativeNetworkRules, netCount);
                    Volatile.Write(ref _nativeCosmeticRules, cosCount);
                    _loadedFromBinaryBlob = fromBlob;

                    // Keep only lightweight seed snapshot in C# heap when native FlatBuffer engine is active,
                    // avoiding duplicate UTF-16 string / HashSet allocations across 100k+ rules!
                    Volatile.Write(ref _snapshot, BuildLightweightSeedSnapshot());

                    var oldHandle = Interlocked.Exchange(ref _nativeEngine, nativeHandle);
                    oldHandle?.Dispose();
                }
                else
                {
                    _loadedFromBinaryBlob = false;
                    var oldHandle = Interlocked.Exchange(ref _nativeEngine, null);
                    oldHandle?.Dispose();

                    // Safe fallback when Tools\bn_adblock.dll is missing or fails to load
                    var fallbackSnapshot = LoadAllFilterFilesFallback();
                    Volatile.Write(ref _snapshot, fallbackSnapshot);
                }

                _domainScriptCache.Clear();
                FiltersReloaded?.Invoke();
            }
            catch
            {
                // Keep existing engine snapshot untouched if an unexpected I/O error occurs
            }
        }

        public static string MapResourceContextToRequestType(
            CoreWebView2WebResourceContext context,
            bool isMainFrameDocument,
            bool isSubFrameDocument)
        {
            if (isMainFrameDocument) return ReqTypeDocument;
            if (isSubFrameDocument) return ReqTypeSubdocument;

            return context switch
            {
                CoreWebView2WebResourceContext.Document => ReqTypeSubdocument,
                CoreWebView2WebResourceContext.Stylesheet => ReqTypeStylesheet,
                CoreWebView2WebResourceContext.Image => ReqTypeImage,
                CoreWebView2WebResourceContext.Media => ReqTypeMedia,
                CoreWebView2WebResourceContext.Font => ReqTypeFont,
                CoreWebView2WebResourceContext.Script => ReqTypeScript,
                CoreWebView2WebResourceContext.XmlHttpRequest => ReqTypeXhr,
                CoreWebView2WebResourceContext.Fetch => ReqTypeFetch,
                CoreWebView2WebResourceContext.Websocket => ReqTypeWebsocket,
                CoreWebView2WebResourceContext.Ping => ReqTypePing,
                CoreWebView2WebResourceContext.EventSource => ReqTypeXhr,
                _ => ReqTypeOther
            };
        }

        // ════════════════════════ LAYER 1: NATIVE ADBLOCK-RUST + FALLBACK NETWORK EVALUATION ════════════════════════

        public NetworkFilterEvaluation EvaluateNetworkRequestDetailed(
            string requestUrl,
            string? topLevelPageUrl,
            CoreWebView2WebResourceContext resourceContext,
            bool isMainFrameDocument,
            bool isSubFrameDocument)
        {
            if (string.IsNullOrEmpty(requestUrl))
                return default;

            // Avoid duplicate network filtering when user selected Auto-Switch to MV3 Extension Mode
            if (FilterManager.Instance.ShouldYieldToMv3Extension)
                return default;

            ReadOnlySpan<char> urlSpan = requestUrl.AsSpan();
            if (!TryExtractHostAndPath(urlSpan, out ReadOnlySpan<char> reqHost, out ReadOnlySpan<char> pathAndQuery))
                return default;

            // Never block or rewrite OAuth / SSO authentication endpoints (preserves OAuth state/code & window.opener)
            if (IsAuthenticationHostOrPath(reqHost, pathAndQuery) || IsAuthenticationOrOAuthUrl(topLevelPageUrl))
                return default;

            var cfg = FilterManager.Instance.CurrentConfig;
            var nativeHandle = Volatile.Read(ref _nativeEngine);

            if (nativeHandle != null && !nativeHandle.IsClosed && !nativeHandle.IsInvalid)
            {
                string reqType = MapResourceContextToRequestType(resourceContext, isMainFrameDocument, isSubFrameDocument);
                if (NativeAdBlockInterop.TryCheckNetworkRequest(
                    nativeHandle,
                    requestUrl,
                    topLevelPageUrl,
                    reqType,
                    out var nativeDecision))
                {
                    if (nativeDecision.HasException)
                    {
                        return new NetworkFilterEvaluation
                        {
                            Decision = NetworkBlockDecision.Allow,
                            RewrittenUrl = nativeDecision.RewrittenUrl
                        };
                    }

                    // Rotating daily Vietnamese gambling/bookmaker mirrors (Layer 6 Custom brand heuristic)
                    if (cfg.CustomEnabled && ContainsGamblingBrandToken(reqHost))
                    {
                        return new NetworkFilterEvaluation
                        {
                            Decision = (isMainFrameDocument || isSubFrameDocument)
                                ? NetworkBlockDecision.Block403
                                : NetworkBlockDecision.Block204
                        };
                    }

                    if (nativeDecision.ShouldBlock)
                    {
                        // Do not block a non-$important top-level URL explicitly typed by the user
                        if (isMainFrameDocument && !nativeDecision.IsImportant &&
                            !string.IsNullOrEmpty(topLevelPageUrl) &&
                            string.Equals(requestUrl, topLevelPageUrl, StringComparison.OrdinalIgnoreCase))
                        {
                            return new NetworkFilterEvaluation
                            {
                                Decision = NetworkBlockDecision.Allow,
                                RewrittenUrl = nativeDecision.RewrittenUrl
                            };
                        }

                        var blockCode = (isMainFrameDocument || isSubFrameDocument)
                            ? NetworkBlockDecision.Block403
                            : NetworkBlockDecision.Block204;

                        return new NetworkFilterEvaluation
                        {
                            Decision = blockCode,
                            HasRedirect = nativeDecision.HasRedirect,
                            RedirectMimeType = nativeDecision.RedirectMimeType,
                            RedirectBody = nativeDecision.RedirectBody
                        };
                    }

                    return new NetworkFilterEvaluation
                    {
                        Decision = NetworkBlockDecision.Allow,
                        RewrittenUrl = nativeDecision.RewrittenUrl
                    };
                }
            }

            // ── Safe C# Fallback (used automatically if Tools\bn_adblock.dll is missing) ──
            var fallbackDecision = EvaluateFallbackSpanEngine(requestUrl, topLevelPageUrl, urlSpan, reqHost, pathAndQuery, isMainFrameDocument, isSubFrameDocument);
            return new NetworkFilterEvaluation { Decision = fallbackDecision };
        }

        public NetworkBlockDecision EvaluateNetworkRequest(
            string requestUrl,
            string? topLevelPageUrl,
            bool isMainFrameDocument,
            bool isSubFrameDocument)
        {
            var context = isMainFrameDocument || isSubFrameDocument
                ? CoreWebView2WebResourceContext.Document
                : CoreWebView2WebResourceContext.Other;
            return EvaluateNetworkRequestDetailed(requestUrl, topLevelPageUrl, context, isMainFrameDocument, isSubFrameDocument).Decision;
        }

        private NetworkBlockDecision EvaluateFallbackSpanEngine(
            string requestUrl,
            string? topLevelPageUrl,
            ReadOnlySpan<char> urlSpan,
            ReadOnlySpan<char> reqHost,
            ReadOnlySpan<char> pathAndQuery,
            bool isMainFrameDocument,
            bool isSubFrameDocument)
        {
            var snap = Volatile.Read(ref _snapshot);

            if (snap.ExceptionDomains.MatchesDomainOrParent(reqHost))
                return NetworkBlockDecision.Allow;

            if (FilterManager.Instance.CurrentConfig.CustomEnabled &&
                (snap.GamblingAndPopups.MatchesDomainOrParent(reqHost) || ContainsGamblingBrandToken(reqHost)))
            {
                return (isMainFrameDocument || isSubFrameDocument)
                    ? NetworkBlockDecision.Block403
                    : NetworkBlockDecision.Block204;
            }

            if (isMainFrameDocument && !string.IsNullOrEmpty(topLevelPageUrl) &&
                string.Equals(requestUrl, topLevelPageUrl, StringComparison.OrdinalIgnoreCase))
            {
                return NetworkBlockDecision.Allow;
            }

            if (snap.UnconditionalBlocked.MatchesDomainOrParent(reqHost))
                return isSubFrameDocument ? NetworkBlockDecision.Block403 : NetworkBlockDecision.Block204;

            ReadOnlySpan<char> pageHost = default;
            if (!string.IsNullOrEmpty(topLevelPageUrl))
                TryExtractHostAndPath(topLevelPageUrl.AsSpan(), out pageHost, out _);

            bool isThirdParty = pageHost.IsEmpty || !IsSameRegistrableSite(reqHost, pageHost);
            if (isThirdParty && snap.ThirdPartyBlocked.MatchesDomainOrParent(reqHost))
                return isSubFrameDocument ? NetworkBlockDecision.Block403 : NetworkBlockDecision.Block204;

            for (int i = 0; i < FastAdPathTokens.Length; i++)
            {
                string token = FastAdPathTokens[i];
                if (token.Contains('.'))
                {
                    if (urlSpan.IndexOf(token.AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0)
                        return NetworkBlockDecision.Block204;
                }
                else if (pathAndQuery.IndexOf(token.AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return NetworkBlockDecision.Block204;
                }
            }

            return NetworkBlockDecision.Allow;
        }

        // ════════════════════════ LAYER 2: POP-UNDER, CLICKJACK & FRAME REDIRECT GUARD ════════════════════════

        public bool ShouldBlockFrameNavigation(string? frameUri, string? topLevelPageUrl)
        {
            if (string.IsNullOrEmpty(frameUri)) return false;
            var eval = EvaluateNetworkRequestDetailed(
                frameUri,
                topLevelPageUrl,
                CoreWebView2WebResourceContext.Document,
                isMainFrameDocument: false,
                isSubFrameDocument: true);
            return eval.Decision != NetworkBlockDecision.Allow;
        }

        public bool ShouldBlockPopupOrRedirect(
            string? targetUri,
            string? openerPageUrl,
            bool isWebViewUserInitiated,
            bool hadValidDomLinkClick)
        {
            string uri = targetUri ?? string.Empty;

            if (uri.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
                uri.StartsWith("edge-extension://", StringComparison.OrdinalIgnoreCase))
                return false;

            // Always allow OAuth / SSO authentication pop-ups (including async promise-initiated OAuth flows on X, Google GIS, Apple, Microsoft, GitHub)
            if (IsAuthenticationOrOAuthUrl(uri) || IsAuthenticationOrOAuthUrl(openerPageUrl))
                return false;

            if (!isWebViewUserInitiated)
                return true;

            // Allow user-initiated about:blank popups when preceded by a valid button/link click (OAuth SDKs often open about:blank first, then assign location.href)
            if (string.IsNullOrWhiteSpace(uri) || uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
                return !hadValidDomLinkClick;

            if (!TryExtractHostAndPath(uri.AsSpan(), out ReadOnlySpan<char> targetHost, out ReadOnlySpan<char> pathAndQuery))
                return false;

            if (IsAuthenticationHostOrPath(targetHost, pathAndQuery) || IsLegitimateAuthPopupHost(targetHost))
                return false;

            if (!FilterManager.Instance.ShouldYieldToMv3Extension)
            {
                var nativeHandle = Volatile.Read(ref _nativeEngine);
                if (nativeHandle != null && !nativeHandle.IsClosed && !nativeHandle.IsInvalid &&
                    NativeAdBlockInterop.TryCheckNetworkRequest(nativeHandle, uri, openerPageUrl, ReqTypePopup, out var popupRes))
                {
                    if (popupRes.HasException)
                        return false;
                    if (popupRes.ShouldBlock)
                        return true;
                }
            }

            var snap = Volatile.Read(ref _snapshot);
            if (snap.ExceptionDomains.MatchesDomainOrParent(targetHost))
                return false;

            if (snap.GamblingAndPopups.MatchesDomainOrParent(targetHost) ||
                snap.UnconditionalBlocked.MatchesDomainOrParent(targetHost) ||
                (FilterManager.Instance.CurrentConfig.CustomEnabled && ContainsGamblingBrandToken(targetHost)))
            {
                return true;
            }

            ReadOnlySpan<char> openerHost = default;
            if (!string.IsNullOrEmpty(openerPageUrl))
                TryExtractHostAndPath(openerPageUrl.AsSpan(), out openerHost, out _);

            bool isCrossSite = openerHost.IsEmpty || !IsSameRegistrableSite(targetHost, openerHost);
            if (isCrossSite && snap.ThirdPartyBlocked.MatchesDomainOrParent(targetHost))
                return true;

            if (isCrossSite)
            {
                for (int i = 0; i < RedirectPopupQueryTokens.Length; i++)
                {
                    if (pathAndQuery.IndexOf(RedirectPopupQueryTokens[i].AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }

            if (!hadValidDomLinkClick && isCrossSite && !IsLegitimateAuthPopupHost(targetHost))
                return true;

            return false;
        }

        private static bool ContainsGamblingBrandToken(ReadOnlySpan<char> host)
        {
            if (host.EndsWith("google.com".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("youtube.com".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("facebook.com".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("github.com".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("microsoft.com".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return false;

            for (int i = 0; i < GamblingHostTokens.Length; i++)
            {
                if (host.IndexOf(GamblingHostTokens[i].AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static bool IsLegitimateAuthPopupHost(ReadOnlySpan<char> host)
        {
            for (int i = 0; i < LegitimateAuthPopupSuffixes.Length; i++)
            {
                ReadOnlySpan<char> s = LegitimateAuthPopupSuffixes[i].AsSpan();
                if (host.Equals(s, StringComparison.OrdinalIgnoreCase) ||
                    (host.Length > s.Length && host.EndsWith(s, StringComparison.OrdinalIgnoreCase) && host[host.Length - s.Length - 1] == '.'))
                    return true;
            }
            return false;
        }

        // ════════════════════════ LAYER 3: YOUTUBE AD SHIELD (*.youtube.com) ════════════════════════

        public const string YouTubeAdShieldScript = """
            (() => {
              const host = location.hostname || '';
              if (host !== 'youtube.com' && !host.endsWith('.youtube.com') && !host.endsWith('.youtube-nocookie.com')) return;
              if (window.__bnYtShieldActive) return;
              window.__bnYtShieldActive = true;

              const notifyBlocked = (n = 1) => {
                try { window.chrome?.webview?.postMessage(JSON.stringify({ type: 'bn-ad-blocked', count: n })); } catch (_) {}
              };

              const AD_KEYS = ['adPlacements', 'playerAds', 'adSlots', 'adBreakHeartbeatParams'];

              const stripPlayerAds = (obj) => {
                if (!obj || typeof obj !== 'object') return 0;
                let removed = 0;
                for (const k of AD_KEYS) {
                  if (k in obj && obj[k] != null) {
                    const len = Array.isArray(obj[k]) ? Math.max(1, obj[k].length) : 1;
                    delete obj[k];
                    removed += len;
                  }
                }
                if (obj.playerResponse && typeof obj.playerResponse === 'object') {
                  removed += stripPlayerAds(obj.playerResponse);
                }
                if (obj.auxiliaryUi?.messageRenderers?.bkaEnforcementMessageViewModel) {
                  delete obj.auxiliaryUi.messageRenderers.bkaEnforcementMessageViewModel;
                  removed++;
                }
                return removed;
              };

              const trapGlobalProp = (propName) => {
                try {
                  let currentVal = window[propName];
                  if (currentVal && typeof currentVal === 'object') {
                    const n = stripPlayerAds(currentVal);
                    if (n > 0) notifyBlocked(n);
                  }
                  Object.defineProperty(window, propName, {
                    configurable: true,
                    enumerable: true,
                    get() { return currentVal; },
                    set(val) {
                      if (val && typeof val === 'object') {
                        const n = stripPlayerAds(val);
                        if (n > 0) notifyBlocked(n);
                      }
                      currentVal = val;
                    }
                  });
                } catch (_) {}
              };
              trapGlobalProp('ytInitialPlayerResponse');
              trapGlobalProp('ytInitialData');

              const isPlayerApiUrl = (u) => typeof u === 'string' && (u.includes('/youtubei/v1/player') || u.includes('/youtubei/v1/next'));

              if (window.fetch) {
                const origFetch = window.fetch;
                window.fetch = async function(input, init) {
                  const reqUrl = typeof input === 'string' ? input : (input?.url || '');
                  const resp = await origFetch.apply(this, arguments);
                  if (!isPlayerApiUrl(reqUrl)) return resp;
                  try {
                    const text = await resp.clone().text();
                    const data = JSON.parse(text);
                    const n = stripPlayerAds(data);
                    if (n > 0) {
                      notifyBlocked(n);
                      return new Response(JSON.stringify(data), {
                        status: resp.status,
                        statusText: resp.statusText,
                        headers: resp.headers
                      });
                    }
                  } catch (_) {}
                  return resp;
                };
              }

              if (window.XMLHttpRequest) {
                const origOpen = XMLHttpRequest.prototype.open;
                const origSend = XMLHttpRequest.prototype.send;
                XMLHttpRequest.prototype.open = function(method, url) {
                  this.__bnYtApi = isPlayerApiUrl(typeof url === 'string' ? url : String(url || ''));
                  return origOpen.apply(this, arguments);
                };
                XMLHttpRequest.prototype.send = function() {
                  if (this.__bnYtApi) {
                    this.addEventListener('readystatechange', function() {
                      if (this.readyState === 4 && this.status === 200) {
                        try {
                          if (!this.responseType || this.responseType === 'text') {
                            const data = JSON.parse(this.responseText);
                            const n = stripPlayerAds(data);
                            if (n > 0) {
                              const cleaned = JSON.stringify(data);
                              Object.defineProperty(this, 'responseText', { configurable: true, get: () => cleaned });
                              Object.defineProperty(this, 'response', { configurable: true, get: () => cleaned });
                              notifyBlocked(n);
                            }
                          } else if (this.responseType === 'json' && this.response) {
                            const data = this.response;
                            const n = stripPlayerAds(data);
                            if (n > 0) notifyBlocked(n);
                          }
                        } catch (_) {}
                      }
                    });
                  }
                  return origSend.apply(this, arguments);
                };
              }

              const YT_CSS_ID = 'bn-yt-adshield-css';
              const ytCss = `
                ytd-ad-slot-renderer,
                ytd-in-feed-ad-layout-renderer,
                #masthead-ad,
                ytd-promoted-sparkles-web-renderer,
                ytd-promoted-video-renderer,
                ytd-compact-promoted-video-renderer,
                ytd-display-ad-renderer,
                ytd-statement-banner-renderer,
                ytd-banner-promo-renderer,
                ytd-video-masthead-ad-v3-renderer,
                ytd-primetime-promo-renderer,
                ytm-promoted-sparkles-web-renderer,
                ytd-engagement-panel-section-list-renderer[target-id="engagement-panel-ads"],
                ytd-reel-video-renderer:has(ytd-ad-slot-renderer),
                #player-ads,
                .ytp-ad-overlay-container,
                .ytp-ad-message-container,
                .ytp-ad-image-overlay,
                .ytp-ad-text-overlay,
                tp-yt-paper-dialog:has(ytd-enforcement-message-view-model) {
                  display: none !important;
                }`;

              const mountCss = () => {
                if (document.getElementById(YT_CSS_ID)) return true;
                const root = document.head || document.documentElement;
                if (!root) return false;
                const st = document.createElement('style');
                st.id = YT_CSS_ID;
                st.textContent = ytCss;
                root.appendChild(st);
                return true;
              };

              let wasMutedBeforeAd = null;
              let observedPlayer = null;

              const sweepResidualAd = () => {
                const player = document.getElementById('movie_player') || document.querySelector('.html5-video-player');
                if (!player) return;

                const closeOverlay = player.querySelector('.ytp-ad-overlay-close-button');
                if (closeOverlay) closeOverlay.click();

                const isAdShowing = player.classList.contains('ad-showing') || player.classList.contains('ad-interrupting');
                const video = player.querySelector('video.html5-main-video') || player.querySelector('video');

                if (isAdShowing) {
                  const skipBtn = player.querySelector(
                    '.ytp-skip-ad-button, .ytp-ad-skip-button, .ytp-ad-skip-button-modern, .ytp-ad-skip-button-slot button');
                  if (skipBtn) skipBtn.click();

                  if (video) {
                    if (wasMutedBeforeAd === null) wasMutedBeforeAd = video.muted;
                    video.muted = true;
                    if (Number.isFinite(video.duration) && video.duration > 0 && video.currentTime < video.duration - 0.1) {
                      video.currentTime = video.duration;
                      notifyBlocked(1);
                    }
                  }
                } else if (wasMutedBeforeAd !== null && video) {
                  video.muted = wasMutedBeforeAd;
                  wasMutedBeforeAd = null;
                }
              };

              const attachPlayerObserver = () => {
                mountCss();
                const player = document.getElementById('movie_player') || document.querySelector('.html5-video-player');
                if (player && player !== observedPlayer) {
                  observedPlayer = player;
                  const pmo = new MutationObserver(sweepResidualAd);
                  pmo.observe(player, { attributes: true, attributeFilter: ['class'], childList: true, subtree: false });
                  sweepResidualAd();
                }
              };

              if (!mountCss()) {
                const bootMo = new MutationObserver(() => { if (mountCss()) bootMo.disconnect(); });
                bootMo.observe(document, { childList: true, subtree: true });
              }

              addEventListener('DOMContentLoaded', attachPlayerObserver, { once: true });
              addEventListener('yt-navigate-finish', attachPlayerObserver, { passive: true });
              setInterval(sweepResidualAd, 750);
            })();
            """;

        // ════════════════════════ LAYER 4: NATIVE COSMETIC CSS + ##+JS SCRIPTLETS + #?# PROCEDURAL ════════════════════════

        public string BuildCosmeticScriptForUrl(string? pageUrl)
        {
            if (FilterManager.Instance.ShouldYieldToMv3Extension || IsAuthenticationOrOAuthUrl(pageUrl))
            {
                return "(() => { document.getElementById('bn-shield-css')?.remove(); })();";
            }

            string hostKey = string.Empty;
            if (!string.IsNullOrEmpty(pageUrl) &&
                TryExtractHostAndPath(pageUrl.AsSpan(), out ReadOnlySpan<char> hSpan, out _))
            {
                hostKey = SpanDomainSuffixSet.NormalizeDomainString(hSpan.ToString());
            }

            if (string.IsNullOrEmpty(hostKey))
                return "(() => {})();";

            // YouTube uses dedicated YouTubeAdShieldScript above
            if (hostKey.Equals("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                hostKey.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase))
            {
                return "(() => {})();";
            }

            if (_domainScriptCache.Count > 256)
                _domainScriptCache.Clear();

            var nativeHandle = Volatile.Read(ref _nativeEngine);
            if (nativeHandle != null && !nativeHandle.IsClosed && !nativeHandle.IsInvalid)
            {
                string canonicalUrl = $"https://{hostKey}/";
                return _domainScriptCache.GetOrAdd(
                    "native|" + hostKey,
                    _ => CompileNativeCosmeticAndScriptletBundle(nativeHandle, canonicalUrl));
            }

            var snap = Volatile.Read(ref _snapshot);
            if (snap.ExceptionDomains.MatchesDomainOrParent(hostKey.AsSpan()))
            {
                return "(() => { document.getElementById('bn-shield-css')?.remove(); })();";
            }

            return _domainScriptCache.GetOrAdd(
                "fallback|" + hostKey,
                _ => CompileFallbackCosmeticScriptForHost(snap, hostKey));
        }

        private static string CompileNativeCosmeticAndScriptletBundle(SafeAdBlockEngineHandle nativeHandle, string canonicalUrl)
        {
            var cos = NativeAdBlockInterop.GetUrlCosmeticResources(nativeHandle, canonicalUrl);
            bool customVnEnabled = FilterManager.Instance.CurrentConfig.CustomEnabled;

            var sbCss = new StringBuilder(cos.ElementHideCss.Length + (customVnEnabled ? BuiltinVietnameseCosmeticCss.Length : 0) + 64);
            if (!cos.GenericHide && customVnEnabled)
            {
                sbCss.Append(BuiltinVietnameseCosmeticCss);
            }
            if (!string.IsNullOrWhiteSpace(cos.ElementHideCss))
            {
                sbCss.Append(cos.ElementHideCss);
            }

            string escapedCss = JsonStringEncode(sbCss.ToString());
            string scriptletJs = string.IsNullOrWhiteSpace(cos.InjectedScript) ? string.Empty : cos.InjectedScript;
            string procJsonLiteral = string.IsNullOrWhiteSpace(cos.ProceduralActionsJson) ? "[]" : cos.ProceduralActionsJson;
            string runVnSweep = customVnEnabled ? "true" : "false";

            return $$"""
                (() => {
                  // 1. Execute adblock-rust ##+js(...) scriptlets at document_start before page scripts run
                  if (!window.__bnScriptletsApplied) {
                    window.__bnScriptletsApplied = true;
                    try {
                      {{scriptletJs}}
                    } catch (_) {}
                  }

                  // 2. Mount domain-matched adblock-rust element-hiding CSS
                  const ID = 'bn-shield-css';
                  const css = {{escapedCss}};
                  if (css.length > 0) {
                    const mount = () => {
                      let st = document.getElementById(ID);
                      if (!st) {
                        const root = document.head || document.documentElement;
                        if (!root) return false;
                        st = document.createElement('style');
                        st.id = ID;
                        root.appendChild(st);
                      }
                      if (st.textContent !== css) st.textContent = css;
                      return true;
                    };
                    if (!mount()) {
                      const mo = new MutationObserver(() => { if (mount()) mo.disconnect(); });
                      mo.observe(document, { childList: true, subtree: true });
                    }
                  }

                  // 3. Evaluate #?# procedural filters (has-text, upward, remove, style) if present
                  const procRaw = {{procJsonLiteral}};
                  const runProcedural = () => {
                    if (!Array.isArray(procRaw) || procRaw.length === 0) return;
                    for (const rawRule of procRaw) {
                      try {
                        const rule = typeof rawRule === 'string' ? JSON.parse(rawRule) : rawRule;
                        if (!rule || !Array.isArray(rule.selector) || rule.selector.length === 0) continue;
                        let nodes = [document];
                        for (const op of rule.selector) {
                          const next = [];
                          if (op['css-selector']) {
                            for (const n of nodes) {
                              if (n.querySelectorAll) next.push(...n.querySelectorAll(op['css-selector']));
                            }
                          } else if (op['has-text']) {
                            const needle = String(op['has-text']);
                            const re = (needle.startsWith('/') && needle.lastIndexOf('/') > 1)
                              ? new RegExp(needle.slice(1, needle.lastIndexOf('/')), needle.slice(needle.lastIndexOf('/') + 1))
                              : null;
                            for (const n of nodes) {
                              const txt = n.textContent || '';
                              if (re ? re.test(txt) : txt.includes(needle)) next.push(n);
                            }
                          } else if (op['upward']) {
                            const arg = op['upward'];
                            for (const n of nodes) {
                              if (typeof arg === 'number' || /^\d+$/.test(String(arg))) {
                                let cur = n, steps = parseInt(arg, 10);
                                while (cur && steps-- > 0) cur = cur.parentElement;
                                if (cur) next.push(cur);
                              } else if (n.closest) {
                                const anc = n.closest(String(arg));
                                if (anc) next.push(anc);
                              }
                            }
                          }
                          nodes = next;
                          if (nodes.length === 0) break;
                        }
                        for (const el of nodes) {
                          if (!el || !el.style) continue;
                          const act = rule.action;
                          if (!act) el.style.setProperty('display', 'none', 'important');
                          else if (act.remove) el.remove();
                          else if (act.style) el.style.cssText += ';' + act.style;
                          else if (act['remove-attr']) el.removeAttribute(act['remove-attr']);
                          else if (act['remove-class']) el.classList.remove(act['remove-class']);
                        }
                      } catch (_) {}
                    }
                  };

                  // 4. Clean self-hosted Vietnamese bookmaker/gambling banners & sticky bottom catfish bars
                  const cleanSelfHostedBanners = () => {
                    runProcedural();
                    if (!{{runVnSweep}}) return;
                    try {
                      const betRe = /(8xbet|kubet|jun88|hi88|new88|789bet|f8bet|shbet|mb66|ok9|go88|sunwin|rikvip|hitclub|b52club|188bet|fun88|fb88|1xbet|bong88|ae888|qh88|ee88|tk88|mu88|s666)/i;
                      const links = document.querySelectorAll('a[href]');
                      let removed = 0;
                      for (const a of links) {
                        if (a.__bnChecked) continue;
                        a.__bnChecked = true;
                        const href = a.getAttribute('href') || '';
                        if (!betRe.test(href)) continue;
                        if (a.querySelector('img, picture, video, canvas, iframe') || a.offsetHeight >= 36) {
                          const box = a.closest('.banner, .quangcao, .ads, .ad-box, .catfish, [id*="banner" i], [class*="banner" i], [class*="catfish" i]') || a;
                          box.style.setProperty('display', 'none', 'important');
                          removed++;
                        }
                      }
                      for (const slot of document.querySelectorAll('.ad-container, .adsbox, .banner-ads, .quangcao, [id^="div-gpt-ad"]')) {
                        if (slot.children.length === 0 && (slot.textContent || '').trim().length === 0 && slot.offsetHeight > 0) {
                          slot.style.setProperty('display', 'none', 'important');
                        }
                      }
                      if (removed > 0) {
                        window.chrome?.webview?.postMessage(JSON.stringify({ type: 'bn-ad-blocked', count: removed }));
                      }
                    } catch (_) {}
                  };

                  if (document.readyState === 'loading') {
                    addEventListener('DOMContentLoaded', cleanSelfHostedBanners, { once: true });
                  } else {
                    cleanSelfHostedBanners();
                  }
                  addEventListener('load', cleanSelfHostedBanners, { once: true });
                })();
                """;
        }

        private string CompileFallbackCosmeticScriptForHost(FilterSnapshot snap, string hostKey)
        {
            var excluded = CollectDomainCosmeticExceptions(snap, hostKey);
            var sbCss = new StringBuilder(snap.GlobalCosmeticCss.Length + 1024);
            sbCss.Append(snap.GlobalCosmeticCss);

            if (!string.IsNullOrEmpty(hostKey))
            {
                ReadOnlySpan<char> cur = hostKey.AsSpan();
                while (!cur.IsEmpty)
                {
                    string lookup = cur.ToString();
                    if (snap.DomainCosmeticRules.TryGetValue(lookup, out var selectors))
                    {
                        foreach (var sel in selectors)
                        {
                            if (excluded != null && excluded.Contains(sel)) continue;
                            sbCss.Append(sel).Append("{display:none!important}\n");
                        }
                    }

                    int dot = cur.IndexOf('.');
                    if (dot < 0) break;
                    cur = cur[(dot + 1)..];
                    if (cur.IndexOf('.') < 0) break;
                }
            }

            string escapedCss = JsonStringEncode(sbCss.ToString());

            return $$"""
                (() => {
                  const ID = 'bn-shield-css';
                  const css = {{escapedCss}};
                  const mount = () => {
                    let st = document.getElementById(ID);
                    if (!st) {
                      const root = document.head || document.documentElement;
                      if (!root) return false;
                      st = document.createElement('style');
                      st.id = ID;
                      root.appendChild(st);
                    }
                    if (st.textContent !== css) st.textContent = css;
                    return true;
                  };

                  if (!mount()) {
                    const mo = new MutationObserver(() => { if (mount()) mo.disconnect(); });
                    mo.observe(document, { childList: true, subtree: true });
                  }

                  const cleanSelfHostedBanners = () => {
                    try {
                      const betRe = /(8xbet|kubet|jun88|hi88|new88|789bet|f8bet|shbet|mb66|ok9|go88|sunwin|rikvip|hitclub|b52club|188bet|fun88|fb88|1xbet|bong88|ae888|qh88|ee88|tk88|mu88|s666)/i;
                      const links = document.querySelectorAll('a[href]');
                      let removed = 0;
                      for (const a of links) {
                        if (a.__bnChecked) continue;
                        a.__bnChecked = true;
                        const href = a.getAttribute('href') || '';
                        if (!betRe.test(href)) continue;
                        if (a.querySelector('img, picture, video, canvas, iframe') || a.offsetHeight >= 36) {
                          const box = a.closest('.banner, .quangcao, .ads, .ad-box, .catfish, [id*="banner" i], [class*="banner" i], [class*="catfish" i]') || a;
                          box.style.setProperty('display', 'none', 'important');
                          removed++;
                        }
                      }
                      for (const slot of document.querySelectorAll('.ad-container, .adsbox, .banner-ads, .quangcao, [id^="div-gpt-ad"]')) {
                        if (slot.children.length === 0 && (slot.textContent || '').trim().length === 0 && slot.offsetHeight > 0) {
                          slot.style.setProperty('display', 'none', 'important');
                        }
                      }
                      if (removed > 0) {
                        window.chrome?.webview?.postMessage(JSON.stringify({ type: 'bn-ad-blocked', count: removed }));
                      }
                    } catch (_) {}
                  };

                  if (document.readyState === 'loading') {
                    addEventListener('DOMContentLoaded', cleanSelfHostedBanners, { once: true });
                  } else {
                    cleanSelfHostedBanners();
                  }
                  addEventListener('load', cleanSelfHostedBanners, { once: true });
                })();
                """;
        }

        private static HashSet<string>? CollectDomainCosmeticExceptions(FilterSnapshot snap, string hostKey)
        {
            if (string.IsNullOrEmpty(hostKey) || snap.DomainCosmeticExceptions.Count == 0)
                return null;

            HashSet<string>? result = null;
            ReadOnlySpan<char> cur = hostKey.AsSpan();
            while (!cur.IsEmpty)
            {
                if (snap.DomainCosmeticExceptions.TryGetValue(cur.ToString(), out var set))
                {
                    result ??= new HashSet<string>(StringComparer.Ordinal);
                    foreach (var s in set) result.Add(s);
                }
                int dot = cur.IndexOf('.');
                if (dot < 0) break;
                cur = cur[(dot + 1)..];
                if (cur.IndexOf('.') < 0) break;
            }
            return result;
        }

        private static string JsonStringEncode(string value)
        {
            var sb = new StringBuilder(value.Length + 16);
            sb.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.AppendFormat("\\u{0:X4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static string BuildIsolatedCssRules(IEnumerable<string>? selectors)
        {
            if (selectors == null) return string.Empty;
            var sb = new StringBuilder();
            foreach (var sel in selectors)
            {
                if (!string.IsNullOrWhiteSpace(sel))
                    sb.Append(sel).Append("{display:none!important}\n");
            }
            return sb.ToString();
        }

        // ════════════════════════ C# FALLBACK FILTER PARSER (HOSTS + ADBLOCK) ════════════════════════

        private static FilterSnapshot LoadAllFilterFilesFallback()
        {
            var cfg = FilterManager.Instance.CurrentConfig;
            string[] adSeed = cfg.DefaultEnabled ? (SeedAdDomains ?? Array.Empty<string>()) : Array.Empty<string>();
            string[] gamblingSeed = cfg.CustomEnabled ? (SeedGamblingDomains ?? Array.Empty<string>()) : Array.Empty<string>();
            string[] cosmeticSeed = cfg.CustomEnabled ? (BuiltinVietnameseCosmeticSelectors ?? Array.Empty<string>()) : Array.Empty<string>();

            var unconditional = new HashSet<string>(adSeed.Concat(gamblingSeed), StringComparer.OrdinalIgnoreCase);
            var thirdParty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var gamblingAndPopups = new HashSet<string>(gamblingSeed, StringComparer.OrdinalIgnoreCase);
            var exceptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var globalCosmetic = new HashSet<string>(cosmeticSeed, StringComparer.Ordinal);
            var globalCosmeticEx = new HashSet<string>(StringComparer.Ordinal);
            var domainCosmetic = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var domainCosmeticEx = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var (filePath, isGamblingList, allowGlobalCosmetic) in FilterManager.Instance.GetEnabledFallbackFiles())
            {
                try
                {
                    ParseSingleFilterFile(
                        filePath, isGamblingList, allowGlobalCosmetic,
                        unconditional, thirdParty, gamblingAndPopups, exceptions,
                        globalCosmetic, globalCosmeticEx, domainCosmetic, domainCosmeticEx);
                }
                catch { }
            }

            foreach (var exSel in globalCosmeticEx)
                globalCosmetic.Remove(exSel);

            var compiledDomainCosmetic = new Dictionary<string, string[]>(domainCosmetic.Count, StringComparer.OrdinalIgnoreCase);
            int cosmeticCount = globalCosmetic.Count;
            foreach (var kv in domainCosmetic)
            {
                if (kv.Value.Count == 0) continue;
                var arr = kv.Value.ToArray();
                compiledDomainCosmetic[kv.Key] = arr;
                cosmeticCount += arr.Length;
            }

            return new FilterSnapshot
            {
                UnconditionalBlocked = new SpanDomainSuffixSet(unconditional),
                ThirdPartyBlocked = new SpanDomainSuffixSet(thirdParty),
                GamblingAndPopups = new SpanDomainSuffixSet(gamblingAndPopups),
                ExceptionDomains = new SpanDomainSuffixSet(exceptions),
                GlobalCosmeticCss = BuildIsolatedCssRules(globalCosmetic),
                DomainCosmeticRules = compiledDomainCosmetic,
                DomainCosmeticExceptions = domainCosmeticEx,
                TotalNetworkRules = unconditional.Count + thirdParty.Count + exceptions.Count,
                TotalCosmeticRules = cosmeticCount
            };
        }

        private static void ParseSingleFilterFile(
            string filePath,
            bool isGamblingList,
            bool allowGlobalCosmetic,
            HashSet<string> unconditional,
            HashSet<string> thirdParty,
            HashSet<string> gamblingAndPopups,
            HashSet<string> exceptions,
            HashSet<string> globalCosmetic,
            HashSet<string> globalCosmeticEx,
            Dictionary<string, HashSet<string>> domainCosmetic,
            Dictionary<string, HashSet<string>> domainCosmeticEx)
        {
            foreach (var rawLine in File.ReadLines(filePath, Encoding.UTF8))
            {
                ReadOnlySpan<char> line = rawLine.AsSpan().Trim();
                if (line.IsEmpty) continue;

                char first = line[0];
                if (first == '!' || first == '[') continue;

                if (first == '#')
                {
                    if (line.Length < 2 || (line[1] != '#' && line[1] != '@'))
                        continue;
                }

                if (line.StartsWith("0.0.0.0 ".AsSpan(), StringComparison.Ordinal) ||
                    line.StartsWith("0.0.0.0\t".AsSpan(), StringComparison.Ordinal) ||
                    line.StartsWith("127.0.0.1 ".AsSpan(), StringComparison.Ordinal) ||
                    line.StartsWith("127.0.0.1\t".AsSpan(), StringComparison.Ordinal))
                {
                    ReadOnlySpan<char> rest = line[8..].TrimStart();
                    int commentIdx = rest.IndexOf('#');
                    if (commentIdx >= 0) rest = rest[..commentIdx].TrimEnd();
                    int spaceIdx = rest.IndexOfAny(' ', '\t');
                    if (spaceIdx >= 0) rest = rest[..spaceIdx];

                    if (IsValidPlainDomain(rest) &&
                        !rest.Equals("localhost".AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                        !rest.Equals("0.0.0.0".AsSpan(), StringComparison.Ordinal))
                    {
                        string dom = rest.ToString().ToLowerInvariant();
                        unconditional.Add(dom);
                        if (isGamblingList) gamblingAndPopups.Add(dom);
                    }
                    continue;
                }

                if (line.IndexOf("##+js(".AsSpan(), StringComparison.Ordinal) >= 0 ||
                    line.IndexOf("#?#".AsSpan(), StringComparison.Ordinal) >= 0 ||
                    line.IndexOf("#$#".AsSpan(), StringComparison.Ordinal) >= 0)
                    continue;

                int exCosIdx = line.IndexOf("#@#".AsSpan(), StringComparison.Ordinal);
                if (exCosIdx >= 0)
                {
                    ReadOnlySpan<char> domainsPart = line[..exCosIdx];
                    string selector = line[(exCosIdx + 3)..].Trim().ToString();
                    if (selector.Length == 0) continue;

                    if (domainsPart.IsEmpty)
                        globalCosmeticEx.Add(selector);
                    else
                        AddDomainMappedSelector(domainsPart, selector, domainCosmeticEx, domainCosmetic);
                    continue;
                }

                int cosIdx = line.IndexOf("##".AsSpan(), StringComparison.Ordinal);
                if (cosIdx >= 0)
                {
                    ReadOnlySpan<char> domainsPart = line[..cosIdx];
                    ReadOnlySpan<char> selectorSpan = line[(cosIdx + 2)..].Trim();
                    if (!IsValidBrowserCssSelector(selectorSpan)) continue;

                    string selector = selectorSpan.ToString();
                    if (domainsPart.IsEmpty)
                    {
                        if (allowGlobalCosmetic && globalCosmetic.Count < 1200)
                            globalCosmetic.Add(selector);
                    }
                    else
                    {
                        AddDomainMappedSelector(domainsPart, selector, domainCosmetic, domainCosmeticEx);
                    }
                    continue;
                }

                if (line.StartsWith("@@||".AsSpan(), StringComparison.Ordinal))
                {
                    ParseAdblockDomainRule(line[4..], isException: true, isGamblingList,
                        unconditional, thirdParty, gamblingAndPopups, exceptions);
                    continue;
                }

                if (line.StartsWith("||".AsSpan(), StringComparison.Ordinal))
                {
                    ParseAdblockDomainRule(line[2..], isException: false, isGamblingList,
                        unconditional, thirdParty, gamblingAndPopups, exceptions);
                }
            }
        }

        private static void AddDomainMappedSelector(
            ReadOnlySpan<char> domainsCsv,
            string selector,
            Dictionary<string, HashSet<string>> targetMap,
            Dictionary<string, HashSet<string>> oppositeExclusionMap)
        {
            while (!domainsCsv.IsEmpty)
            {
                int comma = domainsCsv.IndexOf(',');
                ReadOnlySpan<char> token = (comma >= 0 ? domainsCsv[..comma] : domainsCsv).Trim();
                domainsCsv = comma >= 0 ? domainsCsv[(comma + 1)..] : ReadOnlySpan<char>.Empty;

                if (token.IsEmpty) continue;
                bool negated = token[0] == '~';
                if (negated) token = token[1..].Trim();
                if (token.IsEmpty || token.IndexOf('*') >= 0) continue;

                string dom = SpanDomainSuffixSet.NormalizeDomainString(token.ToString());
                if (dom.Length < 3 || !dom.Contains('.')) continue;

                var dict = negated ? oppositeExclusionMap : targetMap;
                if (!dict.TryGetValue(dom, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    dict[dom] = set;
                }
                if (set.Count < 400) set.Add(selector);
            }
        }

        private static void ParseAdblockDomainRule(
            ReadOnlySpan<char> body,
            bool isException,
            bool isGamblingList,
            HashSet<string> unconditional,
            HashSet<string> thirdParty,
            HashSet<string> gamblingAndPopups,
            HashSet<string> exceptions)
        {
            int dollarIdx = body.IndexOf('$');
            ReadOnlySpan<char> pattern = dollarIdx >= 0 ? body[..dollarIdx] : body;
            ReadOnlySpan<char> options = dollarIdx >= 0 ? body[(dollarIdx + 1)..] : ReadOnlySpan<char>.Empty;

            if (pattern.EndsWith("^".AsSpan(), StringComparison.Ordinal))
                pattern = pattern[..^1];
            else if (pattern.EndsWith("/".AsSpan(), StringComparison.Ordinal))
                pattern = pattern[..^1];

            if (!IsValidPlainDomain(pattern)) return;

            bool hasDomainRestriction = false;
            bool isThirdPartyOnly = false;
            bool isFirstPartyOnly = false;
            bool isPopupRule = false;
            bool hasNarrowTypeOnly = false;

            if (!options.IsEmpty)
            {
                ReadOnlySpan<char> rem = options;
                while (!rem.IsEmpty)
                {
                    int comma = rem.IndexOf(',');
                    ReadOnlySpan<char> opt = (comma >= 0 ? rem[..comma] : rem).Trim();
                    rem = comma >= 0 ? rem[(comma + 1)..] : ReadOnlySpan<char>.Empty;
                    if (opt.IsEmpty) continue;

                    if (opt.StartsWith("domain=".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        opt.StartsWith("from=".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        opt.StartsWith("denyallow=".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        opt.StartsWith("csp=".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        opt.StartsWith("rewrite=".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        opt.StartsWith("redirect".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        opt.StartsWith("removeparam".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        hasDomainRestriction = true;
                        break;
                    }

                    if (opt.Equals("third-party".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        opt.Equals("3p".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        isThirdPartyOnly = true;
                    }
                    else if (opt.Equals("~third-party".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                             opt.Equals("1p".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                             opt.Equals("first-party".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        isFirstPartyOnly = true;
                    }
                    else if (opt.Equals("popup".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        isPopupRule = true;
                    }
                    else if (opt.Equals("elemhide".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                             opt.Equals("generichide".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                             opt.Equals("specifichide".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        hasNarrowTypeOnly = true;
                    }
                }
            }

            if (hasDomainRestriction || isFirstPartyOnly) return;

            string dom = pattern.ToString().ToLowerInvariant();

            if (isException)
            {
                if (!isThirdPartyOnly && !hasNarrowTypeOnly)
                    exceptions.Add(dom);
                return;
            }

            if (hasNarrowTypeOnly) return;

            if (isPopupRule || isGamblingList)
            {
                gamblingAndPopups.Add(dom);
                if (!isThirdPartyOnly) unconditional.Add(dom);
                else thirdParty.Add(dom);
                return;
            }

            if (isThirdPartyOnly)
                thirdParty.Add(dom);
            else
                unconditional.Add(dom);
        }

        private static bool IsValidPlainDomain(ReadOnlySpan<char> span)
        {
            if (span.Length < 4 || span.Length > 253) return false;
            if (span[0] == '.' || span[^1] == '.' || span[0] == '-' || span[^1] == '-') return false;

            bool hasDot = false;
            for (int i = 0; i < span.Length; i++)
            {
                char c = span[i];
                if (c == '.')
                {
                    hasDot = true;
                    if (i > 0 && span[i - 1] == '.') return false;
                }
                else if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                {
                    return false;
                }
            }
            return hasDot;
        }

        private static bool IsValidBrowserCssSelector(ReadOnlySpan<char> sel)
        {
            if (sel.Length < 2 || sel.Length > 500) return false;
            if (sel[0] == '+' || sel.IndexOf('{') >= 0 || sel.IndexOf('}') >= 0) return false;

            if (sel.IndexOf(":has-text(".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                sel.IndexOf(":xpath(".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                sel.IndexOf(":upward(".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                sel.IndexOf(":remove(".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                sel.IndexOf(":remove-attr(".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                sel.IndexOf(":remove-class(".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                sel.IndexOf(":style(".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                sel.IndexOf(":matches-css(".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                sel.IndexOf(":matches-path(".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                sel.IndexOf(":min-text-length(".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                sel.IndexOf(":watch-attr(".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0 ||
                sel.IndexOf(":-abp-".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return true;
        }

        // ════════════════════════ ZERO-ALLOCATION URL HOST EXTRACTION & eTLD+1 COMPARISON ════════════════════════

        public static bool TryExtractHostAndPath(
            ReadOnlySpan<char> url,
            out ReadOnlySpan<char> host,
            out ReadOnlySpan<char> pathAndQuery)
        {
            host = default;
            pathAndQuery = default;

            int schemeLen;
            if (url.StartsWith("https://".AsSpan(), StringComparison.OrdinalIgnoreCase)) schemeLen = 8;
            else if (url.StartsWith("http://".AsSpan(), StringComparison.OrdinalIgnoreCase)) schemeLen = 7;
            else return false;

            ReadOnlySpan<char> afterScheme = url[schemeLen..];
            int slash = afterScheme.IndexOfAny('/', '?', '#');
            ReadOnlySpan<char> authority = slash >= 0 ? afterScheme[..slash] : afterScheme;
            pathAndQuery = slash >= 0 ? afterScheme[slash..] : "/".AsSpan();

            int at = authority.LastIndexOf('@');
            if (at >= 0) authority = authority[(at + 1)..];

            if (!authority.IsEmpty && authority[0] != '[')
            {
                int colon = authority.IndexOf(':');
                if (colon >= 0) authority = authority[..colon];
            }

            while (!authority.IsEmpty && authority[^1] == '.')
                authority = authority[..^1];

            if (authority.IsEmpty) return false;
            host = authority;
            return true;
        }

        public static bool IsSameRegistrableSite(ReadOnlySpan<char> hostA, ReadOnlySpan<char> hostB)
        {
            if (hostA.IsEmpty || hostB.IsEmpty) return false;
            if (hostA.Equals(hostB, StringComparison.OrdinalIgnoreCase)) return true;

            ReadOnlySpan<char> rootA = GetRegistrableDomainSpan(hostA);
            ReadOnlySpan<char> rootB = GetRegistrableDomainSpan(hostB);
            return !rootA.IsEmpty && rootA.Equals(rootB, StringComparison.OrdinalIgnoreCase);
        }

        private static ReadOnlySpan<char> GetRegistrableDomainSpan(ReadOnlySpan<char> host)
        {
            int lastDot = host.LastIndexOf('.');
            if (lastDot <= 0) return host;

            ReadOnlySpan<char> beforeLast = host[..lastDot];
            int secondLastDot = beforeLast.LastIndexOf('.');
            if (secondLastDot < 0) return host;

            ReadOnlySpan<char> sld = host[(secondLastDot + 1)..lastDot];
            ReadOnlySpan<char> tld = host[(lastDot + 1)..];

            bool isMultiPartPublicSuffix = tld.Length == 2 &&
                (sld.Equals("com".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 sld.Equals("net".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 sld.Equals("org".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 sld.Equals("edu".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 sld.Equals("gov".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 sld.Equals("co".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 sld.Equals("ac".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 sld.Equals("biz".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 sld.Equals("info".AsSpan(), StringComparison.OrdinalIgnoreCase));

            if (!isMultiPartPublicSuffix)
                return host[(secondLastDot + 1)..];

            ReadOnlySpan<char> beforeSecond = host[..secondLastDot];
            int thirdLastDot = beforeSecond.LastIndexOf('.');
            return thirdLastDot < 0 ? host : host[(thirdLastDot + 1)..];
        }
    }
}
