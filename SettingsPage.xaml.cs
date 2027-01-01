using HyperMedia_Lite.Helpers;
using HyperMedia_Lite.Services;
using HyperMedia_Lite.ViewModels;
using System;
using System.Collections.Generic;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml.Navigation;

namespace HyperMedia_Lite
{
    /// <summary>
    /// 独立设置页：媒体库管理、访问权限、统计与关于。
    /// </summary>
    public sealed partial class SettingsPage : Page
    {
        private readonly MainViewModel _viewModel = App.MainViewModel;
        private bool _isWindowActive = true;
        private bool _accentPickerSyncing;

        public SettingsPage()
        {
            InitializeComponent();
            DataContext = _viewModel;

            try { Window.Current.SetTitleBar(AppTitleBar); } catch { }
            UpdateTitleAppearance();
            Window.Current.CoreWindow.Activated += CoreWindow_Activated;
            Helpers.ImmersiveTitleBar.PageVisibleBoundsChanged += ImmersiveTitleBar_VisibleBoundsChanged;
            Helpers.ImmersiveTitleBar.Attach(this, AppTitleBar, TitleBarRow);

            SystemMediaControlsSwitch.IsOn = SystemMediaControlsService.IsEnabledByUser;
            AutoStatsSwitch.IsOn = _viewModel.AutoStatsEnabled;
            ExpandRecentSwitch.IsOn = PlaybackSettings.ExpandRecent;
            ExpandLibrarySwitch.IsOn = PlaybackSettings.ExpandLibrary;
            CompactCardSwitch.IsOn = LibraryCardSettings.CompactEnabled;
            DropImportSwitch.IsOn = DragDropSettings.ImportToLibrary;
            // 拖拽是桌面能力（从资源管理器拖入）：无拖拽来源的平台上隐藏该设置避免误导。
            if (!UwpCompat.SupportsExplorerDragDrop)
            {
                DragDropOptionsPanel.Visibility = Visibility.Collapsed;
            }

            CompatibilityText.Text = UwpCompat.HasModernPlayback
                ? "当前系统支持应用内视频播放（MediaPlayerElement / 播放会话）。"
                : "当前为 Windows 10 10240：已启用兼容模式，音频与视频均可应用内播放（视频使用经典 MediaElement 后端）。";

            string saved = ThemeService.CurrentTheme.ToString();
            foreach (var item in ThemeCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == saved)
                {
                    ThemeCombo.SelectedItem = comboItem;
                    break;
                }
            }

            string accentSaved = ThemeService.CurrentAccentSource.ToString();
            foreach (var item in AccentSourceCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == accentSaved)
                {
                    AccentSourceCombo.SelectedItem = comboItem;
                    break;
                }
            }

