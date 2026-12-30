#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace LocalMediaBrowser
{
    public enum AppThemeMode
    {
        DarkLiquidGlass = 0,
        LightSunriseOrange = 1
    }

    public enum MediaLengthStatus
    {
        Unknown = 0,
        Normal = 1,
        LikelyPreview = 2,
        ConfirmedPreview = 3,
        PartialLargeSource = 4
    }

    public enum DownloadQualityTier
    {
        HighVideo = 0,   // 1080p / 2K / 4K + tự động ghép âm thanh qua FFmpeg
        LowVideo = 1,    // 720p / 480p / 360p
        HighAudio = 2,   // MP3 320kbps / M4A 256kbps
        LowAudio = 3     // MP3 128kbps / M4A 64kbps
    }

    public sealed class DownloadQualitySelection
    {
        public DownloadQualityTier Tier { get; set; } = DownloadQualityTier.HighVideo;

        /// <summary>Giới hạn chiều cao video tối đa (vd. 2160, 1440, 1080 cho HighVideo; 720, 480, 360 cho LowVideo; 0 cho Audio).</summary>
        public int MaxHeight { get; set; } = 2160;

        /// <summary>"mp3" hoặc "m4a" khi tải chế độ âm thanh.</summary>
        public string AudioFormat { get; set; } = "mp3";

        /// <summary>320 / 256 cho HighAudio; 128 / 64 cho LowAudio.</summary>
        public int AudioBitrateKbps { get; set; } = 320;

        public bool IsAudioOnly => Tier is DownloadQualityTier.HighAudio or DownloadQualityTier.LowAudio;

        public string OutputExtension => IsAudioOnly ? "." + AudioFormat.ToLowerInvariant() : ".mp4";

        public string DisplayLabel => Tier switch
        {
            DownloadQualityTier.HighVideo => MaxHeight >= 2160
                ? "High-Quality Video (4K / 2K / 1080p + FFmpeg Mux)"
                : $"High-Quality Video ({MaxHeight}p + FFmpeg Mux)",
            DownloadQualityTier.LowVideo => $"Low-Quality Video ({MaxHeight}p)",
            DownloadQualityTier.HighAudio => $"High-Quality Audio ({AudioFormat.ToUpperInvariant()} {AudioBitrateKbps}kbps)",
            DownloadQualityTier.LowAudio => $"Low-Quality Audio ({AudioFormat.ToUpperInvariant()} {AudioBitrateKbps}kbps)",
            _ => "High-Quality Video"
        };
    }

    public enum NetworkResourceCategory
    {
        Media = 0,
        Document = 1,
        ExecutableOrOther = 2
    }

    public class DetectedMediaItem : INotifyPropertyChanged
    {
        private static readonly Brush MediaBadgeBg = FreezeModelBrush(Color.FromArgb(0x2E, 0x10, 0xB9, 0x81));
        private static readonly Brush MediaBadgeFg = FreezeModelBrush(Color.FromRgb(0x6E, 0xE7, 0xB7));
        private static readonly Brush DocBadgeBg = FreezeModelBrush(Color.FromArgb(0x30, 0x38, 0xBD, 0xF8));
        private static readonly Brush DocBadgeFg = FreezeModelBrush(Color.FromRgb(0x7D, 0xD3, 0xFC));
        private static readonly Brush DangerBadgeBg = FreezeModelBrush(Color.FromArgb(0x38, 0xEF, 0x44, 0x44));
        private static readonly Brush DangerBadgeFg = FreezeModelBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
        private static readonly Brush DirectActionBtnBg = FreezeModelBrush(Color.FromArgb(0xCC, 0x02, 0x84, 0xC7));
        private static readonly Brush MediaActionBtnBg = FreezeModelBrush(Color.FromArgb(0xCC, 0x10, 0xB9, 0x81));

        private static SolidColorBrush FreezeModelBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private string _pageTitle = string.Empty;
        private string _fileNameHint = string.Empty;
        private string _sourceBadge = "VIDEO";
        private string _contentType = string.Empty;
        private string _detectedExtension = string.Empty;
        private string _metaSummary = string.Empty;
        private string _inspectorTooltip = string.Empty;
        private long _contentLengthBytes;
        private int _width;
        private int _height;
        private double _durationSeconds;
        private NetworkResourceCategory _category = NetworkResourceCategory.Media;
        private bool _isDirectFileResource;
        private bool _isDangerousExecutable;
        private bool _isCrossDomainResource;

        // ── Preview Detector & Partial Range Properties ──
        private double? _estimatedDurationSeconds;
        private int? _segmentCount;
        private long? _playlistSizeBytes;
        private long? _totalContentLength;
        private bool _isPartialRange;
        private bool? _hasEndList;
        private int? _maxResolutionHeight;
        private bool _hasPreviewUrlHint;
        private MediaLengthStatus _lengthStatus = MediaLengthStatus.Unknown;
        private string _previewReason = string.Empty;

        public string CleanUrl { get; set; } = string.Empty;
        public string RawUrl { get; set; } = string.Empty;
        public string PageUrl { get; set; } = string.Empty;

        public string PageTitle
        {
            get => _pageTitle;
            set
            {
                if (_pageTitle == value) return;
                _pageTitle = value;
                OnPropertyChanged(nameof(PageTitle));
                OnPropertyChanged(nameof(DisplayTitle));
            }
        }

        public string FileNameHint
        {
            get => _fileNameHint;
            set
            {
                if (_fileNameHint == value) return;
                _fileNameHint = value;
                OnPropertyChanged(nameof(FileNameHint));
                OnPropertyChanged(nameof(DisplayTitle));
            }
        }

        public string DisplayTitle
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_fileNameHint) &&
                    (_isDirectFileResource || string.IsNullOrWhiteSpace(_pageTitle) || _pageTitle.StartsWith("Video_", StringComparison.Ordinal)))
                {
                    return _fileNameHint;
                }

                return !string.IsNullOrWhiteSpace(_pageTitle) ? _pageTitle : (_fileNameHint.Length > 0 ? _fileNameHint : "Resource");
            }
        }

        public string SourceBadge
        {
            get => _sourceBadge;
            set
            {
                if (_sourceBadge == value) return;
                _sourceBadge = value;
                OnPropertyChanged(nameof(SourceBadge));
            }
        }

        public NetworkResourceCategory Category
        {
            get => _category;
            set
            {
                if (_category == value) return;
                _category = value;
                OnPropertyChanged(nameof(Category));
                OnPropertyChanged(nameof(BadgeBackground));
                OnPropertyChanged(nameof(BadgeForeground));
            }
        }

        public string ContentType
        {
            get => _contentType;
            set
            {
                if (_contentType == value) return;
                _contentType = value;
                OnPropertyChanged(nameof(ContentType));
                RefreshMetaSummary();
            }
        }

        public long ContentLengthBytes
        {
            get => _contentLengthBytes;
            set
            {
                if (_contentLengthBytes == value) return;
                _contentLengthBytes = value;
                OnPropertyChanged(nameof(ContentLengthBytes));
                OnPropertyChanged(nameof(FormattedSize));
                RefreshMetaSummary();
            }
        }

        public string DetectedExtension
        {
            get => _detectedExtension;
            set
            {
                if (_detectedExtension == value) return;
                _detectedExtension = value;
                OnPropertyChanged(nameof(DetectedExtension));
            }
        }

        public bool IsDirectFileResource
        {
            get => _isDirectFileResource;
            set
            {
                if (_isDirectFileResource == value) return;
                _isDirectFileResource = value;
                OnPropertyChanged(nameof(IsDirectFileResource));
                OnPropertyChanged(nameof(DisplayTitle));
                OnPropertyChanged(nameof(ActionButtonText));
                OnPropertyChanged(nameof(ActionButtonBackground));
            }
        }

        public bool IsDangerousExecutable
        {
            get => _isDangerousExecutable;
            set
            {
                if (_isDangerousExecutable == value) return;
                _isDangerousExecutable = value;
                OnPropertyChanged(nameof(IsDangerousExecutable));
                OnPropertyChanged(nameof(BadgeBackground));
                OnPropertyChanged(nameof(BadgeForeground));
                OnPropertyChanged(nameof(WarningBadgeVisibility));
                OnPropertyChanged(nameof(WarningShortBadge));
            }
        }

        public bool IsCrossDomainResource
        {
            get => _isCrossDomainResource;
            set
            {
                if (_isCrossDomainResource == value) return;
                _isCrossDomainResource = value;
                OnPropertyChanged(nameof(IsCrossDomainResource));
                OnPropertyChanged(nameof(WarningBadgeVisibility));
                OnPropertyChanged(nameof(WarningShortBadge));
            }
        }

        public string MetaSummary
        {
            get => _metaSummary;
            set
            {
                if (_metaSummary == value) return;
                _metaSummary = value;
                OnPropertyChanged(nameof(MetaSummary));
            }
        }

        public string InspectorTooltip
        {
            get => _inspectorTooltip;
            private set
            {
                if (_inspectorTooltip == value) return;
                _inspectorTooltip = value;
                OnPropertyChanged(nameof(InspectorTooltip));
            }
        }

        public bool IsHls { get; set; }
        public bool IsMpd { get; set; }
        public bool RequiresYtDlp { get; set; }

        public int Width
        {
            get => _width;
            set { _width = value; RefreshMetaSummary(); }
        }

        public int Height
        {
            get => _height;
            set { _height = value; RefreshMetaSummary(); }
        }

        public double DurationSeconds
        {
            get => _durationSeconds;
            set
            {
                _durationSeconds = value;
                RefreshMetaSummary();
                NotifyPreviewBindingsChanged();
            }
        }

        public double? EstimatedDurationSeconds
        {
            get => _estimatedDurationSeconds;
            set
            {
                if (_estimatedDurationSeconds == value) return;
                _estimatedDurationSeconds = value;
                OnPropertyChanged(nameof(EstimatedDurationSeconds));
                RefreshMetaSummary();
                NotifyPreviewBindingsChanged();
            }
        }

        public int? SegmentCount
        {
            get => _segmentCount;
            set
            {
                if (_segmentCount == value) return;
                _segmentCount = value;
                OnPropertyChanged(nameof(SegmentCount));
                NotifyPreviewBindingsChanged();
            }
        }

        public long? PlaylistSizeBytes
        {
            get => _playlistSizeBytes;
            set
            {
                if (_playlistSizeBytes == value) return;
                _playlistSizeBytes = value;
                OnPropertyChanged(nameof(PlaylistSizeBytes));
                NotifyPreviewBindingsChanged();
            }
        }

        public long? TotalContentLength
        {
            get => _totalContentLength;
            set
            {
                if (_totalContentLength == value) return;
                _totalContentLength = value;
                OnPropertyChanged(nameof(TotalContentLength));
                OnPropertyChanged(nameof(FormattedSize));
                RefreshMetaSummary();
                NotifyPreviewBindingsChanged();
            }
        }

        public bool IsPartialRange
        {
            get => _isPartialRange;
            set
            {
                if (_isPartialRange == value) return;
                _isPartialRange = value;
                OnPropertyChanged(nameof(IsPartialRange));
                NotifyPreviewBindingsChanged();
            }
        }

        public bool? HasEndList
        {
            get => _hasEndList;
            set
            {
                if (_hasEndList == value) return;
                _hasEndList = value;
                OnPropertyChanged(nameof(HasEndList));
                NotifyPreviewBindingsChanged();
            }
        }

        public int? MaxResolutionHeight
        {
            get => _maxResolutionHeight;
            set
            {
                if (_maxResolutionHeight == value) return;
                _maxResolutionHeight = value;
                OnPropertyChanged(nameof(MaxResolutionHeight));
                RefreshMetaSummary();
                NotifyPreviewBindingsChanged();
            }
        }

        public bool HasPreviewUrlHint
        {
            get => _hasPreviewUrlHint;
            set
            {
                if (_hasPreviewUrlHint == value) return;
                _hasPreviewUrlHint = value;
                OnPropertyChanged(nameof(HasPreviewUrlHint));
                NotifyPreviewBindingsChanged();
            }
        }

        public MediaLengthStatus LengthStatus
        {
            get => _lengthStatus;
            set
            {
                if (_lengthStatus == value) return;
                _lengthStatus = value;
                OnPropertyChanged(nameof(LengthStatus));
                NotifyPreviewBindingsChanged();
            }
        }

        public string PreviewReason
        {
            get => _previewReason;
            set
            {
                if (_previewReason == value) return;
                _previewReason = value;
                OnPropertyChanged(nameof(PreviewReason));
                RefreshMetaSummary();
                NotifyPreviewBindingsChanged();
            }
        }

        public Visibility PreviewBadgeVisibility =>
            _lengthStatus is MediaLengthStatus.ConfirmedPreview or MediaLengthStatus.LikelyPreview
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility PartialLargeBadgeVisibility =>
            _lengthStatus == MediaLengthStatus.PartialLargeSource
                ? Visibility.Visible
                : Visibility.Collapsed;

        public string PreviewBadgeText
        {
            get
            {
                double? secs = _estimatedDurationSeconds ?? (_durationSeconds > 0 ? _durationSeconds : null);
                string durPart = secs.HasValue ? $" ~{Math.Max(1, Math.Round(secs.Value)):0}s" : string.Empty;
                return _lengthStatus == MediaLengthStatus.ConfirmedPreview
                    ? $"Preview{durPart}"
                    : $"Likely Preview{durPart}";
            }
        }

        public string PartialLargeBadgeText
        {
            get
            {
                long len = _totalContentLength ?? _contentLengthBytes;
                return $"Full Stream ({FormatByteSize(len)})";
            }
        }

        public string PreviewBadgeTooltip
        {
            get
            {
                if (_lengthStatus is MediaLengthStatus.ConfirmedPreview or MediaLengthStatus.LikelyPreview)
                {
                    double? secs = _estimatedDurationSeconds ?? (_durationSeconds > 0 ? _durationSeconds : null);
                    int? resH = _maxResolutionHeight ?? (_height > 0 ? _height : null);
                    string durStr = secs.HasValue ? $"~{secs.Value:F1}s" : "Unknown";
                    string segStr = _segmentCount.HasValue
                        ? $"{_segmentCount.Value} segments{(_hasEndList == true ? " (#EXT-X-ENDLIST)" : string.Empty)}"
                        : "Direct file";
                    string sizeStr = _playlistSizeBytes.HasValue
                        ? $"{_playlistSizeBytes.Value:N0} B playlist"
                        : ((_totalContentLength ?? _contentLengthBytes) > 0
                            ? FormatByteSize(_totalContentLength ?? _contentLengthBytes)
                            : "n/a");
                    string resStr = resH.HasValue && resH.Value > 0 ? $"{resH.Value}p" : "n/a";

                    return "The server only returned a preview, not the full stream\n" +
                           $"• Estimated Duration: {durStr}\n" +
                           $"• Segments: {segStr}\n" +
                           $"• Size / Range: {sizeStr}\n" +
                           $"• Max Resolution: {resStr}\n" +
                           $"• Detail: {(string.IsNullOrWhiteSpace(_previewReason) ? "Short bounded stream" : _previewReason)}";
                }

                if (_lengthStatus == MediaLengthStatus.PartialLargeSource)
                {
                    long total = _totalContentLength ?? _contentLengthBytes;
                    return "Full original stream detected via HTTP 206 Partial Content\n" +
                           $"• Total Size: {FormatByteSize(total)} ({total:N0} bytes)\n" +
                           $"• Detail: {_previewReason}\n" +
                           "• Click 1-Click Full Download to fetch all byte ranges with session headers.";
                }

                return string.Empty;
            }
        }

        private void NotifyPreviewBindingsChanged()
        {
            OnPropertyChanged(nameof(PreviewBadgeVisibility));
            OnPropertyChanged(nameof(PartialLargeBadgeVisibility));
            OnPropertyChanged(nameof(PreviewBadgeText));
            OnPropertyChanged(nameof(PartialLargeBadgeText));
            OnPropertyChanged(nameof(PreviewBadgeTooltip));
        }

        public string FormattedSize => FormatByteSize(_totalContentLength ?? _contentLengthBytes, IsHls || IsMpd || RequiresYtDlp);

        public string ResourceHost => Uri.TryCreate(RawUrl, UriKind.Absolute, out var u) ? u.IdnHost : string.Empty;

        public string ActionButtonText => _isDirectFileResource ? "Tải đa luồng" : "Chọn chất lượng ▾";

        public Brush ActionButtonBackground => _isDangerousExecutable
            ? DangerBadgeBg
            : (_isDirectFileResource ? DirectActionBtnBg : MediaActionBtnBg);

        public Brush BadgeBackground => _isDangerousExecutable || _category == NetworkResourceCategory.ExecutableOrOther
            ? DangerBadgeBg
            : (_category == NetworkResourceCategory.Document ? DocBadgeBg : MediaBadgeBg);

        public Brush BadgeForeground => _isDangerousExecutable || _category == NetworkResourceCategory.ExecutableOrOther
            ? DangerBadgeFg
            : (_category == NetworkResourceCategory.Document ? DocBadgeFg : MediaBadgeFg);

        public Visibility WarningBadgeVisibility =>
            (_isDangerousExecutable || _isCrossDomainResource) ? Visibility.Visible : Visibility.Collapsed;

        public string WarningShortBadge =>
            _isDangerousExecutable ? "⚠ EXEC" : (_isCrossDomainResource ? "⚠ CROSS-DOMAIN" : string.Empty);

        public Dictionary<string, string> RequestHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public ObservableCollection<VideoQualityOption> Qualities { get; set; } = new();
        public VideoQualityOption? SelectedQuality { get; set; }

        public static string FormatByteSize(long bytes, bool isStreamManifest = false)
        {
            if (bytes <= 0) return isStreamManifest ? "Stream" : "Kích thước động";
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:F1} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:F1} MB";
            double gb = mb / 1024.0;
            return $"{gb:F2} GB";
        }

        public void RefreshMetaSummary()
        {
            var parts = new List<string>();

            long effectiveBytes = _totalContentLength ?? _contentLengthBytes;
            if (effectiveBytes > 0)
                parts.Add(FormatByteSize(effectiveBytes));
            else if (IsHls || IsMpd || RequiresYtDlp)
                parts.Add("Stream");

            if (!string.IsNullOrWhiteSpace(_contentType))
                parts.Add(_contentType);

            int effectiveHeight = _maxResolutionHeight ?? _height;
            if (effectiveHeight > 0) parts.Add($"{effectiveHeight}p");

            double effectiveDur = _estimatedDurationSeconds ?? _durationSeconds;
            if (effectiveDur >= 1)
            {
                var ts = TimeSpan.FromSeconds(effectiveDur);
                parts.Add(ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss"));
            }

            string host = ResourceHost;
            if (!string.IsNullOrWhiteSpace(host))
                parts.Add(host);
            else if (!string.IsNullOrWhiteSpace(CleanUrl))
                parts.Add(CleanUrl);

            MetaSummary = string.Join("  •  ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

            bool hasCookie = RequestHeaders.TryGetValue("Cookie", out var ck) && !string.IsNullOrEmpty(ck);
            bool hasReferer = RequestHeaders.TryGetValue("Referer", out var rf) && !string.IsNullOrEmpty(rf);
            bool hasUa = RequestHeaders.TryGetValue("User-Agent", out var ua) && !string.IsNullOrEmpty(ua);

            InspectorTooltip =
                $"URL: {RawUrl}\n" +
                $"Content-Type: {(string.IsNullOrWhiteSpace(_contentType) ? "n/a" : _contentType)}\n" +
                $"Size: {FormattedSize}{(effectiveBytes > 0 ? $" ({effectiveBytes:N0} bytes)" : string.Empty)}\n" +
                (!string.IsNullOrWhiteSpace(_previewReason) ? $"Stream Analysis: {_previewReason}\n" : string.Empty) +
                $"Origin Page: {(string.IsNullOrWhiteSpace(PageUrl) ? "n/a" : PageUrl)}\n" +
                $"Session Headers: Cookie={(hasCookie ? "Saved" : "None")} | Referer={(hasReferer ? "Saved" : "None")} | User-Agent={(hasUa ? "Saved" : "None")}";
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public class BookmarkShortcut
    {
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
    }

    /// <summary>
    /// Represents a single starred webpage stored inside a <see cref="BookmarkFolder"/> compartment
    /// and persisted in SQLite (<c>Bookmarks</c> table).
    /// </summary>
    public sealed class BookmarkItem : INotifyPropertyChanged
    {
        private long _id;
        private string _title = string.Empty;
        private string _url = string.Empty;
        private string _normalizedUrl = string.Empty;
        private long _folderId;
        private string _folderName = string.Empty;
        private int _sortOrder;
        private DateTime _createdAt = DateTime.UtcNow;
        private DateTime _updatedAt = DateTime.UtcNow;
        private bool _isEditingTitle;
        private string _draftTitle = string.Empty;

        public long Id
        {
            get => _id;
            set { if (_id != value) { _id = value; OnPropertyChanged(nameof(Id)); } }
        }

        public string Title
        {
            get => _title;
            set
            {
                string next = value ?? string.Empty;
                if (_title == next) return;
                _title = next;
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(DisplayTitle));
            }
        }

        public string Url
        {
            get => _url;
            set
            {
                string next = value ?? string.Empty;
                if (_url == next) return;
                _url = next;
                OnPropertyChanged(nameof(Url));
                OnPropertyChanged(nameof(DisplayTitle));
                OnPropertyChanged(nameof(DomainInitial));
                OnPropertyChanged(nameof(HostSummary));
            }
        }

        public string NormalizedUrl
        {
            get => _normalizedUrl;
            set { if (_normalizedUrl != value) { _normalizedUrl = value ?? string.Empty; OnPropertyChanged(nameof(NormalizedUrl)); } }
        }

        public long FolderId
        {
            get => _folderId;
            set { if (_folderId != value) { _folderId = value; OnPropertyChanged(nameof(FolderId)); } }
        }

        public string FolderName
        {
            get => _folderName;
            set { if (_folderName != value) { _folderName = value ?? string.Empty; OnPropertyChanged(nameof(FolderName)); } }
        }

        public int SortOrder
        {
            get => _sortOrder;
            set { if (_sortOrder != value) { _sortOrder = value; OnPropertyChanged(nameof(SortOrder)); } }
        }

        public DateTime CreatedAt
        {
            get => _createdAt;
            set { if (_createdAt != value) { _createdAt = value; OnPropertyChanged(nameof(CreatedAt)); } }
        }

        public DateTime UpdatedAt
        {
            get => _updatedAt;
            set { if (_updatedAt != value) { _updatedAt = value; OnPropertyChanged(nameof(UpdatedAt)); } }
        }

        public bool IsEditingTitle
        {
            get => _isEditingTitle;
            set
            {
                if (_isEditingTitle == value) return;
                _isEditingTitle = value;
                if (value) _draftTitle = DisplayTitle;
                OnPropertyChanged(nameof(IsEditingTitle));
                OnPropertyChanged(nameof(TitleReadVisibility));
                OnPropertyChanged(nameof(TitleEditVisibility));
            }
        }

        public string DraftTitle
        {
            get => _draftTitle;
            set { if (_draftTitle != value) { _draftTitle = value ?? string.Empty; OnPropertyChanged(nameof(DraftTitle)); } }
        }

        public Visibility TitleReadVisibility => _isEditingTitle ? Visibility.Collapsed : Visibility.Visible;
        public Visibility TitleEditVisibility => _isEditingTitle ? Visibility.Visible : Visibility.Collapsed;

        public string DisplayTitle => string.IsNullOrWhiteSpace(_title) ? _url : _title;

        public string HostSummary
        {
            get
            {
                if (Uri.TryCreate(_url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
                {
                    string h = uri.Host;
                    return h.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? h[4..] : h;
                }
                return _url;
            }
        }

        public string DomainInitial
        {
            get
            {
                string host = HostSummary;
                for (int i = 0; i < host.Length; i++)
                {
                    char c = host[i];
                    if (char.IsLetterOrDigit(c))
                        return char.ToUpperInvariant(c).ToString();
                }
                return "★";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    /// <summary>
    /// Represents a compartment/folder in the "multi-compartment box" Bookmarks system
    /// (<c>BookmarkFolders</c> table in SQLite), holding an observable list of <see cref="BookmarkItem"/>s.
    /// </summary>
    public sealed class BookmarkFolder : INotifyPropertyChanged
    {
        private long _id;
        private string _name = string.Empty;
        private int _sortOrder;
        private bool _isSystemDefault;
        private DateTime _createdAt = DateTime.UtcNow;
        private bool _isExpanded = true;
        private bool _isManagerSelected;

        public BookmarkFolder()
        {
            Items.CollectionChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(Count));
                OnPropertyChanged(nameof(EmptyHintVisibility));
            };
        }

        public long Id
        {
            get => _id;
            set { if (_id != value) { _id = value; OnPropertyChanged(nameof(Id)); } }
        }

        public string Name
        {
            get => _name;
            set
            {
                string next = value ?? string.Empty;
                if (_name == next) return;
                _name = next;
                OnPropertyChanged(nameof(Name));
            }
        }

        public int SortOrder
        {
            get => _sortOrder;
            set { if (_sortOrder != value) { _sortOrder = value; OnPropertyChanged(nameof(SortOrder)); } }
        }

        public bool IsSystemDefault
        {
            get => _isSystemDefault;
            set
            {
                if (_isSystemDefault == value) return;
                _isSystemDefault = value;
                OnPropertyChanged(nameof(IsSystemDefault));
                OnPropertyChanged(nameof(CustomActionsVisibility));
            }
        }

        public DateTime CreatedAt
        {
            get => _createdAt;
            set { if (_createdAt != value) { _createdAt = value; OnPropertyChanged(nameof(CreatedAt)); } }
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value) return;
                _isExpanded = value;
                OnPropertyChanged(nameof(IsExpanded));
                OnPropertyChanged(nameof(ChevronGlyph));
                OnPropertyChanged(nameof(ExpandedItemsVisibility));
                OnPropertyChanged(nameof(EmptyHintVisibility));
            }
        }

        public bool IsManagerSelected
        {
            get => _isManagerSelected;
            set
            {
                if (_isManagerSelected == value) return;
                _isManagerSelected = value;
                OnPropertyChanged(nameof(IsManagerSelected));
            }
        }

        public ObservableCollection<BookmarkItem> Items { get; } = new();

        public int Count => Items.Count;
        public string ChevronGlyph => _isExpanded ? "▾" : "▸";
        public Visibility ExpandedItemsVisibility => _isExpanded ? Visibility.Visible : Visibility.Collapsed;
        public Visibility EmptyHintVisibility => (_isExpanded && Items.Count == 0) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CustomActionsVisibility => _isSystemDefault ? Visibility.Collapsed : Visibility.Visible;

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public enum TabUserAgentProfile
    {
        DesktopEdge = 0,
        Mobile = 1,
        Custom = 2
    }

    public enum TabReferrerPolicyMode
    {
        Default = 0,
        StrictOrigin = 1,
        NoReferrer = 2
    }

    public class BrowserTabItem : INotifyPropertyChanged
    {
        private static readonly string[] GroupColors = { "#38BDF8", "#10B981", "#A855F7", "#F59E0B" };

        private static readonly Brush[] GroupBrushes = GroupColors
            .Select(c =>
            {
                var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c));
                b.Freeze();
                return (Brush)b;
            })
            .ToArray();

        public int TabId { get; set; }

        private string _title = "Thẻ mới";
        private string _url = LocalMediaBrowser.Core.Configuration.AureliusPaths.NewTabUri;
        private bool _isPinned;
        private bool _isSelected;
        private bool _isEntering;
        private bool _isPlayingAudio;
        private bool _isSleeping;
        private bool _isDiscarded;
        private bool _keepAwakeInBackground;
        private long _blockedAdsCount;
        private int _groupIndex;
        private TabUserAgentProfile _userAgentProfile = TabUserAgentProfile.DesktopEdge;
        private string _customUserAgent = string.Empty;
        private TabReferrerPolicyMode _referrerPolicyMode = TabReferrerPolicyMode.Default;

        public TabUserAgentProfile UserAgentProfile
        {
            get => _userAgentProfile;
            set
            {
                if (_userAgentProfile == value) return;
                _userAgentProfile = value;
                OnPropertyChanged(nameof(UserAgentProfile));
            }
        }

        public string CustomUserAgent
        {
            get => _customUserAgent;
            set
            {
                if (_customUserAgent == value) return;
                _customUserAgent = value;
                OnPropertyChanged(nameof(CustomUserAgent));
            }
        }

        public TabReferrerPolicyMode ReferrerPolicyMode
        {
            get => _referrerPolicyMode;
            set
            {
                if (_referrerPolicyMode == value) return;
                _referrerPolicyMode = value;
                OnPropertyChanged(nameof(ReferrerPolicyMode));
            }
        }

        public string Title
        {
            get => _title;
            set { _title = value; OnPropertyChanged(nameof(Title)); }
        }

        public string Url
        {
            get => _url;
            set { _url = value; OnPropertyChanged(nameof(Url)); }
        }

        public bool IsPinned
        {
            get => _isPinned;
            set
            {
                _isPinned = value;
                OnPropertyChanged(nameof(IsPinned));
                OnPropertyChanged(nameof(DisplayWidth));
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; OnPropertyChanged(nameof(IsSelected)); }
        }

        public bool IsEntering
        {
            get => _isEntering;
            set { _isEntering = value; OnPropertyChanged(nameof(IsEntering)); }
        }

        /// <summary>True khi trang trong thẻ đang phát âm thanh (kể cả khi bị mute — theo CoreWebView2.IsDocumentPlayingAudio).</summary>
        public bool IsPlayingAudio
        {
            get => _isPlayingAudio;
            set
            {
                if (_isPlayingAudio == value) return;
                _isPlayingAudio = value;
                OnPropertyChanged(nameof(IsPlayingAudio));
                NotifyStateBadgeChanged();
            }
        }

        /// <summary>True khi thẻ nền đang ở trạng thái ngủ qua CoreWebView2.TrySuspendAsync().</summary>
        public bool IsSleeping
        {
            get => _isSleeping;
            set
            {
                if (_isSleeping == value) return;
                _isSleeping = value;
                OnPropertyChanged(nameof(IsSleeping));
                OnPropertyChanged(nameof(IsDormant));
                NotifyStateBadgeChanged();
            }
        }

        /// <summary>True khi WebView2 của thẻ nền lâu không dùng đã được Dispose hoàn toàn (chỉ giữ URL &amp; Title, tự tải lại khi bấm vào).</summary>
        public bool IsDiscarded
        {
            get => _isDiscarded;
            set
            {
                if (_isDiscarded == value) return;
                _isDiscarded = value;
                OnPropertyChanged(nameof(IsDiscarded));
                OnPropertyChanged(nameof(IsDormant));
                NotifyStateBadgeChanged();
            }
        }

        /// <summary>Cho phép người dùng ghim thẻ luôn chạy nền (chỉ hạ MemoryUsageTargetLevel = Low, không bao giờ Suspend hay Discard).</summary>
        public bool KeepAwakeInBackground
        {
            get => _keepAwakeInBackground;
            set
            {
                if (_keepAwakeInBackground == value) return;
                _keepAwakeInBackground = value;
                OnPropertyChanged(nameof(KeepAwakeInBackground));
                NotifyStateBadgeChanged();
            }
        }

        public bool IsDormant => _isSleeping || _isDiscarded;

        /// <summary>Số lượng quảng cáo / pop-under / tracker đã chặn riêng trên thẻ này.</summary>
        public long BlockedAdsCount
        {
            get => _blockedAdsCount;
            set
            {
                if (_blockedAdsCount == value) return;
                _blockedAdsCount = value;
                OnPropertyChanged(nameof(BlockedAdsCount));
                OnPropertyChanged(nameof(BlockedAdsBadgeText));
                OnPropertyChanged(nameof(BlockedAdsBadgeVisibility));
            }
        }

        public string BlockedAdsBadgeText => _blockedAdsCount > 999 ? "999+" : _blockedAdsCount.ToString();
        public Visibility BlockedAdsBadgeVisibility => _blockedAdsCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        public string StateBadge
        {
            get
            {
                if (_isPlayingAudio) return "🔊";
                if (_isDiscarded) return "◌";
                if (_isSleeping) return "☾";
                if (_keepAwakeInBackground) return "⚡";
                return string.Empty;
            }
        }

        public Visibility StateBadgeVisibility => string.IsNullOrEmpty(StateBadge) ? Visibility.Collapsed : Visibility.Visible;

        private void NotifyStateBadgeChanged()
        {
            OnPropertyChanged(nameof(StateBadge));
            OnPropertyChanged(nameof(StateBadgeVisibility));
        }

        public double DisplayWidth => IsPinned ? 88 : 176;
        public Brush GroupColorBrush => GroupBrushes[_groupIndex];

        public void CycleGroup()
        {
            _groupIndex = (_groupIndex + 1) % GroupColors.Length;
            OnPropertyChanged(nameof(GroupColorBrush));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}
