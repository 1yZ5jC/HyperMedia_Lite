using HyperMedia_Lite.Services;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

namespace HyperMedia_Lite
{
    /// <summary>
    /// 歌词选择面板：可切换来源、自定义搜索、查看候选预览并选定歌词。
    /// 通过 LyricsService.CandidatePicker 回调把结果交回加载管线。
    /// </summary>
    public sealed partial class LyricPickerPage : Page
    {
        private TaskCompletionSource<LyricCandidate> _completion;
        private bool _completionSent;
        private List<LyricCandidate> _candidates = new List<LyricCandidate>();
        private string _artist;
        private string _title;
        private string _album;
        private int _layoutMode = -1;

        public LyricPickerPage()
        {
            InitializeComponent();
            Loaded += LyricPickerPage_Loaded;
            LyricPickerService.CancelRequested += OnCancelRequested;
        }

        private void OnCancelRequested()
        {
            Complete(null);
        }

        private void LyricPickerPage_Loaded(object sender, RoutedEventArgs e)
        {
            ApplyLayout();
        }

        private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            ApplyLayout(e.NewSize.Width, e.NewSize.Height);
        }

        /// <summary>
        /// 按页面实际尺寸切换三种布局：
        /// - 横屏矮窗口（手机横屏）：单行搜索栏 + 左右分栏候选/预览 + 紧凑底栏，把高度全留给列表；
        /// - 宽窗（≥641）：左右分栏候选/预览；
        /// - 竖屏窄窗：候选在上、预览在下。
        /// 之前仅按窗口宽度 ≥641 切换，640×360 的手机横屏会落进竖屏三行搜索 + 上下分栏，内容区只剩几十像素。
        /// </summary>
        private void ApplyLayout()
        {
            double width = ActualWidth;
            double height = ActualHeight;
            if (width <= 0 || height <= 0)
            {
                try
                {
                    width = Window.Current.Bounds.Width;
                    height = Window.Current.Bounds.Height;
                }
                catch { return; }
            }
            ApplyLayout(width, height);
        }

        private void ApplyLayout(double width, double height)
        {
            if (width <= 0 || height <= 0)
            {
                return;
            }

            bool compactLandscape = width > height && height < 520;
            bool wide = width >= 641;
            int mode = compactLandscape ? 2 : (wide ? 1 : 0);
            if (mode == _layoutMode)
            {
                return;
            }
            _layoutMode = mode;

            if (compactLandscape)
            {
                // 横屏矮窗口：紧凑标题 + 单行搜索 + 左右分栏 + 紧凑底栏
                TitleRowDefinition.Height = new GridLength(42);
                TitleBarGrid.Padding = new Thickness(12, 0, 12, 0);
                StatusText.MaxWidth = 120;

                SearchBorder.Margin = new Thickness(12, 4, 12, 0);
                SearchBorder.Padding = new Thickness(8, 4, 8, 4);
                LayoutSearch(compact: true);

                ContentGrid.Margin = new Thickness(12, 4, 12, 4);
                LayoutContent(sideBySide: true, compact: true);

                BottomActions.Margin = new Thickness(12, 0, 12, 4);
                SetButtonMetrics(34, 104, 104, 60, 104);
                return;
            }

            // 普通竖屏 / 宽屏：恢复默认尺寸
            TitleRowDefinition.Height = new GridLength(56);
            TitleBarGrid.Padding = new Thickness(16, 0, 16, 0);
            StatusText.MaxWidth = 140;

            SearchBorder.Margin = new Thickness(16, 8, 16, 0);
            SearchBorder.Padding = new Thickness(10, 8, 10, 8);
            LayoutSearch(compact: false);

            ContentGrid.Margin = new Thickness(16, 8, 16, 8);
            LayoutContent(sideBySide: wide, compact: false);

            BottomActions.Margin = new Thickness(16, 0, 16, 12);
            SetButtonMetrics(38, 126, 126, 80, 126);
        }

