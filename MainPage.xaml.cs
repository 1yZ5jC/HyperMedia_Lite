using HyperMedia_Lite.Controls;
using HyperMedia_Lite.Helpers;
using HyperMedia_Lite.Models;
using HyperMedia_Lite.Services;
using HyperMedia_Lite.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Foundation;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml.Navigation;

namespace HyperMedia_Lite
{
    /// <summary>
    /// 主页：Groove 风格窄导航 + 汉堡菜单 + 媒体库 + 全局播放层 + 图片灯箱。
    /// </summary>
    public sealed partial class MainPage : Page
    {
        private readonly MainViewModel _viewModel;
        private readonly PlaybackService _playback = PlaybackService.Current;

        private List<MediaItem> _photoItems = new List<MediaItem>();
        private int _photoIndex = -1;
        // 胶片条滚轮 / 手势滚动
        private ScrollViewer _filmstripScrollViewer;
        private double _photoRotation;
        private int _flipH = 1;
        private int _flipV = 1;
        private bool _updatingZoomSlider;
        private bool _infoOpen;
        private bool _slideRunning;
        private double _slideElapsed;
        private int _photoLoadId;
        private readonly Brush _filmstripTransparentBorder = new SolidColorBrush(Windows.UI.Colors.Transparent);
        private DispatcherTimer _slideTimer;
        private DispatcherTimer _videoProbeTimer;
        private Windows.System.Display.DisplayRequest _displayRequest;
        private bool _displayActive;
        private FrameworkElement _videoElement;
        private MediaElement _legacyVideoElement;
        private MediaItem _externalVideoItem;
        private DispatcherTimer _videoIdleTimer;
        private bool _isWindowActive = true;
        private bool _isPageActive;
        private bool _isPageLoaded;
        private bool _isProcessingExternalItems;
        private DispatcherTimer _dropNoticeTimer;

        public MainPage()
        {
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("MainPage ctor begin");
            InitializeComponent();
            Windows.ApplicationModel.DataTransfer.DataTransferManager.GetForCurrentView().DataRequested +=
                OnDataRequested;
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("MainPage InitializeComponent done");

            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("MainPage before MainViewModel");
            _viewModel = App.MainViewModel;
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("MainPage after MainViewModel");
            DataContext = _viewModel;

            // Tiny / Narrow / Medium 视觉状态会改写 HomeScrollViewer.Padding；
            // 监听内边距变化，结合滚动区实际宽度重算主页卡片布局。
            HomeScrollViewer.RegisterPropertyChangedCallback(Control.PaddingProperty, OnHomeScrollViewerPaddingChanged);

            // 把在线歌词候选选择页接到加载管线；面板作为覆盖层显示，关闭后回到正在播放。
            LyricPickerService.PickerFrame = LyricPickerFrame;
            LyricPickerService.OverlayVisibilityChanged = visible =>
                LyricPickerOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            LyricsService.CandidatePicker = (candidates, artist, title, album) =>
                LyricPickerService.PickAsync(candidates, artist, title, album);

            // 14393+：动态创建 MediaPlayerElement 并绑定同一个 MediaPlayer；10240 上不存在该类型。
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("MainPage before SetupVideoSurface");
            SetupVideoSurface();
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("MainPage after SetupVideoSurface");

            SubscribeViewModel();
            _viewModel.IsCompact = Window.Current.Bounds.Width < 641;
            ApplyNavRailLayout();
            ApplyMiniPlayerLayout();
            ApplyNowPlayingLayout();
            ApplyPhotoInfoLayout();
            ApplySortMenuVisibility();

            // 按平台能力隐藏桌面专属功能入口（能力定义见 UwpCompat）。
            if (!UwpCompat.SupportsDesktopLyrics)
            {
                DesktopLyricsButton.Visibility = Visibility.Collapsed;
            }
            if (!UwpCompat.SupportsPictureInPicture)
            {
                PictureInPictureButton.Visibility = Visibility.Collapsed;
            }
            if (!UwpCompat.SupportsPrint)
            {
                PhotoPrintButton.Visibility = Visibility.Collapsed;
            }
            if (!UwpCompat.SupportsWallpaper)
            {
                SetWallpaperMenuItem.Visibility = Visibility.Collapsed;
            }
            if (!UwpCompat.SupportsWindowFullscreen)
            {
                NowPlayingFullscreenButton.Visibility = Visibility.Collapsed;
            }

            // 触摸左右滑动翻页：适应窗口时直接切换；放大后先平移，越界继续拖动一段距离才切换。
            PhotoViewer.SwipeNextRequested += (s, args) => PhotoNext_Click(this, new RoutedEventArgs());
            PhotoViewer.SwipePreviousRequested += (s, args) => PhotoPrevious_Click(this, new RoutedEventArgs());
            PhotoViewer.WheelNextRequested += (s, args) => PhotoNext_Click(this, new RoutedEventArgs());
            PhotoViewer.WheelPreviousRequested += (s, args) => PhotoPrevious_Click(this, new RoutedEventArgs());
            // 信息面板打开时，点击面板以外的图片区域收起面板（即使事件被内部标记已处理也接管）。
            PhotoHost.AddHandler(
                Windows.UI.Xaml.UIElement.TappedEvent,
                new Windows.UI.Xaml.Input.TappedEventHandler(PhotoHost_Tapped),
                handledEventsToo: true);

            Loaded += MainPage_Loaded;
        }

        private async void MainPage_Loaded(object sender, RoutedEventArgs e)
        {
            Loaded -= MainPage_Loaded;
            ApplyNavRailLayout();
            ApplyMiniPlayerLayout();
            ApplyNowPlayingLayout();
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("MainPage_Loaded begin");
            _isPageLoaded = true;
            // 文件关联冷启动：页面已加载并订阅事件后立即开始验证，
            // 不等待首次媒体库扫描（移动端可达数分钟），避免打开文件被扫描阻塞。
            TryStartPendingFileActivation();
            try
            {
                await _viewModel.InitializeAsync();
                HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("MainPage initialized");
            }
            finally
            {
                TryStartPendingFileActivation();
            }

            // 自定义标题栏：整个应用生命周期只设置一次拖动区。
            try { Window.Current.SetTitleBar(AppTitleBar); } catch { }
            UpdateTitleBarAppearance();
            SyncMultiSelectControls();
            RestorePendingExternalPresentation();
            ShowPendingExternalNotice();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _isPageActive = true;
            // 页面会被 Frame 缓存复用，返回时重新订阅（先退订确保不重复）。
            UnsubscribeViewModel();
            SubscribeViewModel();
            PrintService.Register();
            // 设置页可能修改了导航栏显示方式，返回时重新应用。
            ApplyNavRailLayout();
            // 设置页可能修改了迷你播放条的信息优先级。
            ApplyMiniPlayerLayout();
            ApplyNowPlayingLayout();
            ApplySortMenuVisibility();

            // 从设置 / 编辑页返回时重新接管标题栏拖动区。
            try { Window.Current.SetTitleBar(AppTitleBar); } catch { }
            UpdateTitleBarAppearance();
            SyncMultiSelectControls();

            // 从音乐信息页返回时恢复播放浮层。
            // MainPage 未被缓存，重建后必须重新按当前曲目切换音频/视频面板，
            // 否则 AudioPanel 保持 Collapsed，歌词和封面全部消失。
            if (App.ReturnToPlayer)
            {
                App.ReturnToPlayer = false;
                PlayerOverlay.Visibility = Visibility.Visible;
                UpdateVideoSurfaceMode(_viewModel.CurrentTrack);
                ApplyNowPlayingLayout();
                UpdateTitleBarAppearance();
            }

            // 从编辑页返回：从查看页进入的恢复灯箱；从图片网格进入的只回到网格。
            if (App.PhotoToRestore != null)
            {
                var item = App.PhotoToRestore;
                App.PhotoToRestore = null;
                bool returnToViewer = App.EditReturnToViewer;
                App.EditReturnToViewer = false;
                if (!_viewModel.CurrentItems.Any(i => i == item))
                {
                    _viewModel.Select(NavTarget.Photos);
                }
                if (returnToViewer)
                {
                    OnPhotoRequested(this, item);
                }
            }

            // 文件关联启动：先暂存传入的媒体文件，初始化完成且页面处于活动状态后再打开。
            if (e.Parameter is IReadOnlyList<IStorageItem> files && files.Count > 0)
            {
                App.PendingFileActivation = files;
                App.PendingPhotoCollection = null;
                App.PendingPhotoStart = null;
                App.PendingPlayerItem = null;
                App.PendingExternalNotice = null;
                // 立即遮住主页：验证期间不再闪现主界面，直接过渡到播放页 / 灯箱。
                ShowOpeningSplash();
            }
            // 接管离开旧页面期间完成的外部打开结果 / 提示。
            RestorePendingExternalPresentation();
            ShowPendingExternalNotice();
            TryStartPendingFileActivation();
        }

        /// <summary>
        /// 文件关联入口：与拖拽共用验证与打开管线，并带重入保护。
        /// </summary>
        private async System.Threading.Tasks.Task HandleExternalItemsAsync(
            IReadOnlyList<IStorageItem> items,
            bool importToLibrary,
            string source)
        {
            if (_isProcessingExternalItems)
            {
                return;
            }
            _isProcessingExternalItems = true;
            try
            {
                await ProcessExternalItemsAsync(items, importToLibrary, source);
            }
            finally
            {
                _isProcessingExternalItems = false;
                TryStartPendingFileActivation();
            }
        }

        /// <summary>
        /// 页面已加载且处于活动状态时，开始处理文件关联暂存的外部文件。
        /// </summary>
        private void TryStartPendingFileActivation()
        {
            if (!_isPageActive || !_isPageLoaded || _isProcessingExternalItems)
            {
                return;
            }
            var files = App.PendingFileActivation;
            App.PendingFileActivation = null;
            if (files == null || files.Count == 0)
            {
                return;
            }
            _ = HandleExternalItemsAsync(files, importToLibrary: false, source: "FILE");
        }

        private void RestorePendingExternalPresentation()
        {
            if (!_isPageActive)
            {
                return;
            }

            var pendingPhotos = App.PendingPhotoCollection;
            var photoStart = App.PendingPhotoStart;
            App.PendingPhotoCollection = null;
            App.PendingPhotoStart = null;
            if (pendingPhotos != null && pendingPhotos.Count > 0)
            {
                OnPhotoCollectionRequested(this, pendingPhotos, photoStart ?? pendingPhotos[0]);
            }

            var pendingPlayer = App.PendingPlayerItem;
            App.PendingPlayerItem = null;
            if (pendingPlayer != null)
            {
                // 只有播放器仍停在这次外部打开的项目上时才恢复播放界面，
                // 避免页面离开后用户又打开了其他媒体时被旧请求覆盖。
                var current = _playback.CurrentItem;
                if (current != null
                    && (ReferenceEquals(current, pendingPlayer)
                        || (current.Kind == pendingPlayer.Kind
                            && !string.IsNullOrEmpty(current.Path)
                            && !string.IsNullOrEmpty(pendingPlayer.Path)
                            && string.Equals(current.Path, pendingPlayer.Path, StringComparison.OrdinalIgnoreCase))))
                {
                    OnPlayerRequested(this, current);
                }
            }
        }

        private void ShowPendingExternalNotice()
        {
            if (!_isPageActive || string.IsNullOrEmpty(App.PendingExternalNotice))
            {
                return;
            }
            string notice = App.PendingExternalNotice;
            double seconds = App.PendingExternalNoticeSeconds;
            App.PendingExternalNotice = null;
            App.PendingExternalNoticeSeconds = 0;
            ShowDropNotice(notice, seconds);
        }

        private void ShowExternalNotice(string message, double autoHideSeconds)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (!_isPageActive)
            {
                // 页面已离开：暂存提示，等主页重新激活时再显示。
                App.PendingExternalNotice = message;
                App.PendingExternalNoticeSeconds = autoHideSeconds;
                return;
            }
            ShowDropNotice(message, autoHideSeconds);
        }

        private void OnPendingExternalPresentationAvailable()
        {
            if (!_isPageActive) return;
            RestorePendingExternalPresentation();
            ShowPendingExternalNotice();
        }