            string mode = TileService.Mode.ToString();
            foreach (var item in TileModeCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == mode)
                {
                    TileModeCombo.SelectedItem = comboItem;
                    break;
                }
            }

            string interval = TileService.RotationInterval.ToString();
            foreach (var item in TileIntervalCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == interval)
                {
                    TileIntervalCombo.SelectedItem = comboItem;
                    break;
                }
            }

            string tileImageCount = TileService.TileImageCount.ToString();
            foreach (var item in TileImageCountCombo.Items)
            {
                if (item is ComboBoxItem countItem && countItem.Tag is string countTag && countTag == tileImageCount)
                {
                    TileImageCountCombo.SelectedItem = countItem;
                    break;
                }
            }

            string transition = PhotoViewerSettings.Transition;
            foreach (var item in TransitionCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == transition)
                {
                    TransitionCombo.SelectedItem = comboItem;
                    break;
                }
            }

            string wheelMode = PhotoViewerSettings.MouseWheelMode;

            foreach (var item in WheelModeCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == wheelMode)
                {
                    WheelModeCombo.SelectedItem = comboItem;
                    break;
                }
            }

            string menuAnim = AnimationSettings.MenuAnimationMode;
            foreach (var item in MenuAnimationCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == menuAnim)
                {
                    MenuAnimationCombo.SelectedItem = comboItem;
                    break;
                }
            }

            string navRail = NavRailSettings.Mode.ToString();
            foreach (var item in NavRailCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == navRail)
                {
                    NavRailCombo.SelectedItem = comboItem;
                    break;
                }
            }

            string miniPlayer = MiniPlayerSettings.Mode.ToString();
            foreach (var item in MiniPlayerCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == miniPlayer)
                {
                    MiniPlayerCombo.SelectedItem = comboItem;
                    break;
                }
            }

            string homeThumb = HomeThumbnailSettings.Shape.ToString();
            foreach (var item in HomeThumbnailCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == homeThumb)
                {
                    HomeThumbnailCombo.SelectedItem = comboItem;
                    break;
                }
            }

            string homeThumbFit = HomeThumbnailSettings.Fit.ToString();
            foreach (var item in HomeThumbnailFitCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == homeThumbFit)
                {
                    HomeThumbnailFitCombo.SelectedItem = comboItem;
                    break;
                }
            }
        }

        private void HomeThumbnailCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (HomeThumbnailCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag
                && Enum.TryParse(tag, out HomeThumbnailShape shape))
            {
                // 构造页面同步当前值也会触发本事件：值未变化时不落盘，
                // 否则仅打开一次设置页就会把当时的默认值永久持久化，掩盖后续默认值的调整。
                if (HomeThumbnailSettings.Shape == shape) return;
                HomeThumbnailSettings.Shape = shape;
                DebugLog.Write("UI", $"home thumbnail shape -> {shape}");
            }
        }

        private void HomeThumbnailFitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (HomeThumbnailFitCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag
                && Enum.TryParse(tag, out HomeThumbnailFit fit))
            {
                // 同上：同步当前值触发的事件不落盘。
                if (HomeThumbnailSettings.Fit == fit) return;
                HomeThumbnailSettings.Fit = fit;
                DebugLog.Write("UI", $"home thumbnail fit -> {fit}");
            }
        }

        private void CompactCardSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (LibraryCardSettings.CompactEnabled == CompactCardSwitch.IsOn) return;
            LibraryCardSettings.CompactEnabled = CompactCardSwitch.IsOn;
            DebugLog.Write("UI", $"compact card mode -> {CompactCardSwitch.IsOn}");
        }

        private void DropImportSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (DragDropSettings.ImportToLibrary == DropImportSwitch.IsOn) return;
            DragDropSettings.ImportToLibrary = DropImportSwitch.IsOn;
            DebugLog.Write("UI", $"drag drop import to library -> {DropImportSwitch.IsOn}");
        }

        private void MiniPlayerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (MiniPlayerCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag
                && Enum.TryParse(tag, out MiniPlayerInfoMode mode))
            {
                MiniPlayerSettings.Mode = mode;
                DebugLog.Write("UI", $"mini player info mode -> {mode}");
            }
        }

        private void NavRailCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (NavRailCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag
                && Enum.TryParse(tag, out NavRailMode mode))
            {
                NavRailSettings.Mode = mode;
                DebugLog.Write("UI", $"nav rail mode -> {mode}");
            }
        }

        private void MenuAnimationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (MenuAnimationCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                AnimationSettings.MenuAnimationMode = tag;
                DebugLog.Write("UI", $"menu animation mode -> {tag}");
            }
        }

        private void ExpandRecentSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            PlaybackSettings.ExpandRecent = ExpandRecentSwitch.IsOn;
            DebugLog.Write("UI", $"queue expand (recent) -> {ExpandRecentSwitch.IsOn}");
        }

        private void ExpandLibrarySwitch_Toggled(object sender, RoutedEventArgs e)
        {
            PlaybackSettings.ExpandLibrary = ExpandLibrarySwitch.IsOn;
            DebugLog.Write("UI", $"queue expand (library) -> {ExpandLibrarySwitch.IsOn}");
        }

        private void TransitionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TransitionCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                PhotoViewerSettings.Transition = tag;
                DebugLog.Write("PHOTO", $"switch transition changed to {tag}");
            }
        }

        private void WheelModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (WheelModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                PhotoViewerSettings.MouseWheelMode = tag;
                DebugLog.Write("WHEEL", $"MouseWheelMode changed to {tag}");
            }
        }

        private void TileModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TileModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag
                && Enum.TryParse(tag, out TileMode mode))
            {
                // 构造页面同步当前值时会触发 SelectionChanged，模式未变化时不重复推送磁贴。
                if (TileService.Mode == mode) return;
                _viewModel.SetTileModeCommand.Execute(mode);
            }
        }

        private void TileIntervalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TileIntervalCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag
                && int.TryParse(tag, out int seconds))
            {
                if (TileService.RotationInterval == seconds) return;
                TileService.RotationInterval = seconds;
                _viewModel.NotifyTileIntervalChanged();
            }
        }

        private void TileImageCountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TileImageCountCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag
                && int.TryParse(tag, out int count))
            {
                // 构造页面同步当前值也会触发本事件：值未变化时不重新生成磁贴。
                if (TileService.TileImageCount == count) return;
                TileService.TileImageCount = count;
                _viewModel.NotifyTileImageCountChanged();
            }
        }

        private void AccentSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (AccentSourceCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag
                && Enum.TryParse(tag, out AccentSource source))
            {
                ThemeService.SetAccentSource(source);
            }
        }

        private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ThemeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag
                && Enum.TryParse(tag, out AppTheme theme))
            {
                ThemeService.SetTheme(theme);
                UpdateTitleAppearance();
            }
        }

        private void SyncAccentSourceCombo()
        {
            string source = ThemeService.CurrentAccentSource.ToString();
            foreach (var item in AccentSourceCombo.Items)
            {
                if (item is ComboBoxItem comboItem && comboItem.Tag is string tag && tag == source)
                {
                    AccentSourceCombo.SelectedItem = comboItem;
                    break;
                }
            }
        }

        private void AccentDefault_Click(object sender, RoutedEventArgs e)
        {
            ThemeService.SetAccent(null);
            SyncAccentSourceCombo();
        }

        private void Accent_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string hex && hex.Length == 8)
            {
                Color color = Color.FromArgb(
                    Convert.ToByte(hex.Substring(0, 2), 16),
                    Convert.ToByte(hex.Substring(2, 2), 16),
                    Convert.ToByte(hex.Substring(4, 2), 16),
                    Convert.ToByte(hex.Substring(6, 2), 16));
                ThemeService.SetAccent(color);
                SyncAccentSourceCombo();
            }
        }

        private void AccentPickerFlyout_Opening(object sender, object e)
        {
            // 以当前实际生效的强调色作为初始值（手动 / 封面 / 系统均可继续微调）。
            Color start = ThemeService.CurrentAccentColor;
            _accentPickerSyncing = true;
            try
            {
                AccentRSlider.Value = start.R;
                AccentGSlider.Value = start.G;
                AccentBSlider.Value = start.B;
            }
            finally
            {
                _accentPickerSyncing = false;
            }
            UpdateAccentPickerPreview();
        }

        private void AccentChannelSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_accentPickerSyncing)
            {
                return;
            }
            UpdateAccentPickerPreview();
        }

        private Color GetAccentPickerColor()
        {
            return Color.FromArgb(255,
                (byte)Math.Round(AccentRSlider.Value),
                (byte)Math.Round(AccentGSlider.Value),
                (byte)Math.Round(AccentBSlider.Value));
        }

        private void UpdateAccentPickerPreview()
        {
            if (AccentPreviewSwatch == null || AccentPreviewHex == null
                || AccentPreviewRgb == null || AccentRValue == null
                || AccentGValue == null || AccentBValue == null)
            {
                return;
            }

            Color color = GetAccentPickerColor();
            AccentPreviewSwatch.Background = new SolidColorBrush(color);
            AccentPreviewHex.Text = "#" + color.R.ToString("X2") + color.G.ToString("X2") + color.B.ToString("X2");
            AccentPreviewRgb.Text = "RGB " + color.R + ", " + color.G + ", " + color.B;
            AccentRValue.Text = color.R.ToString();
            AccentGValue.Text = color.G.ToString();
            AccentBValue.Text = color.B.ToString();
        }

        private void AccentPickerApply_Click(object sender, RoutedEventArgs e)
        {
            Color color = GetAccentPickerColor();
            ThemeService.SetAccent(color);
            SyncAccentSourceCombo();
            AccentPickerFlyout.Hide();
        }

        private void AccentPickerCancel_Click(object sender, RoutedEventArgs e)
        {
            AccentPickerFlyout.Hide();
        }

        private async void SystemMediaControlsSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            SystemMediaControlsService.IsEnabledByUser = SystemMediaControlsSwitch.IsOn;
            if (!SystemMediaControlsSwitch.IsOn)
            {
                await SystemMediaControlsService.Current.UpdateAsync(null, false);
            }
        }

        private void ImmersiveTitleBar_VisibleBoundsChanged(ApplicationView sender, object args)
        {
            var dispatcher = Window.Current?.Dispatcher;
            if (dispatcher != null)
            {
                var ignored = dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal,
                    () => ImmersiveTitleBar.Apply(AppTitleBar, TitleBarRow));
            }
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            ImmersiveTitleBar.Apply(AppTitleBar, TitleBarRow);
            // Mobile 硬件返回键：返回主页。
            SystemNavigationManager.GetForCurrentView().BackRequested += Page_BackRequested;
        }

        private void Page_BackRequested(object sender, BackRequestedEventArgs e)
        {
            e.Handled = true;
            if (Frame.CanGoBack)
            {
                Frame.GoBack();
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            SystemNavigationManager.GetForCurrentView().BackRequested -= Page_BackRequested;
            ImmersiveTitleBar.Detach();
            ImmersiveTitleBar.Apply(AppTitleBar, TitleBarRow);
            base.OnNavigatedFrom(e);            Window.Current.CoreWindow.Activated -= CoreWindow_Activated;
            base.OnNavigatedFrom(e);
        }

        private void CoreWindow_Activated(CoreWindow sender, WindowActivatedEventArgs args)
        {
            bool active = args.WindowActivationState != CoreWindowActivationState.Deactivated;
            if (active == _isWindowActive) return;
            _isWindowActive = active;
            UpdateTitleAppearance();
        }

        private void UpdateTitleAppearance()
        {
            try
            {
                AppTitleText.Foreground = new SolidColorBrush(_isWindowActive
                    ? (ThemeService.IsDarkMode ? Colors.White : Colors.Black)
                    : Colors.Gray);
            }
            catch { }
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (Frame.CanGoBack)
            {
                Frame.GoBack();
            }
        }

        private void ClearAccess_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.ClearSavedFiles();
        }

        private async void ExportLog_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string content = await DebugLog.ReadAsync();
                if (string.IsNullOrEmpty(content))
                {
                    LogStatusText.Text = "日志为空";
                    return;
                }

                var picker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = "hypermedia-log-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
                };
                picker.FileTypeChoices.Add("日志文件", new List<string> { ".log" });

                var file = await picker.PickSaveFileAsync();
                if (file != null)
                {
                    await FileIO.WriteTextAsync(file, content);
                    LogStatusText.Text = "已导出到 " + file.Name;
                }
            }
            catch (Exception ex)
            {
                LogStatusText.Text = "导出失败：" + ex.Message;
            }
        }

        private void AutoStatsSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            _viewModel.AutoStatsEnabled = AutoStatsSwitch.IsOn;
        }

        private void StartPhotoTile_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.StartPhotoTileCommand.Execute(null);
        }

        private void TestTile_Click(object sender, RoutedEventArgs e)
        {
            TileService.PushTestTile();
            LogStatusText.Text = "已推送测试磁贴，请到开始菜单查看";
        }

        private async void ClearLog_Click(object sender, RoutedEventArgs e)
        {
            await DebugLog.ClearAsync();
            LogStatusText.Text = "日志已清理";
        }
    }
}