        private void LayoutSearch(bool compact)
        {
            if (compact)
            {
                Grid.SetRow(TitleLabel, 0);
                Grid.SetColumn(TitleLabel, 0);
                Grid.SetColumnSpan(TitleLabel, 1);
                TitleLabel.Margin = new Thickness(0, 0, 6, 0);

                Grid.SetRow(TitleBox, 0);
                Grid.SetColumn(TitleBox, 1);
                Grid.SetColumnSpan(TitleBox, 1);
                TitleBox.Margin = new Thickness(0);

                Grid.SetRow(ArtistLabel, 0);
                Grid.SetColumn(ArtistLabel, 2);
                Grid.SetColumnSpan(ArtistLabel, 1);
                ArtistLabel.Margin = new Thickness(10, 0, 6, 0);

                Grid.SetRow(ArtistBox, 0);
                Grid.SetColumn(ArtistBox, 3);
                Grid.SetColumnSpan(ArtistBox, 1);
                ArtistBox.Margin = new Thickness(0);

                Grid.SetRow(SourceCombo, 0);
                Grid.SetColumn(SourceCombo, 4);
                SourceCombo.Width = 96;
                SourceCombo.Margin = new Thickness(8, 0, 0, 0);
                SourceCombo.HorizontalAlignment = HorizontalAlignment.Right;

                Grid.SetRow(SearchButton, 0);
                Grid.SetColumn(SearchButton, 5);
                SearchButton.Width = 68;
                SearchButton.Margin = new Thickness(6, 0, 0, 0);
                return;
            }

            Grid.SetRow(TitleLabel, 0);
            Grid.SetColumn(TitleLabel, 0);
            Grid.SetColumnSpan(TitleLabel, 1);
            TitleLabel.Margin = new Thickness(0, 0, 8, 0);

            Grid.SetRow(TitleBox, 0);
            Grid.SetColumn(TitleBox, 1);
            Grid.SetColumnSpan(TitleBox, 5);
            TitleBox.Margin = new Thickness(0);

            Grid.SetRow(ArtistLabel, 1);
            Grid.SetColumn(ArtistLabel, 0);
            Grid.SetColumnSpan(ArtistLabel, 1);
            ArtistLabel.Margin = new Thickness(0, 8, 8, 0);

            Grid.SetRow(ArtistBox, 1);
            Grid.SetColumn(ArtistBox, 1);
            Grid.SetColumnSpan(ArtistBox, 5);
            ArtistBox.Margin = new Thickness(0, 8, 0, 0);

            Grid.SetRow(SourceCombo, 2);
            Grid.SetColumn(SourceCombo, 4);
            SourceCombo.Width = 130;
            SourceCombo.Margin = new Thickness(0, 8, 0, 0);
            SourceCombo.HorizontalAlignment = HorizontalAlignment.Right;

            Grid.SetRow(SearchButton, 2);
            Grid.SetColumn(SearchButton, 5);
            SearchButton.Width = 90;
            SearchButton.Margin = new Thickness(8, 8, 0, 0);
        }

        private void LayoutContent(bool sideBySide, bool compact)
        {
            ContentRow0.Height = new GridLength(1, GridUnitType.Star);
            ContentRow1.Height = new GridLength(sideBySide && !compact ? 1 : 0, GridUnitType.Star);

            if (sideBySide)
            {
                // 紧凑横屏按 0.9 : 1.1 分栏，宽屏保持候选 300 + 预览 *；
                // compact 时行 1 为 0，两个面板只占行 0，把全部高度留给列表与预览。
                ContentCol0.Width = compact
                    ? new GridLength(0.9, GridUnitType.Star)
                    : new GridLength(300);
                ContentCol1.Width = compact
                    ? new GridLength(1.1, GridUnitType.Star)
                    : new GridLength(1, GridUnitType.Star);
                int rowSpan = compact ? 1 : 2;
                Grid.SetRow(CandidateBorder, 0);
                Grid.SetColumn(CandidateBorder, 0);
                Grid.SetRowSpan(CandidateBorder, rowSpan);
                Grid.SetColumnSpan(CandidateBorder, 1);
                CandidateBorder.Margin = new Thickness(0);
                Grid.SetRow(PreviewBorder, 0);
                Grid.SetColumn(PreviewBorder, 1);
                Grid.SetRowSpan(PreviewBorder, rowSpan);
                Grid.SetColumnSpan(PreviewBorder, 1);
                PreviewBorder.Margin = new Thickness(compact ? 8 : 10, 0, 0, 0);
                PreviewBorder.Padding = new Thickness(compact ? 8 : 12);
                return;
            }

            // 竖屏窄窗：候选在上、预览在下，单列撑满整宽。
            ContentCol0.Width = new GridLength(1, GridUnitType.Star);
            ContentCol1.Width = new GridLength(0);
            Grid.SetRow(CandidateBorder, 0);
            Grid.SetColumn(CandidateBorder, 0);
            Grid.SetRowSpan(CandidateBorder, 1);
            Grid.SetColumnSpan(CandidateBorder, 2);
            CandidateBorder.Margin = new Thickness(0, 0, 0, 6);
            Grid.SetRow(PreviewBorder, 1);
            Grid.SetColumn(PreviewBorder, 0);
            Grid.SetRowSpan(PreviewBorder, 1);
            Grid.SetColumnSpan(PreviewBorder, 2);
            PreviewBorder.Margin = new Thickness(0, 6, 0, 0);
            PreviewBorder.Padding = new Thickness(12);
        }