        /// <summary>
        /// 拖拽 / 文件关联共用：先验证再按类型打开，并显示进度与拒绝原因。
        /// 调用方需保证已占用 _isProcessingExternalItems。
        /// </summary>
        private async System.Threading.Tasks.Task ProcessExternalItemsAsync(
            IReadOnlyList<IStorageItem> items,
            bool importToLibrary,
            string source)
        {
            bool isDrop = string.Equals(source, "DROP", StringComparison.OrdinalIgnoreCase);
            try
            {
                DebugLog.Write(source, $"external open count={items?.Count ?? 0}, import={importToLibrary}");
                Action<string> progress = isDrop
                    ? new Action<string>(message => ShowDropNotice(message, 0))
                    : null;
                var result = await _viewModel.OpenExternalFilesAsync(items, importToLibrary, progress);
                // 成功打开展示层时展示层会自行关闭遮罩；这里兜底覆盖“全部被拒 / 无可打开”的情况。
                HideOpeningSplash();
                DebugLog.Write(source,
                    $"valid={result.ValidCount}, opened={result.OpenedCount}, " +
                    $"rejected={result.Rejections.Count}, folders={result.FolderCount}, " +
                    $"ignoredOtherKinds={result.IgnoredOtherKindCount}, added={result.LibraryAddedCount}");

                if (!_isPageActive && result.OpenedCount > 0 && result.OpenedStartItem != null)
                {
                    // 页面在验证期间被导航离开：灯箱 / 播放界面无法显示在旧页面上，
                    // 暂存打开结果，等新主页激活时再恢复。
                    if (result.OpenedKind == MediaKind.Photo)
                    {
                        App.PendingPhotoCollection = new List<MediaItem>(result.OpenedItems);
                        App.PendingPhotoStart = result.OpenedStartItem;
                        App.PendingPlayerItem = null;
                    }
                    else
                    {
                        App.PendingPlayerItem = _playback.CurrentItem ?? result.OpenedStartItem;
                        App.PendingPhotoCollection = null;
                        App.PendingPhotoStart = null;
                    }
                }

                bool hasProblem = result.OpenedCount == 0 || result.Rejections.Count > 0
                    || result.FolderCount > 0 || result.IgnoredOtherKindCount > 0;
                // 文件关联成功打开时保持静默，失败时仍显示拒绝原因；拖拽则始终给出结果反馈。
                if (isDrop || hasProblem)
                {
                    string notice = BuildExternalOpenNotice(result, includeLibraryStatus: isDrop);
                    if (!string.IsNullOrEmpty(notice))
                    {
                        ShowExternalNotice(notice, hasProblem ? 15 : 4);
                    }
                }

                if (!_isPageActive)
                {
                    App.NotifyPendingExternalPresentation();
                }
            }
            catch (Exception ex)
            {
                DebugLog.Write(source, "external open failed: " + ex.Message);
                HideOpeningSplash();
                ShowExternalNotice("处理外部文件失败：" + ex.Message, 15);
                if (!_isPageActive)
                {
                    App.NotifyPendingExternalPresentation();
                }
            }
        }

        private static string BuildExternalOpenNotice(ExternalOpenResult result, bool includeLibraryStatus)
        {
            if (result == null) return string.Empty;
            var lines = new List<string>();
            if (result.TotalFiles == 0 && result.FolderCount == 0)
            {
                return "没有可打开的文件。";
            }

            string kindName = result.OpenedKind == MediaKind.Audio ? "音频"
                : result.OpenedKind == MediaKind.Video ? "视频"
                : result.OpenedKind == MediaKind.Photo ? "图片" : "媒体";

            if (result.OpenedCount > 0)
            {
                string head = result.OpenedCount == 1
                    ? $"已打开{kindName}"
                    : $"已打开 {result.OpenedCount} 个{kindName}文件";
                if (includeLibraryStatus)
                {
                    if (result.ImportToLibrary)
                    {
                        head += result.LibraryAddedCount > 0
                            ? $"，并加入媒体库（新增 {result.LibraryAddedCount} 个）"
                            : "，有效文件已在媒体库中";
                    }
                    else
                    {
                        head += "（仅本次打开，未加入媒体库）";
                    }
                }
                lines.Add(head + "。");

                if (result.IgnoredOtherKindCount > 0)
                {
                    lines.Add(result.ImportToLibrary
                        ? $"另有 {result.IgnoredOtherKindCount} 个其他类型的有效文件已加入媒体库，但未打开。"
                        : $"另有 {result.IgnoredOtherKindCount} 个其他类型的有效文件未打开（本次未加入媒体库）。");
                }
            }
            else
            {
                lines.Add("未打开任何文件。");
            }

            if (result.DuplicateCount > 0)
            {
                lines.Add($"已忽略 {result.DuplicateCount} 个重复文件。");
            }

            if (result.FolderCount > 0)
            {
                lines.Add($"已忽略 {result.FolderCount} 个文件夹（暂不支持拖入文件夹，请使用「导入文件夹」）。");
            }

            if (result.Rejections.Count > 0)
            {
                lines.Add($"已拒绝 {result.Rejections.Count} 个无法打开的文件：");
                foreach (var rejection in result.Rejections.Take(5))
                {
                    lines.Add($"· {rejection.FileName}：{rejection.Reason}");
                }
                if (result.Rejections.Count > 5)
                {
                    lines.Add($"…另有 {result.Rejections.Count - 5} 个未列出");
                }
            }
            return string.Join("\n", lines);
        }

        /// <summary>
        /// 文件关联激活的全屏加载层：从资源管理器双击打开时先显示它，
        /// 验证完成直接过渡到播放页 / 灯箱，不闪现主界面。
        /// </summary>
        private void ShowOpeningSplash()
        {
            OpeningSplash.Visibility = Visibility.Visible;
        }

        private void HideOpeningSplash()
        {
            OpeningSplash.Visibility = Visibility.Collapsed;
        }

        private void ShowDropNotice(string message, double autoHideSeconds)
        {
            if (string.IsNullOrEmpty(message)) return;
            DropNoticeText.Text = message;
            DropNotice.Visibility = Visibility.Visible;

            _dropNoticeTimer?.Stop();
            if (autoHideSeconds <= 0)
            {
                return;
            }
            if (_dropNoticeTimer == null)
            {
                _dropNoticeTimer = new DispatcherTimer();
                _dropNoticeTimer.Tick += (s, e) => HideDropNotice();
            }
            _dropNoticeTimer.Interval = TimeSpan.FromSeconds(autoHideSeconds);
            _dropNoticeTimer.Start();
        }

        private void HideDropNotice()
        {
            _dropNoticeTimer?.Stop();
            DropNotice.Visibility = Visibility.Collapsed;
        }

        private void DropNotice_Tapped(object sender, TappedRoutedEventArgs e)
        {
            HideDropNotice();
            e.Handled = true;
        }

        private void SubscribeViewModel()
        {
            _viewModel.PhotoRequested += OnPhotoRequested;
            _viewModel.PhotoCollectionRequested += OnPhotoCollectionRequested;
            _viewModel.PlayerRequested += OnPlayerRequested;
            _viewModel.PropertyChanged += ViewModel_PropertyChanged;
            App.PendingExternalPresentationAvailable += OnPendingExternalPresentationAvailable;
            // 队列自动换曲 / 播放列表点播时同步视频画面与音乐面板。
            _playback.ItemChanged += OnPlaybackItemSurfaceChanged;
            // 播放状态变化时决定是否保持屏幕常亮（视频 / 幻灯片）。
            _playback.StateChanged += OnPlaybackStateChangedForDisplay;
            // Mobile 硬件返回键：依次关闭覆盖层而不是退出应用。
            Windows.UI.Core.SystemNavigationManager.GetForCurrentView().BackRequested += OnBackRequested;
            Window.Current.CoreWindow.KeyDown += CoreWindow_KeyDown;
            Window.Current.CoreWindow.Activated += CoreWindow_Activated;
            Window.Current.SizeChanged += OnWindowSizeChanged;
        }

        private void UnsubscribeViewModel()
        {
            _viewModel.PhotoRequested -= OnPhotoRequested;
            _viewModel.PhotoCollectionRequested -= OnPhotoCollectionRequested;
            _viewModel.PlayerRequested -= OnPlayerRequested;
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            App.PendingExternalPresentationAvailable -= OnPendingExternalPresentationAvailable;
            _playback.ItemChanged -= OnPlaybackItemSurfaceChanged;
            _playback.StateChanged -= OnPlaybackStateChangedForDisplay;
            Windows.UI.Core.SystemNavigationManager.GetForCurrentView().BackRequested -= OnBackRequested;
            Window.Current.CoreWindow.KeyDown -= CoreWindow_KeyDown;
            Window.Current.CoreWindow.Activated -= CoreWindow_Activated;
            Window.Current.SizeChanged -= OnWindowSizeChanged;
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            _isPageActive = false;
            // 视图模型是全局共享的，离开页面时解除订阅，避免返回后重复注册。
            UnsubscribeViewModel();
            PrintService.Unregister();

            // 离开主页时收起所有多选状态。
            _viewModel.IsMultiSelect = false;
            _viewModel.IsQueueMultiSelect = false;
            _viewModel.IsPlaylistMultiSelect = false;

            // 离开主页后不再保持屏幕常亮（后台音频不受影响）。
            _slideRunning = false;
            UpdateDisplayRequest();
            base.OnNavigatedFrom(e);
        }

        #region 汉堡菜单 / 导航

        private void Hamburger_Click(object sender, RoutedEventArgs e)
        {
            if (MenuOverlay.Visibility == Visibility.Visible)
            {
                CloseMenu();
            }
            else
            {
                OpenMenu();
            }
        }

        private void Search_Click(object sender, RoutedEventArgs e)
        {
            OpenMenu();
            SearchBox.Focus(FocusState.Programmatic);
        }

        private void ClosePane_Click(object sender, RoutedEventArgs e)
        {
            CloseMenu();
        }

        private void ClickAway_Tapped(object sender, TappedRoutedEventArgs e)
        {
            CloseMenu();
        }

        private Storyboard _menuOpenStoryboard;
        private Storyboard _menuCloseStoryboard;
        private bool _menuAnimating;

        private void OpenMenu()
        {
            if (_menuAnimating) return;
            ClickAway.Visibility = Visibility.Visible;
            if (MenuOverlay.Visibility == Visibility.Visible)
            {
                return;
            }

            if (!AnimationSettings.MenuAnimationEnabled)
            {
                MenuOverlay.Visibility = Visibility.Visible;
                return;
            }
            _menuAnimating = true;

            // 弹出：从左侧滑入（TranslateX -260 → 0）+ 淡入。
            MenuOverlay.Visibility = Visibility.Visible;
            MenuOverlay.Opacity = 0;

            var slide = new DoubleAnimation
            {
                From = -260,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(AnimationSettings.MenuOpenMilliseconds)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(slide, MenuOverlay);
            Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(CompositeTransform.TranslateX)");

            var fade = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(Math.Max(60, AnimationSettings.MenuOpenMilliseconds * 2 / 3)))
            };
            Storyboard.SetTarget(fade, MenuOverlay);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var transform = MenuOverlay.RenderTransform as CompositeTransform ?? new CompositeTransform();
            transform.TranslateX = -260;
            MenuOverlay.RenderTransform = transform;

