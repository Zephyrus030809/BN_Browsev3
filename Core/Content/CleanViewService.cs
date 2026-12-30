#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalMediaBrowser.Core.Configuration;

namespace LocalMediaBrowser.Core.Content
{
    /// <summary>
    /// Quản lý chế độ đọc tập trung (Reader / Clean View) theo từng tên miền với độ trễ O(1) trên luồng UI:
    /// - Không chạy Regex hay đọc/ghi đĩa trên UI Thread (bảo toàn 1% low FPS).
    /// - Bơm CSS/JS siêu nhẹ qua AddScriptToExecuteOnDocumentCreatedAsync để:
    ///   (1) Ẩn các ad pop-up / modal / backdrop chắn ngang màn hình.
    ///   (2) Gỡ bỏ hiệu ứng làm mờ nền (filter / backdrop-filter: blur) trên vùng bài viết.
    ///   (3) Đảm bảo html, body luôn giữ overflow: auto để cuộn mượt không bị khóa.
    /// </summary>
    public sealed class CleanViewService
    {
        private static string StorageFilePath => AureliusPaths.CleanViewDomainsFilePath;

        private readonly object _sync = new();
        private readonly HashSet<string> _enabledDomains = new(StringComparer.OrdinalIgnoreCase);
        private string? _cachedDocumentCreatedScript;
        private int _loadStarted;
        private int _savePending;

        private static readonly Lazy<CleanViewService> _instance = new(() => new CleanViewService());
        public static CleanViewService Instance => _instance.Value;

        private CleanViewService()
        {
        }