        private void SetButtonMetrics(double height, double resetWidth, double localWidth, double cancelWidth, double confirmWidth)
        {
            ResetButton.Height = height;
            ResetButton.MinWidth = resetWidth;
            UseLocalButton.Height = height;
            UseLocalButton.MinWidth = localWidth;
            CancelButton.Height = height;
            CancelButton.MinWidth = cancelWidth;
            ConfirmButton.Height = height;
            ConfirmButton.MinWidth = confirmWidth;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            if (e.Parameter is LyricPickerArgs args)
            {
                _completion = args.Completion;
                _artist = args.Artist;
                _title = args.Title;
                _album = args.Album;

                TitleBox.Text = _title ?? string.Empty;
                ArtistBox.Text = _artist ?? string.Empty;
                _candidates = args.Candidates ?? new List<LyricCandidate>();

                if (_candidates.Count > 0)
                {
                    ShowResults(_candidates, $"已找到 {_candidates.Count} 个结果");
                }
                else if (!string.IsNullOrWhiteSpace(_title))
                {
                    // 面板先显示出来，再异步搜索，避免点击按钮后长时间无响应。
                    _ = DoSearchAsync();
                }
                else
                {
                    ShowResults(_candidates, "请输入歌名并搜索");
                }
            }

            ApplyLayout();
        }

        private async void Search_Click(object sender, RoutedEventArgs e)
        {
            await DoSearchAsync();
        }

        private async Task DoSearchAsync()
        {
            string title = TitleBox.Text.Trim();
            string artist = ArtistBox.Text.Trim();
            if (string.IsNullOrEmpty(title))
            {
                StatusText.Text = "请输入歌名";
                return;
            }

            string source = (SourceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";

            SearchButton.IsEnabled = false;
            LoadingBar.Visibility = Visibility.Visible;
            StatusText.Text = "正在搜索…";
            CandidateList.ItemsSource = null;
            PreviewText.Text = string.Empty;
            ConfirmButton.IsEnabled = false;

            try
            {
                var result = await OnlineLyrics.SearchAsync(artist, title, _album, source);
                _candidates = result ?? new List<LyricCandidate>();
                ShowResults(_candidates, _candidates.Count == 0 ? "未找到歌词" : $"找到 {_candidates.Count} 个结果");
            }
            catch (Exception ex)
            {
                StatusText.Text = "搜索失败：" + ex.Message;
            }
            finally
            {
                SearchButton.IsEnabled = true;
                LoadingBar.Visibility = Visibility.Collapsed;
            }
        }

        private void ShowResults(List<LyricCandidate> candidates, string status)
        {
            CandidateList.ItemsSource = candidates;
            StatusText.Text = status;
            PreviewText.Text = string.Empty;
            ConfirmButton.IsEnabled = false;
            if (candidates.Count > 0)
            {
                CandidateList.SelectedIndex = 0;
            }
        }

        private void CandidateList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var candidate = CandidateList.SelectedItem as LyricCandidate;
            ConfirmButton.IsEnabled = candidate != null && !string.IsNullOrEmpty(candidate.LyricText);
            PreviewText.Text = candidate == null ? string.Empty : Preview(candidate.LyricText);
        }

        private static string Preview(string lyricText)
        {
            if (string.IsNullOrEmpty(lyricText)) return "(无歌词内容)";

            string text = Regex.Replace(lyricText, @"\[\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?\]", "");
            text = Regex.Replace(text, @"<\d{1,3}:\d{1,2}(?:\.\d{1,3})?>", "");

            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Join("\n", lines);
        }

        private void Confirm_Click(object sender, RoutedEventArgs e)
        {
            Complete(CandidateList.SelectedItem as LyricCandidate);
        }

        private void Reset_Click(object sender, RoutedEventArgs e)
        {
            Complete(new LyricCandidate { IsResetRequest = true });
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            Complete(null);
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            LyricPickerService.CancelRequested -= OnCancelRequested;
            // 页面被替换时等同于取消，避免回调悬挂。
            Complete(null);
            base.OnNavigatedFrom(e);
        }

        private void Complete(LyricCandidate result)
        {
            if (_completionSent) return;
            _completionSent = true;

            var completion = _completion;
            _completion = null;
            completion?.TrySetResult(result);
            // 覆盖层由 LyricPickerService 在收到结果后隐藏，这里不做导航。
        }

        private async void UseLocal_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker
                {
                    SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.MusicLibrary
                };
                foreach (string ext in new[] { ".lrc", ".krc", ".qrc", ".txt" })
                    picker.FileTypeFilter.Add(ext);

                var file = await picker.PickSingleFileAsync();
                if (file == null) return;

                StatusText.Text = "正在读取本地歌词…";
                string text = await Windows.Storage.FileIO.ReadTextAsync(file);
                if (string.IsNullOrWhiteSpace(text))
                {
                    StatusText.Text = "文件内容为空";
                    return;
                }

                var candidate = new LyricCandidate
                {
                    Source = "本地",
                    SongId = file.Path,
                    Title = file.DisplayName,
                    Artist = _artist ?? string.Empty,
                    LyricText = text,
                    Format = LyricsParser.DetectFormat(text),
                    StrictMatch = true
                };
                Complete(candidate);
            }
            catch (Exception ex)
            {
                StatusText.Text = "读取失败：" + ex.Message;
            }
        }
    }

    /// <summary>导航参数。</summary>
    public sealed class LyricPickerArgs
    {
        public List<LyricCandidate> Candidates { get; set; }
        public string Artist { get; set; }
        public string Title { get; set; }
        public string Album { get; set; }
        public TaskCompletionSource<LyricCandidate> Completion { get; set; }
    }
}
