using HyperMedia_Lite.Helpers;
using System;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.UI;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace HyperMedia_Lite.Models
{
    /// <summary>
    /// 媒体类型。
    /// </summary>
    public enum MediaKind
    {
        Audio,
        Video,
        Photo
    }

    /// <summary>
    /// 一个真实的本地媒体文件。负责读取自身的元数据、缩略图与收藏状态。
    /// </summary>
    public sealed class MediaItem : BindableBase
    {
        private bool _isFavorite;
        private bool _isCurrentQueueItem;
        private BitmapImage _thumbnail;
        private TimeSpan _duration;
        private string _durationText = string.Empty;
        private string _title;
        private string _subtitle;
        private string _artist = string.Empty;
        private string _album = string.Empty;
        private uint _pixelWidth;

        public StorageFile File { get; }

        public MediaKind Kind { get; }

        public string Path => File?.Path ?? string.Empty;

        public string KindGlyph =>
            Kind == MediaKind.Audio ? "\uE8D6" :
            Kind == MediaKind.Video ? "\uE714" : "\uE722";

        public string Title
        {
            get => _title;
            private set => SetProperty(ref _title, value);
        }

        public string Subtitle
        {
            get => _subtitle;
            private set => SetProperty(ref _subtitle, value);
        }

        /// <summary>艺人（来自系统元数据，供歌词搜索预填）。</summary>
        public string Artist
        {
            get => _artist;
            private set => SetProperty(ref _artist, value);
        }

        /// <summary>所属专辑（用于「专辑 / 歌手」视图分组）。</summary>
        public string Album
        {
            get => _album;
            private set => SetProperty(ref _album, value);
        }

        public uint PixelWidth
        {
            get => _pixelWidth;
            private set => SetProperty(ref _pixelWidth, value);
        }

        public TimeSpan Duration
        {
            get => _duration;
            private set
            {
                if (SetProperty(ref _duration, value))
                {
                    DurationText = FormatDuration(value);
                }
            }
        }

        public string DurationText
        {
            get => _durationText;
            private set => SetProperty(ref _durationText, value);
        }

        public BitmapImage Thumbnail
        {
            get => _thumbnail;
            private set
            {
                if (SetProperty(ref _thumbnail, value))
                {
                    OnPropertyChanged(nameof(HasThumbnail));
                    OnPropertyChanged(nameof(ThumbnailBackground));
                }
            }
        }

        public bool HasThumbnail => Thumbnail != null;

        /// <summary>
        /// 缩略图容器底色：未加载出缩略图时使用占位色 + 首字母；
        /// 有缩略图时透明，避免图片按原比例缩小后四周露出占位色条。
        /// </summary>
        public SolidColorBrush ThumbnailBackground => HasThumbnail ? null : FallbackBrush;

        public bool IsFavorite
        {
            get => _isFavorite;
            set
            {
                if (SetProperty(ref _isFavorite, value))
                {
                    OnPropertyChanged(nameof(FavoriteLabel));
                }
            }
        }

        /// <summary>是否正在播放（用于播放队列面板高亮）。</summary>
        public bool IsCurrentQueueItem
        {
            get => _isCurrentQueueItem;
            set => SetProperty(ref _isCurrentQueueItem, value);
        }

        /// <summary>右键菜单里的收藏项文字。</summary>
        public string FavoriteLabel => IsFavorite ? "取消收藏" : "收藏";

        private int _playCount;
        public int PlayCount { get => _playCount; set => SetProperty(ref _playCount, value); }

        private int _skipCount;
        public int SkipCount { get => _skipCount; set => SetProperty(ref _skipCount, value); }

        private string _lastPlayed = string.Empty;
        public string LastPlayed { get => _lastPlayed; set => SetProperty(ref _lastPlayed, value); }

        private uint _rating;
        public uint Rating { get => _rating; set => SetProperty(ref _rating, value); }

        /// <summary>
        /// 无缩略图时的纯色底，按标题生成，保证同一文件颜色稳定。
        /// </summary>
        public SolidColorBrush FallbackBrush { get; }

        public string Initial => string.IsNullOrEmpty(Title) ? "?" : Title.Substring(0, 1);

        /// <summary>主页缓存占位：直接写入标题 / 副标题，跳过逐文件元数据读取。</summary>
        public void SetCachedTitle(string title)
        {
            if (!string.IsNullOrEmpty(title)) Title = title;
        }

        public void SetCachedSubtitle(string subtitle)
        {
            if (!string.IsNullOrEmpty(subtitle)) Subtitle = subtitle;
        }

        /// <summary>
        /// 扫描得到的真实条目接管主页缓存占位条目的文案与缩略图，
        /// 避免主页卡片在属性加载完成前回退为文件名、或从有图闪回占位首字母。
        /// </summary>
        public void AdoptFromCached(MediaItem cached)
        {
            if (cached == null || ReferenceEquals(cached, this)) return;
            SetCachedTitle(cached.Title);
            SetCachedSubtitle(cached.Subtitle);
            if (Thumbnail == null && cached.Thumbnail != null)
            {
                Thumbnail = cached.Thumbnail;
            }
        }

        public MediaItem(StorageFile file, MediaKind kind)
        {
            File = file ?? throw new ArgumentNullException(nameof(file));
            Kind = kind;
            _title = file.DisplayName;
            _subtitle = file.FileType.TrimStart('.').ToUpperInvariant() + " 文件";
            FallbackBrush = new SolidColorBrush(ColorFromTitle(file.DisplayName));
        }

        /// <summary>
        /// 读取系统元数据（标题、艺人/分辨率、时长），失败时保留由文件名推导的默认值。
        /// </summary>
        public async Task LoadPropertiesAsync()
        {
            try
            {
                if (Kind == MediaKind.Audio)
                {
                    var p = await File.Properties.GetMusicPropertiesAsync();
                    if (!string.IsNullOrWhiteSpace(p.Title))
                    {
                        Title = p.Title;
                    }
                    Album = p.Album ?? string.Empty;

                    string artist = p.Artist ?? string.Empty;
                    string album = p.Album ?? string.Empty;
                    Artist = artist;
                    Subtitle = !string.IsNullOrWhiteSpace(artist) ? artist
                        : !string.IsNullOrWhiteSpace(album) ? album
                        : File.FileType.TrimStart('.').ToUpperInvariant() + " 音频";
                    Duration = p.Duration;
                    Rating = p.Rating;
                    Services.PlayStatsService.Apply(this);
                }
                else if (Kind == MediaKind.Video)
                {
                    var p = await File.Properties.GetVideoPropertiesAsync();
                    if (!string.IsNullOrWhiteSpace(p.Title))
                    {
                        Title = p.Title;
                    }
                    Subtitle = p.Width > 0 && p.Height > 0
                        ? $"{p.Width} × {p.Height}"
                        : File.FileType.TrimStart('.').ToUpperInvariant() + " 视频";
                    Duration = p.Duration;
                }
                else
                {
                    var p = await File.Properties.GetImagePropertiesAsync();
                    if (!string.IsNullOrWhiteSpace(p.Title))
                    {
                        Title = p.Title;
                    }
                    PixelWidth = p.Width;
                    Subtitle = p.Width > 0 && p.Height > 0
                        ? $"{p.Width} × {p.Height}"
                        : File.FileType.TrimStart('.').ToUpperInvariant() + " 图片";
                }
            }
            catch (Exception)
            {
                // 部分文件类型不支持属性读取，保留默认值即可。
            }
        }

        /// <summary>列表 / 卡片缩略图的解码尺寸（足够 64~96px 卡片在高 DPI 下清晰）。</summary>
        public const int ThumbnailSize = 240;

        /// <summary>
        /// 读取系统缩略图（音乐封面 / 视频首帧 / 图片预览）。
        /// </summary>
        public async Task LoadThumbnailAsync()
        {
            var image = await LoadImageAsync(ThumbnailSize);
            if (image != null)
            {
                Thumbnail = image;
            }
        }

        /// <summary>
        /// 加载较高分辨率的封面，供正在播放界面使用。
        /// 不写入 <see cref="Thumbnail"/>，避免列表 / 卡片缩略图跟着变大、拖慢加载并占用更多内存。
        /// </summary>
        public Task<BitmapImage> LoadCoverAsync(int size)
        {
            return LoadImageAsync(size > 0 ? size : ThumbnailSize);
        }

        private async Task<BitmapImage> LoadImageAsync(int size)
        {
            try
            {
                // 用户替换过的封面优先。
                var overrideImage = await Services.CoverOverrideService.TryLoadAsync(this);
                if (overrideImage != null)
                {
                    return overrideImage;
                }

                // 统一使用 SingleItem：保留原图宽高比、不裁剪。
                // PicturesView / VideosView 会被系统先裁成约 3:2，MusicView 会裁成正方形，
                // 导致非该比例的图片无论界面怎么缩放都显示不完整。
                using (var stream = await File.GetThumbnailAsync(
                    ThumbnailMode.SingleItem, (uint)size, ThumbnailOptions.ResizeThumbnail))
                {
                    if (stream != null && stream.Size > 0)
                    {
                        var image = new BitmapImage();
                        await image.SetSourceAsync(stream);
                        return image;
                    }
                }
            }
            catch (Exception)
            {
                // 无缩略图时显示 FallbackBrush + 首字母。
            }
            return null;
        }

        /// <summary>
        /// 加载图片原图，供灯箱查看使用。
        /// </summary>
        public async Task<BitmapImage> LoadFullImageAsync()
        {
            var stream = await File.OpenAsync(FileAccessMode.Read);
            var image = new BitmapImage();
            // 超大图降采样到 4K 宽，避免解码占用过多内存；GIF 保持原尺寸以保留动画。
            bool isGif = string.Equals(File.FileType, ".gif", StringComparison.OrdinalIgnoreCase);
            if (!isGif && PixelWidth > 4096)
            {
                image.DecodePixelWidth = 4096;
                image.DecodePixelType = DecodePixelType.Logical;
            }
            await image.SetSourceAsync(stream);
            return image;
        }

        private static string FormatDuration(TimeSpan value)
        {
            if (value <= TimeSpan.Zero)
            {
                return string.Empty;
            }
            return value.TotalHours >= 1
                ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
                : $"{value.Minutes}:{value.Seconds:00}";
        }

        private static Color ColorFromTitle(string title)
        {
            int hash = 17;
            foreach (char c in title ?? string.Empty)
            {
                unchecked
                {
                    hash = hash * 31 + c;
                }
            }
            uint h = (uint)hash;
            byte r = (byte)(70 + h % 130);
            byte g = (byte)(70 + (h / 7) % 130);
            byte b = (byte)(70 + (h / 13) % 130);
            return Color.FromArgb(255, r, g, b);
        }
    }
}
