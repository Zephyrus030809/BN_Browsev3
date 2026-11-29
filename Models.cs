using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows.Media;

namespace LocalMediaBrowser
{
    public class DetectedMediaItem
    {
        public string CleanUrl { get; set; } = string.Empty;
        public string RawUrl { get; set; } = string.Empty;
        public string PageTitle { get; set; } = string.Empty;
        public bool IsHls { get; set; }
        public Dictionary<string, string> RequestHeaders { get; set; } = new();
        public ObservableCollection<VideoQualityOption> Qualities { get; set; } = new();
        public VideoQualityOption? SelectedQuality { get; set; }
    }

    public class BookmarkShortcut
    {
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
    }

    public class BrowserTabItem : INotifyPropertyChanged
    {
        private static readonly string[] GroupColors = { "#38BDF8", "#10B981", "#A855F7", "#F59E0B" };

        // Brush đóng băng, tạo một lần, dùng chung (trước đây mỗi lần binding lại tạo brush mới).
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

        /// <summary>true từ lúc tạo tab đến lúc animation xuất hiện bắt đầu (giữ tab ẩn để không bị chớp khung đầu).</summary>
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
