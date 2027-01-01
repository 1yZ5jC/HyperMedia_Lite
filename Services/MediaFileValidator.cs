using HyperMedia_Lite.Models;
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace HyperMedia_Lite.Services
{
    /// <summary>单个外部文件的验证结果。</summary>
    public sealed class MediaValidationResult
    {
        public StorageFile File { get; set; }
        public MediaKind? Kind { get; set; }
        public MediaItem Item { get; set; }
        public bool IsValid { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// 在文件进入媒体库或播放队列前做真实可读性探测：
    /// 扩展名白名单 → 非空且可打开 → 图片试解码 / 音视频独立 MediaPlayer 探测。
    /// 探测失败的文件不会写入 FutureAccessList、媒体库、播放队列或灯箱。
    /// </summary>
    public static class MediaFileValidator
    {
        private const int AudioProbeTimeoutMs = 10000;
        private const int VideoProbeTimeoutMs = 15000;
        private const uint MaxImageProbeEdge = 512;

        public static async Task<MediaValidationResult> ValidateAsync(StorageFile file)
        {
            if (file == null)
            {
                return Invalid(null, null, "文件无效");
            }

            MediaKind? kind = LibraryService.GetKind(file.FileType);
            if (kind == null)
            {
                return Invalid(file, null, "不支持的文件类型");
            }

            try
            {
                var properties = await file.GetBasicPropertiesAsync();
                if (properties.Size == 0)
                {
                    return Invalid(file, kind, "文件为空");
                }
            }
            catch (Exception)
            {
                return Invalid(file, kind, "无法读取文件信息，可能已移动或无权访问");
            }

            try
            {
                using (var stream = await file.OpenAsync(FileAccessMode.Read))
                {
                    if (stream.Size == 0)
                    {
                        return Invalid(file, kind, "文件为空");
                    }
                }
            }
            catch (Exception)
            {
                return Invalid(file, kind, "无法读取文件，可能已移动或被占用");
            }

            string error = kind.Value == MediaKind.Photo
                ? await ProbeImageAsync(file)
                : await ProbeMediaAsync(file, kind.Value);
            if (!string.IsNullOrEmpty(error))
            {
                return Invalid(file, kind, error);
            }

            return new MediaValidationResult
            {
                File = file,
                Kind = kind,
                Item = new MediaItem(file, kind.Value),
                IsValid = true
            };
        }

        private static async Task<string> ProbeImageAsync(StorageFile file)
        {
            try
            {
                using (var stream = await file.OpenAsync(FileAccessMode.Read))
                {
                    // 用系统解码器实际解码像素（限制到 512px 以内，避免大图占用过多内存），
                    // 比只读文件头或只构造 BitmapImage 更容易发现截断 / 伪装成图片的文件。
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    uint width = decoder.PixelWidth;
                    uint height = decoder.PixelHeight;
                    if (width == 0 || height == 0)
                    {
                        return "图片内容无效或已损坏";
                    }

                    uint targetWidth = width;
                    uint targetHeight = height;
                    double longEdge = Math.Max(width, height);
                    if (longEdge > MaxImageProbeEdge)
                    {
                        double scale = MaxImageProbeEdge / longEdge;
                        targetWidth = Math.Max(1u, (uint)Math.Round(width * scale));
                        targetHeight = Math.Max(1u, (uint)Math.Round(height * scale));
                    }

                    var transform = new BitmapTransform
                    {
                        ScaledWidth = targetWidth,
                        ScaledHeight = targetHeight,
                        InterpolationMode = BitmapInterpolationMode.Fant
                    };

                    var data = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Ignore,
                        transform,
                        ExifOrientationMode.IgnoreExifOrientation,
                        ColorManagementMode.DoNotColorManage);
                    byte[] pixels = data.DetachPixelData();
                    long expectedLength = (long)targetWidth * targetHeight * 4;
                    if (pixels == null || pixels.LongLength < expectedLength)
                    {
                        return "图片内容无效或已损坏";
                    }
                }
                return null;
            }
            catch (Exception)
            {
                return "图片已损坏或当前设备不支持此格式";
            }
        }

        private static async Task<string> ProbeMediaAsync(StorageFile file, MediaKind kind)
        {
            MediaPlayer probe = null;
            try
            {
                var opened = new TaskCompletionSource<bool>();
                probe = new MediaPlayer
                {
                    AutoPlay = false,
                    Volume = 0,
                    IsMuted = true
                };
                // 探测播放器不应响应系统媒体键或干扰正在播放的媒体会话。
                try { probe.CommandManager.IsEnabled = false; } catch { }
                probe.MediaOpened += (sender, args) => opened.TrySetResult(true);
                probe.MediaFailed += (sender, args) => opened.TrySetResult(false);

                probe.Source = MediaSource.CreateFromStorageFile(file);
                // 部分系统版本只在 Play 后才真正开始打开媒体源；音量已置 0，打开后立即释放。
                probe.Play();

                int timeoutMs = kind == MediaKind.Video ? VideoProbeTimeoutMs : AudioProbeTimeoutMs;
                using (var timeoutCts = new CancellationTokenSource())
                {
                    var delay = Task.Delay(timeoutMs, timeoutCts.Token);
                    var finished = await Task.WhenAny(opened.Task, delay);
                    timeoutCts.Cancel();
                    if (finished != opened.Task)
                    {
                        return "打开超时，文件可能已损坏或格式不受支持";
                    }
                }

                bool success = await opened.Task;
                if (!success)
                {
                    return "文件已损坏、格式不受支持或缺少必要的解码器";
                }
                return null;
            }
            catch (Exception)
            {
                return "无法打开此文件，可能已损坏或格式不受支持";
            }
            finally
            {
                if (probe != null)
                {
                    try { probe.Pause(); } catch { }
                    try { probe.Source = null; } catch { }
                    try { probe.Dispose(); } catch { }
                }
            }
        }

        private static MediaValidationResult Invalid(StorageFile file, MediaKind? kind, string error)
        {
            return new MediaValidationResult
            {
                File = file,
                Kind = kind,
                IsValid = false,
                Error = error
            };
        }
    }
}
