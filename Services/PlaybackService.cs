using HyperMedia_Lite.Helpers;
using HyperMedia_Lite.Models;
using System;
using System.Text;
using Windows.ApplicationModel.Core;
using Windows.Storage;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI.Core;
using Windows.UI.Xaml;

// 10240 兼容路径需要 MediaPlayer 的旧 API，新平台上仅作回退使用。
#pragma warning disable 618

namespace HyperMedia_Lite.Services
{
    /// <summary>播放顺序模式。</summary>
    public enum PlaybackMode
    {
        Sequential,   // 顺序播放
        Shuffle,      // 随机播放
        RepeatAll,    // 列表循环
        RepeatOne,    // 单曲循环
        PlayOnce      // 只播放本曲
    }

    /// <summary>
    /// 应用内唯一的播放核心：封装 MediaPlayer，维护播放队列与传输控制状态。
    /// 同一个 MediaPlayer 实例会被 MainPage 上的 MediaPlayerElement 绑定，用于显示视频画面。
    /// </summary>
    public sealed class PlaybackService
    {
        private static readonly Lazy<PlaybackService> LazyInstance =
            new Lazy<PlaybackService>(() => new PlaybackService());

        private readonly MediaPlayer _player = new MediaPlayer();
        private readonly Random _random = new Random();
        private readonly CoreDispatcher _dispatcher;
        private readonly bool _useLegacyPlayback = !UwpCompat.HasModernPlayback;
        private readonly DispatcherTimer _positionTimer;

        public static PlaybackService Current => LazyInstance.Value;

        public MediaPlayer Player => _player;

        /// <summary>最近一次打开的视频轨诊断（编码 / 分辨率 / 解码器状态）。</summary>
        public string LastVideoDiagnostics { get; private set; } = string.Empty;

        /// <summary>
        /// 视频画面实际由 MediaElement 后端承载（MediaPlayerElement 不可用）时，
        /// 现代播放路径也必须把视频交给后端，否则只有声音没有画面。
        /// </summary>
        public bool ForceVideoBackend { get; set; }

        // 最低版本已是 16299（manifest 15063），可直接使用 14393+ 的 MediaPlaybackItem。
        private MediaPlaybackItem _playbackItem;

        /// <summary>是否支持平台内嵌字幕轨选择（14393+ 的 MediaPlaybackItem）。</summary>
        public bool CanSelectEmbeddedSubtitles => !_useLegacyPlayback && _playbackItem != null;

        /// <summary>当前媒体容器中可选择的字幕轨（标签 + 轨道引用）。</summary>
        public IReadOnlyList<Tuple<int, string>> GetEmbeddedSubtitleTracks()
        {
            var result = new List<Tuple<int, string>>();
            if (_playbackItem == null)
            {
                DebugLog.WriteAlways("SUBTITLE", "no playback item");
                return result;
            }
            try
            {
                var tracks = _playbackItem.TimedMetadataTracks;
                DebugLog.WriteAlways("SUBTITLE", $"timed metadata tracks={tracks.Count}");
                for (int i = 0; i < tracks.Count; i++)
                {
                    var track = tracks[i];
                    if (track == null) continue;

                    DebugLog.WriteAlways("SUBTITLE",
                        $"  [{i}] kind={track.TimedMetadataKind}, label={track.Label}, " +
                        $"lang={track.Language}, mode={tracks.GetPresentationMode((uint)i)}");

                    if (track.TimedMetadataKind != TimedMetadataKind.Subtitle) continue;

                    string label = track.Label;
                    if (string.IsNullOrWhiteSpace(label)) label = track.Language;
                    if (string.IsNullOrWhiteSpace(label)) label = "字幕轨 " + i;

                    result.Add(Tuple.Create(i, label));
                }
                DebugLog.WriteAlways("SUBTITLE", $"subtitle tracks={result.Count}");
            }
            catch (Exception ex)
            {
                DebugLog.WriteAlways("SUBTITLE", "GetTracks failed: " + ex.Message);
            }
            return result;
        }

        public bool SelectEmbeddedSubtitle(int trackIndex)
        {
            return SetSubtitlePresentation(trackIndex, true);
        }

        public void ClearEmbeddedSubtitles()
        {
            SetSubtitlePresentation(-1, false);
        }

