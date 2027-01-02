using HyperMedia_Lite;
using HyperMedia_Lite.Helpers;
using HyperMedia_Lite.Models;
using HyperMedia_Lite.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Search;
using Windows.UI;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace HyperMedia_Lite.ViewModels
{
    public enum SortMode
    {
        Title,
        DateCreated,
        Duration,
        Album,
        FavoriteDate
    }

    /// <summary>“最近添加”页面的媒体类型筛选。</summary>
    public enum RecentMediaFilter
    {
        All,
        Music,
        Video,
        Photos
    }

    /// <summary>歌曲列表里的专辑分组（标题 + 该专辑曲目）。</summary>
    public sealed class AlbumSongGroup
    {
        public string Album { get; set; }
        public ObservableCollection<MediaItem> Items { get; } = new ObservableCollection<MediaItem>();
    }

    public delegate void MediaItemEventHandler(object sender, MediaItem item);

    public delegate void MediaCollectionEventHandler(object sender, IReadOnlyList<MediaItem> items, MediaItem startItem);

    /// <summary>被拒绝的外部文件及原因。</summary>
    public sealed class ExternalOpenRejection
    {
        public string FileName { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>一次外部文件（拖拽 / 文件关联）验证与打开的结果汇总。</summary>
    public sealed class ExternalOpenResult
    {
        public int TotalFiles { get; set; }
        public int FolderCount { get; set; }
        public int ValidCount { get; set; }
        public int OpenedCount { get; set; }
        public int IgnoredOtherKindCount { get; set; }
        public int DuplicateCount { get; set; }
        public int LibraryAddedCount { get; set; }
        public bool ImportToLibrary { get; set; }
        public MediaKind? OpenedKind { get; set; }
        public MediaItem OpenedStartItem { get; set; }
        public List<MediaItem> OpenedItems { get; } = new List<MediaItem>();
        public List<ExternalOpenRejection> Rejections { get; } = new List<ExternalOpenRejection>();
    }

    /// <summary>
    /// 主视图模型：导航、搜索、专辑/歌手/歌曲视图、收藏、排序，以及播放状态转发。
    /// </summary>
    public sealed class MainViewModel : BindableBase
    {
        private const string FavoritesKey = "FavoritePaths";
        private const string FavoriteTimesKey = "FavoriteAddedTimes";

        private readonly LibraryService _library = new LibraryService();
        private readonly PlaylistService _playlists = new PlaylistService();
        private readonly PlaybackService _playback = PlaybackService.Current;
        private readonly HashSet<string> _favorites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTimeOffset> _favoriteAdded =
            new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        private const string SubtitleOffsetKey = "SubtitleOffsetMs";
        private const string AutoStatsKey = "AutoPlayStatsEnabled";

        private bool _autoStatsEnabled;
        public bool AutoStatsEnabled
        {
            get => _autoStatsEnabled;
            set
            {
                if (SetProperty(ref _autoStatsEnabled, value))
                {
                    try { ApplicationData.Current.LocalSettings.Values[AutoStatsKey] = value; }
                    catch { }
                }
            }
        }
        private readonly List<MediaItem> _allItems = new List<MediaItem>();
        // 本次会话内新入库的条目（外部拖入 / 选择器导入）：扫描刷新重建 _allItems 时重新并入，
        // 避免刷新期间或访问权限写入失败时条目被清掉；失效时由 RemoveFromLibrary / 清除访问权限移除。
        private readonly List<MediaItem> _sessionImportedItems = new List<MediaItem>();
        private bool _isRefreshing;
        private Task _activeRefreshTask;

        private NavTarget _currentNav = NavTarget.Home;
        private SortMode _sortMode = SortMode.Title;
        // 当前视图可用的排序方式与下拉框显示的选项文本（随导航切换实时更新）。
        private IReadOnlyList<SortMode> _availableSortModes = new[]
        {
            SortMode.Title, SortMode.DateCreated, SortMode.Duration, SortMode.Album
        };
        private IReadOnlyList<string> _sortOptions = new[] { "标题", "最近添加", "时长", "专辑" };
        private bool _updatingSortOptions;
        private RecentMediaFilter _recentFilter = RecentMediaFilter.All;
        private string _recentAutoFilterNote = string.Empty;
        private int _selectedTab = 2; // 默认「专辑」，与参考图一致
        private string _searchText = string.Empty;
        private string _artistFilter = string.Empty;
        private string _statusMessage = string.Empty;
        private bool _isLoading;
        private Task _initializeTask;

        private IReadOnlyList<LyricLine> _lyrics = new List<LyricLine>();
        private IReadOnlyList<SubtitleLine> _subtitles = new List<SubtitleLine>();
        private int _lyricIndex = -1;
        private int _subtitleIndex = -1;
        private MediaItem _activeItem;

        public ObservableCollection<NavItem> NavItems { get; } = new ObservableCollection<NavItem>();
        public ObservableCollection<MediaItem> CurrentItems { get; } = new ObservableCollection<MediaItem>();
        public ObservableCollection<Playlist> Playlists { get; } = new ObservableCollection<Playlist>();
        public ObservableCollection<MediaItem> Songs { get; } = new ObservableCollection<MediaItem>();
        public ObservableCollection<object> SongRows { get; } = new ObservableCollection<object>();

        private readonly List<MediaItem> _recentPlayed = new List<MediaItem>();
        public ObservableCollection<MediaItem> HomeRecent { get; } = new ObservableCollection<MediaItem>();
        public ObservableCollection<MediaItem> HomeTop { get; } = new ObservableCollection<MediaItem>();
        public ObservableCollection<MediaItem> HomeFavorites { get; } = new ObservableCollection<MediaItem>();
        public ObservableCollection<MediaItem> HomeNew { get; } = new ObservableCollection<MediaItem>();
        public bool IsHomeVisible => _currentNav == NavTarget.Home;
        public bool IsRecentVisible => _currentNav == NavTarget.Recent;
        public bool IsToolbarVisible => _currentNav != NavTarget.Home && _currentNav != NavTarget.Stats;
        public bool HasHomeRecent => HomeRecent.Count > 0;
        public bool HasHomeTop => HomeTop.Count > 0;
        public bool HasHomeFavorites => HomeFavorites.Count > 0;
        public bool HasHomeNew => HomeNew.Count > 0;

        private const double HomeMaxContentWidth = 1200;
        private const double HomeMinContentWidth = 160;
        private const double HomeTwoColumnThreshold = 760;
        // 与 LibraryCardSettings 一致，为可能占位的竖向滚动条预留约 17px，
        // 避免内容刚好铺满可视宽度时被滚动条挤出边界。
        private const double HomeScrollbarAllowance = 17;

        private double _homeContentWidth = 1200;
        /// <summary>主页内容区宽度：由主页滚动区实际可视宽度扣除内边距与滚动条预留后得到，最大 1200。</summary>
        public double HomeContentWidth
        {
            get => _homeContentWidth;
            private set => SetProperty(ref _homeContentWidth, value);
        }

        private double _homeItemWidth = 576;
        /// <summary>主页卡片宽度：宽窗时约为内容区一半（两列），窄窗时占满一行（一列）。</summary>
        public double HomeItemWidth
        {
            get => _homeItemWidth;
            private set => SetProperty(ref _homeItemWidth, value);
        }

        /// <summary>
        /// 启动早期（主页尚未完成布局测量）按窗口宽度与导航栏实际占用宽度估算，
        /// 页面加载 / 旋屏后由 <see cref="UpdateHomeLayoutForViewport"/> 按实际宽度校正。
        /// </summary>
        public void UpdateHomeLayoutWidth(double windowWidth, double navRailWidth = 72)
        {
            double viewportWidth = Math.Max(0, windowWidth - navRailWidth);
            ApplyHomeLayout(viewportWidth, HomeHorizontalPaddingForWidth(windowWidth), HomeScrollbarAllowance);
        }

        /// <summary>
        /// 按主页滚动区域的实际宽度与当前水平内边距计算内容宽度与卡片列宽。
        /// 实际宽度已排除导航栏，并随旋屏 / 视觉状态实时更新，不依赖可能滞后于布局的
        /// Window.Current.Bounds；Windows 10 Mobile 横屏等场景下也能保证卡片不超出可视区域。
        /// </summary>
        public void UpdateHomeLayoutForViewport(double viewportWidth, double horizontalPadding,
            double scrollbarAllowance = HomeScrollbarAllowance)
        {
            if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0)
            {
                return;
            }
            if (double.IsNaN(horizontalPadding) || horizontalPadding < 0) horizontalPadding = 0;
            if (double.IsNaN(scrollbarAllowance) || scrollbarAllowance < 0) scrollbarAllowance = 0;
            ApplyHomeLayout(viewportWidth, horizontalPadding, scrollbarAllowance);
        }

        /// <summary>与 MainPage 各档 VisualState 中 HomeScrollViewer.Padding 的左右合计保持一致。</summary>
        private static double HomeHorizontalPaddingForWidth(double width)
        {
            if (width < 420) return 24;   // Tiny：12 + 12
            if (width < 641) return 32;   // Narrow：16 + 16
            return 56;                    // Medium / Wide：28 + 28
        }

        private void ApplyHomeLayout(double viewportWidth, double horizontalPadding, double scrollbarAllowance)
        {
            double visible = Math.Max(0, viewportWidth - horizontalPadding);
            double available = Math.Max(0, visible - scrollbarAllowance);
            // 常规窗口扣除滚动条预留；极窄到不足 160 时以实际可视宽度为准，任何情况下都不超过可视区域。
            double content = Math.Min(HomeMaxContentWidth,
                Math.Max(Math.Min(HomeMinContentWidth, visible), available));
            HomeContentWidth = content;
            // 760 以下放不下两张卡片，改为一列；间距由 ListViewItem 的 Margin 提供。
            HomeItemWidth = content >= HomeTwoColumnThreshold ? Math.Max(240, content / 2) : content;
        }

        private int _homeAudioCount;
        private int _homeVideoCount;
        private int _homePhotoCount;

        public string HomeStatsText => $"音乐 {_homeAudioCount} · 视频 {_homeVideoCount} · 图片 {_homePhotoCount}";

        /// <summary>媒体库变化时一次性统计数量，避免每次绑定读取都遍历全库三次。</summary>
        private void UpdateHomeStats()
        {
            int audio = 0, video = 0, photo = 0;
            foreach (var item in _allItems)
            {
                if (item == null) continue;
                if (item.Kind == MediaKind.Audio) audio++;
                else if (item.Kind == MediaKind.Video) video++;
                else if (item.Kind == MediaKind.Photo) photo++;
            }
            if (audio == _homeAudioCount && video == _homeVideoCount && photo == _homePhotoCount)
            {
                return;
            }
            _homeAudioCount = audio;
            _homeVideoCount = video;
            _homePhotoCount = photo;
            OnPropertyChanged(nameof(HomeStatsText));
        }

        private bool _isMultiSelect;
        public bool IsMultiSelect
        {
            get => _isMultiSelect;
            set
            {
                if (SetProperty(ref _isMultiSelect, value))
                {
                    if (!value) SelectedItems.Clear();
                    OnPropertyChanged(nameof(SelectionSummary));
                    NotifySelectionKinds();
                }
            }
        }

        public ObservableCollection<MediaItem> SelectedItems { get; } = new ObservableCollection<MediaItem>();
        public string SelectionSummary => $"已选 {SelectedItems.Count} 项";

        private bool _isQueueMultiSelect;
        public bool IsQueueMultiSelect
        {
            get => _isQueueMultiSelect;
            set
            {
                if (SetProperty(ref _isQueueMultiSelect, value))
                {
                    if (!value) SelectedQueueItems.Clear();
                    OnPropertyChanged(nameof(QueueSelectionSummary));
                }
            }
        }
        public ObservableCollection<MediaItem> SelectedQueueItems { get; } = new ObservableCollection<MediaItem>();
        public string QueueSelectionSummary => $"已选 {SelectedQueueItems.Count} 项";
        public bool IsLibraryMultiSelectAvailable => _currentNav != NavTarget.Playlists;
        public bool IsQueueNav => _currentNav == NavTarget.Queue;
        public bool IsPhotoNav => _currentNav == NavTarget.Photos;
        public bool IsQueueActionAvailable => _currentNav != NavTarget.Photos;

        // 选中项类型决定多选操作条显示哪组按钮；混合类型只保留通用操作。
        public bool ShowMediaSelectionActions => SelectedItems.Count > 0
            && _currentNav != NavTarget.Queue
            && SelectedItems.All(i => i != null && i.Kind != MediaKind.Photo);
        public bool ShowPhotoSelectionActions => SelectedItems.Count > 0
            && _currentNav != NavTarget.Queue
            && SelectedItems.All(i => i != null && i.Kind == MediaKind.Photo);
        public bool ShowQueueSelectionActions => SelectedItems.Count > 0 && IsQueueNav;

        private bool _isPlaylistMultiSelect;
        public bool IsPlaylistMultiSelect
        {
            get => _isPlaylistMultiSelect;
            set
            {
                if (SetProperty(ref _isPlaylistMultiSelect, value))
                {
                    if (!value) SelectedPlaylists.Clear();
                    OnPropertyChanged(nameof(PlaylistSelectionSummary));
                }
            }
        }
        public ObservableCollection<Playlist> SelectedPlaylists { get; } = new ObservableCollection<Playlist>();
        public string PlaylistSelectionSummary => $"已选 {SelectedPlaylists.Count} 个播放列表";
        public ObservableCollection<AlbumCard> Albums { get; } = new ObservableCollection<AlbumCard>();
        public ObservableCollection<ArtistCard> Artists { get; } = new ObservableCollection<ArtistCard>();
        public IReadOnlyList<string> SortOptions
        {
            get => _sortOptions;
            private set => SetProperty(ref _sortOptions, value);
        }

        /// <summary>当前视图是否提供「按时长排序」（图片、播放列表等无时长的视图不提供）。</summary>
        public bool CanSortByDuration => IndexOfSortMode(SortMode.Duration) >= 0;

        /// <summary>当前视图是否提供「按专辑排序」（纯音乐视图，或“最近添加”的「全部」「音乐」筛选）。</summary>
        public bool CanSortByAlbum => IndexOfSortMode(SortMode.Album) >= 0;

        /// <summary>当前视图是否提供「按最近添加到收藏排序」（收藏视图）。</summary>
        public bool CanSortByFavoriteDate => IndexOfSortMode(SortMode.FavoriteDate) >= 0;

        /// <summary>“最近添加 / 最近添加到库”的排序名称：收藏视图区分库时间与收藏时间。</summary>
        public string DateSortLabel => _currentNav == NavTarget.Favorites ? "最近添加到库" : "最近添加";

        public bool IsRecentFilterAll => _recentFilter == RecentMediaFilter.All;
        public bool IsRecentFilterMusic => _recentFilter == RecentMediaFilter.Music;
        public bool IsRecentFilterVideo => _recentFilter == RecentMediaFilter.Video;
        public bool IsRecentFilterPhotos => _recentFilter == RecentMediaFilter.Photos;

        /// <summary>“最近添加”在「全部」下按时长 / 专辑排序时自动过滤的说明文字，为空表示无需注明。</summary>
        public string RecentAutoFilterNote => _recentAutoFilterNote;
        public bool HasRecentAutoFilterNote => !string.IsNullOrEmpty(_recentAutoFilterNote);

        public RelayCommand AddFilesCommand { get; }
        public RelayCommand AddFolderCommand { get; }
        public RelayCommand RefreshCommand { get; }
        public RelayCommand ClearRecentCommand { get; }
        public RelayCommand ShuffleAllCommand { get; }
        public RelayCommand TogglePlayPauseCommand { get; }
        public RelayCommand NextCommand { get; }
        public RelayCommand PreviousCommand { get; }
        public RelayCommand CyclePlayModeCommand { get; }
        public RelayCommand SetPlayModeCommand { get; }
        public RelayCommand PickLyricsCommand { get; }
        public RelayCommand ReloadLyricsCommand { get; }
        public RelayCommand ToggleDesktopLyricsCommand { get; }
        public RelayCommand SelectEmbeddedSubtitleCommand { get; }
        public RelayCommand ClearSubtitleCommand { get; }
        public RelayCommand PlayQueueItemCommand { get; }
        public RelayCommand RemoveQueueItemCommand { get; }
        public RelayCommand MoveQueueUpCommand { get; }
        public RelayCommand MoveQueueDownCommand { get; }
        public RelayCommand ClearQueueCommand { get; }
        public RelayCommand ToggleQueuePanelCommand { get; }
        public RelayCommand StartPhotoTileCommand { get; }
        public RelayCommand SetTileModeCommand { get; }
        public RelayCommand SeekToLyricCommand { get; }
        public RelayCommand CycleRateCommand { get; }
        public RelayCommand CreatePlaylistCommand { get; }
        public RelayCommand DeletePlaylistCommand { get; }
        public RelayCommand RenamePlaylistCommand { get; }
        public RelayCommand TogglePlaylistItemCommand { get; }
        public RelayCommand PlayPlaylistCommand { get; }
        public RelayCommand ExpandPlayerCommand { get; }
        public RelayCommand ClearArtistFilterCommand { get; }
        public RelayCommand ShareCurrentCommand { get; }
        public RelayCommand SetVideoStretchCommand { get; }

        private const string VideoStretchKey = "VideoStretchMode";
        private string _videoStretchMode = "Uniform";
        public string VideoStretchMode
        {
            get => _videoStretchMode;
            private set
            {
                if (SetProperty(ref _videoStretchMode, value))
                {
                    try { ApplicationData.Current.LocalSettings.Values[VideoStretchKey] = value; }
                    catch { }
                }
            }
        }
        public RelayCommand AdjustSubtitleOffsetCommand { get; }
        public RelayCommand ResetSubtitleOffsetCommand { get; }
        public RelayCommand StartSleepTimerCommand { get; }
        public RelayCommand CancelSleepTimerCommand { get; }

        private Windows.UI.Xaml.DispatcherTimer _sleepTimer;
        private int _sleepRemaining;
        public string SleepTimerText => _sleepTimer == null
            ? "睡眠定时：关闭"
            : $"睡眠定时：{_sleepRemaining / 60}:{_sleepRemaining % 60:00}";
        public RelayCommand AddSelectedToQueueCommand { get; }
        public RelayCommand FavoriteSelectedCommand { get; }
        public RelayCommand RemoveSelectedCommand { get; }
        public RelayCommand PlaySelectedQueueItemsCommand { get; }
        public RelayCommand MoveSelectedQueueUpCommand { get; }
        public RelayCommand MoveSelectedQueueDownCommand { get; }
        public RelayCommand RemoveSelectedFromQueueCommand { get; }
        public RelayCommand PlaySelectedPlaylistsCommand { get; }
        public RelayCommand DeleteSelectedPlaylistsCommand { get; }
        public RelayCommand SetSelectedAsTileCommand { get; }
        public RelayCommand PlaySelectedItemsCommand { get; }
        public RelayCommand MoveSelectedItemsUpCommand { get; }
        public RelayCommand MoveSelectedItemsDownCommand { get; }
        public RelayCommand RemoveSelectedItemsFromQueueCommand { get; }

        public event MediaItemEventHandler PhotoRequested;

        /// <summary>外部文件 / 显式图片集合打开灯箱：直接提供图集，不依赖当前媒体库视图。</summary>
        public event MediaCollectionEventHandler PhotoCollectionRequested;

        public MainViewModel()
        {
            try
            {
                object raw = ApplicationData.Current.LocalSettings.Values[SubtitleOffsetKey];
                if (raw is int saved) _subtitleOffsetMs = saved;
                object statsRaw = ApplicationData.Current.LocalSettings.Values[AutoStatsKey];
                _autoStatsEnabled = statsRaw is bool auto && auto;
                object stretchRaw = ApplicationData.Current.LocalSettings.Values[VideoStretchKey];
                if (stretchRaw is string stretch &&
                    (stretch == "Uniform" || stretch == "UniformToFill" || stretch == "Fill" || stretch == "None"))
                {
                    _videoStretchMode = stretch;
                }
            }
            catch { }

            AdjustSubtitleOffsetCommand = new RelayCommand(parameter =>
            {
                if (parameter is int delta) SubtitleOffsetMs = _subtitleOffsetMs + delta;
            });
            ResetSubtitleOffsetCommand = new RelayCommand(_ => SubtitleOffsetMs = 0);
            StartSleepTimerCommand = new RelayCommand(parameter =>
            {
                int minutes = parameter is int m ? m : 30;
                if (_sleepTimer != null)
                {
                    _sleepTimer.Stop();
                    _sleepTimer = null;
                }
                _sleepRemaining = minutes * 60;
                _sleepTimer = new Windows.UI.Xaml.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(1)
                };
                _sleepTimer.Tick += (s, args) =>
                {
                    _sleepRemaining--;
                    if (_sleepRemaining <= 0)
                    {
                        _sleepTimer.Stop();
                        _sleepTimer = null;
                        _playback.Pause();
                    }
                    OnPropertyChanged(nameof(SleepTimerText));
                };
                _sleepTimer.Start();
                OnPropertyChanged(nameof(SleepTimerText));
                StatusMessage = $"睡眠定时已启动：{minutes} 分钟后暂停";
            });
            CancelSleepTimerCommand = new RelayCommand(_ =>
            {
                if (_sleepTimer != null)
                {
                    _sleepTimer.Stop();
                    _sleepTimer = null;
                    OnPropertyChanged(nameof(SleepTimerText));
                }
            });

            AddFilesCommand = new RelayCommand(_ => _ = AddFilesAsync());
            AddFolderCommand = new RelayCommand(_ => _ = AddFolderAsync());
            RefreshCommand = new RelayCommand(_ => _ = RefreshAsync());
            ClearRecentCommand = new RelayCommand(_ => ClearRecentPlayed());
            ShuffleAllCommand = new RelayCommand(_ => ShuffleAll());
            TogglePlayPauseCommand = new RelayCommand(_ => _playback.TogglePlayPause());
            NextCommand = new RelayCommand(_ => _playback.Next());
            PreviousCommand = new RelayCommand(_ => _playback.Previous());
            CyclePlayModeCommand = new RelayCommand(_ => _playback.CycleMode());
            PickLyricsCommand = new RelayCommand(_ => _ = PickLyricsAsync());
            ReloadLyricsCommand = new RelayCommand(_ => _ = ReloadLyricsAsync());
            ToggleDesktopLyricsCommand = new RelayCommand(_ => _ = DesktopLyricsBridge.ToggleAsync());
            SelectEmbeddedSubtitleCommand = new RelayCommand(parameter =>
            {
                if (parameter is int index)
                {
                    var tracks = _playback.GetEmbeddedSubtitleTracks();
                    if (index >= 0 && index < tracks.Count)
                    {
                        _playback.SelectEmbeddedSubtitle(tracks[index].Item1);
                    }
                }
            });
            ClearSubtitleCommand = new RelayCommand(_ => ClearSubtitles());
            PlayQueueItemCommand = new RelayCommand(item =>
            {
                if (item is MediaItem media) _ = _playback.PlayQueueIndexAsync(_playback.Queue.IndexOf(media));
                else if (item is int index) _ = _playback.PlayQueueIndexAsync(index);
            });
            RemoveQueueItemCommand = new RelayCommand(item =>
            {
                if (item is MediaItem media) _ = _playback.RemoveFromQueueAsync(_playback.Queue.IndexOf(media));
                else if (item is int index) _ = _playback.RemoveFromQueueAsync(index);
            });
            MoveQueueUpCommand = new RelayCommand(item =>
            {
                int index = item is MediaItem media ? _playback.Queue.IndexOf(media)
                    : item is int i ? i : -1;
                if (index > 0) _playback.MoveQueueItem(index, index - 1);
            });
            MoveQueueDownCommand = new RelayCommand(item =>
            {
                int index = item is MediaItem media ? _playback.Queue.IndexOf(media)
                    : item is int i ? i : -1;
                if (index >= 0 && index < _playback.Queue.Count - 1) _playback.MoveQueueItem(index, index + 1);
            });
            ClearQueueCommand = new RelayCommand(_ => _playback.Stop());
            ToggleQueuePanelCommand = new RelayCommand(_ =>
            {
                IsQueuePanelOpen = !IsQueuePanelOpen;
                if (!IsQueuePanelOpen) IsQueueMultiSelect = false;
            });
            StartPhotoTileCommand = new RelayCommand(_ => _ = StartPhotoTileAsync());
            SetTileModeCommand = new RelayCommand(parameter =>
            {
                if (parameter is TileMode mode)
                {
                    TileService.Mode = mode;
                    _ = ApplyTileModeAsync();
                }
                else if (parameter is string text && Enum.TryParse(text, out TileMode parsed))
                {
                    TileService.Mode = parsed;
                    _ = ApplyTileModeAsync();
                }
            });
            CreatePlaylistCommand = new RelayCommand(async parameter =>
            {
                string name = parameter as string;
                var playlist = await _playlists.CreateAsync(name);
                await RefreshPlaylistsAsync();
                Select(NavTarget.Playlists);
            });
            DeletePlaylistCommand = new RelayCommand(async parameter =>
            {
                if (parameter is Playlist playlist)
                {
                    await _playlists.DeleteAsync(playlist);
                    await RefreshPlaylistsAsync();
                }
            });
            RenamePlaylistCommand = new RelayCommand(async parameter =>
            {
                if (parameter is Playlist playlist)
                {
                    await _playlists.RenameAsync(playlist, playlist.Name);
                    await RefreshPlaylistsAsync();
                }
            });
            TogglePlaylistItemCommand = new RelayCommand(async parameter =>
            {
                if (parameter is Playlist playlist && _playback.CurrentItem != null)
                {
                    await _playlists.ToggleItemAsync(playlist, _playback.CurrentItem.Path);
                    await RefreshPlaylistsAsync();
                }
            });
            PlayPlaylistCommand = new RelayCommand(async parameter =>
            {
                if (parameter is Playlist playlist)
                {
                    var items = playlist.ItemPaths
                        .Select(path => _allItems.FirstOrDefault(i => i.Path == path))
                        .Where(i => i != null && i.Kind != MediaKind.Photo)
                        .ToList();
                    if (items.Count == 0) return;
                    await _playback.PlayQueueAsync(items, items[0]);
                    PlayerRequested?.Invoke(this, items[0]);
                    OnPlaybackItemChanged(this, EventArgs.Empty);
                }
            });
            CycleRateCommand = new RelayCommand(_ =>
            {
                double[] rates = { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 };
                double current = _playback.PlaybackRate;
                double next = rates.FirstOrDefault(r => r > current + 0.01);
                _playback.PlaybackRate = next > 0 ? next : rates[0];
            });
            SeekToLyricCommand = new RelayCommand(parameter =>
            {
                if (parameter is LyricLine line)
                {
                    _playback.Seek(line.TimeSeconds);
                }
                else if (parameter is int index && index >= 0 && index < _lyrics.Count)
                {
                    _playback.Seek(_lyrics[index].TimeSeconds);
                }
            });
            SetPlayModeCommand = new RelayCommand(parameter =>
            {
                if (parameter is string text && Enum.TryParse(text, out PlaybackMode mode))
                {
                    _playback.SetMode(mode);
                }
            });
            ExpandPlayerCommand = new RelayCommand(_ => PlayerRequested?.Invoke(this, _playback.CurrentItem));
            ClearArtistFilterCommand = new RelayCommand(_ => ClearArtistFilter());
            ShareCurrentCommand = new RelayCommand(_ => ShareCurrent());
            SetVideoStretchCommand = new RelayCommand(parameter =>
            {
                if (parameter is string mode) VideoStretchMode = mode;
            });
            AddSelectedToQueueCommand = new RelayCommand(_ => AddSelectedToQueue());
            FavoriteSelectedCommand = new RelayCommand(_ => FavoriteSelected());
            RemoveSelectedCommand = new RelayCommand(_ => RemoveSelected());
            PlaySelectedQueueItemsCommand = new RelayCommand(_ => PlaySelectedQueueItems());
            MoveSelectedQueueUpCommand = new RelayCommand(_ => MoveSelectedQueueUp());
            MoveSelectedQueueDownCommand = new RelayCommand(_ => MoveSelectedQueueDown());
            RemoveSelectedFromQueueCommand = new RelayCommand(_ => _ = RemoveSelectedFromQueueAsync());
            PlaySelectedPlaylistsCommand = new RelayCommand(_ => PlaySelectedPlaylists());
            DeleteSelectedPlaylistsCommand = new RelayCommand(_ => _ = DeleteSelectedPlaylistsAsync());
            SetSelectedAsTileCommand = new RelayCommand(_ => _ = SetSelectedAsTileAsync());
            PlaySelectedItemsCommand = new RelayCommand(_ => PlaySelectedItems());
            MoveSelectedItemsUpCommand = new RelayCommand(_ => MoveSelectedItemsUp());
            MoveSelectedItemsDownCommand = new RelayCommand(_ => MoveSelectedItemsDown());
            RemoveSelectedItemsFromQueueCommand = new RelayCommand(_ => _ = RemoveSelectedItemsFromQueueAsync());

            BuildNavItems();
            LoadFavorites();

            _playback.StateChanged += OnPlaybackStateChanged;
            _playback.ItemChanged += OnPlaybackItemChanged;
        }

        public event MediaItemEventHandler PlayerRequested;

        /// <summary>
        /// 启动初始化。多次调用共享同一任务，避免页面重建后第二次调用在首次初始化尚未完成时提前返回。
        /// </summary>
        public Task InitializeAsync()
        {
            if (_initializeTask != null)
            {
                return _initializeTask;
            }
            _initializeTask = InitializeCoreAsync();
            return _initializeTask;
        }

        private async Task InitializeCoreAsync()
        {
            await _playlists.LoadAsync();
            await RefreshPlaylistsAsync();
            // 先用本地缓存渲染主页（条目立即就绪，缩略图后台补齐），不再被磁贴推送阻塞；
            // 扫描完成后再替换为真实数据。
            await LoadHomeCacheAsync();
            // 启动即恢复图片磁贴：仍早于媒体库扫描（移动端可达数分钟）推送，
            // 保留“图片磁贴不等整库扫描”的语义；有缓存/紧急图时零解码立即生效。
            await PushStartupTileAsync();
            await RefreshAsync();
            // 启动后停留主页，不再强制跳到音乐的专辑页。
            Select(NavTarget.Home);
        }

        /// <summary>启动时的图片磁贴恢复：图片轮播与「播放优先」（无播放任务时）立即用持久化缓存推送。</summary>
        private async System.Threading.Tasks.Task PushStartupTileAsync()
        {
            try
            {
                var mode = TileService.Mode;
                if (mode == TileMode.NowPlaying || mode == TileMode.Random) return;
                if (mode == TileMode.PlaybackPriority && _playback.CurrentItem != null) return;
                if (mode == TileMode.Photos)
                {
                    await StartPhotoTileAsync(useCacheIfReady: true, silent: true);
                }
                else
                {
                    await ApplyIdleTileAsync(silent: true);
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "startup tile push failed: " + ex.Message);
            }
        }

        private void BuildNavItems()
        {
            NavItems.Add(new NavItem(NavTarget.Home, "\uE80F", "主页") { IsSelected = true });
            NavItems.Add(new NavItem(NavTarget.Music, "\uE8D6", "音乐"));
            NavItems.Add(new NavItem(NavTarget.Recent, "\uE8B2", "最近添加"));
            NavItems.Add(new NavItem(NavTarget.Stats, "\uE8A5", "统计"));
            NavItems.Add(new NavItem(NavTarget.Queue, "\uE8A6", "播放队列"));
            NavItems.Add(new NavItem(NavTarget.Video, "\uE714", "视频"));
            NavItems.Add(new NavItem(NavTarget.Photos, "\uE722", "图片"));
            NavItems.Add(new NavItem(NavTarget.Favorites, "\uE734", "收藏"));
            NavItems.Add(new NavItem(NavTarget.Playlists, "\uE8FD", "播放列表"));
        }

        private void LoadFavorites()
        {
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(FavoritesKey, out object raw)
                && raw is string saved)
            {
                foreach (string path in saved.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    _favorites.Add(path);
                }
            }

            // 收藏时间与收藏路径分开保存；兼容旧版本（只有路径，没有时间戳）。
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(FavoriteTimesKey, out object timesRaw)
                && timesRaw is string savedTimes)
            {
                foreach (string line in savedTimes.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int split = line.LastIndexOf('\t');
                    if (split <= 0)
                    {
                        continue;
                    }
                    string path = line.Substring(0, split);
                    if (_favorites.Contains(path)
                        && long.TryParse(line.Substring(split + 1), out long utcTicks))
                    {
                        _favoriteAdded[path] = new DateTimeOffset(utcTicks, TimeSpan.Zero);
                    }
                }
            }
        }

        private void SaveFavorites()
        {
            ApplicationData.Current.LocalSettings.Values[FavoritesKey] = string.Join("\n", _favorites);
        }

        private void SaveFavoriteTimes()
        {
            var lines = new List<string>(_favoriteAdded.Count);
            foreach (var entry in _favoriteAdded)
            {
                lines.Add(entry.Key + "\t" + entry.Value.ToUniversalTime().Ticks);
            }
            ApplicationData.Current.LocalSettings.Values[FavoriteTimesKey] = string.Join("\n", lines);
        }

        /// <summary>
        /// 重新扫描媒体库。若已有扫描在进行，返回同一任务，调用方可等待其完成而不会并发重建列表。
        /// </summary>
        public Task RefreshAsync()
        {
            if (_isRefreshing)
            {
                return _activeRefreshTask ?? Task.CompletedTask;
            }
            _isRefreshing = true;
            _activeRefreshTask = RefreshCoreAsync();
            return _activeRefreshTask;
        }

        private async Task RefreshCoreAsync()
        {
            IsLoading = true;
            StatusMessage = "正在读取媒体…";
            try
            {
                // 记录主页缓存占位条目，扫描后由真实条目接管其文案与缩略图。
                var homePlaceholders = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
                CollectHomePlaceholders(homePlaceholders, HomeRecent);
                CollectHomePlaceholders(homePlaceholders, HomeTop);
                CollectHomePlaceholders(homePlaceholders, HomeFavorites);
                CollectHomePlaceholders(homePlaceholders, HomeNew);
                CollectHomePlaceholders(homePlaceholders, _recentPlayed);

                // 恢复已授权文件 / 文件夹、图片库、音乐 / 视频库并行扫描；
                // 图片与恢复结果先就绪后立即合并并推送图片磁贴，不等音乐 / 视频库。
                var restoreTask = _library.RestoreAsync();
                var photosTask = _library.ScanPicturesAsync();
                var librariesTask = _library.ScanLibrariesAsync();

                var saved = await restoreTask;
                var photos = await photosTask;

                var merged = new List<MediaItem>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in saved.Concat(photos))
                {
                    if (seen.Add(item.Path))
                    {
                        merged.Add(item);
                    }
                }
                AppendSessionImports(merged, seen);

                // 图片文件一就绪就先填充媒体库并推送图片磁贴（此时尚未扫描音乐/视频）。
                _allItems.Clear();
                _allItems.AddRange(merged);
                foreach (var item in merged)
                {
                    item.IsFavorite = _favorites.Contains(item.Path);
                }
                ScheduleTileRefreshAfterLibraryLoaded();

                // 音乐 / 视频库扫描已在后台并行启动，这里等待并合并进同一份媒体库列表。
                var scanned = await librariesTask;
                foreach (var item in scanned)
                {
                    if (seen.Add(item.Path))
                    {
                        merged.Add(item);
                    }
                }
                AppendSessionImports(merged, seen);
                _allItems.Clear();
                _allItems.AddRange(merged);
                foreach (var item in merged)
                {
                    item.IsFavorite = _favorites.Contains(item.Path);
                    // 播放统计先于系统属性应用，主页「常听」不必等属性加载完成。
                    PlayStatsService.Apply(item);
                    if (!string.IsNullOrEmpty(item.Path)
                        && homePlaceholders.TryGetValue(item.Path, out var placeholder)
                        && !ReferenceEquals(placeholder, item))
                    {
                        item.AdoptFromCached(placeholder);
                    }
                }

                // 把主页缓存产生的占位实例替换为扫描出的真实实例（按路径匹配），
                // 同时清掉文件已失效的条目，避免卡片停留在无封面的占位状态。
                for (int i = _recentPlayed.Count - 1; i >= 0; i--)
                {
                    var real = merged.FirstOrDefault(m =>
                        string.Equals(m.Path, _recentPlayed[i].Path, StringComparison.OrdinalIgnoreCase));
                    if (real != null)
                    {
                        _recentPlayed[i] = real;
                    }
                    else
                    {
                        _recentPlayed.RemoveAt(i);
                    }
                }

                // 先渲染主页：标题 / 缩略图使用缓存占位，系统属性随后在后台限并发补齐，
                // 不阻塞主页真实数据首显。
                ApplyViews();
                await LoadAllPropertiesAsync(merged);
                ApplyViews();
            }
            catch (Exception ex)
            {
                StatusMessage = "读取媒体失败：" + ex.Message;
            }
            finally
            {
                _isRefreshing = false;
                _activeRefreshTask = null;
                IsLoading = false;
                UpdateStatus();
                UpdateNavCounts();
            }
            // 磁贴刷新已在文件列表合并完成后立即触发（见上方），
            // 不再等到属性加载与视图构建完成，移动端上图片磁贴可以提前数分钟可用。
        }

        private void AppendSessionImports(List<MediaItem> merged, HashSet<string> seen)
        {
            foreach (var item in _sessionImportedItems)
            {
                if (item == null || string.IsNullOrEmpty(item.Path)) continue;
                if (seen.Add(item.Path))
                {
                    merged.Add(item);
                }
            }
        }

        private static void CollectHomePlaceholders(
            Dictionary<string, MediaItem> map, IEnumerable<MediaItem> items)
        {
            if (items == null) return;
            foreach (var item in items)
            {
                if (item == null || string.IsNullOrEmpty(item.Path)) continue;
                if (!map.TryGetValue(item.Path, out var existing)
                    || (existing.Thumbnail == null && item.Thumbnail != null))
                {
                    map[item.Path] = item;
                }
            }
        }

        /// <summary>
        /// 限并发加载媒体项系统属性，避免大媒体库串行等待。
        /// 使用固定数量的工作协程依次领取条目，避免为全库每项都创建等待信号量的任务。
        /// &lt;/summary&gt;
        private static async System.Threading.Tasks.Task LoadAllPropertiesAsync(List<MediaItem> items)
        {
            if (items == null || items.Count == 0) return;
            int concurrency = Helpers.UwpCompat.IsMobile ? 3 : 6;
            int workerCount = Math.Min(concurrency, items.Count);
            var cursor = new int[1];
            var workers = new List<System.Threading.Tasks.Task>(workerCount);
            for (int i = 0; i < workerCount; i++)
            {
                workers.Add(LoadPropertiesWorkerAsync(items, cursor));
            }
            await System.Threading.Tasks.Task.WhenAll(workers);
        }

        private static async System.Threading.Tasks.Task LoadPropertiesWorkerAsync(List<MediaItem> items, int[] cursor)
        {
            while (true)
            {
                int index = System.Threading.Interlocked.Increment(ref cursor[0]) - 1;
                if (index >= items.Count) return;
                var item = items[index];
                if (item == null) continue;
                try
                {
                    await item.LoadPropertiesAsync();
                }
                catch
                {
                    // LoadPropertiesAsync 内部已兜底，这里防止单个条目中断整批。
                }
            }
        }

        private async Task AddFilesAsync()
        {
            var added = await _library.PickFilesAsync();
            await MergeImportedAsync(added, "个媒体文件");
        }

        private async Task AddFolderAsync()
        {
            var added = await _library.PickFolderAsync();
            await MergeImportedAsync(added, "个媒体文件（含子文件夹）");
        }

        private async Task MergeImportedAsync(List<MediaItem> added, string unit)
        {
            if (added.Count == 0)
            {
                return;
            }

            await MergeIntoLibraryAsync(added);
            StatusMessage = $"已添加 {added.Count} {unit}";
        }

        private sealed class LibraryMergeResult
        {
            public List<MediaItem> Items { get; } = new List<MediaItem>();
            public int AddedCount { get; set; }
        }

        /// <summary>
        /// 把已通过验证的文件合并进媒体库；同一路径已有条目时返回库中实例，不创建重复卡片。
        /// </summary>
        private async Task<LibraryMergeResult> MergeIntoLibraryAsync(IEnumerable<MediaItem> incoming)
        {
            var result = new LibraryMergeResult();
            bool changed = false;
            foreach (var item in incoming)
            {
                if (item?.File == null) continue;

                var existing = FindLibraryItem(item.Path);
                if (existing == null)
                {
                    await item.LoadPropertiesAsync();
                    // 读取属性期间刷新扫描或另一批拖入可能已加入同一路径，需要重新检查。
                    existing = FindLibraryItem(item.Path);
                }
                if (existing != null)
                {
                    result.Items.Add(existing);
                    continue;
                }

                item.IsFavorite = _favorites.Contains(item.Path);
                _allItems.Add(item);
                _sessionImportedItems.Add(item);
                result.Items.Add(item);
                result.AddedCount++;
                changed = true;
            }

            if (changed)
            {
                ApplyViews();
                UpdateNavCounts();
            }
            return result;
        }

        private MediaItem FindLibraryItem(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            return _allItems.FirstOrDefault(x =>
                string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 判断两个媒体项是否指向同一文件：优先引用相等，其次比较非空路径；
        /// 无路径的临时文件（部分拖拽 / 文件关联来源）回退到 StorageFile 比较。
        /// </summary>
        private static bool IsSameMedia(MediaItem left, MediaItem right)
        {
            if (left == null || right == null) return false;
            if (ReferenceEquals(left, right)) return true;
            if (left.Kind != right.Kind) return false;
            if (!string.IsNullOrEmpty(left.Path) || !string.IsNullOrEmpty(right.Path))
            {
                return !string.IsNullOrEmpty(left.Path)
                    && !string.IsNullOrEmpty(right.Path)
                    && string.Equals(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);
            }
            if (left.File == null || right.File == null) return false;
            if (ReferenceEquals(left.File, right.File)) return true;
            try
            {
                if (!Windows.Foundation.Metadata.ApiInformation.IsMethodPresent(
                    "Windows.Storage.StorageFile", "IsEqual"))
                {
                    return false;
                }
                return left.File.IsEqual(right.File);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 验证并按类型打开外部文件（拖拽 / 文件关联）。
        /// 无效文件直接拒绝；有效文件按第一个有效项的类型分流：
        /// 图片 → 显式灯箱图集；音频 / 视频 → 显式临时播放队列。
        /// importToLibrary=true 时，有效文件才会写入 FutureAccessList 并合并进媒体库。
        /// </summary>
        public async Task<ExternalOpenResult> OpenExternalFilesAsync(
            IReadOnlyList<IStorageItem> items,
            bool importToLibrary,
            Action<string> progress = null)
        {
            var result = new ExternalOpenResult { ImportToLibrary = importToLibrary };
            if (items == null || items.Count == 0)
            {
                return result;
            }

            var files = new List<StorageFile>();
            foreach (var item in items)
            {
                if (item is StorageFile file) files.Add(file);
                else if (item is StorageFolder) result.FolderCount++;
            }
            result.TotalFiles = files.Count;

            var validated = new List<MediaItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Count; i++)
            {
                var file = files[i];
                progress?.Invoke($"正在检查 {i + 1}/{files.Count}：{file.Name}");
                var check = await MediaFileValidator.ValidateAsync(file);
                if (!check.IsValid)
                {
                    string reason = string.IsNullOrEmpty(check.Error) ? "无法打开" : check.Error;
                    result.Rejections.Add(new ExternalOpenRejection
                    {
                        FileName = file.Name,
                        Reason = reason
                    });
                    DebugLog.Write("DROP", $"rejected {file.Name}: {reason}");
                    continue;
                }

                string key = string.IsNullOrEmpty(file.Path) ? file.Name : file.Path;
                if (!seen.Add(key))
                {
                    result.DuplicateCount++;
                    continue;
                }
                validated.Add(check.Item);
            }

            result.ValidCount = validated.Count;
            if (validated.Count == 0)
            {
                return result;
            }

            List<MediaItem> usable;
            if (importToLibrary)
            {
                // 只把验证通过的文件写入持久访问列表与媒体库。
                _library.RememberFiles(validated.Select(i => i.File));
                var merge = await MergeIntoLibraryAsync(validated);
                usable = merge.Items;
                result.LibraryAddedCount = merge.AddedCount;
            }
            else
            {
                // 仅本次打开：不写入 FutureAccessList、不写入媒体库；
                // 已在库中的文件仍复用库条目，避免同一文件出现两个实例。
                usable = new List<MediaItem>();
                foreach (var item in validated)
                {
                    var existing = FindLibraryItem(item.Path);
                    if (existing != null)
                    {
                        usable.Add(existing);
                    }
                    else
                    {
                        await item.LoadPropertiesAsync();
                        usable.Add(item);
                    }
                }
            }

            var first = usable[0];
            var openedItems = usable.Where(i => i.Kind == first.Kind).ToList();
            result.OpenedKind = first.Kind;
            result.OpenedCount = openedItems.Count;
            result.IgnoredOtherKindCount = usable.Count - openedItems.Count;
            result.OpenedStartItem = first;

            // 从文件夹打开单张图片时，尝试把同文件夹的其余图片补进灯箱集合。
            // 先枚举父文件夹（图片库内 / 已授权文件夹可行）；被沙箱拒绝时退回
            // 媒体库中同文件夹的图片（该文件夹此前导入过时可用）；都没有则维持单张。
            // OpenedCount 保持为用户实际打开的文件数。
            if (first.Kind == MediaKind.Photo && openedItems.Count == 1)
            {
                var siblings = await GetSiblingPhotosAsync(first);
                if (siblings == null)
                {
                    var libraryPhotos = GetSameFolderPhotos(first);
                    if (libraryPhotos.Count > 1)
                    {
                        siblings = libraryPhotos;
                    }
                }
                if (siblings != null && siblings.Count > 1)
                {
                    openedItems = siblings;
                }
            }
            result.OpenedItems.AddRange(openedItems);

            // 文件关联 / 临时打开的文件不在库扫描流程里，必须显式加载缩略图，
            // 否则播放器封面与图片胶片条没有预览；首项等加载完再打开，其余顺序补齐。
            // 预热只覆盖前段，滚动到更后面的项由胶片条的 ContainerContentChanging 按需加载，
            // 凡是已经在胶卷中显示的图片一定会补上预览。
            if (!first.HasThumbnail)
            {
                await first.LoadThumbnailAsync();
            }
            if (openedItems.Count > 1)
            {
                int eagerThumbnails = Helpers.UwpCompat.IsMobile ? 30 : 300;
                _ = LoadExternalThumbnailsAsync(openedItems.Skip(1).Take(eagerThumbnails).ToList());
            }

            if (first.Kind == MediaKind.Photo)
            {
                PhotoCollectionRequested?.Invoke(this, openedItems, first);
            }
            else
            {
                await OpenPlaybackCollectionAsync(openedItems, first);
            }
            return result;
        }

        /// <summary>
        /// 枚举同文件夹图片（父文件夹 → 过滤图片扩展名 → 按文件名排序）。
        /// 沙箱只在有权限时允许枚举：图片库内、已授权（导入 / 选择器记住）的文件夹可行；
        /// 其他位置会拒绝访问——此时返回 null（区别于“文件夹没有图片”的空列表）。
        /// </summary>
        public async Task<List<MediaItem>> GetSiblingPhotosAsync(MediaItem item)
        {
            try
            {
                if (item?.File == null)
                {
                    return null;
                }
                var parent = await item.File.GetParentAsync();
                if (parent == null)
                {
                    return null;
                }
                return await GetPhotosInFolderAsync(parent, item);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 枚举指定文件夹中的图片（浅层，按文件名排序，复用 reuseItem 的实例）。
        /// 选择器返回的文件夹已带授权，必定可枚举；异常时返回 null。
        /// </summary>
        public async Task<List<MediaItem>> GetPhotosInFolderAsync(StorageFolder folder, MediaItem reuseItem)
        {
            try
            {
                if (folder == null)
                {
                    return null;
                }
                var options = new QueryOptions(CommonFileQuery.DefaultQuery, LibraryService.PhotoExtensions)
                {
                    FolderDepth = FolderDepth.Shallow
                };
                var files = await folder.CreateFileQueryWithOptions(options).GetFilesAsync();
                var siblings = new List<MediaItem>();
                foreach (var file in files)
                {
                    if (LibraryService.GetKind(file.FileType) != MediaKind.Photo)
                    {
                        continue;
                    }
                    // 沿用已打开实例（其缩略图 / 属性已就绪），其余新建轻量条目。
                    bool isReuse = reuseItem != null && !string.IsNullOrEmpty(reuseItem.Path)
                        && string.Equals(file.Path, reuseItem.Path, StringComparison.OrdinalIgnoreCase);
                    siblings.Add(isReuse ? reuseItem : new MediaItem(file, MediaKind.Photo));
                }
                siblings.Sort((a, b) => string.Compare(
                    System.IO.Path.GetFileName(a.Path ?? a.File?.Name ?? string.Empty),
                    System.IO.Path.GetFileName(b.Path ?? b.File?.Name ?? string.Empty),
                    StringComparison.OrdinalIgnoreCase));
                return siblings;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static async Task LoadExternalThumbnailsAsync(List<MediaItem> items)
        {
            foreach (var item in items)
            {
                if (item == null || item.HasThumbnail) continue;
                await item.LoadThumbnailAsync();
                await Task.Yield();
            }
        }

        /// <summary>
        /// 用显式列表替换播放队列并开始播放；若起点仍是当前曲目，只更新队列而不重新赋值播放源。
        /// </summary>
        private async Task OpenPlaybackCollectionAsync(List<MediaItem> items, MediaItem start)
        {
            if (items == null || items.Count == 0) return;
            if (start == null) start = items[0];

            var current = _playback.CurrentItem;
            if (current != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (IsSameMedia(items[i], current))
                    {
                        if (IsSameMedia(start, current))
                        {
                            start = current;
                        }
                        items[i] = current;
                    }
                }
            }

            await _playback.PlayQueueAsync(items, start);
            PlayerRequested?.Invoke(this, start);
        }

        private int _thumbnailLoadVersion;
        private readonly HashSet<MediaItem> _visibleThumbnailInFlight = new HashSet<MediaItem>();

        /// <summary>
        /// 只为当前可见视图安排缩略图加载；新请求会使旧循环尽快停止，避免切页 / 刷新后
        /// 仍按旧列表顺序加载全库缩略图。
        /// </summary>
        private void StartVisibleThumbnailLoad()
        {
            int version = ++_thumbnailLoadVersion;
            _ = LoadVisibleThumbnailsAsync(version);
        }

        private List<MediaItem> CollectVisibleThumbnailItems()
        {
            var result = new List<MediaItem>();
            var seen = new HashSet<MediaItem>();
            Action<MediaItem> add = item =>
            {
                if (item == null || item.HasThumbnail) return;
                if (seen.Add(item)) result.Add(item);
            };

            switch (_currentNav)
            {
                case NavTarget.Home:
                    // 按主页从上到下的可见顺序优先加载。
                    foreach (var item in HomeRecent) add(item);
                    foreach (var item in HomeTop) add(item);
                    foreach (var item in HomeFavorites) add(item);
                    foreach (var item in HomeNew) add(item);
                    break;
                case NavTarget.Music:
                    // 歌曲 / 歌手列表不显示缩略图；仅专辑页加载专辑首曲封面。
                    if (_selectedTab == 2)
                    {
                        foreach (var album in Albums) add(album?.FirstItem);
                    }
                    break;
                case NavTarget.Stats:
                case NavTarget.Playlists:
                    break;
                default:
                    foreach (var item in CurrentItems) add(item);
                    break;
            }
            return result;
        }

        private async System.Threading.Tasks.Task LoadVisibleThumbnailsAsync(int version)
        {
            var items = CollectVisibleThumbnailItems();
            if (items.Count == 0) return;

            int concurrency = Helpers.UwpCompat.IsMobile ? 2 : 4;
            int workerCount = Math.Min(concurrency, items.Count);
            var cursor = new int[1];
            var workers = new List<System.Threading.Tasks.Task>(workerCount);
            for (int i = 0; i < workerCount; i++)
            {
                workers.Add(LoadVisibleThumbnailWorkerAsync(items, version, cursor));
            }
            await System.Threading.Tasks.Task.WhenAll(workers);
        }

        private async System.Threading.Tasks.Task LoadVisibleThumbnailWorkerAsync(
            List<MediaItem> items, int version, int[] cursor)
        {
            while (version == _thumbnailLoadVersion)
            {
                int index = System.Threading.Interlocked.Increment(ref cursor[0]) - 1;
                if (index >= items.Count) return;
                var item = items[index];
                // 同一实例可能在前一次视图刷新中仍在加载，跳过以避免重复解码。
                if (item == null || item.HasThumbnail || !_visibleThumbnailInFlight.Add(item))
                {
                    continue;
                }
                try
                {
                    if (version != _thumbnailLoadVersion) return;
                    await LoadOneVisibleThumbnailAsync(item);
                }
                finally
                {
                    _visibleThumbnailInFlight.Remove(item);
                }
            }
        }

        private async System.Threading.Tasks.Task LoadOneVisibleThumbnailAsync(MediaItem item)
        {
            try
            {
                if (item == null || item.HasThumbnail) return;
                await item.LoadThumbnailAsync();
                if (item.Thumbnail == null) return;

                if (_currentNav == NavTarget.Music && _selectedTab == 2)
                {
                    foreach (var album in Albums)
                    {
                        if (ReferenceEquals(album.FirstItem, item) && album.Thumbnail == null)
                        {
                            album.Thumbnail = item.Thumbnail;
                        }
                    }
                }
            }
            catch
            {
                // 单张缩略图失败时保留占位首字母。
            }
        }

        public void Select(NavTarget target)
        {
            // 切换界面时收起所有多选状态，避免操作条串到别的视图。
            IsMultiSelect = false;
            IsQueueMultiSelect = false;
            IsPlaylistMultiSelect = false;

            bool sameNav = _currentNav == target;
            SortMode previousSort = _sortMode;
            _currentNav = target;
            if (target == NavTarget.Recent)
            {
                // “最近添加”默认按添加时间倒序，避免沿用其他视图的排序。
                _sortMode = SortMode.DateCreated;
            }
            else if (target == NavTarget.Favorites)
            {
                // 收藏默认按加入收藏的时间倒序；也可切换为按最近添加到库排序。
                _sortMode = SortMode.FavoriteDate;
            }
            // 排序选项随视图变化：仅音乐视图有「专辑」，图片 / 播放列表没有「时长」；
            // 若当前排序在新视图不可用，回退到「标题」并同步下拉框与溢出菜单。
            UpdateSortOptionsForNav();
            UpdateRecentAutoFilterNote();
            bool viewChanged = !sameNav || previousSort != _sortMode || !_viewsBuilt;
            foreach (var item in NavItems)
            {
                item.IsSelected = item.Target == target;
            }
            PageTitle = target == NavTarget.Music ? "我的音乐"
                : NavItems.FirstOrDefault(n => n.Target == target)?.Label ?? "媒体";
            OnPropertyChanged(nameof(ShowMusicTabs));
            OnPropertyChanged(nameof(PageTitle));
            OnPropertyChanged(nameof(IsLibraryMultiSelectAvailable));
            OnPropertyChanged(nameof(IsQueueNav));
            OnPropertyChanged(nameof(IsPhotoNav));
            OnPropertyChanged(nameof(IsQueueActionAvailable));
            OnPropertyChanged(nameof(IsAlbumsVisible));
            OnPropertyChanged(nameof(IsSongsVisible));
            OnPropertyChanged(nameof(IsArtistsVisible));
            OnPropertyChanged(nameof(IsGenericVisible));
            OnPropertyChanged(nameof(IsStatsVisible));
            OnPropertyChanged(nameof(IsHomeVisible));
            OnPropertyChanged(nameof(IsRecentVisible));
            OnPropertyChanged(nameof(IsToolbarVisible));
            OnPropertyChanged(nameof(IsPlaylistsVisible));
            OnPropertyChanged(nameof(StatsText));
            // 同一导航重复点击且排序未变化时不再重建视图（避免初始化末尾重复 ApplyViews 与重复保存主页缓存）。
            if (viewChanged)
            {
                ApplyViews();
            }
        }

        public void SetTab(int index)
        {
            SelectedTab = index;
        }

        /// <summary>切换“最近添加”的媒体类型筛选（全部 / 音乐 / 视频 / 图片）。</summary>
        public void SetRecentFilter(RecentMediaFilter filter)
        {
            if (_recentFilter == filter)
            {
                return;
            }
            _recentFilter = filter;
            OnPropertyChanged(nameof(IsRecentFilterAll));
            OnPropertyChanged(nameof(IsRecentFilterMusic));
            OnPropertyChanged(nameof(IsRecentFilterVideo));
            OnPropertyChanged(nameof(IsRecentFilterPhotos));
            // 筛选决定了可用排序（例如图片没有时长 / 专辑），先校正排序再重建列表与说明。
            UpdateSortOptionsForNav();
            UpdateRecentAutoFilterNote();
            ApplyViews();
        }

        /// <summary>记住文件夹访问权限（供外部打开后的同文件夹浏览与后续媒体库刷新）。</summary>
        public void RememberFolder(StorageFolder folder)
        {
            _library.RememberFolder(folder);
        }

        /// <summary>
        /// 同一文件夹下的图片（含指定项），按文件名排序。
        /// 主页等会清空 CurrentItems 的视图上点击图片时，用它与同文件夹图片组成灯箱集合。
        /// </summary>
        public List<MediaItem> GetSameFolderPhotos(MediaItem item)
        {
            var result = new List<MediaItem>();
            if (item == null || item.Kind != MediaKind.Photo)
            {
                return result;
            }
            string folder = string.IsNullOrEmpty(item.Path)
                ? null
                : System.IO.Path.GetDirectoryName(item.Path);
            if (string.IsNullOrEmpty(folder))
            {
                result.Add(item);
                return result;
            }

            foreach (var candidate in _allItems)
            {
                if (candidate == null || candidate.Kind != MediaKind.Photo
                    || string.IsNullOrEmpty(candidate.Path))
                {
                    continue;
                }
                string candidateFolder = System.IO.Path.GetDirectoryName(candidate.Path);
                if (string.Equals(candidateFolder, folder, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(candidate);
                }
            }
            // 点击的项可能来自主页缓存等非库实例，确保它在集合里。
            if (!result.Contains(item))
            {
                result.Add(item);
            }
            result.Sort((a, b) => string.Compare(
                System.IO.Path.GetFileName(a.Path ?? string.Empty),
                System.IO.Path.GetFileName(b.Path ?? string.Empty),
                StringComparison.OrdinalIgnoreCase));
            return result;
        }

        public async Task OpenItemAsync(MediaItem item, bool fromRecent = false)
        {
            if (item == null)
            {
                return;
            }

            if (item.Kind == MediaKind.Photo)
            {
                PhotoRequested?.Invoke(this, item);
                return;
            }

            // 再次点击正在播放的同一项时不要重建播放源：
            // 重复赋值 MediaPlayer.Source 会抛异常并导致崩溃，只需重新打开播放界面。
            // 外部临时打开与媒体库条目可能是不同实例，因此按路径比较。
            var current = _playback.CurrentItem;
            if (IsSameMedia(current, item))
            {
                PlayerRequested?.Invoke(this, current);
                return;
            }

            // 队列范围可配置：从最近播放 / 从媒体库分别控制是否带入库中同类内容。
            // 文件关联打开的文件不在媒体库中，此时只把它们自己作为队列。
            bool expand = fromRecent ? PlaybackSettings.ExpandRecent : PlaybackSettings.ExpandLibrary;
            List<MediaItem> queue;
            if (expand)
            {
                queue = _allItems.Where(i => i.Kind == item.Kind).ToList();
                if (!queue.Contains(item))
                {
                    queue = new List<MediaItem> { item };
                }
            }
            else
            {
                queue = new List<MediaItem> { item };
            }
            await _playback.PlayQueueAsync(queue, item);
            PlayerRequested?.Invoke(this, item);
        }

        public async Task OpenAlbumAsync(AlbumCard album)
        {
            if (album?.Items == null || album.Items.Count == 0)
            {
                return;
            }
            await _playback.PlayQueueAsync(album.Items, album.FirstItem);
            PlayerRequested?.Invoke(this, album.FirstItem);
        }

        public void OpenArtist(ArtistCard artist)
        {
            if (artist == null)
            {
                return;
            }
            ArtistFilter = artist.Name;
            SelectedTab = 0;
        }

        public void ToggleFavorite(MediaItem item)
        {
            if (item == null)
            {
                return;
            }

            item.IsFavorite = !item.IsFavorite;
            if (item.IsFavorite)
            {
                _favorites.Add(item.Path);
                _favoriteAdded[item.Path] = DateTimeOffset.Now;
            }
            else
            {
                _favorites.Remove(item.Path);
                _favoriteAdded.Remove(item.Path);
            }
            SaveFavorites();
            SaveFavoriteTimes();
            UpdateNavCounts();
            ApplyViews();
            // 收藏变化会影响「图片轮播优先使用收藏图片」的回落列表，播放中同步预热缓存。
            if (TileService.Mode == TileMode.PlaybackPriority && _playback.CurrentItem != null)
            {
                _ = PrewarmIdlePhotoTileAsync();
            }
        }

        /// <summary>把一项追加到当前播放队列（不立即播放）。</summary>
        public void AddToQueue(MediaItem item)
        {
            if (item == null || item.File == null) return;
            if (item.Kind == MediaKind.Photo) return;
            if (_playback.Queue.Any(i => i.Path == item.Path))
            {
                StatusMessage = "该条目已在播放队列中";
                return;
            }
            _playback.Queue.Add(item);
            UpdateNavCounts();
            StatusMessage = $"已加入播放队列：{item.Title}";
        }

        /// <summary>从媒体库移除一项（只移除列表，不删除磁盘文件）。</summary>
        public void RemoveFromLibrary(MediaItem item)
        {
            if (item == null) return;
            _allItems.Remove(item);
            _sessionImportedItems.RemoveAll(x => x == null || ReferenceEquals(x, item)
                || (!string.IsNullOrEmpty(item.Path) && !string.IsNullOrEmpty(x.Path)
                    && string.Equals(x.Path, item.Path, StringComparison.OrdinalIgnoreCase)));
            CurrentItems.Remove(item);
            Songs.Remove(item);
            _ = _playback.RemoveFromQueueAsync(_playback.Queue.IndexOf(item));
            if (item.IsFavorite)
            {
                _favorites.Remove(item.Path);
                _favoriteAdded.Remove(item.Path);
                SaveFavorites();
                SaveFavoriteTimes();
            }
            UpdateNavCounts();
            ApplyViews();
            StatusMessage = $"已从媒体库移除：{item.Title}（文件未删除）";
        }

        public void SyncSelection(IEnumerable<MediaItem> added, IEnumerable<MediaItem> removed)
        {
            if (removed != null)
            {
                foreach (var item in removed.ToList()) SelectedItems.Remove(item);
            }
            if (added != null)
            {
                foreach (var item in added)
                {
                    if (item != null && !SelectedItems.Contains(item)) SelectedItems.Add(item);
                }
            }
            OnPropertyChanged(nameof(SelectionSummary));
            NotifySelectionKinds();
            UpdateStatus();
        }

        private void NotifySelectionKinds()
        {
            OnPropertyChanged(nameof(ShowMediaSelectionActions));
            OnPropertyChanged(nameof(ShowPhotoSelectionActions));
            OnPropertyChanged(nameof(ShowQueueSelectionActions));
            OnPropertyChanged(nameof(IsQueueActionAvailable));
        }

        public void SyncQueueSelection(IEnumerable<MediaItem> added, IEnumerable<MediaItem> removed)
        {
            if (removed != null)
                foreach (var item in removed.ToList()) SelectedQueueItems.Remove(item);
            if (added != null)
                foreach (var item in added)
                    if (item != null && !SelectedQueueItems.Contains(item)) SelectedQueueItems.Add(item);
            OnPropertyChanged(nameof(QueueSelectionSummary));
        }

        public void SyncPlaylistSelection(IEnumerable<Playlist> added, IEnumerable<Playlist> removed)
        {
            if (removed != null)
                foreach (var item in removed.ToList()) SelectedPlaylists.Remove(item);
            if (added != null)
                foreach (var item in added)
                    if (item != null && !SelectedPlaylists.Contains(item)) SelectedPlaylists.Add(item);
            OnPropertyChanged(nameof(PlaylistSelectionSummary));
        }

        public async System.Threading.Tasks.Task RemoveSelectedFromQueueAsync()
        {
            foreach (var item in SelectedQueueItems.ToList())
            {
                await _playback.RemoveFromQueueAsync(item);
            }
            SelectedQueueItems.Clear();
            OnPropertyChanged(nameof(QueueSelectionSummary));
            StatusMessage = "已从播放队列移除选中项";
        }

        public void MoveSelectedQueueUp()
        {
            foreach (var item in SelectedQueueItems.ToList())
            {
                int index = _playback.Queue.IndexOf(item);
                if (index > 0) _playback.MoveQueueItem(index, index - 1);
            }
        }

        public void MoveSelectedQueueDown()
        {
            foreach (var item in SelectedQueueItems.Reverse())
            {
                int index = _playback.Queue.IndexOf(item);
                if (index >= 0 && index < _playback.Queue.Count - 1)
                    _playback.MoveQueueItem(index, index + 1);
            }
        }

        public void PlaySelectedQueueItems()
        {
            foreach (var item in SelectedQueueItems.ToList())
            {
                PlayQueueItemCommand.Execute(item);
            }
        }

        public async System.Threading.Tasks.Task DeleteSelectedPlaylistsAsync()
        {
            foreach (var playlist in SelectedPlaylists.ToList())
            {
                await _playlists.DeleteAsync(playlist);
            }
            SelectedPlaylists.Clear();
            OnPropertyChanged(nameof(PlaylistSelectionSummary));
            await RefreshPlaylistsAsync();
            StatusMessage = "已删除选中的播放列表";
        }

        public void PlaySelectedPlaylists()
        {
            foreach (var playlist in SelectedPlaylists.ToList())
            {
                PlayPlaylistCommand.Execute(playlist);
            }
        }

        public void PlaySelectedItems()
        {
            foreach (var item in SelectedItems.ToList())
            {
                PlayQueueItemCommand.Execute(item);
            }
        }

        public void MoveSelectedItemsUp()
        {
            foreach (var item in SelectedItems.ToList())
            {
                int index = _playback.Queue.IndexOf(item);
                if (index > 0) _playback.MoveQueueItem(index, index - 1);
            }
        }

        public void MoveSelectedItemsDown()
        {
            foreach (var item in SelectedItems.Reverse())
            {
                int index = _playback.Queue.IndexOf(item);
                if (index >= 0 && index < _playback.Queue.Count - 1)
                    _playback.MoveQueueItem(index, index + 1);
            }
        }

        public async System.Threading.Tasks.Task RemoveSelectedItemsFromQueueAsync()
        {
            foreach (var item in SelectedItems.ToList())
            {
                await _playback.RemoveFromQueueAsync(item);
            }
            SelectedItems.Clear();
            OnPropertyChanged(nameof(SelectionSummary));
            NotifySelectionKinds();
        }

        private async System.Threading.Tasks.Task SetSelectedAsTileAsync()
        {
            var photos = SelectedItems.Where(i => i != null && i.Kind == MediaKind.Photo).ToList();
            if (photos.Count == 0) return;
            await SetPhotoTileAsync(photos);
            StatusMessage = $"已将 {photos.Count} 张图片设为磁贴轮播";
        }

        /// <summary>显式把指定图片设为磁贴（图片页 / 多选 / 右键）；遵循当前轮播间隔设置。</summary>
        public async System.Threading.Tasks.Task SetPhotoTileAsync(IEnumerable<MediaItem> photos)
        {
            _tileNowPlaying = false;
            await TileService.ApplyPhotoTileAsync(photos);
        }

        public void AddSelectedToQueue()
        {
            foreach (var item in SelectedItems.ToList()) AddToQueue(item);
        }

        public async System.Threading.Tasks.Task AddSelectedToPlaylist(Playlist playlist)
        {
            if (playlist == null) return;
            int count = 0;
            foreach (var item in SelectedItems.ToList())
            {
                await _playlists.ToggleItemAsync(playlist, item.Path);
                count++;
            }
            await RefreshPlaylistsAsync();
            StatusMessage = $"已添加 {count} 项到播放列表「{playlist.Name}」";
        }

        public void FavoriteSelected()
        {
            foreach (var item in SelectedItems.ToList())
            {
                if (item != null && !item.IsFavorite) ToggleFavorite(item);
            }
        }

        public void RemoveSelected()
        {
            foreach (var item in SelectedItems.ToList()) RemoveFromLibrary(item);
            SelectedItems.Clear();
            OnPropertyChanged(nameof(SelectionSummary));
            NotifySelectionKinds();
        }

        public void ClearSavedFiles()
        {
            _library.ClearSavedFiles();
            _sessionImportedItems.Clear();
            StatusMessage = "已清除已保存的文件访问权限";
        }

        /// <summary>
        /// 主题 / 强调色变化后刷新使用转换器的绑定。
        /// </summary>
        public void RefreshTheme()
        {
            foreach (var item in NavItems)
            {
                item.RefreshSelection();
            }
            OnPropertyChanged(nameof(TrackFallbackBrush));
        }

        private void ClearArtistFilter()
        {
            ArtistFilter = string.Empty;
        }

        private void ShuffleAll()
        {
            var items = VisiblePlayableItems();
            if (items.Count == 0)
            {
                StatusMessage = "当前视图没有可播放的媒体";
                return;
            }

            _playback.SetMode(PlaybackMode.Shuffle);
            var start = items[new Random().Next(items.Count)];
            _ = _playback.PlayQueueAsync(items, start);
            PlayerRequested?.Invoke(this, start);
        }

        private List<MediaItem> VisiblePlayableItems()
        {
            if (_currentNav == NavTarget.Music)
            {
                IEnumerable<MediaItem> source = Songs;
                if (_selectedTab == 2)
                {
                    source = Albums.SelectMany(a => a.Items);
                }
                return source.Where(i => i.Kind != MediaKind.Photo).ToList();
            }
            return CurrentItems.Where(i => i.Kind != MediaKind.Photo).ToList();
        }

        private bool _viewsBuilt;

        private void ApplyViews()
        {
            _viewsBuilt = true;
            // 主页数据始终维护（缓存快照依赖它），但音乐 / 通用视图只在当前导航需要时构建。
            BuildHomeView();
            if (_currentNav == NavTarget.Music)
            {
                BuildMusicViews();
            }
            else if (_currentNav == NavTarget.Stats || _currentNav == NavTarget.Home)
            {
                // 主页不再把隐藏的通用列表填成全库条目。
                CurrentItems.Clear();
            }
            else
            {
                BuildGenericView();
            }
            UpdateStatus();
            StartVisibleThumbnailLoad();
        }

        private void BuildHomeView()
        {
            var recent = _recentPlayed.Take(8).ToList();
            var top = _allItems.Where(i => i.PlayCount > 0)
                .OrderByDescending(i => i.PlayCount).Take(8).ToList();
            var favorites = _allItems.Where(i => i.IsFavorite).Take(8).ToList();
            var newest = _allItems
                .OrderByDescending(i => i.File == null ? DateTimeOffset.MinValue : i.File.DateCreated)
                .Take(8).ToList();

            bool changed = SyncHomeCollection(HomeRecent, recent);
            changed |= SyncHomeCollection(HomeTop, top);
            changed |= SyncHomeCollection(HomeFavorites, favorites);
            changed |= SyncHomeCollection(HomeNew, newest);

            if (changed)
            {
                NotifyHomeChanged();
            }
            else
            {
                UpdateHomeStats();
            }
            // 仅当四区缓存内容（含标题 / 副标题）确实变化时才写 LocalSettings。
            SaveHomeCacheIfChanged();
        }

        private static bool SyncHomeCollection(ObservableCollection<MediaItem> target, List<MediaItem> source)
        {
            bool same = target.Count == source.Count;
            if (same)
            {
                for (int i = 0; i < source.Count; i++)
                {
                    if (!IsSameHomeEntry(target[i], source[i]))
                    {
                        same = false;
                        break;
                    }
                }
            }
            if (same)
            {
                // 路径未变但刷新替换了实例时同步引用，保证卡片继续跟随新实例更新。
                bool updated = false;
                for (int i = 0; i < source.Count; i++)
                {
                    if (!ReferenceEquals(target[i], source[i]))
                    {
                        target[i] = source[i];
                        updated = true;
                    }
                }
                return updated;
            }

            target.Clear();
            foreach (var item in source)
            {
                target.Add(item);
            }
            return true;
        }

        private static bool IsSameHomeEntry(MediaItem left, MediaItem right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null) return false;
            if (string.IsNullOrEmpty(left.Path) || string.IsNullOrEmpty(right.Path)) return false;
            return string.Equals(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>清空「最近播放」列表（不影响播放统计 / 常听），并同步清理缓存。</summary>
        public void ClearRecentPlayed()
        {
            _recentPlayed.Clear();
            BuildHomeView();
            // BuildHomeView 末尾的 SaveHomeCacheIfChanged 会用清空后的列表覆盖缓存。
            HomeCacheService.Save(HomeCacheService.RecentKey, new List<HomeCacheService.CachedItem>());
        }

        private void NotifyHomeChanged()
        {
            UpdateHomeStats();
            OnPropertyChanged(nameof(HasHomeRecent));
            OnPropertyChanged(nameof(HasHomeTop));
            OnPropertyChanged(nameof(HasHomeFavorites));
            OnPropertyChanged(nameof(HasHomeNew));
        }

        private string _homeCacheSignature;

        private void SaveHomeCacheIfChanged()
        {
            string signature = BuildHomeCacheSignature();
            if (string.Equals(signature, _homeCacheSignature, StringComparison.Ordinal))
            {
                return;
            }
            _homeCacheSignature = signature;
            SaveHomeCache();
        }

        private string BuildHomeCacheSignature()
        {
            var sb = new System.Text.StringBuilder();
            AppendHomeCacheSignature(sb, HomeRecent);
            sb.Append('\u0002');
            AppendHomeCacheSignature(sb, HomeTop);
            sb.Append('\u0002');
            AppendHomeCacheSignature(sb, HomeFavorites);
            sb.Append('\u0002');
            AppendHomeCacheSignature(sb, HomeNew);
            return sb.ToString();
        }

        private static void AppendHomeCacheSignature(System.Text.StringBuilder sb, IEnumerable<MediaItem> items)
        {
            foreach (var item in items)
            {
                if (item == null) continue;
                sb.Append(item.Path).Append('\u0001')
                  .Append((int)item.Kind).Append('\u0001')
                  .Append(item.Title).Append('\u0001')
                  .Append(item.Subtitle).Append('\u0001');
            }
        }

        /// <summary>把当前主页四区快照写入本地缓存，供下次启动立即渲染。</summary>
        private void SaveHomeCache()
        {
            HomeCacheService.Save(HomeCacheService.RecentKey,
                HomeRecent.Select(i => new HomeCacheService.CachedItem
                { Path = i.Path, Kind = (int)i.Kind, Title = i.Title, Subtitle = i.Subtitle }));
            HomeCacheService.Save(HomeCacheService.TopKey,
                HomeTop.Select(i => new HomeCacheService.CachedItem
                { Path = i.Path, Kind = (int)i.Kind, Title = i.Title, Subtitle = i.Subtitle }));
            HomeCacheService.Save(HomeCacheService.FavKey,
                HomeFavorites.Select(i => new HomeCacheService.CachedItem
                { Path = i.Path, Kind = (int)i.Kind, Title = i.Title, Subtitle = i.Subtitle }));
            HomeCacheService.Save(HomeCacheService.NewKey,
                HomeNew.Select(i => new HomeCacheService.CachedItem
                { Path = i.Path, Kind = (int)i.Kind, Title = i.Title, Subtitle = i.Subtitle }));
        }

        /// <summary>
        /// 启动时先用缓存占位渲染主页，避免等待媒体库扫描。
        /// 条目创建完成后立即通知显示文字；缩略图后台限并发补齐，不阻塞主页首显与媒体库扫描。
        /// </summary>
        private async System.Threading.Tasks.Task LoadHomeCacheAsync()
        {
            int concurrency = Helpers.UwpCompat.IsMobile ? 2 : 4;
            var cachedItems = new List<MediaItem>();
            using (var gate = new SemaphoreSlim(concurrency))
            {
                // 四个区并行解析文件，但同一区内的顺序保持不变。
                var recentTask = FillHomeSectionFromCacheAsync(HomeRecent, HomeCacheService.RecentKey, gate);
                var topTask = FillHomeSectionFromCacheAsync(HomeTop, HomeCacheService.TopKey, gate);
                var favoritesTask = FillHomeSectionFromCacheAsync(HomeFavorites, HomeCacheService.FavKey, gate);
                var newTask = FillHomeSectionFromCacheAsync(HomeNew, HomeCacheService.NewKey, gate);
                var sections = await System.Threading.Tasks.Task.WhenAll(
                    recentTask, topTask, favoritesTask, newTask);

                NotifyHomeChanged();

                foreach (var section in sections)
                {
                    cachedItems.AddRange(section);
                }
            }

            if (cachedItems.Count > 0)
            {
                // 占位条目的缩略图在后台补齐，不阻塞主页显示；扫描完成后会被真实条目替换。
                _ = LoadCachedHomeThumbnailsAsync(cachedItems);
            }
        }

        private async System.Threading.Tasks.Task<List<MediaItem>> FillHomeSectionFromCacheAsync(
            ObservableCollection<MediaItem> target, string key, SemaphoreSlim gate)
        {
            var loaded = new List<MediaItem>();
            // 同一文件可能在多个区出现，缓存加载必须按路径去重，
            // 否则重启后最近播放会堆积同一文件的多条记录。
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new List<System.Threading.Tasks.Task<MediaItem>>();
            foreach (var cached in HomeCacheService.Load(key))
            {
                if (string.IsNullOrEmpty(cached.Path) || !seen.Add(cached.Path))
                {
                    continue;
                }
                // 最近播放已在内存列表里的（其他区加载过）不再重复种入。
                if (ReferenceEquals(target, HomeRecent)
                    && _recentPlayed.Any(i => string.Equals(i.Path, cached.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                var entry = cached;
                pending.Add(CreateCachedHomeItemAsync(entry, gate));
            }
            if (pending.Count == 0)
            {
                return loaded;
            }

            var results = await System.Threading.Tasks.Task.WhenAll(pending);
            foreach (var item in results)
            {
                if (item == null) continue;
                target.Add(item);
                loaded.Add(item);

                // 最近播放的缓存项同时种入内存列表，保证扫描后顺序不丢。
                if (ReferenceEquals(target, HomeRecent))
                {
                    _recentPlayed.Add(item);
                }
            }
            return loaded;
        }

        private async System.Threading.Tasks.Task<MediaItem> CreateCachedHomeItemAsync(
            HomeCacheService.CachedItem cached, SemaphoreSlim gate)
        {
            await gate.WaitAsync();
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(cached.Path);
                var kind = LibraryService.GetKind(file.FileType) ?? (MediaKind)cached.Kind;
                var item = new MediaItem(file, kind);
                if (!string.IsNullOrEmpty(cached.Title)) item.SetCachedTitle(cached.Title);
                if (!string.IsNullOrEmpty(cached.Subtitle)) item.SetCachedSubtitle(cached.Subtitle);
                item.IsFavorite = _favorites.Contains(cached.Path);
                PlayStatsService.Apply(item);
                return item;
            }
            catch
            {
                // 文件被移动 / 删除：跳过该缓存条目。
                return null;
            }
            finally
            {
                gate.Release();
            }
        }

        private async System.Threading.Tasks.Task LoadCachedHomeThumbnailsAsync(List<MediaItem> items)
        {
            if (items == null || items.Count == 0) return;
            int concurrency = Helpers.UwpCompat.IsMobile ? 2 : 4;
            using (var gate = new SemaphoreSlim(concurrency))
            {
                var tasks = new List<System.Threading.Tasks.Task>();
                foreach (var item in items)
                {
                    if (item == null || item.HasThumbnail) continue;
                    tasks.Add(LoadCachedHomeThumbnailAsync(item, gate));
                }
                await System.Threading.Tasks.Task.WhenAll(tasks);
            }
        }

        private async System.Threading.Tasks.Task LoadCachedHomeThumbnailAsync(MediaItem item, SemaphoreSlim gate)
        {
            await gate.WaitAsync();
            try
            {
                if (item.HasThumbnail) return;
                // 媒体库扫描可能已用真实条目替换该占位条目，此时不再为旧占位解码。
                if (!IsInHomeCollections(item)) return;
                await item.LoadThumbnailAsync();
            }
            catch
            {
                // 缩略图失败时保留占位首字母。
            }
            finally
            {
                gate.Release();
            }
        }

        private bool IsInHomeCollections(MediaItem item)
        {
            return HomeRecent.Contains(item)
                || HomeTop.Contains(item)
                || HomeFavorites.Contains(item)
                || HomeNew.Contains(item);
        }

        private void BuildMusicViews()
        {
            IEnumerable<MediaItem> audio = _allItems.Where(i => i.Kind == MediaKind.Audio);
            if (!string.IsNullOrWhiteSpace(_searchText))
            {
                string q = _searchText.Trim();
                audio = audio.Where(i => Matches(i, q));
            }
            if (!string.IsNullOrWhiteSpace(_artistFilter))
            {
                audio = audio.Where(i => string.Equals(i.Subtitle, _artistFilter, StringComparison.OrdinalIgnoreCase));
            }

            var list = SortItems(audio).ToList();

            Songs.Clear();
            foreach (var item in list)
            {
                Songs.Add(item);
            }

            // 歌曲列表：仅「专辑」排序时插入专辑标题行，其它排序保持平铺。
            SongRows.Clear();
            if (_sortMode == SortMode.Album)
            {
                foreach (var group in list.GroupBy(KeyForAlbum, StringComparer.OrdinalIgnoreCase))
                {
                    SongRows.Add(new AlbumSongGroup { Album = group.Key.Split('\u0001')[0] });
                    foreach (var item in group)
                    {
                        SongRows.Add(item);
                    }
                }
            }
            else
            {
                foreach (var item in list)
                {
                    SongRows.Add(item);
                }
            }

            // 专辑：按「专辑名 + 艺人」分组
            Albums.Clear();
            foreach (var group in list.GroupBy(KeyForAlbum, StringComparer.OrdinalIgnoreCase))
            {
                var items = group.ToList();
                string title = group.Key.Split('\u0001')[0];
                string artist = items.First().Subtitle;
                Albums.Add(new AlbumCard
                {
                    Title = title,
                    Subtitle = artist,
                    SongCount = items.Count,
                    Items = items,
                    FirstItem = items[0],
                    FallbackBrush = AlbumCard.ColorFor(title),
                    Thumbnail = items[0].Thumbnail
                });
            }

            // 歌手：按艺人分组
            Artists.Clear();
            foreach (var group in list
                .Where(i => !string.IsNullOrWhiteSpace(i.Subtitle))
                .GroupBy(i => i.Subtitle, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
            {
                Artists.Add(new ArtistCard
                {
                    Name = group.Key,
                    SongCount = group.Count(),
                    FallbackBrush = ArtistCard.ColorFor(group.Key)
                });
            }
        }

        private void BuildGenericView()
        {
            if (_currentNav == NavTarget.Music || _currentNav == NavTarget.Stats || _currentNav == NavTarget.Home)
            {
                CurrentItems.Clear();
                return;
            }

            IEnumerable<MediaItem> source;
            switch (_currentNav)
            {
                case NavTarget.Video:
                    source = _allItems.Where(i => i.Kind == MediaKind.Video);
                    break;
                case NavTarget.Photos:
                    source = _allItems.Where(i => i.Kind == MediaKind.Photo);
                    break;
                case NavTarget.Favorites:
                    source = _allItems.Where(i => i.IsFavorite);
                    break;
                case NavTarget.Queue:
                    source = _playback.Queue;
                    break;
                default:
                    source = _allItems;
                    break;
            }

            if (!string.IsNullOrWhiteSpace(_searchText))
            {
                string q = _searchText.Trim();
                source = source.Where(i => Matches(i, q));
            }

            if (_currentNav == NavTarget.Recent)
            {
                source = ApplyRecentFilter(source);
            }

            source = SortItems(source);

            CurrentItems.Clear();
            foreach (var item in source)
            {
                CurrentItems.Add(item);
            }
        }

        /// <summary>
        /// 应用“最近添加”的类型筛选。「全部」下还会按排序自动收窄：
        /// 按时长排序隐藏无时长的图片；按专辑排序只保留音乐。对应说明文字由 UpdateRecentAutoFilterNote 生成。
        /// </summary>
        private IEnumerable<MediaItem> ApplyRecentFilter(IEnumerable<MediaItem> source)
        {
            switch (_recentFilter)
            {
                case RecentMediaFilter.Music:
                    return source.Where(i => i.Kind == MediaKind.Audio);
                case RecentMediaFilter.Video:
                    return source.Where(i => i.Kind == MediaKind.Video);
                case RecentMediaFilter.Photos:
                    return source.Where(i => i.Kind == MediaKind.Photo);
                default:
                    if (_sortMode == SortMode.Duration)
                    {
                        return source.Where(i => i.Kind != MediaKind.Photo);
                    }
                    if (_sortMode == SortMode.Album)
                    {
                        return source.Where(i => i.Kind == MediaKind.Audio);
                    }
                    return source;
            }
        }

        private IEnumerable<MediaItem> SortItems(IEnumerable<MediaItem> source)
        {
            switch (_sortMode)
            {
                case SortMode.DateCreated:
                    return source.OrderByDescending(i => i.File == null ? DateTimeOffset.MinValue : i.File.DateCreated);
                case SortMode.Duration:
                    return source.OrderByDescending(i => i.Duration);
                case SortMode.Album:
                    // 同一专辑排在一起，无专辑名的放最后；专辑内按艺人、标题排序。
                    return source
                        .OrderBy(i => string.IsNullOrWhiteSpace(i.Album) ? "\uffff" : i.Album,
                            StringComparer.CurrentCultureIgnoreCase)
                        .ThenBy(i => i.Subtitle ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                        .ThenBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase);
                case SortMode.FavoriteDate:
                    return source
                        .OrderByDescending(GetFavoriteAdded)
                        .ThenBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase);
                default:
                    return source.OrderBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase);
            }
        }

        /// <summary>
        /// 条目加入收藏的时间；旧版本只保存了收藏路径、没有时间戳时，
        /// 回退到文件加入库的时间，避免全部挤在同一时间。
        /// </summary>
        private DateTimeOffset GetFavoriteAdded(MediaItem item)
        {
            if (item == null)
            {
                return DateTimeOffset.MinValue;
            }
            if (!string.IsNullOrEmpty(item.Path)
                && _favoriteAdded.TryGetValue(item.Path, out DateTimeOffset when))
            {
                return when;
            }
            return item.File == null ? DateTimeOffset.MinValue : item.File.DateCreated;
        }

        private static string KeyForAlbum(MediaItem item)
        {
            string album = string.IsNullOrWhiteSpace(item.Album) ? item.Title : item.Album;
            string artist = item.Subtitle ?? string.Empty;
            return album + "\u0001" + artist;
        }

        private static bool Matches(MediaItem item, string query)
        {
            return (item.Title != null && item.Title.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0)
                || (item.Subtitle != null && item.Subtitle.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0)
                || (item.Album != null && item.Album.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0);
        }

        private void UpdateStatus()
        {
            if (IsLoading)
            {
                return;
            }

            if (_currentNav == NavTarget.Music)
            {
                StatusMessage = IsEmpty ? EmptyHint
                    : _selectedTab == 0 ? $"{Songs.Count} 首歌曲"
                    : _selectedTab == 1 ? $"{Artists.Count} 位歌手"
                    : $"{Albums.Count} 张专辑";
            }
            else if (_currentNav == NavTarget.Stats)
            {
                StatusMessage = string.Empty;
            }
            else
            {
                StatusMessage = IsEmpty ? EmptyHint : $"{CurrentItems.Count} 个项目";
            }
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(PlayAllText));
            OnPropertyChanged(nameof(StatsText));
        }

        private string EmptyHint
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_searchText))
                {
                    return $"没有匹配“{_searchText.Trim()}”的结果。";
                }
                switch (_currentNav)
                {
                    case NavTarget.Queue:
                        return "播放队列为空。先从音乐或视频中选择一项开始播放。";
                    case NavTarget.Favorites:
                        return "还没有收藏。点击媒体卡片右上角的爱心即可收藏。";
                    case NavTarget.Photos:
                        return "没有找到图片。点击「添加媒体」选择本地图片。";
                    case NavTarget.Video:
                        return "没有找到视频。点击「添加媒体」选择本地视频，或确认已授予视频库访问权限。";
                    case NavTarget.Recent:
                        switch (_recentFilter)
                        {
                            case RecentMediaFilter.Music:
                                return "没有找到音乐。点击「添加媒体」选择本地音频，或确认已授予音乐库访问权限。";
                            case RecentMediaFilter.Video:
                                return "没有找到视频。点击「添加媒体」选择本地视频，或确认已授予视频库访问权限。";
                            case RecentMediaFilter.Photos:
                                return "没有找到图片。点击「添加媒体」选择本地图片。";
                            default:
                                return "没有找到媒体。点击「添加媒体」选择本地音乐、视频或图片。";
                        }
                    default:
                        return "没有找到音乐。点击「添加媒体」选择本地音频，或确认已授予音乐库访问权限。";
                }
            }
        }

        private void UpdateNavCounts()
        {
            SetCount(NavTarget.Music, _allItems.Count(i => i.Kind == MediaKind.Audio));
            SetCount(NavTarget.Video, _allItems.Count(i => i.Kind == MediaKind.Video));
            SetCount(NavTarget.Photos, _allItems.Count(i => i.Kind == MediaKind.Photo));
            SetCount(NavTarget.Favorites, _allItems.Count(i => i.IsFavorite));
            SetCount(NavTarget.Queue, _playback.Queue.Count);
            SetCount(NavTarget.Recent, _allItems.Count);
        }

        private void SetCount(NavTarget target, int count)
        {
            var item = NavItems.FirstOrDefault(n => n.Target == target);
            if (item != null)
            {
                item.CountText = count == 0 ? string.Empty : count.ToString();
            }
        }

        private void OnPlaybackStateChanged(object sender, EventArgs e)
        {
            OnPropertyChanged(nameof(IsPlaying));
            OnPropertyChanged(nameof(PlayPauseGlyph));
            OnPropertyChanged(nameof(IsShuffle));
            OnPropertyChanged(nameof(IsRepeat));
            OnPropertyChanged(nameof(PlayModeGlyph));
            OnPropertyChanged(nameof(PlayModeText));
            OnPropertyChanged(nameof(CurrentTimeText));
            OnPropertyChanged(nameof(TotalTimeText));
            OnPropertyChanged(nameof(PlaybackPosition));
            OnPropertyChanged(nameof(PlaybackDuration));
            OnPropertyChanged(nameof(Volume));
            OnPropertyChanged(nameof(RateText));
            SystemMediaControlsService.Current.UpdateStatus(_playback.IsPlaying);
            bool isPlaying = _playback.IsPlaying;
            bool playbackStateChanged = _lastTileIsPlaying != isPlaying;
            _lastTileIsPlaying = isPlaying;
            // StateChanged 同时随播放进度每 ~200ms 触发；只有播放/暂停真正变化时才更新磁贴，
            // 否则每次进度更新都推一条通知会让磁贴在播放阶段不停重播动画（抖动）。
            if (playbackStateChanged)
            {
                if (TileService.Mode == TileMode.PlaybackPriority && IsInBackground)
                {
                    // 后台暂停/停止/播完后没有“退出应用”事件，需主动切回图片磁贴；
                    // 从后台恢复播放时再切回正在播放。
                    if (isPlaying)
                    {
                        if (!_tileNowPlaying && _playback.CurrentItem != null)
                        {
                            _tileNowPlaying = true;
                            _ = TileService.UpdateNowPlayingAsync(_playback.CurrentItem, true);
                        }
                    }
                    else if (_tileNowPlaying)
                    {
                        _tileNowPlaying = false;
                        _ = ApplyIdleTileAsync(background: true, silent: true);
                    }
                }
                else if (_tileNowPlaying && TileService.Mode != TileMode.Photos)
                {
                    TileService.UpdatePlayStatus(isPlaying);
                }
            }
            UpdateLyricAndSubtitle(_playback.Position.TotalSeconds);
        }

        private void OnPlaybackItemChanged(object sender, EventArgs e)
        {
            _activeItem = _playback.CurrentItem;
            WatchTrackThumbnail(_activeItem);
            StartTrackCoverLoad(_activeItem);
            if (_activeItem != null)
            {
                _recentPlayed.Remove(_activeItem);
                _recentPlayed.Insert(0, _activeItem);
                if (_recentPlayed.Count > 20) _recentPlayed.RemoveAt(_recentPlayed.Count - 1);
                if (_currentNav == NavTarget.Home)
                {
                    BuildHomeView();
                    StartVisibleThumbnailLoad();
                }
            }
            if (AutoStatsEnabled && _activeItem != null
                && _activeItem.Kind != MediaKind.Photo)
            {
                PlayStatsService.RecordPlay(_activeItem);
            }
            _ = UpdateTileForTrackAsync();
            _ = ApplyCoverAccentAsync(_activeItem);
            _ = SystemMediaControlsService.Current.UpdateAsync(_activeItem, _playback.IsPlaying);
            _ = LoadLyricsAsync(_activeItem);
            _ = LoadSubtitlesAsync(_activeItem);
            OnPropertyChanged(nameof(IsPlayerVisible));
            OnPropertyChanged(nameof(CurrentTrack));
            OnPropertyChanged(nameof(TrackTitle));
            OnPropertyChanged(nameof(TrackSubtitle));
            OnPropertyChanged(nameof(TrackThumbnail));
            OnPropertyChanged(nameof(HasTrackThumbnail));
            OnPropertyChanged(nameof(TrackFallbackBrush));
            OnPropertyChanged(nameof(TrackInitial));
            OnPropertyChanged(nameof(ShowTrackInitial));
            OnPropertyChanged(nameof(ShowAlbumPlaceholder));
            OnPropertyChanged(nameof(CurrentTimeText));
            OnPropertyChanged(nameof(TotalTimeText));
            OnPropertyChanged(nameof(PlaybackDuration));
            OnPropertyChanged(nameof(HasEmbeddedSubtitles));
            OnPropertyChanged(nameof(IsCurrentVideo));
            OnPropertyChanged(nameof(IsCurrentAudio));
            OnPropertyChanged(nameof(PlayOnceText));
            OnPropertyChanged(nameof(IsPlayOrderVisible));
            UpdateNavCounts();
            if (_currentNav == NavTarget.Queue)
            {
                ApplyViews();
            }
        }

        private MediaItem _thumbnailWatchItem;

        private void WatchTrackThumbnail(MediaItem item)
        {
            if (_thumbnailWatchItem != null)
            {
                _thumbnailWatchItem.PropertyChanged -= TrackItem_PropertyChanged;
            }
            _thumbnailWatchItem = item;
            if (_thumbnailWatchItem != null)
            {
                _thumbnailWatchItem.PropertyChanged += TrackItem_PropertyChanged;
            }
        }

        private void TrackItem_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // 内嵌封面是异步加载的，加载完成后要刷新迷你播放器的绑定。
            if (e.PropertyName == nameof(MediaItem.Thumbnail))
            {
                // 高分辨率封面已加载时，缩略图再次变化通常来自用户替换 / 恢复封面（MetadataPage），
                // 重新加载播放界面封面，同时继续用旧高分辨率图兜底，避免闪烁。
                if (ReferenceEquals(sender, _playback.CurrentItem)
                    && ReferenceEquals(sender, _thumbnailWatchItem)
                    && sender is MediaItem item
                    && item.Kind == MediaKind.Audio
                    && _trackCover != null)
                {
                    StartTrackCoverLoad(item, keepCurrent: true);
                }
                OnPropertyChanged(nameof(TrackThumbnail));
                OnPropertyChanged(nameof(HasTrackThumbnail));
                OnPropertyChanged(nameof(ShowTrackInitial));
                OnPropertyChanged(nameof(TrackFallbackBrush));
            }
        }

        private BitmapImage _trackCover;
        private MediaItem _trackCoverItem;
        private int _trackCoverVersion;

        /// <summary>播放界面封面的目标尺寸：桌面宽窗可放大到约 640 物理像素，移动端收缩以节省内存。</summary>
        private static int TrackCoverSize => Helpers.UwpCompat.IsMobile ? 400 : 640;

        private void StartTrackCoverLoad(MediaItem item, bool keepCurrent = false)
        {
            _trackCoverVersion++;
            _trackCoverItem = item;
            if (!keepCurrent)
            {
                _trackCover = null;
            }
            if (item == null || item.Kind != MediaKind.Audio)
            {
                return;
            }
            _ = LoadTrackCoverAsync(item, _trackCoverVersion);
        }

        private async System.Threading.Tasks.Task LoadTrackCoverAsync(MediaItem item, int version)
        {
            try
            {
                var cover = await item.LoadCoverAsync(TrackCoverSize);
                if (cover == null
                    || version != _trackCoverVersion
                    || !ReferenceEquals(_trackCoverItem, item)
                    || !ReferenceEquals(_playback.CurrentItem, item))
                {
                    return;
                }
                _trackCover = cover;
                OnPropertyChanged(nameof(TrackThumbnail));
                OnPropertyChanged(nameof(HasTrackThumbnail));
                OnPropertyChanged(nameof(ShowTrackInitial));
            }
            catch
            {
                // 高分辨率封面加载失败时继续使用列表缩略图。
            }
        }

        private async System.Threading.Tasks.Task LoadLyricsAsync(MediaItem item)
        {
            _lyrics = new List<LyricLine>();
            _lyricIndex = -1;
            OnPropertyChanged(nameof(Lyrics));
            OnPropertyChanged(nameof(HasLyrics));
            OnPropertyChanged(nameof(CurrentLyricText));
            OnPropertyChanged(nameof(NextLyricText));
            DesktopLyricsBridge.Clear();

            if (item == null || item.Kind != MediaKind.Audio)
            {
                return;
            }

            var lines = await LyricsService.LoadAsync(item);
            if (_activeItem != item || lines == null)
            {
                return;
            }
            _lyrics = lines;
            DebugLog.Write("LYRIC",
                $"loaded {lines.Count} lines, firstStart=" +
                (lines.Count > 0 ? lines[0].TimeSeconds.ToString("0.00") : "n/a") + "s");
            OnPropertyChanged(nameof(Lyrics));
            OnPropertyChanged(nameof(HasLyrics));
            UpdateLyricAndSubtitle(_playback.Position.TotalSeconds);
        }

        public async System.Threading.Tasks.Task LoadSubtitleAsync(StorageFile file)
        {
            var lines = await SubtitleService.LoadAsync(file);
            _subtitles = lines ?? new List<SubtitleLine>();
            _subtitleIndex = -1;
            OnPropertyChanged(nameof(Subtitles));
            OnPropertyChanged(nameof(HasSubtitle));
            UpdateLyricAndSubtitle(_playback.Position.TotalSeconds);
        }

        private async System.Threading.Tasks.Task RefreshPlaylistsAsync()
        {
            Playlists.Clear();
            foreach (var playlist in _playlists.Playlists)
            {
                Playlists.Add(playlist);
            }
            OnPropertyChanged(nameof(IsPlaylistsVisible));
            OnPropertyChanged(nameof(PlayAllText));
            SetCount(NavTarget.Playlists, Playlists.Count);
            await System.Threading.Tasks.Task.CompletedTask;
        }

        private async System.Threading.Tasks.Task ApplyCoverAccentAsync(MediaItem item)
        {
            if (item == null)
            {
                ThemeService.SetDynamicAccent(null);
                return;
            }
            var color = await AccentColorService.ExtractAsync(item);
            if (_activeItem == item)
            {
                ThemeService.SetDynamicAccent(color);
            }
        }

        private bool _tileNowPlaying = true;
        private bool? _lastTileIsPlaying;

        /// <summary>应用当前是否处于后台（由 App 生命周期回调维护）。</summary>
        public bool IsInBackground { get; private set; }

        /// <summary>应用进入后台：移动端没有桌面“关闭应用”，需要在这里完成图片磁贴回落。</summary>
        public async System.Threading.Tasks.Task OnEnteredBackgroundAsync()
        {
            IsInBackground = true;
            try
            {
                var mode = TileService.Mode;
                if (mode == TileMode.PlaybackPriority)
                {
                    if (_playback.CurrentItem == null || !_playback.IsPlaying)
                    {
                        await ApplyIdleTileAsync(background: true, silent: true);
                    }
                    else
                    {
                        // 后台音频仍在播放：确保显示正在播放磁贴，并预热回落图片缓存，
                        // 之后在后台暂停/停止时可直接同步切换为图片磁贴。
                        _ = PrewarmIdlePhotoTileAsync();
                        if (!_tileNowPlaying)
                        {
                            _tileNowPlaying = true;
                            await TileService.UpdateNowPlayingAsync(_playback.CurrentItem, true);
                        }
                    }
                }
                else if (mode == TileMode.Photos)
                {
                    if (UwpCompat.IsMobile)
                    {
                        // 移动端图片轮播由系统预排更新驱动，离开前台时保留预排继续轮播：
                        // 有缓存时直接套用/续排（同一配置且预排仍充足时内部跳过，不打断当前画面）；
                        // 尚无缓存时走紧急单图/单张解码兜底，避免在挂起期限内解码整组。
                        if (TileService.HasCachedPhotoTile)
                        {
                            TileService.ApplyCachedPhotoTile();
                        }
                        else if (!TileService.ApplyCachedOrEmergencyPhotoTile())
                        {
                            await ApplyIdleTileAsync(background: true, silent: true);
                        }
                    }
                    else if (TileService.RotationInterval > 0)
                    {
                        // 桌面端自定义间隔轮换依赖应用内定时器，离开前台时固定当前画面。
                        if (!TileService.ApplyCachedOrEmergencyPhotoTile())
                        {
                            await ApplyIdleTileAsync(background: true, silent: true);
                        }
                    }
                    else if (!TileService.HasCachedPhotoTile)
                    {
                        // 系统默认间隔：前台轮播推送可能还没来得及完成（进程即将冻结），
                        // 必须在这里兜底推出图片，否则磁贴一直是启动前的旧内容。
                        await ApplyIdleTileAsync(background: true, silent: true);
                    }
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "entered background tile update failed: " + ex.Message);
            }
        }

        /// <summary>应用回到前台：恢复正在播放磁贴或重新启动被挂起暂停的自定义间隔轮换。</summary>
        public async System.Threading.Tasks.Task OnLeavingBackgroundAsync()
        {
            IsInBackground = false;
            try
            {
                var mode = TileService.Mode;
                if (mode == TileMode.PlaybackPriority)
                {
                    var current = _playback.CurrentItem ?? _activeItem;
                    if (current != null)
                    {
                        _activeItem = current;
                        if (!_tileNowPlaying || !_playback.IsPlaying)
                        {
                            _tileNowPlaying = true;
                            await TileService.UpdateNowPlayingAsync(current, _playback.IsPlaying);
                            if (_tileNowPlaying)
                            {
                                // 解码封面期间播放/暂停状态可能已变化，用最新状态校正一次（未变化时内部会去重）。
                                TileService.UpdatePlayStatus(_playback.IsPlaying);
                            }
                        }
                    }
                    else if (TileService.RotationInterval > 0)
                    {
                        _tileNowPlaying = false;
                        if (!await TileService.ResumeTimedRotationFromCacheAsync())
                        {
                            await StartPhotoTileAsync(useCacheIfReady: true, silent: true);
                        }
                    }
                    else
                    {
                        // 进入后台时可能打断了进行中的整组解码：回前台恢复完整图片磁贴
                        //（缓存与来源一致时零解码，仅重推）。
                        _tileNowPlaying = false;
                        await StartPhotoTileAsync(useCacheIfReady: true, silent: true);
                    }
                }
                else if (mode == TileMode.Photos)
                {
                    _tileNowPlaying = false;
                    if (TileService.RotationInterval > 0)
                    {
                        if (!await TileService.ResumeTimedRotationFromCacheAsync())
                        {
                            await StartPhotoTileAsync(useCacheIfReady: true, silent: true);
                        }
                    }
                    else if (UwpCompat.IsMobile)
                    {
                        // 移动端默认模式依赖系统预排；回到前台时优先复用缓存，预排耗尽则自动续排；
                        // 缓存尚未生成时在此时（前台）完整解码，不再让紧急单图长期占位。
                        await StartPhotoTileAsync(useCacheIfReady: true, silent: true);
                    }
                    else if (!TileService.HasCachedPhotoTile)
                    {
                        await StartPhotoTileAsync(useCacheIfReady: true, silent: true);
                    }
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "leaving background tile restore failed: " + ex.Message);
            }
        }

        /// <summary>设置页切换轮播间隔后立即应用：前台重新应用轮播/停止计时，后台回落状态按新间隔刷新。</summary>
        public void NotifyTileIntervalChanged()
        {
            _ = ApplyTileIntervalChangeAsync();
        }

        /// <summary>设置页调整磁贴图片数量后：缓存按新数量重新解码并重新应用/预热。</summary>
        public void NotifyTileImageCountChanged()
        {
            _ = ApplyTileImageCountChangeAsync();
        }

        private async System.Threading.Tasks.Task ApplyTileImageCountChangeAsync()
        {
            try
            {
                // 数量变了，来源键随之变化，缓存需按新数量重新生成。
                TileService.InvalidatePhotoCache();
                var mode = TileService.Mode;
                if (mode == TileMode.Photos)
                {
                    await StartPhotoTileAsync(useCacheIfReady: true, silent: true);
                }
                else if (mode == TileMode.PlaybackPriority)
                {
                    if (_playback.CurrentItem == null)
                    {
                        await ApplyIdleTileAsync(background: IsInBackground, silent: true);
                    }
                    else
                    {
                        // 播放中不打断正在播放磁贴：按新数量重建回落缓存即可。
                        await PrewarmIdlePhotoTileAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "tile image count change failed: " + ex.Message);
            }
        }

        private async System.Threading.Tasks.Task ApplyTileIntervalChangeAsync()
        {
            try
            {
                var mode = TileService.Mode;
                if (mode == TileMode.Photos)
                {
                    await StartPhotoTileAsync(useCacheIfReady: true, silent: true);
                }
                else if (mode == TileMode.PlaybackPriority)
                {
                    if (IsInBackground)
                    {
                        if (_playback.CurrentItem == null || !_playback.IsPlaying)
                        {
                            await ApplyIdleTileAsync(background: true, silent: true);
                        }
                    }
                    else if (_playback.CurrentItem == null)
                    {
                        await StartPhotoTileAsync(useCacheIfReady: true, silent: true);
                    }
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "apply tile interval change failed: " + ex.Message);
            }
        }

        /// <summary>应用挂起/退出前的最后兜底；图片使用已持久化缓存，避免在挂起期限内现场解码。</summary>
        public async System.Threading.Tasks.Task OnSuspendingAsync()
        {
            try
            {
                // ApplyIdleTileAsync 已同时覆盖「播放优先」与「图片轮播」的挂起兜底（缓存→紧急单图→单张解码）。
                await ApplyIdleTileAsync(force: true, silent: true);
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "suspending tile update failed: " + ex.Message);
            }
        }

        private void ScheduleTileRefreshAfterLibraryLoaded()
        {
            _ = RefreshTileAfterLibraryLoadedAsync();
        }

        /// <summary>媒体库扫描完成后按当前磁贴模式刷新图片磁贴/预热回落缓存。</summary>
        private async System.Threading.Tasks.Task RefreshTileAfterLibraryLoadedAsync()
        {
            try
            {
                var mode = TileService.Mode;
                if (mode == TileMode.PlaybackPriority)
                {
                    if (_playback.CurrentItem == null)
                    {
                        await ApplyIdleTileAsync(background: IsInBackground, silent: true);
                    }
                    else
                    {
                        await PrewarmIdlePhotoTileAsync();
                    }
                }
                else if (mode == TileMode.Photos)
                {
                    _tileNowPlaying = false;
                    bool hasPhotos = _allItems.Any(i => i.Kind == MediaKind.Photo);
                    if (hasPhotos)
                    {
                        // 缓存与当前收藏/图片列表一致时直接复用，否则重新解码（例如收藏变化后）。
                        await StartPhotoTileAsync(useCacheIfReady: true, silent: true);
                    }
                    else
                    {
                        // 库里没有图片：用持久化缓存 / 紧急单图恢复磁贴。
                        if (TileService.RotationInterval > 0)
                        {
                            if (!await TileService.ResumeTimedRotationFromCacheAsync())
                            {
                                TileService.ApplyCachedOrEmergencyPhotoTile();
                            }
                        }
                        else
                        {
                            TileService.ApplyCachedOrEmergencyPhotoTile();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "tile refresh after library load failed: " + ex.Message);
            }
        }

        private List<MediaItem> GetPreferredTilePhotos()
        {
            var photos = _allItems.Where(i => i.Kind == MediaKind.Photo).ToList();
            var favorites = photos.Where(i => i.IsFavorite).ToList();
            return favorites.Count > 0 ? favorites : photos;
        }

        /// <summary>播放优先模式播放期间预热图片回落缓存，避免进入后台/暂停时临时解码超时。</summary>
        private async System.Threading.Tasks.Task PrewarmIdlePhotoTileAsync()
        {
            try
            {
                if (TileService.Mode != TileMode.PlaybackPriority) return;
                if (_playback.CurrentItem == null) return;
                var chosen = GetPreferredTilePhotos();
                if (chosen.Count == 0) return;
                await TileService.PreparePhotoTileCacheAsync(chosen);
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "prewarm idle photo tile failed: " + ex.Message);
            }
        }

        private async System.Threading.Tasks.Task UpdateTileForTrackAsync()
        {
            var mode = TileService.Mode;
            if (mode == TileMode.Photos)
            {
                _tileNowPlaying = false;
                return;
            }

            // 播放优先：有当前曲目就显示正在播放，没有则回落到图片磁贴。
            if (mode == TileMode.PlaybackPriority && _activeItem == null)
            {
                _tileNowPlaying = false;
                await ApplyIdleTileAsync(background: IsInBackground, silent: IsInBackground);
                return;
            }

            // 后台暂停状态（例如锁屏/媒体键暂停后切歌）不覆盖图片磁贴。
            if (mode == TileMode.PlaybackPriority && IsInBackground && !_playback.IsPlaying)
            {
                _tileNowPlaying = false;
                await ApplyIdleTileAsync(background: true, silent: true);
                return;
            }

            bool nowPlaying = mode == TileMode.NowPlaying
                || (mode == TileMode.PlaybackPriority && _activeItem != null)
                || (mode == TileMode.Random && new Random().Next(2) == 0);
            if (nowPlaying)
            {
                _tileNowPlaying = true;
                await TileService.UpdateNowPlayingAsync(_activeItem, _playback.IsPlaying);
                if (mode != TileMode.Photos && _tileNowPlaying)
                {
                    // UpdateNowPlayingAsync 捕获的状态可能已过期（切歌瞬间正在加载），按最新状态校正。
                    TileService.UpdatePlayStatus(_playback.IsPlaying);
                }
                if (mode == TileMode.PlaybackPriority)
                {
                    _ = PrewarmIdlePhotoTileAsync();
                }
            }
            else
            {
                _tileNowPlaying = false;
                await ApplyIdleTileAsync();
            }
        }

        /// <summary>
        /// 无播放任务 / 离开前台 / 应用退出时显示图片磁贴。「播放优先」与「图片轮播」模式都适用。
        /// background=true 时走快速缓存路径（移动端进入后台/暂停时使用）；force=true 用于真正退出，不再补推正在播放。
        /// </summary>
        public async System.Threading.Tasks.Task ApplyIdleTileAsync(
            bool force = false, bool background = false, bool silent = false)
        {
            var mode = TileService.Mode;
            if (mode != TileMode.PlaybackPriority && mode != TileMode.Photos) return;
            // 生成图片期间用户可能已经开始播放：此时必须放弃回落，否则会覆盖正在播放磁贴。
            // force 用于应用退出：即使队列还有文件，也要切回图片磁贴。
            if (mode == TileMode.PlaybackPriority && !force && !background && _playback.CurrentItem != null) return;
            _tileNowPlaying = false;
            try
            {
                if (background || force)
                {
                    // 后台/挂起只有数秒执行期（Windows 10 Mobile 上尤其紧张），
                    // 在期限内解码整组轮播图必然超时，进程冻结后推送永远不会执行。
                    // PushIdlePhotoTileAsync 三级兜底：缓存 → 紧急单图 → 最多现场解码一张。
                    await TileService.PushIdlePhotoTileAsync(GetPreferredTilePhotos());
                }
                else
                {
                    // 前台空闲：按当前收藏/图片列表恢复轮播，缓存匹配时无需重新解码。
                    await StartPhotoTileAsync(useCacheIfReady: true, silent: silent);
                }
            }
            catch { }
            // 生成图片期间如果开始/恢复播放，立即把磁贴切回正在播放，避免被图片覆盖（仅播放优先模式）；
            // 退出时（force）即使队列还有文件也不要补推正在播放，否则刚切好的图片磁贴会被覆盖。
            if (mode == TileMode.PlaybackPriority && !force
                && _playback.CurrentItem != null && (!background || _playback.IsPlaying))
            {
                _tileNowPlaying = true;
                await TileService.UpdateNowPlayingAsync(_playback.CurrentItem, _playback.IsPlaying);
            }
        }

        private async System.Threading.Tasks.Task ApplyTileModeAsync()
        {
            var mode = TileService.Mode;
            if (mode == TileMode.Photos)
            {
                _tileNowPlaying = false;
                await StartPhotoTileAsync();
                return;
            }

            if (mode == TileMode.PlaybackPriority && _activeItem == null)
            {
                await ApplyIdleTileAsync(background: IsInBackground);
                return;
            }

            if (mode == TileMode.Random && new Random().Next(2) == 0)
            {
                _tileNowPlaying = false;
                await StartPhotoTileAsync();
                return;
            }

            await TileService.UpdateNowPlayingAsync(_activeItem, _playback.IsPlaying);
            _tileNowPlaying = true;
        }

        private async System.Threading.Tasks.Task StartPhotoTileAsync(bool useCacheIfReady = false, bool silent = false)
        {
            _tileNowPlaying = false;
            var chosen = GetPreferredTilePhotos();
            if (chosen.Count == 0)
            {
                // 媒体库尚未加载/无照片：用持久化缓存恢复轮播，缓存也没有时退而推送紧急单图。
                if (useCacheIfReady)
                {
                    if (TileService.RotationInterval > 0
                        && await TileService.ResumeTimedRotationFromCacheAsync())
                    {
                        return;
                    }
                    if (TileService.ApplyCachedOrEmergencyPhotoTile())
                    {
                        return;
                    }
                }
                if (!silent)
                {
                    StatusMessage = "媒体库里没有可用图片";
                    Helpers.DebugLog.WriteAlways("TILE", "no photos available for tile (library empty?)");
                }
                return;
            }

            await TileService.ApplyPhotoTileAsync(chosen, useCacheIfReady);
            if (!silent)
            {
                if (TileService.RotationInterval > 0)
                {
                    StatusMessage = UwpCompat.IsMobile
                        ? $"已按 {TileService.RotationInterval} 秒间隔预排轮播（挂起后仍继续）"
                        : $"已按 {TileService.RotationInterval} 秒间隔开始轮播（应用运行时）";
                }
                else
                {
                    StatusMessage = UwpCompat.IsMobile
                        ? $"已将 {chosen.Count} 张图片设为磁贴轮播（移动端小磁贴按 10 秒预排）"
                        : $"已将 {chosen.Count} 张图片设为磁贴轮播（系统默认间隔）";
                }
            }
        }

        private void ClearSubtitles()
        {
            _playback.ClearEmbeddedSubtitles();
            _subtitles = new List<SubtitleLine>();
            _subtitleIndex = -1;
            OnPropertyChanged(nameof(Subtitles));
            OnPropertyChanged(nameof(HasSubtitle));
            OnPropertyChanged(nameof(CurrentSubtitleText));
        }

        /// <summary>
        /// 打开歌词选择面板：以当前曲目信息搜索候选，用户选定后替换歌词。
        /// 与「重新搜索」不同，这里不清除已记住的选择。
        /// </summary>
        private async System.Threading.Tasks.Task PickLyricsAsync()
        {
            var item = _activeItem;
            if (item == null || item.File == null)
            {
                return;
            }

            // 优先用元数据；元数据缺失时再从「艺人 - 歌名」形式的文件名解析。
            string display = item.File.DisplayName;
            var parsed = LyricMatcher.ParseArtistTitleFromFileName(display);
            bool fileNameHasArtist = !string.IsNullOrWhiteSpace(parsed.Item1);

            string title = fileNameHasArtist && item.Title == display
                ? parsed.Item2
                : (!string.IsNullOrWhiteSpace(item.Title) ? item.Title : parsed.Item2);
            string artist = !string.IsNullOrWhiteSpace(item.Artist) ? item.Artist : parsed.Item1;
            string album = item.Album;

            // 立即打开面板，由面板内部异步搜索，避免按钮点击后长时间等待。
            var candidates = new List<LyricCandidate>();

            var chosen = LyricsService.CandidatePicker != null
                ? await LyricsService.CandidatePicker(candidates, artist, title, album)
                : null;

            if (chosen != null && chosen.IsResetRequest)
            {
                // 清除显式选择，改回内嵌 / 本地同名歌词（不再走在线、不重复弹面板）。
                await LyricsService.ForgetChoiceAsync(item);
                ApplyLyrics(await LyricsService.LoadDefaultAsync(item));
                return;
            }

            if (chosen == null || string.IsNullOrEmpty(chosen.LyricText))
            {
                return;
            }

            var lines = LyricsParser.Parse(chosen.LyricText, chosen.Format);
            await LyricsService.PersistChoiceAsync(item, chosen.Source, chosen.SongId, lines);
            ApplyLyrics(lines);
        }

        private void ApplyLyrics(List<LyricLine> lines)
        {
            _lyrics = lines ?? new List<LyricLine>();
            _lyricIndex = -1;
            OnPropertyChanged(nameof(Lyrics));
            OnPropertyChanged(nameof(HasLyrics));
            OnPropertyChanged(nameof(CurrentLyricText));
            OnPropertyChanged(nameof(NextLyricText));
            DesktopLyricsBridge.Clear();
            UpdateLyricAndSubtitle(_playback.Position.TotalSeconds);
        }

        private async System.Threading.Tasks.Task ReloadLyricsAsync()
        {
            var item = _activeItem;
            if (item == null)
            {
                return;
            }
            // 清除已记住的选择与缓存，重新搜索并弹出候选选择。
            await LyricsService.ForgetChoiceAsync(item);
            await LoadLyricsAsync(item);
        }

        private async System.Threading.Tasks.Task LoadSubtitlesAsync(MediaItem item)
        {
            _subtitles = new List<SubtitleLine>();
            _subtitleIndex = -1;
            OnPropertyChanged(nameof(Subtitles));
            OnPropertyChanged(nameof(CurrentSubtitleText));
            OnPropertyChanged(nameof(HasSubtitle));

            if (item == null || item.Kind != MediaKind.Video || item.File == null)
            {
                return;
            }

            var file = await SubtitleService.FindSiblingAsync(item.File, item);
            if (file == null)
            {
                return;
            }
            var lines = await SubtitleService.LoadAsync(file);
            if (_activeItem != item || lines == null || lines.Count == 0)
            {
                return;
            }
            _subtitles = lines;
            OnPropertyChanged(nameof(Subtitles));
            OnPropertyChanged(nameof(HasSubtitle));
            UpdateLyricAndSubtitle(_playback.Position.TotalSeconds);
        }

        private void UpdateLyricAndSubtitle(double position)
        {
            int lyricIndex = LyricsParser.GetCurrentIndex(_lyrics, position);
            if (lyricIndex != _lyricIndex)
            {
                DebugLog.Write("LYRIC",
                    $"index {_lyricIndex} -> {lyricIndex}, pos={position:0.00}s, " +
                    $"lines={_lyrics.Count}, " +
                    (lyricIndex >= 0 && lyricIndex < _lyrics.Count
                        ? $"lineStart={_lyrics[lyricIndex].TimeSeconds:0.00}s"
                        : "no active line"));
                if (_lyricIndex >= 0 && _lyricIndex < _lyrics.Count)
                {
                    var previous = _lyrics[_lyricIndex];
                    previous.IsCurrent = false;
                    if (previous.Words != null)
                    {
                        foreach (var w in previous.Words) w.IsLineCurrent = false;
                    }
                }
                _lyricIndex = lyricIndex;
                if (_lyricIndex >= 0 && _lyricIndex < _lyrics.Count)
                {
                    var current = _lyrics[_lyricIndex];
                    current.IsCurrent = true;
                    if (current.Words != null)
                    {
                        foreach (var w in current.Words) w.IsLineCurrent = true;
                    }
                }
                OnPropertyChanged(nameof(CurrentLyricText));
                OnPropertyChanged(nameof(CurrentLyricStartTime));
                OnPropertyChanged(nameof(NextLyricText));
                OnPropertyChanged(nameof(PreviousLyricText));
                OnPropertyChanged(nameof(Next2LyricText));

                if (lyricIndex >= 0 && lyricIndex < _lyrics.Count)
                {
                    if (DesktopLyricsBridge.Enabled)
                    {
                        string next = lyricIndex + 1 < _lyrics.Count ? _lyrics[lyricIndex + 1].Text : "";
                        DesktopLyricsBridge.Update(_lyrics[lyricIndex].Text, next);
                    }
                }
                else
                {
                    DesktopLyricsBridge.Clear();
                }
            }

            int subtitleIndex = SubtitleParser.FindCurrentIndex(
                _subtitles, position + SubtitleOffsetMs / 1000.0);
            if (subtitleIndex != _subtitleIndex)
            {
                _subtitleIndex = subtitleIndex;
                OnPropertyChanged(nameof(CurrentSubtitleText));
                OnPropertyChanged(nameof(CurrentSubtitleFontSize));
                OnPropertyChanged(nameof(CurrentSubtitleBold));
                OnPropertyChanged(nameof(CurrentSubtitleItalic));
                OnPropertyChanged(nameof(CurrentSubtitleColorHex));
                OnPropertyChanged(nameof(CurrentSubtitleAlignment));
            }

            UpdateWordProgress(position);
        }

        private void UpdateWordProgress(double position)
        {
            if (_lyricIndex < 0 || _lyricIndex >= _lyrics.Count)
            {
                return;
            }

            var line = _lyrics[_lyricIndex];
            if (line.Words == null || line.Words.Count == 0)
            {
                return;
            }

            // 未到本行开始时间时不点亮任何字。
            if (position < line.TimeSeconds)
            {
                foreach (var word in line.Words)
                {
                    if (word.IsSung) word.IsSung = false;
                }
                return;
            }

            // 兼容绝对时间与相对行首的字级时间。
            bool relative = line.Words[0].StartSeconds < line.TimeSeconds - 0.01;
            foreach (var word in line.Words)
            {
                double start = relative ? line.TimeSeconds + word.StartSeconds : word.StartSeconds;
                bool sung = position + 0.05 >= start;
                if (word.IsSung != sung)
                {
                    word.IsSung = sung;
                }
            }
        }

        #region 界面绑定属性

        public NavTarget CurrentNav => _currentNav;

        public bool ShowMusicTabs => _currentNav == NavTarget.Music;

        public bool IsPlaylistsVisible => _currentNav == NavTarget.Playlists;

        public bool IsAlbumsVisible => _currentNav == NavTarget.Music && _selectedTab == 2;

        public bool IsSongsVisible => _currentNav == NavTarget.Music && _selectedTab == 0;

        public bool IsArtistsVisible => _currentNav == NavTarget.Music && _selectedTab == 1;

        public bool IsGenericVisible => _currentNav != NavTarget.Music
            && _currentNav != NavTarget.Stats
            && _currentNav != NavTarget.Playlists
            && _currentNav != NavTarget.Home;

        public bool IsStatsVisible => _currentNav == NavTarget.Stats;

        public bool IsEmpty => !IsLoading && (_currentNav == NavTarget.Stats || _currentNav == NavTarget.Home ? false
            : _currentNav == NavTarget.Music
                ? (_selectedTab == 0 ? Songs.Count == 0 : _selectedTab == 1 ? Artists.Count == 0 : Albums.Count == 0)
                : CurrentItems.Count == 0);

        public string PageTitle { get; private set; } = "主页";

        public string ArtistFilter
        {
            get => _artistFilter;
            private set
            {
                if (SetProperty(ref _artistFilter, value))
                {
                    OnPropertyChanged(nameof(HasArtistFilter));
                    BuildMusicViews();
                    UpdateStatus();
                    if (_currentNav == NavTarget.Music)
                    {
                        StartVisibleThumbnailLoad();
                    }
                }
            }
        }

        public bool HasArtistFilter => !string.IsNullOrWhiteSpace(_artistFilter);

        public string PlayAllText => _currentNav == NavTarget.Playlists
            ? $"无序播放所有 ({Playlists.Count})"
            : $"无序播放所有 ({VisiblePlayableItems().Count})";

        public string SortDescription
        {
            get
            {
                switch (_sortMode)
                {
                    case SortMode.Title: return "标题";
                    case SortMode.DateCreated: return DateSortLabel;
                    case SortMode.FavoriteDate: return "最近添加到收藏";
                    case SortMode.Duration: return "时长";
                    default: return "专辑";
                }
            }
        }

        public void SetStatus(string message) => StatusMessage = message;

        public void ShareCurrent()
        {
            if (_playback.CurrentItem?.File != null)
            {
                Windows.ApplicationModel.DataTransfer.DataTransferManager.ShowShareUI();
            }
        }

        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        public string SearchText
        {
            get => _searchText;
            set
            {
                if (SetProperty(ref _searchText, value))
                {
                    ApplyViews();
                }
            }
        }

        public string StatsText => $"音乐 {_allItems.Count(i => i.Kind == MediaKind.Audio)} 个 · " +
            $"视频 {_allItems.Count(i => i.Kind == MediaKind.Video)} 个 · " +
            $"图片 {_allItems.Count(i => i.Kind == MediaKind.Photo)} 个 · " +
            $"收藏 {_allItems.Count(i => i.IsFavorite)} 个";

        public int SelectedTab
        {
            get => _selectedTab;
            set
            {
                if (_selectedTab != value)
                {
                    _selectedTab = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsEmpty));
                    OnPropertyChanged(nameof(IsAlbumsVisible));
                    OnPropertyChanged(nameof(IsSongsVisible));
                    OnPropertyChanged(nameof(IsArtistsVisible));
                    OnPropertyChanged(nameof(PlayAllText));
                    UpdateStatus();
                    if (_currentNav == NavTarget.Music)
                    {
                        // 切到专辑页时按需加载当前可见的专辑封面。
                        StartVisibleThumbnailLoad();
                    }
                }
            }
        }

        public bool IsLoading
        {
            get => _isLoading;
            private set
            {
                if (SetProperty(ref _isLoading, value))
                {
                    OnPropertyChanged(nameof(IsEmpty));
                }
            }
        }

        /// <summary>当前排序方式在当前视图下拉框中的索引；不可用时回退显示第一项。</summary>
        public int SortIndex
        {
            get
            {
                int index = IndexOfSortMode(_sortMode);
                return index >= 0 ? index : 0;
            }
            set
            {
                // 切换视图替换 SortOptions 时，ComboBox 可能短暂回写 -1 或越界索引，忽略即可。
                if (_updatingSortOptions || value < 0 || value >= _availableSortModes.Count)
                {
                    return;
                }
                SortMode mode = _availableSortModes[value];
                if (_sortMode != mode)
                {
                    _sortMode = mode;
                    UpdateRecentAutoFilterNote();
                    ApplyViews();
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(SortDescription));
                }
            }
        }

        private void UpdateRecentAutoFilterNote()
        {
            string note = string.Empty;
            if (_currentNav == NavTarget.Recent && _recentFilter == RecentMediaFilter.All)
            {
                if (_sortMode == SortMode.Duration)
                {
                    note = "当前在「全部」下按时长排序，已自动过滤图片（仅显示音乐与视频）。";
                }
                else if (_sortMode == SortMode.Album)
                {
                    note = "当前在「全部」下按专辑排序，仅显示音乐。";
                }
            }
            if (_recentAutoFilterNote != note)
            {
                _recentAutoFilterNote = note;
                OnPropertyChanged(nameof(RecentAutoFilterNote));
                OnPropertyChanged(nameof(HasRecentAutoFilterNote));
            }
        }

        /// <summary>从溢出菜单等入口切换排序方式；当前视图不支持时忽略。</summary>
        public void SetSortMode(SortMode mode)
        {
            int index = IndexOfSortMode(mode);
            if (index >= 0)
            {
                SortIndex = index;
            }
        }

        private int IndexOfSortMode(SortMode mode)
        {
            for (int i = 0; i < _availableSortModes.Count; i++)
            {
                if (_availableSortModes[i] == mode)
                {
                    return i;
                }
            }
            return -1;
        }

        private IReadOnlyList<SortMode> GetSortModesForNav(NavTarget nav)
        {
            // 主页 / 统计不显示工具条，保留全部选项避免离开音乐页时丢失已选排序。
            if (nav == NavTarget.Home || nav == NavTarget.Stats)
            {
                return new[] { SortMode.Title, SortMode.DateCreated, SortMode.Duration, SortMode.Album };
            }

            if (nav == NavTarget.Favorites)
            {
                // 收藏：区分「最近添加到收藏」与「最近添加到库」（文件入库时间）。
                return new[]
                {
                    SortMode.Title, SortMode.FavoriteDate, SortMode.DateCreated, SortMode.Duration
                };
            }

            var modes = new List<SortMode> { SortMode.Title, SortMode.DateCreated };
            if (nav == NavTarget.Recent)
            {
                // 最近添加：视频 / 音乐有时长；图片没有时长；音乐与「全部」提供专辑排序
                // （「全部」下按专辑排序会自动只显示音乐，并在头部注明）。
                if (_recentFilter != RecentMediaFilter.Photos)
                {
                    modes.Add(SortMode.Duration);
                }
                if (_recentFilter == RecentMediaFilter.All || _recentFilter == RecentMediaFilter.Music)
                {
                    modes.Add(SortMode.Album);
                }
                return modes;
            }
            if (nav == NavTarget.Music)
            {
                // 纯音乐视图：标题 / 最近添加 / 时长 / 专辑。
                modes.Add(SortMode.Duration);
                modes.Add(SortMode.Album);
            }
            else if (nav != NavTarget.Photos && nav != NavTarget.Playlists)
            {
                // 视频、播放队列：可按时长，但没有专辑维度。
                modes.Add(SortMode.Duration);
            }
            // 图片（无时长、无专辑）与播放列表（条目无时长、非纯音乐）只保留标题 / 最近添加。
            return modes;
        }

        private string LabelForSortMode(SortMode mode)
        {
            switch (mode)
            {
                case SortMode.DateCreated: return DateSortLabel;
                case SortMode.FavoriteDate: return "最近添加到收藏";
                case SortMode.Duration: return "时长";
                case SortMode.Album: return "专辑";
                default: return "标题";
            }
        }

        private void UpdateSortOptionsForNav()
        {
            IReadOnlyList<SortMode> modes = GetSortModesForNav(_currentNav);
            // 注意：GetSortModesForNav 会按“最近添加”的当前筛选决定可用排序。
            bool modeAvailable = false;
            foreach (var mode in modes)
            {
                if (mode == _sortMode)
                {
                    modeAvailable = true;
                    break;
                }
            }
            if (!modeAvailable)
            {
                _sortMode = SortMode.Title;
            }

            var labels = new List<string>(modes.Count);
            foreach (var mode in modes)
            {
                labels.Add(LabelForSortMode(mode));
            }

            _updatingSortOptions = true;
            try
            {
                bool modesChanged = _availableSortModes.Count != modes.Count;
                if (!modesChanged)
                {
                    for (int i = 0; i < modes.Count; i++)
                    {
                        if (_availableSortModes[i] != modes[i])
                        {
                            modesChanged = true;
                            break;
                        }
                    }
                }

                _availableSortModes = modes;
                if (modesChanged)
                {
                    _sortOptions = labels;
                    OnPropertyChanged(nameof(SortOptions));
                }
                OnPropertyChanged(nameof(SortIndex));
                OnPropertyChanged(nameof(SortDescription));
                OnPropertyChanged(nameof(DateSortLabel));
                OnPropertyChanged(nameof(CanSortByDuration));
                OnPropertyChanged(nameof(CanSortByAlbum));
                OnPropertyChanged(nameof(CanSortByFavoriteDate));
            }
            finally
            {
                _updatingSortOptions = false;
            }
        }

        public bool IsPlayerVisible => _playback.CurrentItem != null;

        public MediaItem CurrentTrack => _playback.CurrentItem;

        public string TrackTitle => _playback.CurrentItem?.Title ?? "未播放";

        public string TrackSubtitle => _playback.CurrentItem?.Subtitle ?? string.Empty;

        /// <summary>
        /// 播放界面与迷你播放条共用：优先使用高分辨率封面，尚未加载完成时回退到 240px 列表缩略图。
        /// </summary>
        public BitmapImage TrackThumbnail => _trackCover ?? _playback.CurrentItem?.Thumbnail;

        public bool HasTrackThumbnail => TrackThumbnail != null;

        /// <summary>有曲目但没有封面时显示标题首字。</summary>
        public bool ShowTrackInitial => CurrentTrack != null && !HasTrackThumbnail;

        /// <summary>没有播放任务时显示专辑图标（Segoe MDL2 的 MusicAlbum）。</summary>
        public bool ShowAlbumPlaceholder => CurrentTrack == null;

        public SolidColorBrush TrackFallbackBrush =>
            _playback.CurrentItem?.FallbackBrush ?? new SolidColorBrush(Colors.Gray);

        public string TrackInitial =>
            _playback.CurrentItem == null ? "\uE8D6" :
            string.IsNullOrEmpty(_playback.CurrentItem.Title) ? "?" : _playback.CurrentItem.Title.Substring(0, 1);

        public bool IsPlaying => _playback.IsPlaying;

        public string PlayPauseGlyph => IsPlaying ? "\uE769" : "\uE768";

        public bool IsShuffle => _playback.IsShuffle;

        public bool IsRepeat => _playback.IsRepeat;

        // ───────────────────── 歌词 / 字幕 ─────────────────────

        public IReadOnlyList<LyricLine> Lyrics => _lyrics;

        public IList<LyricWord> LyricWords => _lyricIndex >= 0 && _lyricIndex < _lyrics.Count
            ? _lyrics[_lyricIndex].Words : null;

        public double CurrentLyricStartTime => _lyricIndex >= 0 && _lyricIndex < _lyrics.Count
            ? _lyrics[_lyricIndex].TimeSeconds : 0;

        public int LyricIndex => _lyricIndex;

        public bool HasLyrics => _lyrics != null && _lyrics.Count > 0;

        public string CurrentLyricText => _lyricIndex >= 0 && _lyricIndex < _lyrics.Count
            ? _lyrics[_lyricIndex].Text : "";

        public string NextLyricText => _lyricIndex >= 0 && _lyricIndex + 1 < _lyrics.Count
            ? _lyrics[_lyricIndex + 1].Text : "";

        public string PreviousLyricText => _lyricIndex > 0 && _lyricIndex - 1 < _lyrics.Count
            ? _lyrics[_lyricIndex - 1].Text : "";

        public string Next2LyricText => _lyricIndex >= 0 && _lyricIndex + 2 < _lyrics.Count
            ? _lyrics[_lyricIndex + 2].Text : "";

        public IReadOnlyList<string> EmbeddedSubtitleNames =>
            _playback.GetEmbeddedSubtitleTracks().Select(t => t.Item2).ToList();

        public bool HasEmbeddedSubtitles => EmbeddedSubtitleNames.Count > 0;

        public bool IsCurrentVideo => _activeItem != null && _activeItem.Kind == MediaKind.Video;

        public bool IsCurrentAudio => _activeItem != null && _activeItem.Kind == MediaKind.Audio;

        private bool _isCompact;
        public bool IsCompact
        {
            get => _isCompact;
            set
            {
                if (SetProperty(ref _isCompact, value))
                {
                    OnPropertyChanged(nameof(IsPlayOrderVisible));
                }
            }
        }

        public bool IsPlayOrderVisible => IsCurrentAudio && !IsCompact;

        private bool _isQueuePanelOpen;
        public bool IsQueuePanelOpen
        {
            get => _isQueuePanelOpen;
            set => SetProperty(ref _isQueuePanelOpen, value);
        }

        public ObservableCollection<MediaItem> Queue => _playback.Queue;
        public MediaItem CurrentQueueItem => _playback.CurrentItem;
        public int CurrentQueueIndex => _playback.CurrentIndex;

        private int _subtitleOffsetMs;
        public int SubtitleOffsetMs
        {
            get => _subtitleOffsetMs;
            private set
            {
                if (SetProperty(ref _subtitleOffsetMs, value))
                {
                    try { ApplicationData.Current.LocalSettings.Values[SubtitleOffsetKey] = value; }
                    catch { }
                    OnPropertyChanged(nameof(SubtitleOffsetText));
                    UpdateLyricAndSubtitle(_playback.Position.TotalSeconds);
                }
            }
        }

        public string SubtitleOffsetText => _subtitleOffsetMs == 0
            ? "字幕同步：0 ms"
            : "字幕同步：" + (_subtitleOffsetMs > 0 ? "+" : "") + _subtitleOffsetMs + " ms";

        public IReadOnlyList<SubtitleLine> Subtitles => _subtitles;

        public bool HasSubtitle => _subtitles != null && _subtitles.Count > 0;

        public string CurrentSubtitleText => _subtitleIndex >= 0 && _subtitleIndex < _subtitles.Count
            ? _subtitles[_subtitleIndex].Text : "";

        public double CurrentSubtitleFontSize => _subtitleIndex >= 0 && _subtitleIndex < _subtitles.Count
            ? _subtitles[_subtitleIndex].FontSize : 28;

        public bool CurrentSubtitleBold => _subtitleIndex >= 0 && _subtitleIndex < _subtitles.Count
            && _subtitles[_subtitleIndex].Bold;

        public bool CurrentSubtitleItalic => _subtitleIndex >= 0 && _subtitleIndex < _subtitles.Count
            && _subtitles[_subtitleIndex].Italic;

        public string CurrentSubtitleColorHex => _subtitleIndex >= 0 && _subtitleIndex < _subtitles.Count
            ? _subtitles[_subtitleIndex].ColorHex : "#FFFFFFFF";

        public int CurrentSubtitleAlignment => _subtitleIndex >= 0 && _subtitleIndex < _subtitles.Count
            ? _subtitles[_subtitleIndex].Alignment : 2;

        public string PlayModeGlyph
        {
            get
            {
                switch (_playback.Mode)
                {
                    case PlaybackMode.Shuffle: return "\uE8B1";   // 随机
                    case PlaybackMode.RepeatAll: return "\uE8EE"; // 列表循环
                    case PlaybackMode.RepeatOne: return "\uE8ED"; // 单曲循环
                    case PlaybackMode.PlayOnce: return "\uE71A";  // 本曲后停止
                    default: return "\uE8A6";                     // 顺序
                }
            }
        }

        public string PlayModeText
        {
            get
            {
                switch (_playback.Mode)
                {
                    case PlaybackMode.Shuffle: return "随机";
                    case PlaybackMode.RepeatAll: return "列表循环";
                    case PlaybackMode.RepeatOne: return "单曲循环";
                    case PlaybackMode.PlayOnce: return "只播放本曲";
                    default: return "顺序";
                }
            }
        }

        /// <summary>「只播放本曲」菜单项文案：播放视频时显示「只播放本视频」。</summary>
        public string PlayOnceText => IsCurrentVideo ? "只播放本视频" : "只播放本曲";

        public string CurrentTimeText => FormatTime(_playback.Position);

        public string TotalTimeText => FormatTime(_playback.Duration);

        public double PlaybackDuration => _playback.Duration.TotalSeconds;

        public double PlaybackPosition
        {
            get => _playback.Position.TotalSeconds;
            set
            {
                if (Math.Abs(value - _playback.Position.TotalSeconds) > 0.75)
                {
                    _playback.Seek(value);
                }
            }
        }

        public double Volume
        {
            get => _playback.VolumePercent;
            set => _playback.SetVolume(value);
        }

        public string RateText => _playback.PlaybackRate.ToString("0.##") + "x";

        #endregion

        private static string FormatTime(TimeSpan value)
        {
            if (value <= TimeSpan.Zero || double.IsNaN(value.TotalSeconds))
            {
                return "0:00";
            }
            return value.TotalHours >= 1
                ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
                : $"{value.Minutes}:{value.Seconds:00}";
        }
    }
}
