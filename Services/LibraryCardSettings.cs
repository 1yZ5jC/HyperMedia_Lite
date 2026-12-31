using System;
using HyperMedia_Lite.Helpers;
using Windows.Storage;

namespace HyperMedia_Lite.Services
{
    /// <summary>
    /// 媒体库卡片布局设置（专辑 / 歌手 / 视频 / 图片 / 收藏 / 队列 / 最近添加 / 播放列表）。
    /// 标准模式保持原有固定宽度；开启「紧凑卡片模式」后在当前可用宽度下比标准模式多排一列，
    /// 卡片与方形封面按列宽等比缩小。主页卡片与歌曲列表不使用此设置。
    /// 以 App.xaml 资源 LibraryCardSettings 暴露绑定属性，模板与 ItemsWrapGrid 实时响应。
    /// </summary>
    public sealed class LibraryCardSettings : BindableBase
    {
        private const string CompactKey = "LibraryCardCompact";

        // 模板根 Grid 左右各 Margin 6，相邻两列间距共 12。
        private const double CardGap = 12;
        private const double AlbumBaseWidth = 200;
        private const double ArtistBaseWidth = 180;
        private const double GenericBaseWidth = 180;
        private const double PlaylistBaseWidth = 200;
        // 极窄窗口下再多一列会把卡片压得过小，此时保持标准宽度。
        private const double MinCompactCardWidth = 120;
        // 与主页布局一致，为可能占位的竖向滚动条预留约 17px，避免刚好铺满时被挤回少一列。
        private const double ScrollbarAllowance = 17;

        private static LibraryCardSettings _instance;

        private bool _compact;
        private bool _hasWindowLayout;
        private double _windowWidth;
        private double _navRailWidth;
        private double _albumCardWidth = AlbumBaseWidth;
        private double _artistCardWidth = ArtistBaseWidth;
        private double _genericCardWidth = GenericBaseWidth;
        private double _playlistCardWidth = PlaylistBaseWidth;

        public LibraryCardSettings()
        {
            _instance = this;
            _compact = CompactEnabled;
        }

        /// <summary>是否开启紧凑卡片模式（本地持久化，默认关闭）。</summary>
        public static bool CompactEnabled
        {
            get
            {
                try
                {
                    if (ApplicationData.Current.LocalSettings.Values.TryGetValue(CompactKey, out object raw)
                        && raw is bool enabled)
                    {
                        return enabled;
                    }
                }
                catch { }
                return false;
            }
            set
            {
                try { ApplicationData.Current.LocalSettings.Values[CompactKey] = value; }
                catch { }
                _instance?.OnCompactChanged();
            }
        }

        /// <summary>当前实例的紧凑状态，便于模板绑定。</summary>
        public bool IsCompact => _compact;

        public double AlbumCardWidth => _albumCardWidth;

        public double AlbumItemWidth => _albumCardWidth + CardGap;

        public double ArtistCardWidth => _artistCardWidth;

        public double ArtistItemWidth => _artistCardWidth + CardGap;

        public double GenericCardWidth => _genericCardWidth;

        public double GenericItemWidth => _genericCardWidth + CardGap;

        public double PlaylistCardWidth => _playlistCardWidth;

        public double PlaylistItemWidth => _playlistCardWidth + CardGap;

        /// <summary>播放列表封面保持约 200:120 的横向比例。</summary>
        public double PlaylistCoverHeight => Math.Max(72, Math.Round(_playlistCardWidth * 0.6));

        /// <summary>
        /// 按窗口宽度、左侧导航栏实际占用宽度与各档 VisualState 的 GridView 水平内边距
        /// 计算可用宽度，再决定每种卡片的列数与宽度。
        /// </summary>
        public static void UpdateLayoutWidth(double windowWidth, double navRailWidth = 72)
        {
            _instance?.ApplyWindowLayout(windowWidth, navRailWidth);
        }

        private void ApplyWindowLayout(double windowWidth, double navRailWidth)
        {
            _windowWidth = windowWidth;
            _navRailWidth = navRailWidth;
            _hasWindowLayout = true;
            Recalculate();
        }

        private void OnCompactChanged()
        {
            bool compact = CompactEnabled;
            if (_compact != compact)
            {
                _compact = compact;
                OnPropertyChanged(nameof(IsCompact));
            }
            if (_hasWindowLayout)
            {
                Recalculate();
            }
        }

        private void Recalculate()
        {
            double available = 0;
            if (_hasWindowLayout)
            {
                // 与 MainPage 各档 VisualState 中四个 GridView 的 Padding 水平值保持一致：
                // Tiny(<420) 4+4，Narrow(420–640) 8+8，Medium(641–1023) 16+16，Wide(>=1024) 28+28。
                double horizontalPadding;
                if (_windowWidth < 420) horizontalPadding = 8;
                else if (_windowWidth < 641) horizontalPadding = 16;
                else if (_windowWidth < 1024) horizontalPadding = 32;
                else horizontalPadding = 56;
                available = Math.Max(0, _windowWidth - _navRailWidth - horizontalPadding);
            }

            UpdateCardWidth(ref _albumCardWidth, ResolveCardWidth(available, AlbumBaseWidth),
                nameof(AlbumCardWidth), nameof(AlbumItemWidth));
            UpdateCardWidth(ref _artistCardWidth, ResolveCardWidth(available, ArtistBaseWidth),
                nameof(ArtistCardWidth), nameof(ArtistItemWidth));
            UpdateCardWidth(ref _genericCardWidth, ResolveCardWidth(available, GenericBaseWidth),
                nameof(GenericCardWidth), nameof(GenericItemWidth));
            if (UpdateCardWidth(ref _playlistCardWidth, ResolveCardWidth(available, PlaylistBaseWidth),
                nameof(PlaylistCardWidth), nameof(PlaylistItemWidth)))
            {
                OnPropertyChanged(nameof(PlaylistCoverHeight));
            }
        }

        private double ResolveCardWidth(double available, double baseWidth)
        {
            if (!_compact || available <= 0) return baseWidth;

            // 标准模式固定宽度下当前可排的列数；紧凑模式在此基础上多排一列。
            // 列数按完整可用宽度判定（与标准模式实际列数一致），卡片宽度再按扣除滚动条预留后的
            // 宽度取整，确保出现竖向滚动条时仍能稳定排下多出的一列。
            int standardColumns = Math.Max(1, (int)Math.Floor(available / (baseWidth + CardGap)));
            int compactColumns = standardColumns + 1;
            double widthAvailable = Math.Max(0, available - ScrollbarAllowance);
            double compactWidth = Math.Floor(widthAvailable / compactColumns) - CardGap;
            return compactWidth >= MinCompactCardWidth ? compactWidth : baseWidth;
        }

        private bool UpdateCardWidth(ref double field, double value, string cardProperty, string itemProperty)
        {
            if (Math.Abs(field - value) < 0.01) return false;
            field = value;
            OnPropertyChanged(cardProperty);
            OnPropertyChanged(itemProperty);
            return true;
        }
    }
}