        private bool SetSubtitlePresentation(int selectedIndex, bool onlySelected)
        {
            if (_playbackItem == null)
            {
                return false;
            }
            try
            {
                var tracks = _playbackItem.TimedMetadataTracks;
                for (int i = 0; i < tracks.Count; i++)
                {
                    var track = tracks[i];
                    if (track == null) continue;
                    if (track.TimedMetadataKind != TimedMetadataKind.Subtitle) continue;

                    bool enable = onlySelected && i == selectedIndex;
                    // 交回平台呈现：MediaPlayerElement 会直接绘制这些轨。
                    var mode = enable
                        ? TimedMetadataTrackPresentationMode.PlatformPresented
                        : TimedMetadataTrackPresentationMode.Disabled;
                    tracks.SetPresentationMode((uint)i, mode);
                    DebugLog.WriteAlways("SUBTITLE", $"track[{i}] mode={tracks.GetPresentationMode((uint)i)}");
                }
                DebugLog.WriteAlways("SUBTITLE", $"presentation set, selected={selectedIndex}, only={onlySelected}");
                return true;
            }
            catch (Exception ex)
            {
                DebugLog.WriteAlways("SUBTITLE", "SetPresentation failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>10240 上的视频后端（MediaElement）。14393+ 保持为 null。</summary>
        private IVideoBackend _videoBackend;
        public IVideoBackend VideoBackend
        {
            get => _videoBackend;
            set
            {
                if (_videoBackend != null)
                {
                    _videoBackend.StateChanged -= OnBackendStateChanged;
                    _videoBackend.MediaEnded -= OnBackendMediaEnded;
                }
                _videoBackend = value;
                if (_videoBackend != null)
                {
                    _videoBackend.StateChanged += OnBackendStateChanged;
                    _videoBackend.MediaEnded += OnBackendMediaEnded;
                }
                RaiseStateChanged();
            }
        }

        private bool UseVideoBackend =>
            _useLegacyPlayback && _videoBackend != null && CurrentItem?.Kind == MediaKind.Video;

        public ObservableCollection<MediaItem> Queue { get; } = new ObservableCollection<MediaItem>();

        public int CurrentIndex { get; private set; } = -1;

        public MediaItem CurrentItem =>
            CurrentIndex >= 0 && CurrentIndex < Queue.Count ? Queue[CurrentIndex] : null;

        private const string ModeKey = "PlaybackMode";

        public PlaybackMode Mode { get; private set; } = PlaybackMode.Sequential;

        public bool IsShuffle => Mode == PlaybackMode.Shuffle;

        public bool IsRepeat => Mode == PlaybackMode.RepeatAll || Mode == PlaybackMode.RepeatOne;

        public bool IsPlaying => UseVideoBackend
            ? _videoBackend.IsPlaying
            : _useLegacyPlayback
                ? _player.CurrentState == MediaPlayerState.Playing
                : _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

        public TimeSpan Position => UseVideoBackend
            ? _videoBackend.Position
            : _useLegacyPlayback
                ? _player.Position
                : _player.PlaybackSession.Position;

        public TimeSpan Duration => UseVideoBackend
            ? _videoBackend.Duration
            : _useLegacyPlayback
                ? _player.NaturalDuration
                : _player.PlaybackSession.NaturalDuration;

        /// <summary>播放状态 / 进度发生变化。</summary>
        public event EventHandler StateChanged;

        /// <summary>当前曲目发生变化。</summary>
        public event EventHandler ItemChanged;

        private PlaybackService()
        {
            // MediaPlayer 的事件可能来自 MTA 线程，UI 绑定更新必须切回 UI 线程。
            _dispatcher = Window.Current?.CoreWindow?.Dispatcher
                ?? CoreApplication.MainView.CoreWindow.Dispatcher;

            _player.AutoPlay = false;

            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(ModeKey, out object rawMode)
                && rawMode is string modeText && Enum.TryParse(modeText, out PlaybackMode savedMode))
            {
                Mode = savedMode;
            }

            if (_useLegacyPlayback)
            {
                // 10240：PlaybackSession 不存在，使用 MediaPlayer 旧 API + 定时器轮询进度。
                _player.CurrentStateChanged += (sender, args) => RaiseStateChanged();
                _player.SeekCompleted += (sender, args) => RaiseStateChanged();
                _positionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
                _positionTimer.Tick += (sender, args) =>
                {
                    if (IsPlaying)
                    {
                        RaiseStateChanged();
                    }
                };
                _positionTimer.Start();
            }
            else
            {
                var session = _player.PlaybackSession;
                session.PlaybackStateChanged += (sender, args) => RaiseStateChanged();
                session.PositionChanged += (sender, args) => RaiseStateChanged();
                session.NaturalDurationChanged += (sender, args) => RaiseStateChanged();
            }

            _player.MediaOpened += (sender, args) => RaiseStateChanged();
            _player.MediaFailed += (sender, args) => RaiseStateChanged();
            _player.MediaEnded += (sender, args) => HandleMediaEnded();
        }

        private void OnBackendStateChanged(object sender, EventArgs e) => RaiseStateChanged();

        private void OnBackendMediaEnded(object sender, EventArgs e) => HandleMediaEnded();

        private void HandleMediaEnded()
        {
            switch (Mode)
            {
                case PlaybackMode.RepeatOne:
                    Seek(0);
                    PlayCurrent();
                    break;
                case PlaybackMode.PlayOnce:
                    PauseCurrent();
                    Seek(0);
                    break;
                case PlaybackMode.Shuffle:
                case PlaybackMode.RepeatAll:
                    Next();
                    break;
                default:
                    if (CurrentIndex + 1 < Queue.Count)
                    {
                        Next();
                    }
                    else
                    {
                        PauseCurrent();
                        Seek(0);
                    }
                    break;
            }
        }

        private void PlayCurrent()
        {
            if (UseVideoBackend) _videoBackend.Play(); else _player.Play();
        }

        private void PauseCurrent()
        {
            if (UseVideoBackend) _videoBackend.Pause(); else _player.Pause();
        }

        private void DispatchToUIThread(Action action)
        {
            if (_dispatcher == null || _dispatcher.HasThreadAccess)
            {
                action();
                return;
            }
            _ = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action());
        }

        private void RaiseStateChanged()
        {
            DispatchToUIThread(() => StateChanged?.Invoke(this, EventArgs.Empty));
        }

        private void RaiseItemChanged()
        {
            DispatchToUIThread(() => ItemChanged?.Invoke(this, EventArgs.Empty));
        }

        /// <summary>
        /// 用给定的播放列表替换当前队列，并从 startItem 开始播放。
        /// </summary>
        public async System.Threading.Tasks.Task PlayQueueAsync(IEnumerable<MediaItem> items, MediaItem startItem)
        {
            var currentBefore = CurrentItem;
            bool keepCurrentSource = currentBefore != null && startItem != null
                && (ReferenceEquals(currentBefore, startItem)
                    || (currentBefore.Kind == startItem.Kind
                        && !string.IsNullOrEmpty(currentBefore.Path)
                        && string.Equals(currentBefore.Path, startItem.Path, StringComparison.OrdinalIgnoreCase)));

            Queue.Clear();
            foreach (var item in items)
            {
                Queue.Add(item);
            }

            CurrentIndex = startItem != null ? Queue.IndexOf(startItem) : -1;
            if (CurrentIndex < 0 && Queue.Count > 0)
            {
                CurrentIndex = 0;
            }
            if (keepCurrentSource && CurrentIndex >= 0)
            {
                // 队列里换成当前正在使用的实例，避免给 MediaPlayer.Source 重复赋同一个文件。
                Queue[CurrentIndex] = currentBefore;
            }
            RefreshQueueFlags();

            if (keepCurrentSource && CurrentItem == currentBefore)
            {
                // 重复给 MediaPlayer.Source 赋同一个文件可能抛异常；只更新队列并保持当前播放。
                RaiseItemChanged();
                RaiseStateChanged();
                return;
            }

            await LoadCurrentAsync();
        }

        /// <summary>跳到队列中的指定项并播放。</summary>
        public async System.Threading.Tasks.Task PlayQueueIndexAsync(int index)
        {
            if (index < 0 || index >= Queue.Count) return;
            CurrentIndex = index;
            await LoadCurrentAsync();
        }

        /// <summary>从队列移除指定项，妥善处理当前项被移除的情况。</summary>
        public async System.Threading.Tasks.Task RemoveFromQueueAsync(int index)
        {
            if (index < 0 || index >= Queue.Count) return;

            bool isCurrent = index == CurrentIndex;
            Queue.RemoveAt(index);

            if (Queue.Count == 0)
            {
                Stop();
                return;
            }

            if (index < CurrentIndex)
            {
                CurrentIndex--;
            }
            else if (isCurrent)
            {
                if (CurrentIndex >= Queue.Count) CurrentIndex = Queue.Count - 1;
                await LoadCurrentAsync();
            }
        }

        public async System.Threading.Tasks.Task RemoveFromQueueAsync(MediaItem item)
        {
            if (item == null) return;
            await RemoveFromQueueAsync(Queue.IndexOf(item));
        }

        /// <summary>在队列中移动一项（上移 / 下移），保持当前项指向正确。</summary>
        public void MoveQueueItem(int from, int to)
        {
            if (from < 0 || from >= Queue.Count || to < 0 || to >= Queue.Count || from == to) return;

            var item = Queue[from];
            Queue.RemoveAt(from);
            Queue.Insert(to, item);

            if (from == CurrentIndex)
            {
                CurrentIndex = to;
            }
            else if (from < CurrentIndex && to >= CurrentIndex)
            {
                CurrentIndex--;
            }
            else if (from > CurrentIndex && to <= CurrentIndex)
            {
                CurrentIndex++;
            }
            RefreshQueueFlags();
        }

        private void RefreshQueueFlags()
        {
            for (int i = 0; i < Queue.Count; i++)
            {
                Queue[i].IsCurrentQueueItem = i == CurrentIndex;
            }
        }

        private async System.Threading.Tasks.Task LoadCurrentAsync()
        {
            var item = CurrentItem;
            if (item == null || item.File == null)
            {
                Stop();
                return;
            }

            _playbackItem = null;
            RefreshQueueFlags();

            try
            {
                if (item.Kind == MediaKind.Video && _videoBackend != null
                    && (_useLegacyPlayback || ForceVideoBackend))
                {
                    // 视频走 MediaElement 后端（10240 或 MediaPlayerElement 创建失败时）。
                    _playbackItem = null;
                    _player.Source = null;
                    await _videoBackend.PlayAsync(item.File);
                }
                else if (!_useLegacyPlayback)
                {
                    // 现代路径：MediaPlaybackItem 会解析容器内嵌字幕轨。
                    try
                    {
                        _playbackItem = new MediaPlaybackItem(MediaSource.CreateFromStorageFile(item.File));
                        _playbackItem.VideoTracksChanged += OnPlaybackItemVideoTracksChanged;
                        LogVideoTrackDiagnostics(_playbackItem);
                        _player.Source = _playbackItem;
                    }
                    catch (Exception ex)
                    {
                        DebugLog.WriteAlways("SUBTITLE", "create playback item failed: " + ex.Message);
                        _playbackItem = null;
                        _player.Source = MediaSource.CreateFromStorageFile(item.File);
                    }
                    _player.Play();
                }
                else
                {
                    _player.Source = MediaSource.CreateFromStorageFile(item.File);
                    _player.Play();
                }
            }
            catch (Exception)
            {
                // 格式不支持或文件不可访问时保留队列，由界面显示当前曲目信息。
            }

            RaiseItemChanged();
            RaiseStateChanged();
        }

        private void OnPlaybackItemVideoTracksChanged(MediaPlaybackItem sender, Windows.Foundation.Collections.IVectorChangedEventArgs args)
        {
            LogVideoTrackDiagnostics(sender);
        }

        private void LogVideoTrackDiagnostics(MediaPlaybackItem item)
        {
            if (item == null)
            {
                return;
            }
            try
            {
                var tracks = item.VideoTracks;
                var lines = new List<string>();
                DebugLog.WriteAlways("HDR", $"video tracks={tracks.Count}");
                for (int i = 0; i < tracks.Count; i++)
                {
                    var track = tracks[i];
                    if (track == null) continue;

                    var support = track.SupportInfo;
                    var props = track.GetEncodingProperties();
                    string line = $"track[{i}] subtype={props.Subtype} " +
                        $"{props.Width}x{props.Height} bitrate={props.Bitrate} " +
                        $"decoder={support.DecoderStatus} source={support.MediaSourceStatus}";
                    DebugLog.WriteAlways("HDR", line);
                    lines.Add(line);

                    // 解码器打开失败时会带扩展错误，这里记录下来用于定位。
                    track.OpenFailed += OnVideoTrackOpenFailed;
                }

                if (lines.Count > 0)
                {
                    LastVideoDiagnostics = string.Join(Environment.NewLine, lines);
                }
            }
            catch (Exception ex)
            {
                DebugLog.WriteAlways("HDR", "log video track failed: " + ex.Message);
            }
        }

        private void OnVideoTrackOpenFailed(Windows.Media.Core.VideoTrack sender, Windows.Media.Core.VideoTrackOpenFailedEventArgs args)
        {
            string message = args.ExtendedError == null
                ? "unknown"
                : $"{args.ExtendedError.Message} (0x{args.ExtendedError.HResult:X8})";
            DebugLog.WriteAlways("HDR", $"video track open failed: {message}");
        }

        /// <summary>枚举系统已安装的视频解码器（用于判断 HEVC / HDR10 支持是否缺失）。</summary>
        public async System.Threading.Tasks.Task<string> GetVideoCodecSummaryAsync()
        {
            // CodecQuery 随 UniversalApiContract v4 (15063) 引入。
            if (!UwpCompat.HasContractV4)
            {
                return "codec query unavailable";
            }
            try
            {
                var query = new CodecQuery();
                var decoders = await query.FindAllAsync(
                    CodecKind.Video, CodecCategory.Decoder, string.Empty);
                var names = new List<string>();
                foreach (var codec in decoders)
                {
                    names.Add(codec.DisplayName);
                }
                string summary = string.Join(", ", names);
                DebugLog.WriteAlways("HDR", $"video decoders: {summary}");
                return summary;
            }
            catch (Exception ex)
            {
                DebugLog.WriteAlways("HDR", "codec query failed: " + ex.Message);
                return "unknown";
            }
        }

        public void TogglePlayPause()
        {
            if (IsPlaying)
            {
                PauseCurrent();
            }
            else if (Queue.Count > 0)
            {
                if (UseVideoBackend)
                {
                    _videoBackend.Play();
                }
                else if (_player.Source == null)
                {
                    _ = LoadCurrentAsync();
                }
                else
                {
                    _player.Play();
                }
            }
        }

        public void Pause()
        {
            if (IsPlaying)
            {
                PauseCurrent();
            }
        }

        public void Next()
        {
            if (Queue.Count == 0)
            {
                return;
            }
            CurrentIndex = IsShuffle ? _random.Next(Queue.Count) : (CurrentIndex + 1) % Queue.Count;
            _ = LoadCurrentAsync();
        }

        public void Previous()
        {
            if (Queue.Count == 0)
            {
                return;
            }

            if (Position > TimeSpan.FromSeconds(3))
            {
                Seek(0);
                return;
            }

            CurrentIndex = IsShuffle
                ? _random.Next(Queue.Count)
                : (CurrentIndex - 1 + Queue.Count) % Queue.Count;
            _ = LoadCurrentAsync();
        }

        public void Seek(double seconds)
        {
            if (seconds < 0)
            {
                return;
            }

            if (UseVideoBackend)
            {
                _videoBackend.Seek(TimeSpan.FromSeconds(seconds));
            }
            else if (_useLegacyPlayback)
            {
                if (_player.CanSeek)
                {
                    _player.Position = TimeSpan.FromSeconds(seconds);
                }
            }
            else
            {
                var session = _player.PlaybackSession;
                if (session.CanSeek)
                {
                    session.Position = TimeSpan.FromSeconds(seconds);
                }
            }
        }

        public void SetVolume(double percent)
        {
            double volume = Math.Max(0, Math.Min(100, percent)) / 100.0;
            _player.Volume = volume;
            if (_videoBackend != null)
            {
                _videoBackend.Volume = volume;
            }
        }

        public double VolumePercent => (UseVideoBackend ? _videoBackend.Volume : _player.Volume) * 100.0;

        public double PlaybackRate
        {
            get => UseVideoBackend
                ? _videoBackend.Rate
                : _useLegacyPlayback ? _player.PlaybackRate : _player.PlaybackSession.PlaybackRate;
            set
            {
                double rate = Math.Max(0.25, Math.Min(4.0, value));
                if (UseVideoBackend)
                {
                    _videoBackend.Rate = rate;
                }
                else if (_useLegacyPlayback)
                {
                    _player.PlaybackRate = rate;
                }
                else
                {
                    _player.PlaybackSession.PlaybackRate = rate;
                }
                RaiseStateChanged();
            }
        }

        public void SetMode(PlaybackMode mode)
        {
            Mode = mode;
            ApplicationData.Current.LocalSettings.Values[ModeKey] = mode.ToString();
            RaiseStateChanged();
        }

        /// <summary>按 顺序 → 随机 → 列表循环 → 单曲循环 → 只播放本曲 依次切换。</summary>
        public void CycleMode()
        {
            SetMode((PlaybackMode)(((int)Mode + 1) % Enum.GetValues(typeof(PlaybackMode)).Length));
        }

        public void Stop()
        {
            // MediaPlayer 没有 Stop：暂停并清空源即可停止播放。
            _videoBackend?.Stop();
            _player.Pause();
            _player.Source = null;
            _playbackItem = null;
            CurrentIndex = -1;
            RefreshQueueFlags();
            Queue.Clear();
            RaiseItemChanged();
            RaiseStateChanged();
        }
    }
}
