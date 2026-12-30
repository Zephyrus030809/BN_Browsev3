#nullable enable
using System;
using System.Collections.Generic;
using System.Text;

namespace LocalMediaBrowser.Core.Navigation
{
    public enum ArchiveProvider
    {
        WaybackMachine = 0, // web.archive.org
        ArchiveToday = 1    // archive.today
    }

    /// <summary>
    /// Tiện ích tra cứu bản lưu trang web (Web Archive Lookup) phục vụ nghiên cứu:
    /// - Tự động lọc bỏ toàn bộ tham số theo dõi quảng cáo (utm_*, fbclid, gclid, msclkid...) trong O(K) không dùng Regex.
    /// - Tạo URL tra cứu 1-click mở thẳng trên web.archive.org hoặc archive.today ở thẻ mới.
    /// </summary>
    public static class ArchiveLookupService
    {
        private static readonly HashSet<string> ExactTrackingQueryKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "fbclid", "gclid", "dclid", "gbraid", "wbraid", "msclkid",
            "twclid", "ttclid", "li_fat_id", "yclid", "srsltid",
            "igshid", "igsh", "_ga", "_gl", "_hsenc", "_hsmi",
            "mkt_tok", "vero_id", "oly_anon_id", "oly_enc_id",
            "rb_clickid", "s_kwcid", "spm", "ref_src", "ref_url"
        };

        private static readonly string[] TrackingQueryPrefixes =
        {
            "utm_",
            "hsa_",
            "mtm_",
            "pk_",
            "mc_"
        };

        /// <summary>Loại bỏ các tham số tracking (utm_*, fbclid, gclid...) nhưng giữ nguyên các tham số nội dung hợp lệ.</summary>
        public static bool TryStripTrackingParameters(string? rawUrl, out string cleanUrl)
        {
            cleanUrl = string.Empty;
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;

            if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
                return false;

            if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var keptQueryParts = new List<string>();
            string rawQuery = uri.Query;
            if (!string.IsNullOrEmpty(rawQuery) && rawQuery.Length > 1)
            {
                string[] pairs = rawQuery.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
                foreach (string pair in pairs)
                {
                    int eq = pair.IndexOf('=');
                    string rawKey = eq >= 0 ? pair[..eq] : pair;
                    string key = rawKey;
                    try { key = Uri.UnescapeDataString(rawKey); } catch { }

                    if (IsTrackingParameterKey(key))
                        continue;

                    keptQueryParts.Add(pair);
                }
            }

            var sb = new StringBuilder();
            sb.Append(uri.Scheme.ToLowerInvariant())
              .Append("://")
              .Append(uri.Authority)
              .Append(uri.AbsolutePath);

            if (keptQueryParts.Count > 0)
            {
                sb.Append('?').Append(string.Join('&', keptQueryParts));
            }

            // Giữ lại anchor nội dung thông thường nhưng xoá bỏ fragment theo dõi (#utm_... / #fbclid=...)
            if (!string.IsNullOrEmpty(uri.Fragment) && uri.Fragment.Length > 1)
            {
                string fragBody = uri.Fragment[1..];
                if (!IsTrackingFragment(fragBody))
                {
                    sb.Append(uri.Fragment);
                }
            }

            cleanUrl = sb.ToString();
            return true;
        }

        public static bool TryBuildArchiveLookupUrl(
            string? rawUrl,
            ArchiveProvider provider,
            out string archiveLookupUrl,
            out string sanitizedTargetUrl)
        {
            archiveLookupUrl = string.Empty;
            if (!TryStripTrackingParameters(rawUrl, out sanitizedTargetUrl))
                return false;

            archiveLookupUrl = provider switch
            {
                ArchiveProvider.ArchiveToday => $"https://archive.today/newest/{sanitizedTargetUrl}",
                _ => $"https://web.archive.org/web/{sanitizedTargetUrl}"
            };

            return true;
        }

        private static bool IsTrackingParameterKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            key = key.Trim();

            if (ExactTrackingQueryKeys.Contains(key))
                return true;

            for (int i = 0; i < TrackingQueryPrefixes.Length; i++)
            {
                if (key.StartsWith(TrackingQueryPrefixes[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool IsTrackingFragment(string fragmentBody)
        {
            int eq = fragmentBody.IndexOf('=');
            if (eq <= 0) return false;
            string firstKey = fragmentBody[..eq];
            return IsTrackingParameterKey(firstKey);
        }
    }
}