            _menuOpenStoryboard = new Storyboard();
            _menuOpenStoryboard.Children.Add(slide);
            _menuOpenStoryboard.Children.Add(fade);
            _menuOpenStoryboard.Completed += (s, e) =>
            {
                MenuOverlay.Opacity = 1;
                transform.TranslateX = 0;
                MenuOverlay.RenderTransform = transform;
                _menuAnimating = false;
            };
            _menuOpenStoryboard.Begin();
        }

        private void CloseMenu()
        {
            if (_menuAnimating) return;
            if (MenuOverlay.Visibility != Visibility.Visible)
            {
                ClickAway.Visibility = Visibility.Collapsed;
                return;
            }

            if (!AnimationSettings.MenuAnimationEnabled)
            {
                MenuOverlay.Visibility = Visibility.Collapsed;
                ClickAway.Visibility = Visibility.Collapsed;
                return;
            }
            _menuAnimating = true;

            // 收起：滑出左侧（TranslateX 0 → -260）+ 淡出，完成后再隐藏。
            var slide = new DoubleAnimation
            {
                From = 0,
                To = -260,
                Duration = new Duration(TimeSpan.FromMilliseconds(AnimationSettings.MenuCloseMilliseconds)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            Storyboard.SetTarget(slide, MenuOverlay);
            Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(CompositeTransform.TranslateX)");

            var fade = new DoubleAnimation
            {
                From = 1,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(Math.Max(60, AnimationSettings.MenuCloseMilliseconds * 4 / 5)))
            };
            Storyboard.SetTarget(fade, MenuOverlay);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var transform = MenuOverlay.RenderTransform as CompositeTransform ?? new CompositeTransform();
            MenuOverlay.RenderTransform = transform;

            _menuCloseStoryboard = new Storyboard();
            _menuCloseStoryboard.Children.Add(slide);
            _menuCloseStoryboard.Children.Add(fade);
            _menuCloseStoryboard.Completed += (s, e) =>
            {
                MenuOverlay.Visibility = Visibility.Collapsed;
                MenuOverlay.Opacity = 1;
                transform.TranslateX = -260;
                MenuOverlay.RenderTransform = transform;
                _menuAnimating = false;
            };
            _menuCloseStoryboard.Begin();
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (PlayerOverlay.Visibility == Visibility.Visible)
            {
                PlayerOverlay.Visibility = Visibility.Collapsed;
                UpdateTitleBarAppearance();
                UpdateDisplayRequest();
            }
            else if (PhotoOverlay.Visibility == Visibility.Visible)
            {
                ClosePhotoOverlay();
            }
            else if (MenuOverlay.Visibility == Visibility.Visible)
            {
                CloseMenu();
            }
            UpdateTitleBarAppearance();
        }

        private void NavList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is NavItem item)
            {
                _viewModel.Select(item.Target);
                CloseMenu();
            }
        }

        #endregion

        #region 内容区

        private void Tab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string tag && int.TryParse(tag, out int index))
            {
                _viewModel.SetTab(index);
            }
        }

        private void RecentFilter_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string tag
                && Enum.TryParse(tag, out RecentMediaFilter filter))
            {
                _viewModel.SetRecentFilter(filter);
            }
        }

        private void CreatePlaylist_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.CreatePlaylistCommand.Execute("新建播放列表 " + (_viewModel.Playlists.Count + 1));
        }

        private void DeletePlaylist_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.DataContext is Playlist playlist)
            {
                _viewModel.DeletePlaylistCommand.Execute(playlist);
            }
        }

        private void Playlist_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is Playlist playlist)
            {
                _viewModel.PlayPlaylistCommand.Execute(playlist);
            }
        }

        private void MultiSelect_Click(object sender, RoutedEventArgs e)
        {
            // 先清控件选中项再切模式（由 SyncMultiSelectControls 统一处理），
            // 避免改为 None 后再 Clear() 抛 E_UNEXPECTED。
            if (_viewModel.IsMultiSelect)
            {
                try
                {
                    if (SongList.SelectedItems.Count > 0) SongList.SelectedItems.Clear();
                }
                catch { }
                try
                {
                    if (GenericGrid.SelectedItems.Count > 0) GenericGrid.SelectedItems.Clear();
                }
                catch { }
            }
            _viewModel.IsMultiSelect = !_viewModel.IsMultiSelect;
        }

        private void QueueMultiSelect_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.IsQueueMultiSelect)
            {
                try
                {
                    if (QueueList.SelectedItems.Count > 0) QueueList.SelectedItems.Clear();
                }
                catch { }
            }
            _viewModel.IsQueueMultiSelect = !_viewModel.IsQueueMultiSelect;
        }

        private void QueueList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_viewModel.IsQueueMultiSelect) return;
            _viewModel.SyncQueueSelection(
                e.AddedItems.OfType<MediaItem>(), e.RemovedItems.OfType<MediaItem>());
        }

        private void PlaylistMultiSelect_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.IsPlaylistMultiSelect)
            {
                try
                {
                    if (PlaylistGrid.SelectedItems.Count > 0) PlaylistGrid.SelectedItems.Clear();
                }
                catch { }
            }
            _viewModel.IsPlaylistMultiSelect = !_viewModel.IsPlaylistMultiSelect;
        }

        private void PlaylistGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_viewModel.IsPlaylistMultiSelect) return;
            _viewModel.SyncPlaylistSelection(
                e.AddedItems.OfType<Playlist>(), e.RemovedItems.OfType<Playlist>());
        }

        private void SongList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_viewModel.IsMultiSelect) return;
            _viewModel.SyncSelection(
                e.AddedItems.OfType<MediaItem>(),
                e.RemovedItems.OfType<MediaItem>());
        }

        private void SelectedToPlaylist_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.SelectedItems.Count == 0) return;

            var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Top };
            if (_viewModel.Playlists.Count == 0)
            {
                menu.Items.Add(new MenuFlyoutItem { Text = "暂无播放列表，请先创建", IsEnabled = false });
            }
            else
            {
                foreach (var playlist in _viewModel.Playlists)
                {
                    var target = playlist;
                    var item = new MenuFlyoutItem { Text = target.Name };
                    item.Click += async (s, args) => await _viewModel.AddSelectedToPlaylist(target);
                    menu.Items.Add(item);
                }
            }
            if (sender is Button button) menu.ShowAt(button);
        }

        private void AddToPlaylist_Click(object sender, RoutedEventArgs e)
        {
            var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };
            if (_viewModel.Playlists.Count == 0)
            {
                menu.Items.Add(new MenuFlyoutItem { Text = "暂无播放列表，请先创建", IsEnabled = false });
            }
            else
            {
                foreach (var playlist in _viewModel.Playlists)
                {
                    var item = new MenuFlyoutItem { Text = playlist.Name };
                    Playlist target = playlist;
                    item.Click += (s, args) => _viewModel.TogglePlaylistItemCommand.Execute(target);
                    menu.Items.Add(item);
                }
            }
            if (sender is Button button)
            {
                menu.ShowAt(button);
            }
        }

        private void SetSortTitle_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.SetSortMode(SortMode.Title);
        }

        private void SetSortDate_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.SetSortMode(SortMode.DateCreated);
        }

        private void SetSortFavoriteDate_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.SetSortMode(SortMode.FavoriteDate);
        }

        private void SetSortDuration_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.SetSortMode(SortMode.Duration);
        }

        private void SetSortAlbum_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.SetSortMode(SortMode.Album);
        }

        /// <summary>窄屏「更多」菜单里的排序项与当前视图可用排序保持一致。</summary>
        private void ApplySortMenuVisibility()
        {
            SortFavoriteDateMenuItem.Visibility = _viewModel.CanSortByFavoriteDate
                ? Visibility.Visible : Visibility.Collapsed;
            SortDateMenuItem.Text = "按" + _viewModel.DateSortLabel + "排序";
            SortDurationMenuItem.Visibility = _viewModel.CanSortByDuration
                ? Visibility.Visible : Visibility.Collapsed;
            SortAlbumMenuItem.Visibility = _viewModel.CanSortByAlbum
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AlbumGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            _ = _viewModel.OpenAlbumAsync(e.ClickedItem as AlbumCard);
        }

        private void SongList_ItemClick(object sender, ItemClickEventArgs e)
        {
            _ = _viewModel.OpenItemAsync(e.ClickedItem as MediaItem);
        }

        private void ArtistGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            _viewModel.OpenArtist(e.ClickedItem as ArtistCard);
        }

        private void MediaGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            _ = _viewModel.OpenItemAsync(e.ClickedItem as MediaItem);
        }

        private void Favorite_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.DataContext is MediaItem item)
            {
                _viewModel.ToggleFavorite(item);
            }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _viewModel.SearchText = SearchBox.Text;
        }

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            CloseMenu();
            Frame.Navigate(typeof(SettingsPage));
        }

        #endregion

        #region 播放界面

        private void SetupVideoSurface()
        {
            if (!UwpCompat.HasMediaPlayerElement)
            {
                // 10240：用经典 MediaElement 作为视频后端，仍可应用内播放。
                try
                {
                    _legacyVideoElement = new MediaElement
                    {
                        Stretch = Windows.UI.Xaml.Media.Stretch.Uniform,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Stretch
                    };
                    VideoHost.Children.Add(_legacyVideoElement);
                    _playback.VideoBackend = new MediaElementVideoBackend(_legacyVideoElement);
                    return;
                }
                catch (Exception)
                {
                    _legacyVideoElement = null;
                }

                // 兜底：MediaElement 不可用时，交系统播放器。
                var panel = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                panel.Children.Add(new TextBlock
                {
                    Text = "当前系统无法在应用内播放视频",
                    FontSize = 16,
                    Foreground = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                var openButton = new Button
                {
                    Content = "用系统播放器打开",
                    Margin = new Thickness(0, 16, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                openButton.Click += (s, e) =>
                {
                    if (_externalVideoItem != null)
                    {
                        _ = Launcher.LaunchFileAsync(_externalVideoItem.File);
                    }
                };
                panel.Children.Add(openButton);
                VideoHost.Children.Add(panel);
                return;
            }

            // 编译期最低版本已是 16299，MediaPlayerElement（14393+）可直接实例化；
            // 之前用反射创建，Type.GetType 在部分环境返回 null 会静默回退 MediaElement，
            // 而现代播放路径又不使用 MediaElement，导致视频只有声音没有画面。
            try
            {
                var element = new Windows.UI.Xaml.Controls.MediaPlayerElement
                {
                    AreTransportControlsEnabled = false,
                    Stretch = Windows.UI.Xaml.Media.Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                element.SetMediaPlayer(_playback.Player);
                _videoElement = element;
                VideoHost.Children.Add(element);
                DebugLog.WriteAlways("VIDEO", "video surface: MediaPlayerElement (direct)");
                return;
            }
            catch (Exception ex)
            {
                DebugLog.WriteAlways("VIDEO", "MediaPlayerElement creation failed: " + ex.Message);
            }

            _legacyVideoElement = new MediaElement
            {
                Stretch = Windows.UI.Xaml.Media.Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            VideoHost.Children.Add(_legacyVideoElement);
            _playback.VideoBackend = new MediaElementVideoBackend(_legacyVideoElement);
            // 现代播放路径也要把视频交给 MediaElement 后端，否则只有声音没有画面。
            _playback.ForceVideoBackend = true;
            DebugLog.WriteAlways("VIDEO", "video surface: MediaElement fallback (ForceVideoBackend=true)");
        }

        /// <summary>
        /// 按当前播放项切换视频画面 / 音乐面板的可见性。
        /// 队列自动换曲和播放列表点播都必须调用，否则视频会用音乐播放器形式播放。
        /// </summary>
        private void OnPlaybackItemSurfaceChanged(object sender, EventArgs e)
        {
            UpdateVideoSurfaceMode(_playback.CurrentItem);
        }

        private void OnPlaybackStateChangedForDisplay(object sender, EventArgs e)
        {
            // StateChanged 可能来自非 UI 线程，DisplayRequest 调用切回 UI 线程。
            var ignored = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, UpdateDisplayRequest);
        }

        /// <summary>Mobile 硬件返回键：按优先级关闭覆盖层，避免直接退出应用。</summary>
        private void OnBackRequested(object sender, Windows.UI.Core.BackRequestedEventArgs e)
        {
            if (LyricPickerOverlay.Visibility == Visibility.Visible)
            {
                LyricPickerService.RequestCancel();
                e.Handled = true;
                return;
            }
            if (PhotoOverlay.Visibility == Visibility.Visible)
            {
                if (_infoOpen)
                {
                    // 先收起图片信息面板，下一次返回键才关闭灯箱。
                    CloseInfoPanel();
                }
                else
                {
                    ClosePhotoOverlay();
                }
                e.Handled = true;
                return;
            }
            if (PlayerOverlay.Visibility == Visibility.Visible)
            {
                if (_viewModel.IsQueuePanelOpen)
                {
                    // 先收起播放队列面板，下一次返回键才关闭播放页。
                    _viewModel.IsQueuePanelOpen = false;
                }
                else
                {
                    _videoIdleTimer?.Stop();
                    PlayerOverlay.Visibility = Visibility.Collapsed;
                    UpdateTitleBarAppearance();
                }
                e.Handled = true;
                return;
            }
            if (MenuOverlay.Visibility == Visibility.Visible)
            {
                CloseMenu();
                e.Handled = true;
            }
        }

        private void UpdateVideoSurfaceMode(MediaItem item)
        {
            bool isVideo = item != null && item.Kind == MediaKind.Video;

            if (_videoElement != null)
            {
                _videoElement.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
            }
            if (_legacyVideoElement != null)
            {
                _legacyVideoElement.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
            }
            AudioPanel.Visibility = isVideo ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>
        /// 视频播放 / 幻灯片放映期间保持屏幕常亮（抑制息屏和屏保），停止后释放。
        /// </summary>
        private void UpdateDisplayRequest()
        {
            // 播放页可见且正在播放（音频 / 视频）或幻灯片放映时保持屏幕常亮。
            bool keepOn = _slideRunning
                || (PlayerOverlay.Visibility == Visibility.Visible && _playback.IsPlaying);

            try
            {
                if (keepOn && !_displayActive)
                {
                    if (_displayRequest == null)
                    {
                        _displayRequest = new Windows.System.Display.DisplayRequest();
                    }
                    _displayRequest.RequestActive();
                    _displayActive = true;
                }
                else if (!keepOn && _displayActive)
                {
                    _displayRequest?.RequestRelease();
                    _displayActive = false;
                }
            }
            catch { }
        }

        private void OnPlayerRequested(object sender, MediaItem item)
        {
            bool isVideo = item != null && item.Kind == MediaKind.Video;
            HideOpeningSplash();

            // 拖入音频 / 视频时可能正停留在图片灯箱或歌词选择面板上，先收起这些覆盖层，
            // 确保播放界面显示在最上层。
            if (PhotoOverlay.Visibility == Visibility.Visible)
            {
                ClosePhotoOverlay();
            }
            if (LyricPickerOverlay.Visibility == Visibility.Visible)
            {
                LyricPickerService.RequestCancel();
            }

            VideoCodecWarning.Visibility = Visibility.Collapsed;
            _videoProbeTimer?.Stop();
            _videoProbeTimer = null;

            if (isVideo && !UwpCompat.HasMediaPlayerElement && _playback.VideoBackend == null)
            {
                // 极端兜底：MediaElement 也不可用时才交系统播放器。
                _externalVideoItem = item;
                _ = Launcher.LaunchFileAsync(item.File);
                return;
            }

            UpdateVideoSurfaceMode(item);
            PlayerOverlay.Visibility = Visibility.Visible;
            ApplyNowPlayingLayout();
            UpdateDisplayRequest();
            ApplyVideoStretch();
            UpdateTitleBarAppearance();

            if (isVideo)
            {
                ShowVideoBars();
                StartVideoDecodeProbe();
            }
            else
            {
                _videoIdleTimer?.Stop();
                VideoTopBar.Visibility = Visibility.Visible;
                VideoBottomBar.Visibility = Visibility.Visible;
            }
        }

        private async void StartVideoDecodeProbe()
        {
            // MediaElement 回退路径下 MediaPlayer 的画面不会显示，直接提示后端问题。
            string surface = _videoElement != null ? "MediaPlayerElement"
                : _legacyVideoElement != null ? "MediaElement(fallback)" : "none";
            DebugLog.Write("VIDEO", $"probe start surface={surface} forceBackend={_playback.ForceVideoBackend}");
            if (surface != "MediaPlayerElement")
            {
                VideoCodecWarningText.Text =
                    $"视频后端为 {surface}，无法在应用内渲染画面。\n" +
                    $"轨诊断：{_playback.LastVideoDiagnostics}";
                VideoCodecWarning.Visibility = Visibility.Visible;
                return;
            }

            if (!UwpCompat.HasMediaPlayerElement || _playback.Player?.PlaybackSession == null)
            {
                return;
            }

            string codecs = await _playback.GetVideoCodecSummaryAsync();
            DebugLog.Write("VIDEO", $"installed video decoders: {codecs}");

            _videoProbeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            int ticks = 0;
            _videoProbeTimer.Tick += (s, args) =>
            {
                ticks++;
                var session = _playback.Player?.PlaybackSession;
                if (session == null || _playback.CurrentItem?.Kind != MediaKind.Video
                    || PlayerOverlay.Visibility != Visibility.Visible)
                {
                    _videoProbeTimer?.Stop();
                    return;
                }

                if (session.NaturalVideoHeight > 0)
                {
                    VideoCodecWarning.Visibility = Visibility.Collapsed;
                    _videoProbeTimer?.Stop();
                    return;
                }

                if (session.PlaybackState != MediaPlaybackState.Playing && ticks < 6)
                {
                    return;
                }

                string subtype = "未识别";
                string decoder = "未知";
                try
                {
                    var item = _playback.Player.Source as Windows.Media.Playback.MediaPlaybackItem;
                    if (item != null && item.VideoTracks.Count > 0)
                    {
                        var track = item.VideoTracks[0];
                        subtype = track.GetEncodingProperties().Subtype;
                        decoder = track.SupportInfo.DecoderStatus.ToString();
                    }
                }
                catch { }

                VideoCodecWarningText.Text =
                    $"检测到音频轨，但视频轨没有输出画面（编码：{subtype}，解码器状态：{decoder}）。\n" +
                    $"轨诊断：{_playback.LastVideoDiagnostics}\n" +
                    $"系统视频解码器：{codecs}\n" +
                    "HDR / H.265（HEVC Main10）需要系统安装对应编解码器。请安装「HEVC 视频扩展」，或改用系统播放器打开。";
                VideoCodecWarning.Visibility = Visibility.Visible;
                DebugLog.Write("VIDEO", $"video decode probe: audio-only, subtype={subtype}, decoder={decoder}, state={session.PlaybackState}");
                _videoProbeTimer?.Stop();
            };
            _videoProbeTimer.Start();
        }

        private void OpenVideoExternally_Click(object sender, RoutedEventArgs e)
        {
            var item = _playback.CurrentItem ?? _externalVideoItem;
            if (item?.File != null)
            {
                _ = Launcher.LaunchFileAsync(item.File);
            }
        }

        private void CloseVideoWarning_Click(object sender, RoutedEventArgs e)
        {
            VideoCodecWarning.Visibility = Visibility.Collapsed;
        }

        private void ShowVideoBars()
        {
            VideoTopBar.Visibility = Visibility.Visible;
            VideoBottomBar.Visibility = Visibility.Visible;

            if (_videoIdleTimer == null)
            {
                _videoIdleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                _videoIdleTimer.Tick += (s, e) =>
                {
                    if (PlayerOverlay.Visibility == Visibility.Visible &&
                        _playback.CurrentItem?.Kind == MediaKind.Video)
                    {
                        VideoTopBar.Visibility = Visibility.Collapsed;
                        VideoBottomBar.Visibility = Visibility.Collapsed;
                    }
                    _videoIdleTimer?.Stop();
                };
            }
            _videoIdleTimer.Stop();
            _videoIdleTimer.Start();
        }

        private void PlayerOverlay_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_playback.CurrentItem?.Kind == MediaKind.Video)
            {
                ShowVideoBars();
            }
        }

        private void OpenPlayer_Click(object sender, RoutedEventArgs e)
        {
            // 点击迷你播放器的封面直接展开播放页面。
            OnPlayerRequested(this, _playback.CurrentItem);
        }

        private void Fullscreen_Click(object sender, RoutedEventArgs e)
        {
            if (!UwpCompat.SupportsWindowFullscreen)
            {
                return;
            }

            try
            {
                var view = ApplicationView.GetForCurrentView();
                if (view.IsFullScreenMode)
                {
                    view.ExitFullScreenMode();
                }
                else
                {
                    view.TryEnterFullScreenMode();
                }
                UpdateTitleBarAppearance();
                ImmersiveTitleBar.Apply(AppTitleBar, TitleBarRow);
            }
            catch { }
        }

        private void VolumeUp_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.Volume = Math.Min(100, _viewModel.Volume + 10);
        }

        private void VolumeDown_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.Volume = Math.Max(0, _viewModel.Volume - 10);
        }

        private void Mute_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.Volume = 0;
        }

        private void ClosePlayer_Click(object sender, RoutedEventArgs e)
        {
            _videoIdleTimer?.Stop();
            PlayerOverlay.Visibility = Visibility.Collapsed;
            UpdateTitleBarAppearance();
            UpdateDisplayRequest();
        }

        private bool _syncingSelectionMode;

        private static void ApplySelectionMode(ListViewBase list, bool multi)
        {
            var mode = multi ? ListViewSelectionMode.Multiple : ListViewSelectionMode.None;
            if (list.SelectionMode == mode) return;
            if (!multi && list.SelectedItems.Count > 0)
            {
                try { list.SelectedItems.Clear(); } catch { }
            }
            list.SelectionMode = mode;
            list.IsItemClickEnabled = !multi;
        }

        /// <summary>让列表控件的选择模式始终跟随 ViewModel，切换页面时一并收起选择框。</summary>
        private void SyncMultiSelectControls()
        {
            if (_syncingSelectionMode) return;
            _syncingSelectionMode = true;
            try
            {
                ApplySelectionMode(SongList, _viewModel.IsMultiSelect);
                ApplySelectionMode(GenericGrid, _viewModel.IsMultiSelect);
                ApplySelectionMode(QueueList, _viewModel.IsQueueMultiSelect);
                ApplySelectionMode(PlaylistGrid, _viewModel.IsPlaylistMultiSelect);
            }
            finally
            {
                _syncingSelectionMode = false;
            }
        }

        private void ViewModel_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.IsMultiSelect)
                || e.PropertyName == nameof(MainViewModel.IsQueueMultiSelect)
                || e.PropertyName == nameof(MainViewModel.IsPlaylistMultiSelect))
            {
                SyncMultiSelectControls();
            }
            if (e.PropertyName == nameof(MainViewModel.VideoStretchMode))
            {
                ApplyVideoStretch();
            }
            if (e.PropertyName == nameof(MainViewModel.CanSortByDuration)
                || e.PropertyName == nameof(MainViewModel.CanSortByAlbum)
                || e.PropertyName == nameof(MainViewModel.CanSortByFavoriteDate)
                || e.PropertyName == nameof(MainViewModel.DateSortLabel))
            {
                ApplySortMenuVisibility();
            }
            if (e.PropertyName == nameof(MainViewModel.Lyrics)
                || e.PropertyName == nameof(MainViewModel.HasLyrics))
            {
                // 切换歌曲 / 重新加载歌词后，只有当前可见的歌词列表需要重新挂数据源。
                SyncActiveLyricListSource();
                UpdateLyricHighlight();
            }
            if (e.PropertyName == "CurrentLyricText")
            {
                UpdateLyricHighlight();
            }
            else if (e.PropertyName == nameof(MainViewModel.IsPlayerVisible))
            {
                UpdateTitleBarAppearance();
            }
            if (e.PropertyName == nameof(MainViewModel.IsHomeVisible) && _viewModel.IsHomeVisible)
            {
                // 切回主页时 HomeScrollViewer 才重新参与布局，布局完成后再按实际宽度校正一次，
                // 避免旋屏 / 调整窗口发生在其他页面时主页宽度停留在旧值。
                _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low,
                    () => UpdateHomeLayoutFromViewport());
            }
            // 逐字点亮由 LyricWord.IsSung 通过绑定驱动，不在此处操作 Inlines。
        }

        private void ApplyVideoStretch()
        {
            try
            {
                var stretch = (Windows.UI.Xaml.Media.Stretch)Enum.Parse(
                    typeof(Windows.UI.Xaml.Media.Stretch), _viewModel.VideoStretchMode);
                if (_videoElement != null)
                {
                    _videoElement.GetType().GetProperty("Stretch")?.SetValue(_videoElement, stretch);
                }
                if (_legacyVideoElement != null)
                {
                    _legacyVideoElement.Stretch = stretch;
                }
            }
            catch { }
        }

        private void CoreWindow_Activated(CoreWindow sender, WindowActivatedEventArgs args)
        {
            bool active = args.WindowActivationState != CoreWindowActivationState.Deactivated;
            _isWindowActive = active;
            UpdateTitleBarAppearance();
        }

        /// <summary>
        /// 播放 / 图片全屏时标题栏变黑，平时恢复普通底色；
        /// 窗口失焦时标题文字转灰，获得焦点时恢复黑 / 白。
        /// </summary>
        private void UpdateTitleBarAppearance()
        {
            try
            {
                bool immersive = PlayerOverlay.Visibility == Visibility.Visible
                    || PhotoOverlay.Visibility == Visibility.Visible
                    || LyricPickerOverlay.Visibility == Visibility.Visible;

                // 先设文字颜色：即使背景取色失败也不会让标题停在初始灰色。
                // 黑底或深色主题下用白字，浅色主题下用黑字；失焦一律灰。
                Windows.UI.Color activeColor = (immersive || ThemeService.IsDarkMode)
                    ? Windows.UI.Colors.White
                    : Windows.UI.Colors.Black;
                AppTitleText.Foreground = new SolidColorBrush(_isWindowActive
                    ? activeColor
                    : Windows.UI.Colors.Gray);

                Brush normalBrush = Application.Current.Resources.TryGetValue("SurfaceBrush", out object value)
                    ? value as Brush
                    : new SolidColorBrush(Windows.UI.Colors.Transparent);
                AppTitleBar.Background = immersive
                    ? new SolidColorBrush(Windows.UI.Colors.Black)
                    : normalBrush;

                // 只在真正的窗口全屏模式（播放页/灯箱的放大按钮）隐藏自绘标题栏；
                // 普通的播放覆盖层不是全屏，标题栏必须保留。
                ImmersiveTitleBar.Apply(AppTitleBar, TitleBarRow);
                _ = MobileStatusBar.ApplyAsync(immersive);
            }
            catch { }
        }

        private void OnWindowSizeChanged(object sender, Windows.UI.Core.WindowSizeChangedEventArgs e)
        {
            // 事件参数里的 e.Size 就是本次新窗口尺寸；Windows 10 Mobile 旋屏时
            // Window.Current.Bounds 可能尚未同步，优先使用 e.Size 计算导航栏与主页布局。
            double windowWidth = e.Size.Width > 0 ? e.Size.Width : Window.Current.Bounds.Width;
            _viewModel.IsCompact = windowWidth < 641;
            ApplyNavRailLayout(windowWidth);
            ApplyMiniPlayerLayout();
            ApplyNowPlayingLayout();
            ApplyPhotoInfoLayout();
        }

        private const double CompactTopBarHeight = 44;
        private const double CompactBottomBarHeight = 92;
        private const double CompactAudioTopMargin = 48;
        private const double CompactAudioBottomMargin = 96;
        private bool _isCompactLandscape;

        /// <summary>
        /// 手机横屏 / 矮窗口判定：宽大于高且高度不足 520 DIP。此时竖屏的「小封面头部 + 歌词」
        /// 与宽屏的「大封面 + 歌词」都会把歌词压到只剩一两行，需要切到专用的紧凑横屏布局。
        /// </summary>
        private static bool IsCompactLandscapeSize(double width, double height) =>
            width > height && height < 520;

        private double GetPlayerOverlayHeight()
        {
            double titleHeight = 0;
            try
            {
                if (TitleBarRow != null && TitleBarRow.Height.IsAbsolute)
                {
                    titleHeight = TitleBarRow.Height.Value;
                }
            }
            catch { }
            return Math.Max(0, Window.Current.Bounds.Height - titleHeight);
        }

        /// <summary>
        /// 正在播放页底部控制行：传输按钮在 XAML 中独立水平居中，这里只决定右侧控制组
        /// 哪些按钮直接显示、哪些收进「更多」浮出菜单，保证任何宽度下都不会与传输按钮重叠。
        /// </summary>
        private void ApplyNowPlayingControlsLayout()
        {
            try
            {
                double windowWidth = Window.Current.Bounds.Width;
                bool inlineRate = windowWidth >= 780;
                bool inlineVolume = windowWidth >= 420;
                bool inlineFullscreen = UwpCompat.SupportsWindowFullscreen && inlineRate;
                bool showMore = !inlineRate;

                NowPlayingRateButton.Visibility = inlineRate ? Visibility.Visible : Visibility.Collapsed;
                NowPlayingVolumeButton.Visibility = inlineVolume ? Visibility.Visible : Visibility.Collapsed;
                NowPlayingFullscreenButton.Visibility = inlineFullscreen ? Visibility.Visible : Visibility.Collapsed;
                NowPlayingMoreButton.Visibility = showMore ? Visibility.Visible : Visibility.Collapsed;
                // 音量图标按钮已内联显示时，「更多」菜单里的音量滑杆是重复入口，按宽度二选一。
                bool showMoreVolume = !inlineVolume;
                if (MoreVolumeHeader != null)
                {
                    MoreVolumeHeader.Visibility = showMoreVolume ? Visibility.Visible : Visibility.Collapsed;
                }
                if (MoreVolumeSlider != null)
                {
                    MoreVolumeSlider.Visibility = showMoreVolume ? Visibility.Visible : Visibility.Collapsed;
                }
                if (MoreFullscreenButton != null)
                {
                    MoreFullscreenButton.Visibility = UwpCompat.SupportsWindowFullscreen
                        ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            catch { }
        }

        /// <summary>
        /// 正在播放浮层的统一响应式布局：
        /// 竖屏窄窗保持「小封面头部 + 歌词」，宽屏保持「大封面 + 歌词」，
        /// 手机横屏 / 矮窗口切到「左侧紧凑封面信息 + 右侧整高歌词」，并同步压缩顶栏、底栏、
        /// 队列面板与字幕边距，保证歌词、队列、选词与视频控制都有足够可用空间。
        /// </summary>
        private void ApplyNowPlayingLayout()
        {
            try
            {
                double windowWidth = Window.Current.Bounds.Width;
                double windowHeight = Window.Current.Bounds.Height;
                bool compactLandscape = IsCompactLandscapeSize(windowWidth, windowHeight);
                _isCompactLandscape = compactLandscape;
                double overlayHeight = GetPlayerOverlayHeight();

                ApplyNowPlayingControlsLayout();

                if (compactLandscape)
                {
                    VideoTopBar.Height = CompactTopBarHeight;
                    VideoBottomBar.Padding = new Thickness(12, 4, 12, 6);
                    ProgressRow.Margin = new Thickness(0, 6, 0, 0);
                    SubtitleLayer.Margin = new Thickness(0, 0, 0, CompactBottomBarHeight + 4);
                    AudioPanel.Margin = new Thickness(12, CompactAudioTopMargin, 12, CompactAudioBottomMargin);
                    // 横屏高度非常有限：队列面板改为接近整高的右侧浮层，
                    // 不再夹在顶栏与底栏之间导致列表只剩一行。
                    QueuePanel.Margin = new Thickness(0, 8, 8, 8);
                    QueuePanel.Width = windowWidth < 420 ? 280 : 340;
                    QueueHeaderRow.Height = new GridLength(42);

                    SetActiveLyricLayout(LandscapeLyricLayout);

                    double available = Math.Max(72, overlayHeight - CompactAudioTopMargin - CompactAudioBottomMargin);
                    double cover = Math.Max(64, Math.Min(120, available - 56));
                    LandscapeCover.Width = cover;
                    LandscapeCover.Height = cover;
                    // 左侧信息列宽度跟随封面收缩，歌名 / 副标题按封面宽度截断，避免长标题挤占歌词区。
                    LandscapeArtPanel.Width = cover;
                    LandscapeArtPanel.Visibility = windowWidth >= 460 && available >= 108
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                }
                else
                {
                    bool tiny = windowWidth < 420;
                    bool narrow = windowWidth < 641;
                    VideoTopBar.Height = 64;
                    VideoBottomBar.Padding = narrow
                        ? new Thickness(12, 10, 12, 10)
                        : new Thickness(24, 16, 24, 16);
                    ProgressRow.Margin = new Thickness(0, 10, 0, 0);
                    SubtitleLayer.Margin = new Thickness(0, 0, 0, 150);
                    AudioPanel.Margin = tiny
                        ? new Thickness(12, 64, 12, 140)
                        : narrow
                            ? new Thickness(16, 64, 16, 140)
                            : new Thickness(16, 72, 16, 150);
                    QueuePanel.Margin = new Thickness(0, 64, 0, 118);
                    QueuePanel.Width = tiny ? 280 : 340;
                    QueueHeaderRow.Height = new GridLength(48);

                    SetActiveLyricLayout(narrow ? NarrowLyricLayout : WideLyricLayout);
                    UpdateNowPlayingArtScale();
                }

                SyncActiveLyricListSource();
                UpdateLyricHighlight();
            }
            catch { }
        }

        private void SetActiveLyricLayout(FrameworkElement active)
        {
            if (WideLyricLayout != null)
            {
                WideLyricLayout.Visibility = ReferenceEquals(active, WideLyricLayout)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            if (NarrowLyricLayout != null)
            {
                NarrowLyricLayout.Visibility = ReferenceEquals(active, NarrowLyricLayout)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            if (LandscapeLyricLayout != null)
            {
                LandscapeLyricLayout.Visibility = ReferenceEquals(active, LandscapeLyricLayout)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        /// <summary>
        /// 三个歌词布局共用同一份歌词数据，但只有当前可见的列表挂 ItemsSource：
        /// 隐藏列表不生成容器，避免旋转 / 缩放时同时创建多份歌词项，也避免复用旧容器造成高度错乱。
        /// </summary>
        private void SyncActiveLyricListSource()
        {
            try
            {
                var active = ActiveLyricList;
                var lyrics = _viewModel.Lyrics;
                SyncLyricListSource(WideLyricList, ReferenceEquals(WideLyricList, active) ? lyrics : null);
                SyncLyricListSource(NarrowLyricList, ReferenceEquals(NarrowLyricList, active) ? lyrics : null);
                SyncLyricListSource(LandscapeLyricList, ReferenceEquals(LandscapeLyricList, active) ? lyrics : null);
            }
            catch { }
        }

        private static void SyncLyricListSource(ListView list, object source)
        {
            if (list == null) return;
            if (!ReferenceEquals(list.ItemsSource, source))
            {
                list.ItemsSource = source;
            }
        }

        /// <summary>
        /// 按设置决定左侧导航栏显示 / 收起；收起时在内容区标题旁补一个汉堡按钮，
        /// 用来打开带文字的完整导航面板。
        /// </summary>
        private void ApplyNavRailLayout(double? windowWidthOverride = null)
        {
            try
            {
                double windowWidth = windowWidthOverride.HasValue && windowWidthOverride.Value > 0
                    ? windowWidthOverride.Value
                    : Window.Current.Bounds.Width;
                bool collapsed = NavRailSettings.IsCollapsed(
                    NavRailSettings.Mode, windowWidth, UwpCompat.IsMobile);
                double railWidth = collapsed ? 0 : 72;

                RailColumn.Width = new GridLength(railWidth);
                NavRail.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
                HeaderMenuButton.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
                _viewModel.UpdateHomeLayoutWidth(windowWidth, railWidth);
                // 非主页卡片网格（专辑 / 歌手 / 媒体 / 播放列表）按可用宽度与紧凑模式同步列宽。
                LibraryCardSettings.UpdateLayoutWidth(windowWidth, railWidth);
                // 主页已测量时以 HomeScrollViewer 的实际宽度为准，覆盖上面的窗口宽度估算。
                UpdateHomeLayoutFromViewport();

                if (collapsed && MenuOverlay.Visibility == Visibility.Visible)
                {
                    CloseMenu();
                }
            }
            catch { }
        }

        private void OnHomeScrollViewerPaddingChanged(DependencyObject sender, DependencyProperty dp)
        {
            UpdateHomeLayoutFromViewport();
        }

        private void HomeScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateHomeLayoutFromViewport(e.NewSize.Width);
        }

        /// <summary>
        /// 与 VisualState 中 HomeScrollViewer.Padding 的左右合计保持一致：
        /// Tiny 12+12、Narrow 16+16、Medium / Wide 28+28。
        /// </summary>
        private static double HomeHorizontalPaddingForWidth(double width)
        {
            if (width < 420) return 24;
            if (width < 641) return 32;
            return 56;
        }

        /// <summary>
        /// 按主页滚动区的实际宽度与水平内边距重算主页内容 / 卡片宽度。
        /// Windows 10 Mobile 横屏旋转时 Window.Current.Bounds 可能滞后于实际布局，
        /// 而 ScrollViewer 的 SizeChanged 与实际宽度始终来自已完成的布局，
        /// 因此用它计算可保证卡片在任何旋屏 / 视觉状态切换后都不会超出可视区域。
        /// </summary>
        private void UpdateHomeLayoutFromViewport(double? viewportWidthOverride = null)
        {
            try
            {
                if (HomeScrollViewer == null)
                {
                    return;
                }
                double viewportWidth = viewportWidthOverride ?? HomeScrollViewer.ActualWidth;
                if (viewportWidth <= 0 || double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth))
                {
                    return;
                }
                Thickness padding = HomeScrollViewer.Padding;
                double actualPadding = (double.IsNaN(padding.Left) ? 0 : Math.Max(0, padding.Left))
                    + (double.IsNaN(padding.Right) ? 0 : Math.Max(0, padding.Right));
                // 视觉状态切换瞬间 Padding 可能尚未落到 ScrollViewer 上，取两者较大值更稳妥。
                double horizontalPadding = Math.Max(actualPadding, HomeHorizontalPaddingForWidth(viewportWidth));
                _viewModel.UpdateHomeLayoutForViewport(viewportWidth, horizontalPadding);
            }
            catch { }
        }

        /// <summary>
        /// 迷你播放条在窄屏按设置二选一：保留曲名与艺人，或隐藏曲名直接显示音量滑杆。
        /// 宽屏空间充足时曲名与音量同时显示。
        /// </summary>
        private void ApplyMiniPlayerLayout()
        {
            try
            {
                double windowWidth = Window.Current.Bounds.Width;
                bool wide = windowWidth >= 1024;
                bool preferVolume = MiniPlayerSettings.PreferVolume(
                    MiniPlayerSettings.Mode, windowWidth);
                bool showTitle = wide || !preferVolume;
                bool showVolume = wide || preferVolume;

                PlayerTitlePanel.Visibility = showTitle ? Visibility.Visible : Visibility.Collapsed;
                VolumePanel.Visibility = showVolume ? Visibility.Visible : Visibility.Collapsed;

                // 只显示音量时把播放顺序按钮收进「更多」菜单，给滑杆留出空间。
                ModeButtonHost.Visibility = showVolume && !showTitle
                    ? Visibility.Collapsed
                    : Visibility.Visible;

                bool compact = windowWidth < 641;
                VolumeValueText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                VolumeSlider.Width = compact ? (windowWidth < 420 ? 64 : 80) : 120;
                VolumeSlider.Margin = compact ? new Thickness(8, 0, 0, 0) : new Thickness(12, 0, 0, 0);

                MoreButton.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
                PlayerOverflowButton.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
                // 播放条上已显示音量滑杆时，菜单里的「音量 ±10%」是重复调节器，一并隐藏（保留静音）。
                bool showOverflowVolumeItems = !showVolume;
                if (OverflowVolumeSeparator != null)
                {
                    OverflowVolumeSeparator.Visibility = showOverflowVolumeItems
                        ? Visibility.Visible : Visibility.Collapsed;
                }
                if (OverflowVolumeUpItem != null)
                {
                    OverflowVolumeUpItem.Visibility = showOverflowVolumeItems
                        ? Visibility.Visible : Visibility.Collapsed;
                }
                if (OverflowVolumeDownItem != null)
                {
                    OverflowVolumeDownItem.Visibility = showOverflowVolumeItems
                        ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            catch { }
        }

        /// <summary>
        /// 窗口高度不足时按可用空间缩小正在播放页的封面 + 文案块，
        /// 避免 280px 固定封面遮挡歌名、乐队与副标题。
        /// </summary>
        private void UpdateNowPlayingArtScale()
        {
            if (NowPlayingArtViewbox == null)
            {
                return;
            }

            try
            {
                // AudioPanel 可用高度 = 播放层高度 - 上边距(72) - 底部控制区(150)，再留 24px 呼吸空间。
                double available = GetPlayerOverlayHeight() - 72 - 150 - 24;
                NowPlayingArtViewbox.MaxHeight = Math.Max(200, available);
            }
            catch { }
        }

        private ListView ActiveLyricList
        {
            get
            {
                if (WideLyricList == null) return null;
                if (_isCompactLandscape) return LandscapeLyricList;
                return Window.Current.Bounds.Width < 641 ? NarrowLyricList : WideLyricList;
            }
        }

        private static ScrollViewer FindScrollViewer(DependencyObject root)
        {
            if (root == null) return null;
            if (root is ScrollViewer viewer && viewer.ScrollableHeight > 0) return viewer;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>把指定行滚到列表垂直中间位置。</summary>
        private static void ScrollToIndexCentered(ListView list, int index)
        {
            try
            {
                if (list == null || index < 0 || index >= list.Items.Count) return;
                var item = list.Items[index];
                var container = list.ContainerFromIndex(index) as ListViewItem;
                if (container == null)
                {
                    // 列表刚切换布局 / 刚绑定数据时容器可能还没生成：先滚过去并强制布局，再取容器。
                    list.ScrollIntoView(item, ScrollIntoViewAlignment.Default);
                    list.UpdateLayout();
                    container = list.ContainerFromIndex(index) as ListViewItem;
                    if (container == null) return;
                }

                var viewer = FindScrollViewer(list);
                if (viewer == null)
                {
                    list.ScrollIntoView(item);
                    return;
                }

                var point = container.TransformToVisual(viewer)
                    .TransformPoint(new Windows.Foundation.Point(0, 0));
                double itemTop = point.Y + viewer.VerticalOffset;
                double target = itemTop - (viewer.ViewportHeight - container.ActualHeight) / 2;
                viewer.ChangeView(null, Math.Max(0, target), null, false);
            }
            catch { }
        }

        private void UpdateLyricHighlight()
        {
            try
            {
                var list = ActiveLyricList;
                if (list == null) return;

                // 当前行的字号/字重/颜色由 LyricLine.IsCurrent 通过绑定驱动。
                int index = _viewModel.LyricIndex;
                if (index >= 0 && index < list.Items.Count)
                {
                    ScrollToIndexCentered(list, index);
                }

            }
            catch { }
        }

        private void LyricLine_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is LyricLine line)
            {
                _viewModel.SeekToLyricCommand.Execute(line);
            }
        }

        private void HomeNav_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.Tag is string tag && Enum.TryParse(tag, out NavTarget target))
            {
                _viewModel.Select(target);
            }
        }

        private void HomeMedia_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is MediaItem item)
            {
                // 最近播放区的点击走独立的队列范围开关，其余区按媒体库规则。
                bool fromRecent = ReferenceEquals(sender, HomeRecentList);
                _ = _viewModel.OpenItemAsync(item, fromRecent);
            }
        }

        private void RootGrid_DragOver(object sender, Windows.UI.Xaml.DragEventArgs e)
        {
            try
            {
                bool hasStorageItems = e.DataView != null && e.DataView.Contains(
                    Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems);
                bool allowsCopy = (e.AllowedOperations
                    & Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy) != 0;
                if (!hasStorageItems || !allowsCopy)
                {
                    e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
                    e.Handled = true;
                    return;
                }

                e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
                e.DragUIOverride.IsCaptionVisible = true;
                e.DragUIOverride.Caption = _isProcessingExternalItems
                    ? "正在处理上一批拖入的文件…"
                    : DragDropSettings.ImportToLibrary
                        ? "打开支持的媒体并加入媒体库"
                        : "打开支持的媒体（不加入媒体库）";
                e.Handled = true;
            }
            catch { }
        }

        private async void RootGrid_Drop(object sender, Windows.UI.Xaml.DragEventArgs e)
        {
            e.Handled = true;
            if (_isProcessingExternalItems)
            {
                ShowDropNotice("正在处理上一批拖入的文件，请稍候。", 4);
                return;
            }
            if (e.DataView == null ||
                !e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                return;
            }

            // 在等待 GetStorageItemsAsync 之前就占用处理状态，防止连续两次 Drop 并发进入。
            _isProcessingExternalItems = true;
            try
            {
                var items = await e.DataView.GetStorageItemsAsync();
                if (items == null || items.Count == 0)
                {
                    return;
                }
                await ProcessExternalItemsAsync(items, DragDropSettings.ImportToLibrary, source: "DROP");
            }
            catch (Exception ex)
            {
                DebugLog.Write("DROP", "drop handling failed: " + ex.Message);
                ShowDropNotice("处理拖入文件失败：" + ex.Message, 15);
            }
            finally
            {
                _isProcessingExternalItems = false;
                TryStartPendingFileActivation();
            }
        }

        private void Metadata_Click(object sender, RoutedEventArgs e)
        {
            var item = _viewModel.CurrentTrack;
            if (item != null)
            {
                App.ReturnToPlayer = PlayerOverlay.Visibility == Visibility.Visible;
                Frame.Navigate(typeof(MetadataPage), item);
            }
        }

        private static MediaItem ContextItem(object sender) =>
            (sender as FrameworkElement)?.DataContext as MediaItem;

        private async void SetWallpaper_Click(object sender, RoutedEventArgs e)
        {
            var item = ContextItem(sender);
            if (item?.File == null) return;
            try
            {
                bool ok = await Windows.System.UserProfile.UserProfilePersonalizationSettings.Current
                    .TrySetWallpaperImageAsync(item.File);
                _viewModel.SetStatus(ok ? $"已设为壁纸：{item.Title}" : "系统拒绝设置壁纸");
            }
            catch (Exception ex)
            {
                _viewModel.SetStatus("设置壁纸失败：" + ex.Message);
            }
        }

        private void ContextPlay_Click(object sender, RoutedEventArgs e)
        {
            var item = ContextItem(sender);
            if (item != null) _ = _viewModel.OpenItemAsync(item);
        }

        private void ContextQueue_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.AddToQueue(ContextItem(sender));
        }

        private void ContextEditPhoto_Click(object sender, RoutedEventArgs e)
        {
            var item = ContextItem(sender);
            if (item == null) return;
            App.PhotoToRestore = item;
            App.EditReturnToViewer = false;
            Frame.Navigate(typeof(EditPage), item);
        }

        private async void ContextTile_Click(object sender, RoutedEventArgs e)
        {
            var item = ContextItem(sender);
            if (item == null) return;
            await _viewModel.SetPhotoTileAsync(new[] { item });
        }

        private void ContextFavorite_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.ToggleFavorite(ContextItem(sender));
        }

        private void ContextRemove_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.RemoveFromLibrary(ContextItem(sender));
        }

        private void EditMetadata_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is MediaItem item
                && item.Kind == MediaKind.Audio)
            {
                App.ReturnToPlayer = false;
                Frame.Navigate(typeof(MetadataPage), item);
            }
        }

        private void OnDataRequested(
            Windows.ApplicationModel.DataTransfer.DataTransferManager sender,
            Windows.ApplicationModel.DataTransfer.DataRequestedEventArgs args)
        {
            var item = _viewModel.CurrentTrack;
            if (item?.File == null) return;
            args.Request.Data.Properties.Title = item.Title;
            args.Request.Data.Properties.Description = item.Subtitle;
            args.Request.Data.SetStorageItems(new[] { item.File });
        }

        private async void PictureInPicture_Click(object sender, RoutedEventArgs e)
        {
            if (!UwpCompat.SupportsPictureInPicture) return;
            try
            {
                var view = ApplicationView.GetForCurrentView();
                if (view.ViewMode == ApplicationViewMode.CompactOverlay)
                {
                    await view.TryEnterViewModeAsync(ApplicationViewMode.Default);
                }
                else
                {
                    var preferences = ViewModePreferences.CreateDefault(ApplicationViewMode.CompactOverlay);
                    preferences.CustomSize = new Windows.Foundation.Size(360, 240);
                    await view.TryEnterViewModeAsync(ApplicationViewMode.CompactOverlay, preferences);
                }
                // 不改动 ExtendViewIntoTitleBar / SetTitleBar：那是视图级设置，
                // 恢复失败会连带把普通窗口的标题栏也去掉。系统关闭按钮留在标题栏里，
                // 与我们的控制栏不重叠。
            }
            catch { }
        }

        private void Subtitle_Click(object sender, RoutedEventArgs e)
        {
            var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };

            var clear = new MenuFlyoutItem { Text = "关闭字幕" };
            clear.Click += (s, args) => _viewModel.ClearSubtitleCommand.Execute(null);
            menu.Items.Add(clear);

            var tracks = _playback.GetEmbeddedSubtitleTracks();
            if (tracks.Count > 0)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                for (int i = 0; i < tracks.Count; i++)
                {
                    var item = new MenuFlyoutItem { Text = "[内嵌] " + tracks[i].Item2 };
                    int index = i;
                    item.Click += (s, args) => _viewModel.SelectEmbeddedSubtitleCommand.Execute(index);
                    menu.Items.Add(item);
                }
            }

            menu.Items.Add(new MenuFlyoutSeparator());
            var load = new MenuFlyoutItem { Text = "加载外部字幕..." };
            load.Click += async (s, args) =>
            {
                try
                {
                    var picker = new Windows.Storage.Pickers.FileOpenPicker
                    {
                        SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.VideosLibrary
                    };
                    foreach (string ext in new[] { ".srt", ".vtt", ".ass", ".ssa" })
                        picker.FileTypeFilter.Add(ext);

                    var file = await picker.PickSingleFileAsync();
                    if (file != null)
                    {
                        _playback.ClearEmbeddedSubtitles();
                        await _viewModel.LoadSubtitleAsync(file);
                    }
                }
                catch { }
            };
            menu.Items.Add(load);

            // 外挂字幕时间偏移（平台内嵌轨不支持，提示文本说明）。
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(new MenuFlyoutItem { Text = _viewModel.SubtitleOffsetText, IsEnabled = false });
            var minus = new MenuFlyoutItem { Text = "字幕延后 0.5 秒" };
            minus.Click += (s, args) => _viewModel.AdjustSubtitleOffsetCommand.Execute(-500);
            var plus = new MenuFlyoutItem { Text = "字幕提前 0.5 秒" };
            plus.Click += (s, args) => _viewModel.AdjustSubtitleOffsetCommand.Execute(500);
            var reset = new MenuFlyoutItem { Text = "重置字幕同步" };
            reset.Click += (s, args) => _viewModel.ResetSubtitleOffsetCommand.Execute(null);
            menu.Items.Add(minus);
            menu.Items.Add(plus);
            menu.Items.Add(reset);

            // 视频画面模式
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(new MenuFlyoutItem { Text = "画面模式", IsEnabled = false });
            foreach (var mode in new[]
            {
                new Tuple<string, string>("适应（黑边）", "Uniform"),
                new Tuple<string, string>("填充（裁切）", "UniformToFill"),
                new Tuple<string, string>("拉伸", "Fill"),
                new Tuple<string, string>("原始尺寸", "None")
            })
            {
                var item = new MenuFlyoutItem { Text = mode.Item1 };
                string value = mode.Item2;
                item.Click += (s, args) => _viewModel.SetVideoStretchCommand.Execute(value);
                menu.Items.Add(item);
            }

            if (sender is Button button)
            {
                menu.ShowAt(button);
            }
        }

        #endregion

        #region 图片灯箱

        private void OnPhotoRequested(object sender, MediaItem item)
        {
            HideOpeningSplash();
            _photoItems = _viewModel.CurrentItems.Where(i => i.Kind == MediaKind.Photo).ToList();
            _photoIndex = _photoItems.IndexOf(item);
            if (_photoIndex < 0)
            {
                // 主页 / 统计视图会清空 CurrentItems：点「最近添加」等卡片的图片时
                // 用同一文件夹下的图片组成灯箱集合，而不是只显示这一张。
                _photoItems = _viewModel.GetSameFolderPhotos(item);
                _photoIndex = _photoItems.IndexOf(item);
                if (_photoIndex < 0)
                {
                    // 文件关联打开且不在媒体库的图片，单独组成可翻页列表。
                    _photoItems = new List<MediaItem> { item };
                    _photoIndex = 0;
                }
            }
            ShowPhotoOverlay();
        }

        private void OnPhotoCollectionRequested(
            object sender, IReadOnlyList<MediaItem> items, MediaItem startItem)
        {
            HideOpeningSplash();
            if (items == null || items.Count == 0) return;
            _photoItems = items.Where(i => i != null && i.Kind == MediaKind.Photo).ToList();
            if (_photoItems.Count == 0) return;
            _photoIndex = _photoItems.IndexOf(startItem);
            if (_photoIndex < 0) _photoIndex = 0;
            ShowPhotoOverlay();
        }

        /// <summary>当前灯箱项（索引越界时取最后一项）。</summary>
        private MediaItem CurrentLightboxItem()
        {
            if (_photoItems.Count == 0)
            {
                return null;
            }
            int index = Math.Min(Math.Max(_photoIndex, 0), _photoItems.Count - 1);
            return _photoItems[index];
        }

        private void ApplySiblingCollection(MediaItem item, List<MediaItem> siblings)
        {
            if (siblings == null)
            {
                ShowExternalNotice("系统未授权访问该文件夹。", 6);
                return;
            }
            if (siblings.Count <= 1)
            {
                ShowExternalNotice("该文件夹没有其他图片。", 4);
                return;
            }
            OnPhotoCollectionRequested(this, siblings, item);
            ShowExternalNotice($"已加载同文件夹的 {siblings.Count} 张图片。", 4);
        }

        /// <summary>
        /// 「加载同文件夹图片」：先静默枚举（图片库内 / 已授权文件夹可行）；
        /// 被沙箱拒绝时弹出文件夹选择器让用户授权一次（记住访问权限，之后不再需要）。
        /// 不支持的设备（如 Xbox）上选择器会抛异常，给出提示后保持现状。
        /// </summary>
        private async void LoadFolderPhotos_Click(object sender, RoutedEventArgs e)
        {
            var item = CurrentLightboxItem();
            if (item?.File == null)
            {
                return;
            }

            var siblings = await _viewModel.GetSiblingPhotosAsync(item);
            if (siblings != null)
            {
                // 枚举成功（可能为空 = 文件夹里没有其他图片）。
                ApplySiblingCollection(item, siblings);
                return;
            }

            var folder = await PickPhotoFolderAsync();
            if (folder == null)
            {
                return;
            }

            // 记住访问权限：之后的媒体库刷新会包含该文件夹，同文件夹浏览不再需要重新授权。
            _viewModel.RememberFolder(folder);
            siblings = await _viewModel.GetPhotosInFolderAsync(folder, item);
            if (siblings == null)
            {
                ShowExternalNotice("无法读取该文件夹。", 6);
                return;
            }
            ApplySiblingCollection(item, siblings);
        }

        private async System.Threading.Tasks.Task<StorageFolder> PickPhotoFolderAsync()
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FolderPicker
                {
                    ViewMode = Windows.Storage.Pickers.PickerViewMode.Thumbnail,
                    SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary
                };
                picker.FileTypeFilter.Add("*");
                return await picker.PickSingleFolderAsync();
            }
            catch (Exception ex)
            {
                ShowExternalNotice("当前平台不支持文件夹选择：" + ex.Message, 8);
                return null;
            }
        }

        private void ShowPhotoOverlay()
        {
            PhotoOverlay.Visibility = Visibility.Visible;
            UpdateTitleBarAppearance();
            ApplyPhotoInfoLayout();
            // 单张打开（外部文件 / 单图文件夹）时提供「加载同文件夹图片」入口。
            LoadFolderPhotosButton.Visibility = _photoItems.Count == 1
                ? Visibility.Visible : Visibility.Collapsed;
            Filmstrip.ItemsSource = _photoItems;
            if (_photoIndex >= 0 && _photoIndex < _photoItems.Count)
            {
                Filmstrip.ScrollIntoView(_photoItems[_photoIndex]);
            }
            _ = ShowPhotoAsync();
        }

        private async System.Threading.Tasks.Task ShowPhotoAsync(int direction = 0)
        {
            if (_photoIndex < 0 || _photoIndex >= _photoItems.Count)
            {
                return;
            }

            int loadId = ++_photoLoadId;
            var item = _photoItems[_photoIndex];
            PhotoTitle.Text = item.Title;
            PhotoCounter.Text = $"{_photoIndex + 1} / {_photoItems.Count}";
            Filmstrip.SelectedIndex = _photoIndex;
            CenterFilmstripItem(_photoIndex);
            UpdateFilmstripHighlight();
            // 先定格当前画面再重置旋转 / 翻转，载入完成后由 PlayImageSwitch 播放过渡。
            PhotoViewer.BeginImageSwitch();
            _photoRotation = 0;
            _flipH = 1;
            _flipV = 1;
            PhotoViewer.ImageRotation = 0;
            PhotoViewer.FlipH = 1;
            PhotoViewer.FlipV = 1;
            PhotoFailedPanel.Visibility = Visibility.Collapsed;
            PhotoLoadingRing.IsActive = true;
            PhotoLoadingRing.Visibility = Visibility.Visible;

            // 先用系统缩略图作为占位，高清解码完成后替换，避免空白等待。
            PhotoViewer.IsPlaceholder = item.Thumbnail != null;
            PhotoViewer.Source = item.Thumbnail;

            var fullImage = await ImageLoaderService.LoadAsync(item);
            if (loadId != _photoLoadId)
            {
                return;
            }

            PhotoLoadingRing.IsActive = false;
            PhotoLoadingRing.Visibility = Visibility.Collapsed;

            if (fullImage == null)
            {
                PhotoViewer.CancelImageSwitch();
                PhotoFailedPanel.Visibility = Visibility.Visible;
                return;
            }

            PhotoViewer.IsPlaceholder = false;
            PhotoViewer.Source = fullImage;
            PhotoViewer.PlayImageSwitch(direction);
            SyncZoomSlider();

            // 灯箱刚显示时布局可能还在稳定，稍后再居中一次；
            // 若用户已经手动缩放（不再处于适应窗口）或过渡动画仍在进行则不打扰。
            await System.Threading.Tasks.Task.Delay(120);
            if (loadId == _photoLoadId && PhotoOverlay.Visibility == Visibility.Visible
                && PhotoViewer.IsAtFitZoom && !PhotoViewer.IsSwitchTransitionRunning)
            {
                PhotoViewer.ResetView();
                SyncZoomSlider();
            }

            await LoadPhotoInfoAsync(item, loadId);
        }

        private async System.Threading.Tasks.Task LoadPhotoInfoAsync(MediaItem item, int loadId)
        {
            var info = await ImageInfoService.LoadAsync(item);
            if (loadId != _photoLoadId || info == null)
            {
                return;
            }
            InfoList.ItemsSource = info.BuildRows();
        }

        private void PhotoRetry_Click(object sender, RoutedEventArgs e)
        {
            _ = ShowPhotoAsync();
        }

        private void PhotoViewer_ZoomFactorChanged(object sender, EventArgs e)
        {
            SyncZoomSlider();
        }

        private void SyncZoomSlider()
        {
            _updatingZoomSlider = true;
            ZoomSlider.Value = Math.Max(ZoomSlider.Minimum,
                Math.Min(ZoomSlider.Maximum, PhotoViewer.CurrentZoomFactor * 100));
            _updatingZoomSlider = false;
        }

        private void ZoomSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            // InitializeComponent 期间滑杆先于文本解析，ValueChanged 可能在字段赋值前触发。
            if (ZoomValueText != null)
            {
                ZoomValueText.Text = $"{Math.Round(e.NewValue)}%";
            }
            if (!_updatingZoomSlider && PhotoOverlay.Visibility == Visibility.Visible)
            {
                PhotoViewer.SetZoomFactor((float)(e.NewValue / 100.0));
            }
        }

        private void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (VolumeValueText != null)
            {
                VolumeValueText.Text = $"{Math.Round(e.NewValue)}%";
            }
        }

        private void Fit_Click(object sender, RoutedEventArgs e)
        {
            PhotoViewer.ResetView();
            SyncZoomSlider();
        }

        private async void PrintPhoto_Click(object sender, RoutedEventArgs e)
        {
            if (_photoIndex < 0 || _photoIndex >= _photoItems.Count) return;
            var item = _photoItems[_photoIndex];
            if (item?.File == null) return;

            PhotoPrintButton.IsEnabled = false;
            try
            {
                await PrintService.PrintAsync(item.File, item.Title);
            }
            catch { }
            finally
            {
                PhotoPrintButton.IsEnabled = true;
            }
        }

        private static MediaItem GetQueueItem(object sender) =>
            (sender as FrameworkElement)?.DataContext as MediaItem;

        private async void PhotoTile_Click(object sender, RoutedEventArgs e)
        {
            if (_photoItems.Count == 0) return;
            PhotoTileButton.IsEnabled = false;
            try
            {
                await _viewModel.SetPhotoTileAsync(_photoItems);
            }
            catch { }
            finally
            {
                PhotoTileButton.IsEnabled = true;
            }
        }

        private void QueueClickAway_PointerPressed(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            // 只响应左键/触摸：鼠标侧键（返回键）按下会同时触发 BackRequested，
            // 若在这里也收起队列，一次按键就会“先关队列再关播放页”连跳两级。
            var point = e.GetCurrentPoint(QueueClickAway);
            if (point.Properties.PointerUpdateKind != Windows.UI.Input.PointerUpdateKind.LeftButtonPressed)
            {
                return;
            }
            _viewModel.IsQueuePanelOpen = false;
        }

        private void QueuePlay_Click(object sender, RoutedEventArgs e)
        {
            var item = GetQueueItem(sender);
            if (item != null) _viewModel.PlayQueueItemCommand.Execute(item);
        }

        private void QueueUp_Click(object sender, RoutedEventArgs e)
        {
            var item = GetQueueItem(sender);
            if (item != null) _viewModel.MoveQueueUpCommand.Execute(item);
        }

        private void QueueDown_Click(object sender, RoutedEventArgs e)
        {
            var item = GetQueueItem(sender);
            if (item != null) _viewModel.MoveQueueDownCommand.Execute(item);
        }

        private void QueueRemove_Click(object sender, RoutedEventArgs e)
        {
            var item = GetQueueItem(sender);
            if (item != null) _viewModel.RemoveQueueItemCommand.Execute(item);
        }

        private void Rotate_Click(object sender, RoutedEventArgs e)
        {
            _photoRotation = (_photoRotation + 90) % 360;
            PhotoViewer.ImageRotation = _photoRotation;
            PhotoViewer.ResetView();
        }

        private void RotateBack_Click(object sender, RoutedEventArgs e)
        {
            _photoRotation = (_photoRotation - 90 + 360) % 360;
            PhotoViewer.ImageRotation = _photoRotation;
            PhotoViewer.ResetView();
        }

        private void FlipH_Click(object sender, RoutedEventArgs e)
        {
            _flipH = -_flipH;
            PhotoViewer.FlipH = _flipH;
            PhotoViewer.ResetView();
        }

        private void FlipV_Click(object sender, RoutedEventArgs e)
        {
            _flipV = -_flipV;
            PhotoViewer.FlipV = _flipV;
            PhotoViewer.ResetView();
        }

        private void Edit_Click(object sender, RoutedEventArgs e)
        {
            if (_photoIndex < 0 || _photoIndex >= _photoItems.Count)
            {
                return;
            }
            StopSlideShow();
            App.PhotoToRestore = _photoItems[_photoIndex];
            App.EditReturnToViewer = true;
            Frame.Navigate(typeof(EditPage), App.PhotoToRestore);
        }

        private void Info_Click(object sender, RoutedEventArgs e)
        {
            _infoOpen = !_infoOpen;
            ApplyPhotoInfoLayout();
            PhotoViewer.ResetView();
        }

        /// <summary>关闭图片信息面板（面板关闭按钮 / 点击面板外 / 返回键 / Esc 共用）。</summary>
        private void CloseInfoPanel()
        {
            if (!_infoOpen)
            {
                return;
            }
            _infoOpen = false;
            ApplyPhotoInfoLayout();
            PhotoViewer.ResetView();
        }

        private void CloseInfo_Click(object sender, RoutedEventArgs e)
        {
            CloseInfoPanel();
        }

        /// <summary>点击信息面板以外的图片区域时收起面板（按钮上的点击除外，避免误关）。</summary>
        private void PhotoHost_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (!_infoOpen)
            {
                return;
            }
            if (IsInsideButton(e.OriginalSource as DependencyObject))
            {
                return;
            }
            CloseInfoPanel();
            e.Handled = true;
        }

        private static bool IsInsideButton(DependencyObject source)
        {
            while (source != null)
            {
                if (source is Windows.UI.Xaml.Controls.Button)
                {
                    return true;
                }
                source = VisualTreeHelper.GetParent(source);
            }
            return false;
        }

        /// <summary>
        /// 图片信息面板的排列：宽窗左右（右侧栏，挤压图片宽度）；
        /// 窄窗（&lt;641）上下——信息面板变为图片下方的整宽底部面板，图片保持完整宽度。
        /// </summary>
        private void ApplyPhotoInfoLayout()
        {
            bool narrow = Window.Current.Bounds.Width < 641;
            if (narrow)
            {
                Grid.SetRow(InfoPanel, 1);
                Grid.SetColumn(InfoPanel, 0);
                Grid.SetColumnSpan(InfoPanel, 2);
                double height = Math.Min(280, Math.Max(150, GetPlayerOverlayHeight() * 0.4));
                InfoPanel.Height = height;
                // 胶片条位于第 0 行底部（信息面板上方），不与信息面板重叠：
                // 面板直接贴到灯箱底边，不再预留 92px 的胶片条空白。
                InfoPanel.Margin = new Thickness(0, 0, 0, 0);
                InfoPanel.BorderThickness = new Thickness(0, 1, 0, 0);
                InfoColumn.Width = new GridLength(0);
            }
            else
            {
                Grid.SetRow(InfoPanel, 0);
                Grid.SetColumn(InfoPanel, 1);
                Grid.SetColumnSpan(InfoPanel, 1);
                InfoPanel.Height = double.NaN;
                InfoPanel.Margin = new Thickness(0, 56, 0, 92);
                InfoPanel.BorderThickness = new Thickness(1, 0, 0, 0);
                double panelWidth = Math.Min(300, Math.Max(180, Window.Current.Bounds.Width - 260));
                InfoColumn.Width = new GridLength(_infoOpen ? panelWidth : 0);
            }
            InfoPanel.Visibility = _infoOpen ? Visibility.Visible : Visibility.Collapsed;
            PhotoHost.SetValue(Grid.ColumnSpanProperty, narrow ? 2 : 1);
        }

        private void PhotoViewer_DoubleTappedOccurred(object sender, EventArgs e)
        {
            // 双击交由控件处理缩放，这里仅同步滑条（缩放事件已在控件内触发）。
            SyncZoomSlider();
        }

        private ScrollViewer GetFilmstripScrollViewer()
        {
            if (_filmstripScrollViewer == null)
            {
                _filmstripScrollViewer = FindDescendantScrollViewer(Filmstrip);
            }
            return _filmstripScrollViewer;
        }

        private static ScrollViewer FindDescendantScrollViewer(DependencyObject parent)
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is ScrollViewer viewer)
                {
                    return viewer;
                }
                var found = FindDescendantScrollViewer(child);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }

        /// <summary>把当前图片滚动到胶片条中央。</summary>
        private void CenterFilmstripItem(int index)
        {
            if (index < 0 || index >= Filmstrip.Items.Count)
            {
                return;
            }

            Filmstrip.ScrollIntoView(Filmstrip.Items[index]);
            Filmstrip.UpdateLayout();
            var viewer = GetFilmstripScrollViewer();
            var container = Filmstrip.ContainerFromIndex(index) as FrameworkElement;
            if (viewer == null || container == null)
            {
                return;
            }

            Point position = container.TransformToVisual(Filmstrip).TransformPoint(new Point(0, 0));
            double max = Math.Max(0, viewer.ExtentWidth - viewer.ViewportWidth);
            double target = viewer.HorizontalOffset + position.X
                + container.ActualWidth / 2 - Filmstrip.ActualWidth / 2;
            viewer.ChangeView(Math.Max(0, Math.Min(max, target)), null, null);
        }

        private void Filmstrip_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            var viewer = GetFilmstripScrollViewer();
            if (viewer == null)
            {
                return;
            }

            int delta = e.GetCurrentPoint(Filmstrip).Properties.MouseWheelDelta;
            if (delta == 0)
            {
                return;
            }

            double max = Math.Max(0, viewer.ExtentWidth - viewer.ViewportWidth);
            if (max <= 0)
            {
                return;
            }

            double before = viewer.HorizontalOffset;
            double target = Math.Max(0, Math.Min(max, before + (delta > 0 ? -96 : 96)));
            viewer.ChangeView(target, null, null);
            e.Handled = true;
            DebugLog.Write("WHEEL", $"Filmstrip delta={delta} offset {before:F0} -> {viewer.HorizontalOffset:F0}");
        }

        private bool _stripOverlaySwiped;
        private uint _stripTapPointerId = uint.MaxValue;
        private Point _stripTapStart;

        private void FilmstripOverlay_ManipulationStarting(object sender, ManipulationStartingRoutedEventArgs e)
        {
            _stripOverlaySwiped = false;
            // 这里不能 Handled，否则 Tapped / Pointer 事件会被抑制，轻点无法切图。
            DebugLog.Write("TOUCH", "Filmstrip overlay starting");
        }

        private void FilmstripOverlay_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            double dx = e.Cumulative.Translation.X;
            double dy = e.Cumulative.Translation.Y;
            DebugLog.Write("TOUCH", $"Filmstrip overlay completed device={e.PointerDeviceType} dx={dx:F0} dy={dy:F0}");

            if (Math.Abs(dx) > 12 && Math.Abs(dx) > Math.Abs(dy))
            {
                var viewer = GetFilmstripScrollViewer();
                if (viewer != null)
                {
                    double max = Math.Max(0, viewer.ExtentWidth - viewer.ViewportWidth);
                    double before = viewer.HorizontalOffset;
                    // 触摸屏拖动 = 内容跟手（手指右移 → 胶卷右移，向前翻）；
                    // 触摸板双指平移 = 滚动语义（手指右移 → 视图向右推进，查看更后面的照片）。
                    bool isTouch = e.PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Touch;
                    double delta = isTouch ? -dx : dx;
                    viewer.ChangeView(Math.Max(0, Math.Min(max, before + delta)), null, null);
                    DebugLog.Write("TOUCH", $"Filmstrip overlay scroll {before:F0} -> {viewer.HorizontalOffset:F0} (delta={delta:F0}, touch={isTouch})");
                    _stripOverlaySwiped = true;
                }
            }
            e.Handled = true;
        }

        private void FilmstripOverlay_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _stripOverlaySwiped = false;
            _stripTapPointerId = e.Pointer.PointerId;
            _stripTapStart = e.GetCurrentPoint(FilmstripOverlay).Position;
            FilmstripOverlay.CapturePointer(e.Pointer);
            DebugLog.Write("TOUCH", $"Filmstrip overlay pressed device=" +
                $"{e.GetCurrentPoint(FilmstripOverlay).PointerDevice.PointerDeviceType} id={e.Pointer.PointerId}");
        }

        private void FilmstripOverlay_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_stripTapPointerId != e.Pointer.PointerId)
            {
                return;
            }

            Point p = e.GetCurrentPoint(FilmstripOverlay).Position;
            double dx = p.X - _stripTapStart.X;
            double dy = p.Y - _stripTapStart.Y;
            foreach (var captured in FilmstripOverlay.PointerCaptures)
            {
                if (captured.PointerId == e.Pointer.PointerId)
                {
                    FilmstripOverlay.ReleasePointerCapture(e.Pointer);
                    break;
                }
            }
            _stripTapPointerId = uint.MaxValue;
            DebugLog.Write("TOUCH", $"Filmstrip overlay released dx={dx:F0} dy={dy:F0} swiped={_stripOverlaySwiped}");

            if (_stripOverlaySwiped || Math.Abs(dx) > 8 || Math.Abs(dy) > 8)
            {
                return;
            }
            SelectFilmstripItemAt(p);
        }

        private void FilmstripOverlay_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            Filmstrip_PointerWheelChanged(sender, e);
        }

        private void SelectFilmstripItemAt(Point position)
        {
            // 覆盖层本身会挡住命中测试，临时关掉才能取到下面的 ListViewItem。
            FilmstripOverlay.IsHitTestVisible = false;
            var elements = VisualTreeHelper.FindElementsInHostCoordinates(position, Filmstrip).ToList();
            FilmstripOverlay.IsHitTestVisible = true;

            DebugLog.Write("TOUCH", $"Filmstrip tap hit elements={elements.Count} " +
                $"types={string.Join("/", elements.Take(4).Select(x => x.GetType().Name))}");

            foreach (var element in elements)
            {
                ListViewItem container = FindListViewItem(element);
                if (container?.DataContext is MediaItem media)
                {
                    int index = _photoItems.IndexOf(media);
                    if (index >= 0 && index != _photoIndex)
                    {
                        int direction = index > _photoIndex ? 1 : -1;
                        _photoIndex = index;
                        _ = ShowPhotoAsync(direction);
                    }
                    DebugLog.Write("TOUCH", $"Filmstrip overlay tap index={index}");
                    return;
                }
            }

            // 命中测试拿不到容器时，用滚动偏移 + 卡片宽度直接算索引。
            var viewer = GetFilmstripScrollViewer();
            if (viewer == null || _photoItems.Count == 0)
            {
                return;
            }
            double itemWidth = 78;
            if (Filmstrip.ContainerFromIndex(0) is FrameworkElement first && first.ActualWidth > 1)
            {
                itemWidth = first.ActualWidth;
            }
            int fallback = (int)Math.Floor((viewer.HorizontalOffset + position.X) / itemWidth);
            DebugLog.Write("TOUCH", $"Filmstrip tap fallback index={fallback} itemWidth={itemWidth:F0} " +
                $"offset={viewer.HorizontalOffset:F0}");
            if (fallback >= 0 && fallback < _photoItems.Count && fallback != _photoIndex)
            {
                int direction = fallback > _photoIndex ? 1 : -1;
                _photoIndex = fallback;
                _ = ShowPhotoAsync(direction);
            }
        }

        /// <summary>胶片条已发起加载的项（容器反复实现 / 导航时去重），仅 UI 线程访问。</summary>
        private readonly HashSet<MediaItem> _filmstripThumbnailInFlight = new HashSet<MediaItem>();

        /// <summary>
        /// 胶片条容器进入视图（虚拟化实现）即确保该项的预览已加载：
        /// 凡是已在胶卷中显示的图片必须能看到缩略图，与固定数量的预取无关。
        /// </summary>
        private void Filmstrip_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (PhotoOverlay.Visibility != Visibility.Visible || args.InRecycleQueue)
            {
                return;
            }
            if (args.Item is MediaItem item)
            {
                _ = EnsureFilmstripThumbnailAsync(item);
            }
        }

        private async System.Threading.Tasks.Task EnsureFilmstripThumbnailAsync(MediaItem item)
        {
            if (item == null || item.HasThumbnail)
            {
                return;
            }
            if (!_filmstripThumbnailInFlight.Add(item))
            {
                return;
            }
            try
            {
                await item.LoadThumbnailAsync();
            }
            catch
            {
                // 单张加载失败保留占位块，滚动回来时会随容器重新实现而重试。
            }
            finally
            {
                _filmstripThumbnailInFlight.Remove(item);
            }
        }

        private void Filmstrip_LayoutUpdated(object sender, object e)
        {
            // 容器会随虚拟化和滚动陆续生成；每次布局完成后按当前索引重画，
            // 既能在灯箱刚打开时补上高亮，也能清掉之前选中项的边框。
            if (PhotoOverlay.Visibility != Visibility.Visible)
            {
                return;
            }
            UpdateFilmstripHighlight();
        }

        private void UpdateFilmstripHighlight()
        {
            Brush accent = Application.Current.Resources["AccentBrush"] as Brush
                ?? new SolidColorBrush(Windows.UI.Colors.White);
            for (int i = 0; i < Filmstrip.Items.Count; i++)
            {
                ListViewItem container = Filmstrip.ContainerFromIndex(i) as ListViewItem;
                if (container == null)
                {
                    continue;
                }
                Border border = FindNamedBorder(container, "RootBorder");
                if (border == null)
                {
                    continue;
                }
                Brush target = i == _photoIndex ? accent : _filmstripTransparentBorder;
                if (!ReferenceEquals(border.BorderBrush, target))
                {
                    border.BorderBrush = target;
                }
            }
        }

        private static Border FindNamedBorder(DependencyObject root, string name)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is Border border && border.Name == name)
                {
                    return border;
                }
                Border found = FindNamedBorder(child, name);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }

        private static ListViewItem FindListViewItem(DependencyObject element)
        {
            while (element != null)
            {
                if (element is ListViewItem item)
                {
                    return item;
                }
                element = VisualTreeHelper.GetParent(element);
            }
            return null;
        }
        private void Filmstrip_ItemClick(object sender, ItemClickEventArgs e)
        {
            int index = _photoItems.IndexOf(e.ClickedItem as MediaItem);
            if (index < 0 || index == _photoIndex)
            {
                return;
            }
            int direction = index > _photoIndex ? 1 : -1;
            _photoIndex = index;
            _ = ShowPhotoAsync(direction);
        }

        private void SlideShow_Click(object sender, RoutedEventArgs e)
        {
            if (_slideRunning)
            {
                StopSlideShow();
            }
            else
            {
                StartSlideShow();
            }
        }

        private void StartSlideShow()
        {
            _slideRunning = true;
            _slideElapsed = 0;
            SlideProgressHost.Visibility = Visibility.Visible;
            SlideProgress.Value = 0;

            _slideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _slideTimer.Tick += SlideTimer_Tick;
            _slideTimer.Start();
            UpdateDisplayRequest();
        }

        private void StopSlideShow()
        {
            _slideRunning = false;
            _slideTimer?.Stop();
            _slideTimer = null;
            SlideProgressHost.Visibility = Visibility.Collapsed;
            UpdateDisplayRequest();
        }

        private void SlideTimer_Tick(object sender, object e)
        {
            _slideElapsed += 0.05;
            double seconds = PhotoViewerSettings.SlideShowSeconds;
            SlideProgress.Value = Math.Min(1, _slideElapsed / seconds);
            if (_slideElapsed >= seconds && _photoItems.Count > 0)
            {
                _slideElapsed = 0;
                PhotoNext_Click(this, new RoutedEventArgs());
            }
        }

        private void PhotoPrevious_Click(object sender, RoutedEventArgs e)
        {
            if (_photoItems.Count == 0)
            {
                return;
            }
            _photoIndex = (_photoIndex - 1 + _photoItems.Count) % _photoItems.Count;
            _ = ShowPhotoAsync(-1);
        }

        private void PhotoNext_Click(object sender, RoutedEventArgs e)
        {
            if (_photoItems.Count == 0)
            {
                return;
            }
            _photoIndex = (_photoIndex + 1) % _photoItems.Count;
            _ = ShowPhotoAsync(1);
        }

        private void ClosePhoto_Click(object sender, RoutedEventArgs e)
        {
            ClosePhotoOverlay();
        }

        private void ClosePhotoOverlay()
        {
            StopSlideShow();
            // 作废尚未完成的图片加载回调，并清空查看器与过渡状态。
            _photoLoadId++;
            PhotoViewer.ClearImage();
            PhotoOverlay.Visibility = Visibility.Collapsed;
            UpdateTitleBarAppearance();
            UpdateDisplayRequest();
        }

        private void CoreWindow_KeyDown(CoreWindow sender, KeyEventArgs args)
        {
            if (PlayerOverlay.Visibility == Visibility.Visible)
            {
                if (args.VirtualKey == VirtualKey.Escape)
                {
                    HandlePlayerOverlayEscape();
                    args.Handled = true;
                }
                return;
            }

            if (PhotoOverlay.Visibility != Visibility.Visible)
            {
                return;
            }

            switch (args.VirtualKey)
            {
                case VirtualKey.Escape:
                    if (_infoOpen)
                    {
                        // 与返回键同级：先收起图片信息面板。
                        CloseInfoPanel();
                    }
                    else
                    {
                        ClosePhoto_Click(this, new RoutedEventArgs());
                    }
                    args.Handled = true;
                    break;
                case VirtualKey.Left:
                    // 放大后方向键先平移画面，到达左边缘后再切换上一张。
                    if (!PhotoViewer.TryPanByKeyboard(-ImageViewer.KeyboardPanStep, 0))
                    {
                        PhotoPrevious_Click(this, new RoutedEventArgs());
                    }
                    args.Handled = true;
                    break;
                case VirtualKey.Right:
                    if (!PhotoViewer.TryPanByKeyboard(ImageViewer.KeyboardPanStep, 0))
                    {
                        PhotoNext_Click(this, new RoutedEventArgs());
                    }
                    args.Handled = true;
                    break;
                case VirtualKey.Up:
                    if (PhotoViewer.IsZoomedIn)
                    {
                        PhotoViewer.TryPanByKeyboard(0, -ImageViewer.KeyboardPanStep);
                        args.Handled = true;
                    }
                    break;
                case VirtualKey.Down:
                    if (PhotoViewer.IsZoomedIn)
                    {
                        PhotoViewer.TryPanByKeyboard(0, ImageViewer.KeyboardPanStep);
                        args.Handled = true;
                    }
                    break;
                case VirtualKey.Number0:
                    Fit_Click(this, new RoutedEventArgs());
                    args.Handled = true;
                    break;
                case VirtualKey.Add:
                    PhotoViewer.SetZoomFactor(PhotoViewer.CurrentZoomFactor * 1.25f);
                    args.Handled = true;
                    break;
                case VirtualKey.Subtract:
                    PhotoViewer.SetZoomFactor(PhotoViewer.CurrentZoomFactor / 1.25f);
                    args.Handled = true;
                    break;
                case VirtualKey.R:
                    Rotate_Click(this, new RoutedEventArgs());
                    args.Handled = true;
                    break;
                case VirtualKey.F:
                    Fit_Click(this, new RoutedEventArgs());
                    args.Handled = true;
                    break;
                case VirtualKey.I:
                    Info_Click(this, new RoutedEventArgs());
                    args.Handled = true;
                    break;
                case VirtualKey.Space:
                    SlideShow_Click(this, new RoutedEventArgs());
                    args.Handled = true;
                    break;
            }
        }

        /// <summary>
        /// 播放页的 Esc 分级：先收起播放队列面板，再按一次才关闭播放页。
        /// 与返回键（OnBackRequested）同一套优先级。
        /// </summary>
        private void HandlePlayerOverlayEscape()
        {
            if (_viewModel.IsQueuePanelOpen)
            {
                // 与返回键同级：先收起播放队列面板。
                _viewModel.IsQueuePanelOpen = false;
                return;
            }
            _videoIdleTimer?.Stop();
            PlayerOverlay.Visibility = Visibility.Collapsed;
            UpdateTitleBarAppearance();
        }

        #endregion
    }
}
