using HyperMedia_Lite;
using HyperMedia_Lite.Helpers;
using HyperMedia_Lite.Models;
using HyperMedia_Lite.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;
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
        private bool _isInitialized;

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

        private double _homeContentWidth = 1200;
        /// <summary>主页内容区固定宽度：导航 72 + 内边距 56 + 滚动条 17 已扣除，最大 1200。</summary>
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

        /// <summary>按窗口宽度与导航栏实际占用宽度决定内容区宽度和卡片列数，避免布局反馈循环。</summary>
        public void UpdateHomeLayoutWidth(double windowWidth, double navRailWidth = 72)
        {
            // 内容区 = 窗口 - 导航栏 - 滚动区左右内边距（56）- 滚动条（约 17）。
            double content = Math.Min(1200, Math.Max(160, windowWidth - navRailWidth - 73));
            HomeContentWidth = content;
            // 760 以下放不下两张卡片，改为一列；间距由 ListViewItem 的 Margin 提供。
            HomeItemWidth = content >= 760 ? Math.Max(240, content / 2) : content;
        }

        public string HomeStatsText => $"音乐 {_allItems.Count(i => i.Kind == MediaKind.Audio)} · " +
            $"视频 {_allItems.Count(i => i.Kind == MediaKind.Video)} · " +
            $"图片 {_allItems.Count(i => i.Kind == MediaKind.Photo)}";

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

        public async Task InitializeAsync()
        {
            if (_isInitialized)
            {
                return;
            }
            _isInitialized = true;
            await _playlists.LoadAsync();
            await RefreshPlaylistsAsync();
            // 启动即恢复图片磁贴：媒体库扫描（移动端可达数分钟）之前就先把磁贴推出去，
            // 不等扫描，也不等用户离开前台。有缓存/紧急图时零解码立即生效。
            await PushStartupTileAsync();
            // 先用本地缓存渲染主页，扫描完成后再替换为真实数据。
            await LoadHomeCacheAsync();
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
            NavItems.Add(new NavItem(NavTarget.Home, "\uE80F", "主页"));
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

        public async Task RefreshAsync()
        {
            IsLoading = true;
            StatusMessage = "正在读取媒体…";
            try
            {
                var saved = await _library.RestoreAsync();

                // 图片库最先扫描：图片磁贴只依赖图片文件，
                // 移动端音乐库扫描可能耗时数分钟，磁贴不应等整库就绪才开始工作。
                var photos = await _library.ScanPicturesAsync();

                var merged = new List<MediaItem>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in saved.Concat(photos))
                {
                    if (seen.Add(item.Path))
                    {
                        merged.Add(item);
                    }
                }

                // 图片文件一就绪就先填充媒体库并推送图片磁贴（此时尚未扫描音乐/视频）。
                _allItems.Clear();
                _allItems.AddRange(merged);
                foreach (var item in merged)
                {
                    item.IsFavorite = _favorites.Contains(item.Path);
                }
                ScheduleTileRefreshAfterLibraryLoaded();

                // 再扫描音乐 / 视频库，合并进同一份媒体库列表。
                var scanned = await _library.ScanLibrariesAsync();
                foreach (var item in scanned)
                {
                    if (seen.Add(item.Path))
                    {
                        merged.Add(item);
                    }
                }
                _allItems.Clear();
                _allItems.AddRange(merged);
                foreach (var item in merged)
                {
                    item.IsFavorite = _favorites.Contains(item.Path);
                }

                foreach (var item in merged)
                {
                    await item.LoadPropertiesAsync();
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
                foreach (var item in _recentPlayed.Where(i => !i.HasThumbnail).Take(8).ToList())
                {
                    await item.LoadThumbnailAsync();
                }

                ApplyViews();
            }
            catch (Exception ex)
            {
                StatusMessage = "读取媒体失败：" + ex.Message;
            }
            finally
            {
                IsLoading = false;
                UpdateStatus();
                UpdateNavCounts();
            }
            // 磁贴刷新已在文件列表合并完成后立即触发（见上方），
            // 不再等到属性加载与视图构建完成，移动端上图片磁贴可以提前数分钟可用。
        }

        private async Task AddFilesAsync()
        {
            var added = await _library.PickFilesAsync();
            await MergeImportedAsync(added, "个媒体文件");
        }

        public async System.Threading.Tasks.Task ImportDroppedFilesAsync(
            IEnumerable<Windows.Storage.StorageFile> files)
        {
            var added = await _library.ImportFilesAsync(files);
            await MergeImportedAsync(added, "个拖入的媒体文件");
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

            foreach (var item in added)
            {
                await item.LoadPropertiesAsync();
                item.IsFavorite = _favorites.Contains(item.Path);
                if (_allItems.All(x => !string.Equals(x.Path, item.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    _allItems.Add(item);
                }
            }

            ApplyViews();
            UpdateNavCounts();
            StatusMessage = $"已添加 {added.Count} {unit}";
        }

        private async Task LoadThumbnailsAsync()
        {
            foreach (var item in CurrentItems.Concat(Songs).Concat(Albums.Select(a => a.FirstItem).Where(i => i != null)).Distinct().ToList())
            {
                if (!item.HasThumbnail)
                {
                    await item.LoadThumbnailAsync();
                }

                foreach (var album in Albums.Where(a => a.FirstItem == item))
                {
                    if (album.Thumbnail == null && item.Thumbnail != null)
                    {
                        album.Thumbnail = item.Thumbnail;
                    }
                }
                await Task.Yield();
            }
        }

        public void Select(NavTarget target)
        {
            // 切换界面时收起所有多选状态，避免操作条串到别的视图。
            IsMultiSelect = false;
            IsQueueMultiSelect = false;
            IsPlaylistMultiSelect = false;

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
            ApplyViews();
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
            if (_playback.CurrentItem == item)
            {
                PlayerRequested?.Invoke(this, item);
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

        private void ApplyViews()
        {
            BuildHomeView();
            BuildMusicViews();
            BuildGenericView();
            UpdateStatus();
            _ = LoadThumbnailsAsync();
        }

        private void BuildHomeView()
        {
            HomeRecent.Clear();
            foreach (var item in _recentPlayed.Take(8)) HomeRecent.Add(item);

            HomeTop.Clear();
            foreach (var item in _allItems.Where(i => i.PlayCount > 0)
                .OrderByDescending(i => i.PlayCount).Take(8)) HomeTop.Add(item);

            HomeFavorites.Clear();
            foreach (var item in _allItems.Where(i => i.IsFavorite).Take(8)) HomeFavorites.Add(item);

            HomeNew.Clear();
            foreach (var item in _allItems
                .OrderByDescending(i => i.File == null ? DateTimeOffset.MinValue : i.File.DateCreated)
                .Take(8)) HomeNew.Add(item);

            NotifyHomeChanged();
            SaveHomeCache();
        }

        /// <summary>清空「最近播放」列表（不影响播放统计 / 常听），并同步清理缓存。</summary>
        public void ClearRecentPlayed()
        {
            _recentPlayed.Clear();
            BuildHomeView();
            // BuildHomeView 末尾的 SaveHomeCache 会用清空后的列表覆盖缓存。
            HomeCacheService.Save(HomeCacheService.RecentKey, new List<HomeCacheService.CachedItem>());
        }

        private void NotifyHomeChanged()
        {
            OnPropertyChanged(nameof(HomeStatsText));
            OnPropertyChanged(nameof(HasHomeRecent));
            OnPropertyChanged(nameof(HasHomeTop));
            OnPropertyChanged(nameof(HasHomeFavorites));
            OnPropertyChanged(nameof(HasHomeNew));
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

        /// <summary>启动时先用缓存占位渲染主页，避免等待媒体库扫描。</summary>
        private async System.Threading.Tasks.Task LoadHomeCacheAsync()
        {
            await FillHomeSectionFromCache(HomeRecent, HomeCacheService.RecentKey);
            await FillHomeSectionFromCache(HomeTop, HomeCacheService.TopKey);
            await FillHomeSectionFromCache(HomeFavorites, HomeCacheService.FavKey);
            await FillHomeSectionFromCache(HomeNew, HomeCacheService.NewKey);
            NotifyHomeChanged();
        }

        private async System.Threading.Tasks.Task FillHomeSectionFromCache(
            ObservableCollection<MediaItem> target, string key)
        {
            // 同一文件可能在多个区出现，缓存加载必须按路径去重，
            // 否则重启后最近播放会堆积同一文件的多条记录。
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

                try
                {
                    var file = await StorageFile.GetFileFromPathAsync(cached.Path);
                    var kind = LibraryService.GetKind(file.FileType) ?? (MediaKind)cached.Kind;
                    var item = new MediaItem(file, kind);
                    if (!string.IsNullOrEmpty(cached.Title)) item.SetCachedTitle(cached.Title);
                    if (!string.IsNullOrEmpty(cached.Subtitle)) item.SetCachedSubtitle(cached.Subtitle);
                    item.IsFavorite = _favorites.Contains(cached.Path);
                    PlayStatsService.Apply(item);
                    // 占位条目必须加载封面，否则打开后播放界面和迷你播放器没有封面。
                    await item.LoadThumbnailAsync();
                    target.Add(item);

                    // 最近播放的缓存项同时种入内存列表，保证扫描后顺序不丢。
                    if (ReferenceEquals(target, HomeRecent))
                    {
                        _recentPlayed.Add(item);
                    }
                }
                catch
                {
                    // 文件被移动 / 删除：跳过该缓存条目。
                }
            }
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
            if (_currentNav == NavTarget.Music || _currentNav == NavTarget.Stats)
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
            if (_activeItem != null)
            {
                _recentPlayed.Remove(_activeItem);
                _recentPlayed.Insert(0, _activeItem);
                if (_recentPlayed.Count > 20) _recentPlayed.RemoveAt(_recentPlayed.Count - 1);
                if (_currentNav == NavTarget.Home) BuildHomeView();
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
                OnPropertyChanged(nameof(TrackThumbnail));
                OnPropertyChanged(nameof(HasTrackThumbnail));
                OnPropertyChanged(nameof(ShowTrackInitial));
                OnPropertyChanged(nameof(TrackFallbackBrush));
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
                    if (TileService.RotationInterval > 0)
                    {
                        // 自定义间隔轮换依赖应用内定时器，离开前台时固定当前画面。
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
                    StatusMessage = $"已按 {TileService.RotationInterval} 秒间隔开始轮播（应用运行时）";
                }
                else
                {
                    StatusMessage = $"已将 {chosen.Count} 张图片设为磁贴轮播（系统默认间隔）";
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

        public string PageTitle { get; private set; } = "我的音乐";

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

        public BitmapImage TrackThumbnail => _playback.CurrentItem?.Thumbnail;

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
