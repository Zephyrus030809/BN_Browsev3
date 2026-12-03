#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows.Media;

namespace LocalMediaBrowser
{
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

    public class DetectedMediaItem : INotifyPropertyChanged
    {
        private string _pageTitle = string.Empty;
        private string _sourceBadge = "VIDEO";
        private string _metaSummary = string.Empty;
        private int _width;
        private int _height;
        private double _durationSeconds;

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
            set { _durationSeconds = value; RefreshMetaSummary(); }
        }

        public Dictionary<string, string> RequestHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public ObservableCollection<VideoQualityOption> Qualities { get; set; } = new();
        public VideoQualityOption? SelectedQuality { get; set; }

        public void RefreshMetaSummary()
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(SourceBadge)) parts.Add(SourceBadge);
            if (_height > 0) parts.Add($"{_height}p");
            if (_durationSeconds >= 1)
            {
                var ts = TimeSpan.FromSeconds(_durationSeconds);
                parts.Add(ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss"));
            }
            parts.Add(CleanUrl);
            MetaSummary = string.Join("  •  ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public class BookmarkShortcut
    {
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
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
        private string _url = "bn://newtab";
        private bool _isPinned;
        private bool _isSelected;
        private bool _isEntering;
        private int _groupIndex;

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