        /// <summary>Nạp danh sách tên miền đã bật Clean View ở luồng nền, hoàn toàn không chặn UI Thread.</summary>
        public void StartBackgroundLoad(Action? onLoaded = null)
        {
            if (Interlocked.Exchange(ref _loadStarted, 1) != 0) return;

            _ = Task.Run(() =>
            {
                try
                {
                    if (!File.Exists(StorageFilePath)) return;
                    string json = File.ReadAllText(StorageFilePath, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<List<string>>(json);
                    if (loaded == null || loaded.Count == 0) return;

                    bool anyAdded = false;
                    lock (_sync)
                    {
                        foreach (var raw in loaded)
                        {
                            string norm = NormalizeDomainKey(raw);
                            if (!string.IsNullOrEmpty(norm) && _enabledDomains.Add(norm))
                                anyAdded = true;
                        }

                        if (anyAdded)
                            _cachedDocumentCreatedScript = BuildScriptFromDomainsLocked();
                    }

                    if (anyAdded)
                        onLoaded?.Invoke();
                }
                catch
                {
                    // Bỏ qua nếu tệp cấu hình chưa tồn tại hoặc bị hỏng
                }
            });
        }

        /// <summary>Trích xuất khóa tên miền chuẩn hóa (chữ thường, bỏ www., không dùng Regex) trong O(1).</summary>
        public static bool TryExtractDomainKey(string? urlOrHost, out string domainKey)
        {
            domainKey = string.Empty;
            if (string.IsNullOrWhiteSpace(urlOrHost)) return false;

            ReadOnlySpan<char> span = urlOrHost.AsSpan().Trim();
            ReadOnlySpan<char> host;

            if (AdBlockEngine.TryExtractHostAndPath(span, out ReadOnlySpan<char> parsedHost, out _))
            {
                host = parsedHost;
            }
            else if (Uri.TryCreate(urlOrHost, UriKind.Absolute, out var uri) &&
                     (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                      uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                host = uri.IdnHost.AsSpan();
            }
            else
            {
                return false;
            }

            string normalized = NormalizeDomainKey(host);
            if (string.IsNullOrEmpty(normalized)) return false;

            domainKey = normalized;
            return true;
        }

        private static string NormalizeDomainKey(ReadOnlySpan<char> host)
        {
            host = host.Trim().Trim('.');
            if (host.IsEmpty) return string.Empty;

            if (host.StartsWith("www.".AsSpan(), StringComparison.OrdinalIgnoreCase) && host.Length > 4)
                host = host[4..];

            return host.IsEmpty ? string.Empty : host.ToString().ToLowerInvariant();
        }

        /// <summary>Kiểm tra tên miền của URL có đang bật Clean View hay không (hỗ trợ khớp cả subdomain).</summary>
        public bool IsEnabledForUrl(string? url)
        {
            if (!TryExtractDomainKey(url, out string host)) return false;
            return IsDomainEnabled(host);
        }

        public bool IsDomainEnabled(string? hostOrDomain)
        {
            if (string.IsNullOrWhiteSpace(hostOrDomain)) return false;
            string current = NormalizeDomainKey(hostOrDomain.AsSpan());
            if (string.IsNullOrEmpty(current)) return false;

            lock (_sync)
            {
                if (_enabledDomains.Count == 0) return false;
                if (_enabledDomains.Contains(current)) return true;

                int dot = current.IndexOf('.');
                while (dot > 0 && dot < current.Length - 1)
                {
                    string parent = current[(dot + 1)..];
                    if (parent.IndexOf('.') > 0 && _enabledDomains.Contains(parent))
                        return true;
                    dot = current.IndexOf('.', dot + 1);
                }

                return false;
            }
        }

        /// <summary>Bật / tắt Clean View cho tên miền của URL hiện tại và lưu nền xuống đĩa.</summary>
        public bool ToggleForUrl(string? url, out string domainKey)
        {
            if (!TryExtractDomainKey(url, out domainKey))
                return false;

            string targetKey = domainKey;
            bool nowEnabled;
            lock (_sync)
            {
                // Nếu một miền cha đã bật sẵn, gỡ cả miền cha để thao tác tắt có hiệu lực ngay lập tức
                var matchingEntries = _enabledDomains
                    .Where(d => string.Equals(d, targetKey, StringComparison.OrdinalIgnoreCase) ||
                                targetKey.EndsWith("." + d, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (matchingEntries.Count > 0)
                {
                    foreach (var entry in matchingEntries)
                        _enabledDomains.Remove(entry);
                    nowEnabled = false;
                }
                else
                {
                    _enabledDomains.Add(domainKey);
                    nowEnabled = true;
                }

                _cachedDocumentCreatedScript = BuildScriptFromDomainsLocked();
            }

            QueueBackgroundSave();
            return nowEnabled;
        }

        /// <summary>
        /// Trả về script đã cache sẵn để đăng ký qua CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync.
        /// Trả về null nếu chưa có tên miền nào bật Clean View để không tốn chu kỳ xử lý trên mọi trang.
        /// </summary>
        public string? BuildDocumentCreatedScript()
        {
            lock (_sync)
            {
                return _cachedDocumentCreatedScript;
            }
        }

        /// <summary>Script bật hoặc gỡ Clean View tức thì ngay trên trang đang mở mà không bắt buộc tải lại trang.</summary>
        public static string BuildImmediateToggleScript(bool enable)
        {
            return enable ? ImmediateEnableScript : ImmediateDisableScript;
        }

        private void QueueBackgroundSave()
        {
            if (Interlocked.Exchange(ref _savePending, 1) != 0) return;

            _ = Task.Run(async () =>
            {
                await Task.Delay(250).ConfigureAwait(false);
                Interlocked.Exchange(ref _savePending, 0);

                string[] snapshot;
                lock (_sync)
                {
                    snapshot = _enabledDomains.OrderBy(d => d, StringComparer.Ordinal).ToArray();
                }

                try
                {
                    string? dir = Path.GetDirectoryName(StorageFilePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    string json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
                    await File.WriteAllTextAsync(StorageFilePath, json, new UTF8Encoding(false)).ConfigureAwait(false);
                }
                catch
                {
                    // Không ảnh hưởng luồng chính nếu ổ đĩa bận tạm thời
                }
            });
        }

        private string? BuildScriptFromDomainsLocked()
        {
            if (_enabledDomains.Count == 0) return null;

            string domainsJsonArray = JsonSerializer.Serialize(_enabledDomains.ToArray());
            return $$"""
                (() => {
                  try {
                    const ENABLED = new Set({{domainsJsonArray}});
                    let host = (window.location && window.location.hostname ? window.location.hostname : '').toLowerCase();
                    if (host.startsWith('www.') && host.length > 4) host = host.slice(4);
                    if (!host) return;

                    let matched = ENABLED.has(host);
                    if (!matched) {
                      let dot = host.indexOf('.');
                      while (dot > 0 && dot < host.length - 1) {
                        const parent = host.slice(dot + 1);
                        if (parent.indexOf('.') > 0 && ENABLED.has(parent)) { matched = true; break; }
                        dot = host.indexOf('.', dot + 1);
                      }
                    }
                    if (!matched) return;
                  } catch (_) { return; }

                  {{CoreCleanViewPayloadJs}}
                })();
                """;
        }

        // CSS & JS lõi siêu nhẹ: không lắng nghe sự kiện scroll/mousemove, không quét subtree sâu,
        // chỉ dùng CSS cấp trình duyệt + lượt quét phần tử con trực tiếp của body có điều tiết requestAnimationFrame.
        private const string CoreCleanViewPayloadJs = """
            if (window.__bnCleanViewActive) return;
            window.__bnCleanViewActive = true;

            const STYLE_ID = 'bn-clean-view-style';
            const CLEAN_CSS = `
              html, body {
                overflow: auto !important;
                overflow-x: hidden !important;
                overflow-y: auto !important;
                position: static !important;
                height: auto !important;
                max-height: none !important;
                touch-action: auto !important;
                overscroll-behavior: auto !important;
                scroll-behavior: smooth;
                pointer-events: auto !important;
              }
              html, body, main, article, [role="main"], [itemprop="articleBody"],
              #content, #main, #main-content, #article, #primary,
              .content, .main-content, .article, .article-body, .article-content,
              .post-content, .entry-content, .story-body, .detail-content, .fck_detail,
              body > div, main *, article *, [style*="blur("] {
                filter: none !important;
                -webkit-filter: none !important;
                backdrop-filter: none !important;
                -webkit-backdrop-filter: none !important;
              }
              main, article, [role="main"], [itemprop="articleBody"],
              .article-body, .article-content, .post-content, .entry-content, .story-body, .detail-content, .fck_detail {
                max-height: none !important;
                overflow: visible !important;
                mask-image: none !important;
                -webkit-mask-image: none !important;
                user-select: text !important;
                -webkit-user-select: text !important;
                pointer-events: auto !important;
              }
              .modal-backdrop, .popup-backdrop, .overlay-backdrop,
              .tp-modal, .tp-backdrop, .fc-ab-root, .fc-dialog-overlay,
              .nytc---modal-window, .piano-modal,
              [id*="adblock-modal" i], [class*="adblock-modal" i],
              [id*="paywall-modal" i], [class*="paywall-modal" i],
              [id*="paywall-overlay" i], [class*="paywall-overlay" i],
              [id*="subscribe-modal" i], [class*="subscribe-modal" i],
              [id*="newsletter-modal" i], [class*="newsletter-modal" i],
              [id*="popup-ad" i], [class*="popup-ad" i],
              [id*="interstitial-ad" i], [class*="interstitial-ad" i],
              [id*="ad-modal" i], [class*="ad-modal" i],
              [id*="ad-popup" i], [class*="ad-popup" i],
              [id*="catfish" i], [class*="catfish" i],
              [data-bn-clean-hidden="1"] {
                display: none !important;
                visibility: hidden !important;
                opacity: 0 !important;
                pointer-events: none !important;
              }
            `;

            const ensureStyle = () => {
              if (document.getElementById(STYLE_ID)) return;
              const target = document.head || document.documentElement;
              if (!target) return;
              const st = document.createElement('style');
              st.id = STYLE_ID;
              st.textContent = CLEAN_CSS;
              target.appendChild(st);
            };

            const SCROLL_LOCK_CLASSES = [
              'modal-open', 'no-scroll', 'noscroll', 'overflow-hidden',
              'scroll-locked', 'lock-scroll', 'is-locked', 'tp-modal-open', ' popup-open'
            ];
            const BLOCKING_HINT_RE = /(modal|popup|overlay|backdrop|paywall|adblock|interstitial|newsletter|subscribe|gate|wall|dialog|banner-ad|promo-box)/i;

            const unlockDocumentScroll = () => {
              const docEl = document.documentElement;
              const body = document.body;
              if (!docEl) return;

              let restoreY = -1;
              if (body && body.style) {
                if (body.style.position === 'fixed' && body.style.top) {
                  const topVal = parseInt(body.style.top, 10);
                  if (!Number.isNaN(topVal) && topVal < 0) restoreY = -topVal;
                }
                if (body.style.overflow || body.style.overflowY || body.style.position === 'fixed') {
                  body.style.removeProperty('overflow');
                  body.style.removeProperty('overflow-y');
                  body.style.removeProperty('position');
                  body.style.removeProperty('top');
                  body.style.removeProperty('height');
                }
              }

              if (docEl.style && (docEl.style.overflow || docEl.style.overflowY)) {
                docEl.style.removeProperty('overflow');
                docEl.style.removeProperty('overflow-y');
                docEl.style.removeProperty('height');
              }

              for (let i = 0; i < SCROLL_LOCK_CLASSES.length; i++) {
                const cls = SCROLL_LOCK_CLASSES[i].trim();
                if (docEl.classList && docEl.classList.contains(cls)) docEl.classList.remove(cls);
                if (body && body.classList && body.classList.contains(cls)) body.classList.remove(cls);
              }

              if (restoreY > 0) window.scrollTo(0, restoreY);
            };

            const isProtectedContentContainer = (el, primaryNode) => {
              const tag = el.tagName;
              if (tag === 'MAIN' || tag === 'ARTICLE' || tag === 'HEADER' || tag === 'NAV') return true;
              if (primaryNode && (el === primaryNode || el.contains(primaryNode))) return true;
              if (el.querySelector && el.querySelector('article, main, video')) return true;
              return false;
            };

            const sweepBlockingOverlays = () => {
              if (!window.__bnCleanViewActive) return;
              ensureStyle();
              unlockDocumentScroll();

              const body = document.body;
              if (!body) return;

              const vw = Math.max(window.innerWidth || 0, 320);
              const vh = Math.max(window.innerHeight || 0, 240);
              const primary = document.querySelector('article, main, [role="main"], [itemprop="articleBody"], .article-body, .post-content, .fck_detail');

              const candidates = new Set();
              const children = body.children;
              for (let i = 0; i < children.length && i < 60; i++) candidates.add(children[i]);
              const dialogs = document.querySelectorAll('[role="dialog"], [aria-modal="true"]');
              for (let i = 0; i < dialogs.length && i < 20; i++) candidates.add(dialogs[i]);

              candidates.forEach((el) => {
                if (!el || !el.tagName || el.id === STYLE_ID) return;
                const tag = el.tagName;
                if (tag === 'SCRIPT' || tag === 'STYLE' || tag === 'LINK') return;
                if (el.getAttribute('data-bn-clean-hidden') === '1') return;
                if (isProtectedContentContainer(el, primary)) return;

                const cs = window.getComputedStyle(el);
                if (cs.display === 'none' || cs.visibility === 'hidden') return;

                if (cs.filter && cs.filter.includes('blur')) {
                  el.style.setProperty('filter', 'none', 'important');
                }

                const pos = cs.position;
                if (pos !== 'fixed' && pos !== 'sticky') return;

                const z = parseInt(cs.zIndex, 10) || 0;
                const rect = el.getBoundingClientRect();
                if (rect.width <= 0 || rect.height <= 0) return;

                // Không ẩn thanh điều hướng mảnh ở đỉnh trang
                if (rect.top <= 12 && rect.height <= 108 && rect.width >= vw * 0.7) return;

                const coversScreen = rect.width >= vw * 0.55 && rect.height >= vh * 0.45 && (z >= 30 || el.getAttribute('aria-modal') === 'true');
                const attrText = ((el.id || '') + ' ' + (typeof el.className === 'string' ? el.className : '')).slice(0, 260);
                const hasModalHint = BLOCKING_HINT_RE.test(attrText) && rect.height >= 110 && z >= 20;

                if (coversScreen || hasModalHint) {
                  el.setAttribute('data-bn-clean-hidden', '1');
                }
              });
            };

            let rafScheduled = false;
            let lastSweepTs = 0;
            const scheduleSweep = () => {
              if (!window.__bnCleanViewActive || rafScheduled) return;
              const now = performance.now();
              const delay = Math.max(0, 220 - (now - lastSweepTs));
              rafScheduled = true;
              setTimeout(() => {
                requestAnimationFrame(() => {
                  rafScheduled = false;
                  lastSweepTs = performance.now();
                  try { sweepBlockingOverlays(); } catch (_) {}
                });
              }, delay);
            };

            ensureStyle();

            let observer = null;
            const attachShallowObserver = () => {
              if (observer || !document.documentElement) return;
              observer = new MutationObserver((mutations) => {
                for (let i = 0; i < mutations.length; i++) {
                  const m = mutations[i];
                  if (m.type === 'attributes' || (m.addedNodes && m.addedNodes.length > 0)) {
                    scheduleSweep();
                    break;
                  }
                }
              });

              observer.observe(document.documentElement, { attributes: true, attributeFilter: ['class', 'style'] });
              if (document.body) {
                observer.observe(document.body, { childList: true, attributes: true, attributeFilter: ['class', 'style'] });
              }
            };

            if (document.readyState === 'loading') {
              document.addEventListener('DOMContentLoaded', () => {
                attachShallowObserver();
                scheduleSweep();
              }, { once: true });
            } else {
              attachShallowObserver();
              scheduleSweep();
            }

            window.addEventListener('load', () => {
              attachShallowObserver();
              scheduleSweep();
              setTimeout(scheduleSweep, 1200);
            }, { once: true });

            window.__bnDisableCleanView = () => {
              window.__bnCleanViewActive = false;
              if (observer) { try { observer.disconnect(); } catch (_) {} observer = null; }
              document.getElementById(STYLE_ID)?.remove();
              document.querySelectorAll('[data-bn-clean-hidden="1"]').forEach((el) => {
                el.removeAttribute('data-bn-clean-hidden');
              });
            };
            """;

        private const string ImmediateEnableScript =
            "(() => { try { " + CoreCleanViewPayloadJs + " } catch (_) {} })();";

        private const string ImmediateDisableScript = """
            (() => {
              try {
                if (typeof window.__bnDisableCleanView === 'function') {
                  window.__bnDisableCleanView();
                } else {
                  window.__bnCleanViewActive = false;
                  document.getElementById('bn-clean-view-style')?.remove();
                  document.querySelectorAll('[data-bn-clean-hidden="1"]').forEach((el) => el.removeAttribute('data-bn-clean-hidden'));
                }
              } catch (_) {}
            })();
            """;
    }
}
