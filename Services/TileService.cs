using HyperMedia_Lite.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Graphics.Imaging;
using Windows.UI.Notifications;
using Windows.UI.Xaml;

namespace HyperMedia_Lite.Services
{
    /// <summary>
    /// 动态磁贴：正在播放（封面 + 歌名）与图片轮播（桌面端 Photos/通知队列；
    /// Windows 10 Mobile 仅小磁贴改用系统预排更新，其余尺寸保留原有 Photos 分组表现）。
    /// TileUpdateManager 与 ScheduledTileNotification 自 10240 起可用，无需版本守卫。
    /// </summary>
    public enum TileMode
    {
        NowPlaying,  // 正在播放
        Photos,      // 图片轮播
        Random,      // 两者随机
        PlaybackPriority // 播放时显示正在播放，无播放任务 / 退出时显示图片
    }

    public static class TileService
    {
        private const string TileImageFolder = "TileImages";
        private const string CurrentImage = "ms-appdata:///local/TileImages/nowplaying.png";
        // 后台/退出快速回落专用的单张图片：不写入持久化轮播缓存列表，
        // 避免只解码成功一张时把 12 张的缓存列表截断成 1 张。
        private const string IdleImageName = "idle.png";
        private static string _currentTileTitle;
        private static string _currentTileArtist;
        private static bool? _currentTilePlaying;

        private const string IntervalKey = "PhotoTileIntervalSeconds";
        private const string ModeKey = "TileMode";
        private const string PhotoTileImagesKey = "PhotoTileCacheImages";
        private const string PhotoTileSourceKey = "PhotoTileCacheSource";
        private const string TileImageCountKey = "TileImageCount";
        private const string MobileScheduleKeySetting = "MobilePhotoScheduleKey";
        private const string MobileScheduleEndSetting = "MobilePhotoScheduleEndTicks";

        /// <summary>Photos 演示模板单条通知的图片上限（桌面端 12 张）；超过部分按组经通知队列轮换，最多 5 组。</summary>
        public const int PerNotificationImages = 12;

        /// <summary>系统通知队列最多保留的条数（桌面端超过 12 张时分组轮换；移动端默认间隔沿用 5 组划分）。</summary>
        private const int MaxQueuedNotifications = 5;

        /// <summary>
        /// Windows 10 Mobile 的 Photos 模板单条通知最多 9 张（见 tile schema）。
        /// 移动端 Medium / Wide / Large 仍使用 Photos 模板，分组上限与桌面端 5 组保持一致。
        /// </summary>
        private const int MobilePerNotificationImages = 9;

        /// <summary>
        /// Windows 10 Mobile 的 TileSmall 不识别 Photos 模板、也不随系统通知队列轮换，
        /// 「系统默认」间隔下小磁贴按 10 秒节奏由系统预排更新驱动。
        /// </summary>
        private const int MobileSystemIntervalSeconds = 10;

        /// <summary>
        /// 移动端一次预排的后续更新数量。系统预排更新在应用挂起/关闭后仍会按时交付，
        /// 360 条约覆盖：5 秒档 30 分钟、10 秒档 60 分钟、30 秒档 3 小时、60 秒档 6 小时；
        /// 重新打开应用、进入前台或重新应用磁贴设置时会自动续排。
        /// </summary>
        private const int MobileScheduledNotificationCount = 360;

        /// <summary>剩余预排少于该步数时视为需要续排，避免带着即将耗尽的计划进入后台。</summary>
        private const int MobileMinRemainingScheduled = 30;

        // 记录当前移动端已生效的预排图片配置与最后一条预排的到期时间（同时持久化到 LocalSettings），
        // 避免进入后台/挂起或重新启动应用时重复清理并重建同一份预排。
        private static string _mobilePhotoKey;
        private static long _mobilePhotoScheduleEndUtcTicks;
        private static bool _mobilePhotoStateLoaded;

        /// <summary>磁贴轮播图片数量上限（桌面端 5 组 × 12 张 = 60 张）。</summary>
        public const int MaxTileImages = PerNotificationImages * 5;
        // 紧急单图：历史上第一张成功解码的磁贴图。后台/重启后即使整组缓存尚未生成，也能零解码回落。
        private const string EmergencyImageKey = "PhotoTileEmergencyImage";
        private static List<string> _photoTileImages = new List<string>();
        private static string _photoCacheSourceKey;
        private static bool _photoCacheLoaded;
        // 串行化缩略图生成，避免预热与显式推送互相覆盖 slideN.png。
        private static readonly SemaphoreSlim PhotoCacheLock = new SemaphoreSlim(1, 1);
        private static int _generation;
        // 进行中的整组解码令牌：进入后台时取消，避免它占满挂起期限并长期持有缓存锁。
        private static CancellationTokenSource _decodeCts = new CancellationTokenSource();

        /// <summary>磁贴轮播图片数量（1–60；默认 12）。可在设置页调整。
        /// 桌面端超过 12 张时按 12 张一组拆分为多条通知经通知队列轮换；
        /// 移动端图片轮播由系统预排更新驱动（默认间隔下小磁贴换单图、其余尺寸保留 Photos 分组；
        /// 最多一次预排 360 次）。</summary>
        public static int TileImageCount
        {
            get
            {
                try
                {
                    object raw = ApplicationData.Current.LocalSettings.Values[TileImageCountKey];
                    if (raw is int value && value >= 1 && value <= MaxTileImages)
                    {
                        return value;
                    }
                }
                catch { }
                return 12;
            }
            set
            {
                try
                {
                    int clamped = Math.Max(1, Math.Min(MaxTileImages, value));
                    ApplicationData.Current.LocalSettings.Values[TileImageCountKey] = clamped;
                }
                catch { }
            }
        }

        /// <summary>使持久化的图片磁贴缓存失效（图片数量等来源规则变化后需按新规则重新解码）。
        /// 紧急单图保留，后台仍可零解码回落。</summary>
        public static void InvalidatePhotoCache()
        {
            _photoTileImages = new List<string>();
            _photoCacheSourceKey = null;
            try { ApplicationData.Current.LocalSettings.Values.Remove(PhotoTileImagesKey); }
            catch { }
        }

        private static DispatcherTimer _rotationTimer;
        private static List<string> _rotationImages = new List<string>();
        private static int _rotationIndex;

        private static int NextGeneration() => ++_generation;

        /// <summary>开始一次可取消的整组解码。必须在拿到 PhotoCacheLock 之后调用，保证取消的是当前持锁的解码。</summary>
        private static CancellationToken BeginDecode()
        {
            _decodeCts = new CancellationTokenSource();
            return _decodeCts.Token;
        }

        /// <summary>打断进行中的整组解码：进入后台/挂起时不再让它占用执行期限和缓存锁。</summary>
        private static void CancelPendingDecodes()
        {
            try { _decodeCts.Cancel(); } catch { }
        }

        private static void SaveEmergencyImage(string uri)
        {
            try { ApplicationData.Current.LocalSettings.Values[EmergencyImageKey] = uri; }
            catch { }
        }

        /// <summary>上一次成功解码的单张磁贴图（文件仍存在时），用于零解码的后台回落。</summary>
        private static string GetEmergencyImage()
        {
            try
            {
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue(EmergencyImageKey, out object raw)
                    && raw is string uri && !string.IsNullOrEmpty(uri))
                {
                    string folder = Path.Combine(ApplicationData.Current.LocalFolder.Path, TileImageFolder);
                    string name = Path.GetFileName(uri);
                    if (!string.IsNullOrEmpty(name) && File.Exists(Path.Combine(folder, name)))
                    {
                        return uri;
                    }
                }
            }
            catch { }
            return null;
        }

        private static void PushNowPlaying(string image, bool isPlaying, int generation)
        {
            if (generation != _generation) return;
            var updater = TileUpdateManager.CreateTileUpdaterForApplication();
            ClearMobileSchedule(updater);
            updater.EnableNotificationQueue(false);
            updater.Clear();
            updater.Update(CreateNotification(BuildXml(image, isPlaying, true)));
            _currentTilePlaying = isPlaying;
            Helpers.DebugLog.WriteAlways("TILE", "now playing tile pushed");
        }

        /// <summary>磁贴内容模式，持久化保存。</summary>
        public static TileMode Mode
        {
            get
            {
                try
                {
                    object raw = ApplicationData.Current.LocalSettings.Values[ModeKey];
                    return raw is int value && Enum.IsDefined(typeof(TileMode), value)
                        ? (TileMode)value : TileMode.PlaybackPriority;
                }
                catch { return TileMode.PlaybackPriority; }
            }
            set
            {
                try
                {
                    ApplicationData.Current.LocalSettings.Values[ModeKey] = (int)value;
                }
                catch { }
            }
        }

        public static bool HasCachedPhotoTile
        {
            get
            {
                EnsurePhotoCacheLoaded();
                return _photoTileImages.Count > 0;
            }
        }

        /// <summary>把已生成的图片列表持久化，应用重启或后台挂起后仍可直接复用。</summary>
        private static void SavePhotoCache(List<string> images, string sourceKey)
        {
            _photoTileImages = new List<string>(images);
            _photoCacheSourceKey = sourceKey;
            _photoCacheLoaded = true;
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                values[PhotoTileImagesKey] = string.Join("|", images);
                values[PhotoTileSourceKey] = sourceKey ?? string.Empty;
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "save photo cache list failed: " + ex.Message);
            }
        }

        private static void EnsurePhotoCacheLoaded()
        {
            if (_photoCacheLoaded) return;
            _photoCacheLoaded = true;
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                if (values.TryGetValue(PhotoTileSourceKey, out object sourceRaw)
                    && sourceRaw is string sourceText && sourceText.Length > 0)
                {
                    _photoCacheSourceKey = sourceText;
                }
                if (!values.TryGetValue(PhotoTileImagesKey, out object raw)
                    || !(raw is string text) || string.IsNullOrEmpty(text))
                {
                    return;
                }

                string folder = Path.Combine(ApplicationData.Current.LocalFolder.Path, TileImageFolder);
                var restored = new List<string>();
                foreach (string uri in text.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string name = Path.GetFileName(uri);
                    if (!string.IsNullOrEmpty(name) && File.Exists(Path.Combine(folder, name)))
                    {
                        restored.Add(uri);
                    }
                }
                if (restored.Count > 0)
                {
                    _photoTileImages = restored;
                }
                else
                {
                    _photoCacheSourceKey = null;
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "restore photo cache list failed: " + ex.Message);
            }
        }

        private static string TileFolderPath =>
            Path.Combine(ApplicationData.Current.LocalFolder.Path, TileImageFolder);

        private static bool CacheMatchesSource(string sourceKey)
        {
            EnsurePhotoCacheLoaded();
            if (_photoTileImages.Count == 0
                || !string.Equals(_photoCacheSourceKey, sourceKey, StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                string folder = TileFolderPath;
                foreach (string uri in _photoTileImages)
                {
                    string name = Path.GetFileName(uri);
                    if (string.IsNullOrEmpty(name) || !File.Exists(Path.Combine(folder, name)))
                    {
                        return false;
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static List<MediaItem> TakeTilePhotos(IEnumerable<MediaItem> photos)
        {
            return photos?
                .Where(p => p != null && p.Kind == MediaKind.Photo && p.File != null)
                .Take(TileImageCount).ToList() ?? new List<MediaItem>();
        }

        private static string BuildSourceKey(IEnumerable<MediaItem> photos)
        {
            return string.Join("|", photos.Select(p => p.Path ?? string.Empty));
        }

        /// <summary>调用方必须已持有 PhotoCacheLock。单张失败时跳过，避免一张坏图导致整组磁贴失败；
        /// 取消令牌在每张之间检查，进入后台时可立即中止以让位给快速回落。</summary>
        private static async Task<List<string>> DecodeThumbnailsAsync(
            List<MediaItem> list, string sourceKey, Action<string> onFirstImage, CancellationToken ct)
        {
            var images = new List<string>();
            for (int i = 0; i < list.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string uri = await SaveThumbnailAsync(list[i], "slide" + i + ".png");
                    images.Add(uri);
                    if (images.Count == 1)
                    {
                        // 首张就绪即持久化紧急图：之后无论进程是否在后台被冻结，
                        // 下次进入后台/重启都能零解码回落出图片磁贴。
                        SaveEmergencyImage(uri);
                        if (onFirstImage != null)
                        {
                            try { onFirstImage(uri); }
                            catch { }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (ex is OperationCanceledException) throw;
                    Helpers.DebugLog.WriteAlways("TILE",
                        "thumbnail skipped (" + list[i].Title + "): " + ex.Message);
                }
            }
            if (images.Count == 0)
            {
                throw new InvalidOperationException("no tile thumbnails generated");
            }
            SavePhotoCache(images, sourceKey);
            return images;
        }

        /// <summary>后台/低速设备上首张缩略图就绪后立即先推一张静态图片，后续再替换为完整 Photos 模板。</summary>
        private static void PushSinglePhotoPreview(string image)
        {
            try
            {
                var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                ClearMobileSchedule(updater);
                updater.EnableNotificationQueue(false);
                var notification = CreateNotification(BuildSingleImageXml(image));
                notification.ExpirationTime = DateTimeOffset.Now.AddDays(7);
                updater.Update(notification);
                Helpers.DebugLog.WriteAlways("TILE", "photo tile preview pushed");
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "photo tile preview failed: " + ex.Message);
            }
        }

        /// <summary>
        /// 预先解码并保存图片磁贴缩略图（前台调用）。
        /// 供「播放优先」模式在播放期间 / 媒体库加载完成后预热；
        /// 应用进入后台时可直接套用缓存推送，无需在挂起期限内赶工。
        /// 后台/挂起路径请使用 <see cref="PushIdlePhotoTileAsync"/>，不要在期限内解码整组图片。
        /// </summary>
        public static async Task<bool> PreparePhotoTileCacheAsync(IEnumerable<MediaItem> photos)
        {
            var list = TakeTilePhotos(photos);
            if (list.Count == 0) return false;
            string sourceKey = BuildSourceKey(list);

            await PhotoCacheLock.WaitAsync();
            try
            {
                var ct = BeginDecode();
                if (CacheMatchesSource(sourceKey))
                {
                    Helpers.DebugLog.WriteAlways("TILE", "photo tile cache up to date");
                    return true;
                }
                var images = await DecodeThumbnailsAsync(list, sourceKey, null, ct);
                Helpers.DebugLog.WriteAlways("TILE", "photo tile cache prepared, images=" + images.Count);
                return true;
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "photo tile cache prepare failed: " + ex.Message);
                return false;
            }
            finally
            {
                PhotoCacheLock.Release();
            }
        }

        /// <summary>
        /// 无播放任务时的图片磁贴快速回落（进入后台 / 挂起 / 退出路径专用），按优先级三级兜底：
        /// 1) 完整轮播缓存 → 零解码直接套用；
        /// 2) 紧急单图（历史会话成功解码过的第一张）→ 零解码推送单图磁贴；
        /// 3) 什么都没有 → 现场解码一张（坏图快速跳过，最多尝试 3 张）推送并持久化为紧急图。
        /// Windows 10 Mobile 上从 EnteredBackground/Suspending 到进程冻结只有数秒执行期，
        /// 这里绝不现场解码整组图片，并且会先取消在途的整组解码，不让它占满期限、长期持有缓存锁。
        /// 返回 true 表示磁贴已切换为图片。
        /// </summary>
        public static async Task<bool> PushIdlePhotoTileAsync(IEnumerable<MediaItem> photos)
        {
            // 进入后台/挂起：先打断进行中的整组解码，释放执行期限。
            CancelPendingDecodes();

            EnsurePhotoCacheLoaded();
            if (_photoTileImages.Count > 0)
            {
                ApplyCachedPhotoTile();
                return true;
            }

            string emergency = GetEmergencyImage();
            if (emergency != null)
            {
                PushIdleSingleImage(emergency);
                return true;
            }

            var list = TakeTilePhotos(photos);
            if (list.Count == 0)
            {
                Helpers.DebugLog.WriteAlways("TILE",
                    "idle tile fallback has no photos (library not ready or empty)");
                return false;
            }

            await PhotoCacheLock.WaitAsync();
            try
            {
                // 等锁期间前台路径可能已经生成缓存/紧急图，拿到锁后再查一次。
                EnsurePhotoCacheLoaded();
                if (_photoTileImages.Count > 0)
                {
                    ApplyCachedPhotoTile();
                    return true;
                }
                emergency = GetEmergencyImage();
                if (emergency != null)
                {
                    PushIdleSingleImage(emergency);
                    return true;
                }

                var ct = BeginDecode();
                int generation = NextGeneration();
                StopTimedRotation();
                _currentTileTitle = null;
                _currentTileArtist = null;
                _currentTilePlaying = null;
                // 最多尝试 3 张：坏图通常立刻抛异常（不耗时），
                // 而正常解码一张的耗时已接近挂起期限，不能无限制重试。
                string uri = null;
                foreach (var photo in list.Take(3))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        uri = await SaveThumbnailAsync(photo, IdleImageName);
                        break;
                    }
                    catch (Exception ex)
                    {
                        Helpers.DebugLog.WriteAlways("TILE",
                            "idle thumbnail skipped (" + photo.Title + "): " + ex.Message);
                    }
                }
                if (uri == null || generation != _generation) return false;
                SaveEmergencyImage(uri);
                PushSinglePhotoPreview(uri);
                Helpers.DebugLog.WriteAlways("TILE", "idle photo tile pushed from single decode");
                return true;
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "idle photo tile failed: " + ex.Message);
                return false;
            }
            finally
            {
                PhotoCacheLock.Release();
            }
        }

        /// <summary>推送一张已就绪的单图磁贴并作废在途推送（进入后台 / 紧急回落用）。</summary>
        private static void PushIdleSingleImage(string image)
        {
            try
            {
                StopTimedRotation();
                _currentTileTitle = null;
                _currentTileArtist = null;
                _currentTilePlaying = null;
                NextGeneration();
                PushSinglePhotoPreview(image);
                Helpers.DebugLog.WriteAlways("TILE", "idle photo tile pushed (cached single image)");
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "idle single image push failed: " + ex.Message);
            }
        }

        /// <summary>
        /// 用持久化缓存恢复图片磁贴；缓存为空时退而推送紧急单图。
        /// 返回 true 表示已推送（调用方可据此跳过现场解码）。
        /// </summary>
        public static bool ApplyCachedOrEmergencyPhotoTile()
        {
            EnsurePhotoCacheLoaded();
            if (_photoTileImages.Count > 0)
            {
                ApplyCachedPhotoTile();
                return true;
            }
            string emergency = GetEmergencyImage();
            if (emergency != null)
            {
                PushIdleSingleImage(emergency);
                return true;
            }
            return false;
        }

        /// <summary>
        /// 推送图片轮播。桌面端不超过 12 张时推单条 Photos 演示模板通知，超过时按 12 张一组拆为
        /// 最多 5 组经通知队列轮换（桌面端自定义间隔使用应用内计时器，不受此限制）；
        /// Windows 10 Mobile 走 <see cref="PushMobilePhotosSlideshow"/> 的系统预排路径
        ///（仅小磁贴逐帧换单图，Medium / Wide / Large 继续用原 Photos 分组）。
        /// </summary>
        private static void PushPhotosSlideshow(TileUpdater updater, List<string> images)
        {
            if (Helpers.UwpCompat.IsMobile)
            {
                PushMobilePhotosSlideshow(updater, images);
                return;
            }

            if (images.Count <= PerNotificationImages)
            {
                updater.EnableNotificationQueue(false);
                updater.Clear();
                var single = CreateNotification(BuildPhotosXml(images));
                single.ExpirationTime = DateTimeOffset.Now.AddDays(7);
                updater.Update(single);
                return;
            }

            updater.EnableNotificationQueue(true);
            updater.Clear();
            int groups = Math.Min(MaxQueuedNotifications,
                (int)Math.Ceiling(images.Count / (double)PerNotificationImages));
            for (int g = 0; g < groups; g++)
            {
                var group = images.Skip(g * PerNotificationImages).Take(PerNotificationImages).ToList();
                if (group.Count == 0) break;
                var notification = CreateNotification(BuildPhotosXml(group));
                notification.ExpirationTime = DateTimeOffset.Now.AddDays(7);
                updater.Update(notification);
            }
            Helpers.DebugLog.WriteAlways("TILE",
                "photo slideshow queue pushed, groups=" + groups + ", perNotification=" + PerNotificationImages);
        }

        /// <summary>
        /// Windows 10 Mobile 的系统默认图片轮播：
        /// TileSmall 不按 Photos 模板渲染，也不随系统通知队列轮换；若沿用队列，小磁贴会出现
        /// 只显示一/两张后停住。这里保持 Medium / Wide / Large 原有的 Photos 模板与原分组划分，
        /// 改由系统预排通知逐帧驱动：TileSmall 每帧换成下一张单图，其余尺寸继续显示原分组。
        /// </summary>
        private static void PushMobilePhotosSlideshow(TileUpdater updater, List<string> images)
        {
            if (images == null || images.Count == 0) return;
            int seconds = RotationInterval > 0 ? RotationInterval : MobileSystemIntervalSeconds;
            ApplyMobilePhotoRotation(updater, images, seconds);
            Helpers.DebugLog.WriteAlways("TILE",
                "mobile photo slideshow applied (scheduled), images=" + images.Count + ", interval=" + seconds + "s");
        }

        /// <summary>用上次已生成的图片重新推送磁贴，避免重复解码原图。</summary>
        public static void ApplyCachedPhotoTile()
        {
            EnsurePhotoCacheLoaded();
            if (_photoTileImages.Count == 0) return;
            try
            {
                // 自定义间隔模式下只显示单张静态图片；优先保留当前轮播画面，避免回到第一张。
                string primary = _photoTileImages[0];
                if (RotationInterval > 0 && _rotationImages.Count > 0)
                {
                    int count = _rotationImages.Count;
                    int current = ((_rotationIndex - 1) % count + count) % count;
                    primary = _rotationImages[current];
                }
                var images = new List<string>(_photoTileImages);
                StopTimedRotation();
                _currentTileTitle = null;
                _currentTileArtist = null;
                _currentTilePlaying = null;
                NextGeneration();
                var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                if (Helpers.UwpCompat.IsMobile)
                {
                    // 移动端：保留或建立系统预排轮换；同一配置且预排仍充足时跳过，避免挂起时清空重建。
                    int seconds = RotationInterval > 0 ? RotationInterval : MobileSystemIntervalSeconds;
                    ApplyMobilePhotoRotation(updater, images, seconds);
                    Helpers.DebugLog.WriteAlways("TILE",
                        "cached mobile photo tile applied, images=" + images.Count + ", interval=" + seconds + "s");
                    return;
                }
                if (RotationInterval > 0)
                {
                    // 桌面端自定义间隔：后台/离开前台时固定当前画面为单张。
                    updater.EnableNotificationQueue(false);
                    var pinned = CreateNotification(BuildSingleImageXml(primary));
                    pinned.ExpirationTime = DateTimeOffset.Now.AddDays(7);
                    updater.Update(pinned);
                }
                else
                {
                    // 桌面端系统默认间隔：完整轮播（超过 12 张时分组经通知队列轮换）。
                    PushPhotosSlideshow(updater, images);
                }
                Helpers.DebugLog.WriteAlways("TILE", "cached photo tile applied, images=" + images.Count);
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "cached photo tile failed: " + ex.Message);
            }
        }

        /// <summary>0 = 使用系统默认节奏（桌面端为 Photos 模板，移动端小磁贴按 10 秒预排）；>0 = 自定义轮换间隔秒数（桌面端为应用内计时器，移动端为系统预排间隔）。</summary>
        public static int RotationInterval
        {
            get
            {
                try
                {
                    object raw = ApplicationData.Current.LocalSettings.Values[IntervalKey];
                    return raw is int value ? value : 0;
                }
                catch { return 0; }
            }
            set
            {
                try
                {
                    ApplicationData.Current.LocalSettings.Values[IntervalKey] = value;
                    if (_rotationTimer != null && value > 0)
                    {
                        _rotationTimer.Interval = TimeSpan.FromSeconds(value);
                    }
                }
                catch { }
            }
        }

        /// <summary>更新为正在播放磁贴。</summary>
        public static async Task UpdateNowPlayingAsync(MediaItem item, bool isPlaying)
        {
            if (item == null || item.File == null)
            {
                Clear();
                return;
            }
            try
            {
                Helpers.DebugLog.WriteAlways("TILE", "UpdateNowPlaying: " + item.Title);
                StopTimedRotation();

                // 先立即推送一次（用已缓存的封面），让磁贴马上切到正在播放；
                // 再保存新封面后推送最终版本。
                _currentTileTitle = XmlEscape(item.Title ?? item.File.DisplayName);
                _currentTileArtist = XmlEscape(item.Subtitle ?? string.Empty);
                int generation = NextGeneration();
                PushNowPlaying(CurrentImage, isPlaying, generation);

                string image = await SaveThumbnailAsync(item, "nowplaying.png");
                if (generation == _generation)
                {
                    PushNowPlaying(image, isPlaying, generation);
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "now playing failed: " + ex.Message);
            }
        }

        /// <summary>
        /// 只更新播放/暂停状态，复用已保存的封面；状态未变化时不重复推送，减少移动端无效通知。
        /// 注意：播放进度事件也会触发 StateChanged，若不按状态去重，磁贴会在播放阶段不停重播更新动画。
        /// </summary>
        public static void UpdatePlayStatus(bool isPlaying)
        {
            if (_currentTileTitle == null) return;
            if (_currentTilePlaying == isPlaying) return;
            try
            {
                var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                updater.Update(CreateNotification(BuildXml(CurrentImage, isPlaying, true)));
                _currentTilePlaying = isPlaying;
                Helpers.DebugLog.WriteAlways("TILE", "play status tile updated: " + (isPlaying ? "playing" : "paused"));
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "status update failed: " + ex.Message);
            }
        }

        /// <summary>按设置推送图片磁贴：桌面端系统默认用 Photos 模板、自定义间隔用应用内定时轮换；移动端用系统预排（默认保留 Photos 分组、自定义为单图）。</summary>
        public static Task ApplyPhotoTileAsync(IEnumerable<MediaItem> photos, bool useCacheIfReady = false)
        {
            return RotationInterval > 0
                ? StartTimedRotationAsync(photos, useCacheIfReady)
                : StartPhotoSlideshowAsync(photos, useCacheIfReady);
        }

        /// <summary>
        /// 图片磁贴：桌面端所有尺寸使用 Photos 模板（hint-presentation="photos"），
        /// 由 Windows 原生缩放 + 淡入淡出循环播放，最多 12 张；Windows 10 Mobile 改用
        /// 小磁贴单张全幅图片 + 系统预排更新轮换（其余尺寸保留 Photos 分组），详见 <see cref="PushMobilePhotosSlideshow"/>。
        /// </summary>
        public static async Task StartPhotoSlideshowAsync(IEnumerable<MediaItem> photos, bool useCacheIfReady = false)
        {
            var list = TakeTilePhotos(photos);
            if (list.Count == 0) return;
            string sourceKey = BuildSourceKey(list);

            try
            {
                int generation = NextGeneration();
                StopTimedRotation();
                _currentTileTitle = null;
                _currentTileArtist = null;
                _currentTilePlaying = null;

                List<string> images;
                await PhotoCacheLock.WaitAsync();
                try
                {
                    var ct = BeginDecode();
                    if (useCacheIfReady && CacheMatchesSource(sourceKey))
                    {
                        images = new List<string>(_photoTileImages);
                    }
                    else
                    {
                        images = await DecodeThumbnailsAsync(list, sourceKey, first =>
                        {
                            if (generation == _generation) PushSinglePhotoPreview(first);
                        }, ct);
                    }
                }
                finally
                {
                    PhotoCacheLock.Release();
                }

                if (generation != _generation) return;

                var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                PushPhotosSlideshow(updater, images);

                Helpers.DebugLog.WriteAlways("TILE", "photo tile pushed, images=" + images.Count);
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "slideshow failed: " + ex.Message);
            }
        }

        /// <summary>按自定义间隔在应用内定时轮换图片（应用挂起/退出后停止）。</summary>
        public static async Task StartTimedRotationAsync(IEnumerable<MediaItem> photos, bool useCacheIfReady = false)
        {
            var list = TakeTilePhotos(photos);
            if (list.Count == 0) return;
            string sourceKey = BuildSourceKey(list);

            try
            {
                int generation = NextGeneration();
                StopTimedRotation();
                _currentTileTitle = null;
                _currentTileArtist = null;
                _currentTilePlaying = null;

                List<string> images;
                await PhotoCacheLock.WaitAsync();
                try
                {
                    var ct = BeginDecode();
                    if (useCacheIfReady && CacheMatchesSource(sourceKey))
                    {
                        images = new List<string>(_photoTileImages);
                    }
                    else
                    {
                        images = await DecodeThumbnailsAsync(list, sourceKey, first =>
                        {
                            if (generation == _generation) PushSinglePhotoPreview(first);
                        }, ct);
                    }
                }
                finally
                {
                    PhotoCacheLock.Release();
                }

                if (generation != _generation) return;

                _rotationImages = new List<string>(images);
                _rotationIndex = 0;
                int seconds = RotationInterval;
                if (seconds <= 0) seconds = 10;

                if (Helpers.UwpCompat.IsMobile)
                {
                    // 移动端不用前台 DispatcherTimer（切到开始屏幕后应用会挂起），改由系统预排更新（单图模式）。
                    var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                    ApplyMobilePhotoRotation(updater, images, seconds);
                    Helpers.DebugLog.WriteAlways("TILE",
                        "timed rotation scheduled (mobile), interval=" + seconds + "s, images=" + images.Count);
                    return;
                }

                PushCurrentRotationImage();
                StartRotationTimer(seconds);

                Helpers.DebugLog.WriteAlways("TILE",
                    "timed rotation started, interval=" + seconds + "s, images=" + images.Count);
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "timed rotation failed: " + ex.Message);
            }
        }

        /// <summary>使用已持久化的图片缓存恢复应用内定时轮换（重启/回到前台时复用，不重新解码）。</summary>
        public static async Task<bool> ResumeTimedRotationFromCacheAsync()
        {
            await PhotoCacheLock.WaitAsync();
            try
            {
                EnsurePhotoCacheLoaded();
                if (_photoTileImages.Count == 0) return false;

                NextGeneration();
                StopTimedRotation();
                _currentTileTitle = null;
                _currentTileArtist = null;
                _currentTilePlaying = null;
                _rotationImages = new List<string>(_photoTileImages);
                _rotationIndex = 0;
                int seconds = RotationInterval;
                if (seconds <= 0) seconds = 10;

                if (Helpers.UwpCompat.IsMobile)
                {
                    // 同一配置且系统预排仍充足时 ApplyMobilePhotoRotation 会直接跳过，不打断当前画面。
                    var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                    ApplyMobilePhotoRotation(updater, _rotationImages, seconds);
                    Helpers.DebugLog.WriteAlways("TILE",
                        "timed rotation resumed from cache (mobile scheduled), interval=" + seconds + "s, images=" + _rotationImages.Count);
                    return true;
                }

                PushCurrentRotationImage();
                StartRotationTimer(seconds);

                Helpers.DebugLog.WriteAlways("TILE",
                    "timed rotation resumed from cache, interval=" + seconds + "s, images=" + _rotationImages.Count);
                return true;
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "timed rotation resume failed: " + ex.Message);
                return false;
            }
            finally
            {
                PhotoCacheLock.Release();
            }
        }

        private static void StartRotationTimer(int seconds)
        {
            _rotationTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(seconds)
            };
            _rotationTimer.Tick += (s, e) => PushCurrentRotationImage();
            _rotationTimer.Start();
        }

        public static void StopTimedRotation()
        {
            if (_rotationTimer != null)
            {
                _rotationTimer.Stop();
                _rotationTimer = null;
                Helpers.DebugLog.WriteAlways("TILE", "timed rotation stopped");
            }
            _rotationImages.Clear();
        }

        private static void PushCurrentRotationImage()
        {
            if (_rotationImages.Count == 0) return;
            string image = _rotationImages[_rotationIndex % _rotationImages.Count];
            _rotationIndex = (_rotationIndex + 1) % _rotationImages.Count;

            try
            {
                var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                updater.EnableNotificationQueue(false);
                updater.Update(CreateNotification(BuildSingleImageXml(image)));
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "rotation push failed: " + ex.Message);
            }
        }

        /// <summary>
        /// 移动端原有分组划分（每条 Photos 模板按顺序取 9 张、最多 5 组 / 45 张），
        /// 与原通知队列的拆分方式保持一致，让 Medium / Wide / Large 继续显示相同分组。
        /// </summary>
        private static List<List<string>> BuildMobilePhotoGroups(List<string> images)
        {
            var groups = new List<List<string>>();
            if (images == null || images.Count == 0) return groups;

            int usable = Math.Min(images.Count, MobilePerNotificationImages * MaxQueuedNotifications);
            if (usable < images.Count)
            {
                Helpers.DebugLog.WriteAlways("TILE",
                    "mobile photo slideshow capped at " + usable + " images for Photos bindings (requested " + images.Count + ")");
            }
            int groupCount = Math.Max(1, Math.Min(MaxQueuedNotifications,
                (int)Math.Ceiling(usable / (double)MobilePerNotificationImages)));
            for (int g = 0; g < groupCount; g++)
            {
                var group = images.Skip(g * MobilePerNotificationImages)
                    .Take(MobilePerNotificationImages).ToList();
                if (group.Count > 0) groups.Add(group);
            }
            return groups;
        }

        /// <summary>
        /// 把一组图片按偏移量轮转，保证每次预排重新播放 Photos 模板时从组内不同图片开始，
        /// 避免组内靠后的图片永远轮不到显示。
        /// </summary>
        private static List<string> RotateGroupOrder(List<string> group, int offset)
        {
            int count = group.Count;
            if (count <= 1) return group;
            offset = ((offset % count) + count) % count;
            if (offset == 0) return group;
            var rotated = new List<string>(count);
            rotated.AddRange(group.Skip(offset));
            rotated.AddRange(group.Take(offset));
            return rotated;
        }

        /// <summary>预排配置键使用稳定哈希，避免把整组图片 URI 写进 LocalSettings 造成值过长。</summary>
        private static string BuildMobilePhotoStateKey(string modeTag, int seconds, List<string> images)
        {
            ulong hash = 14695981039346656037UL;
            foreach (string image in images)
            {
                if (image == null) continue;
                for (int c = 0; c < image.Length; c++)
                {
                    hash ^= (ulong)image[c];
                    hash *= 1099511628211UL;
                }
                hash ^= (ulong)'|';
                hash *= 1099511628211UL;
            }
            return modeTag + "#" + seconds + "#" + images.Count + "#" + hash.ToString("X16");
        }

        /// <summary>
        /// 仅移动端使用：立即推送第一帧，再通过 ScheduledTileNotification 预排后续更新。
        /// - 系统默认间隔（RotationInterval == 0）：TileSmall 轮换全部单图，Medium / Wide / Large
        ///   继续按原分组使用 Photos 模板（每组出现时轮转起始顺序，避免反复重置只显示组内前几张）；
        /// - 自定义间隔：沿用原前台 DispatcherTimer 的单图模板与所选秒数，所有尺寸仍按原顺序轮换，
        ///   只是改由系统预排驱动，应用挂起后不中断。
        /// 同一模式/图片/间隔配置且预排仍充足时直接跳过重建，避免进入后台/挂起时清空重来。
        /// </summary>
        private static void ApplyMobilePhotoRotation(TileUpdater updater, List<string> images, int seconds)
        {
            if (images == null || images.Count == 0) return;
            seconds = Math.Max(1, seconds);
            bool singleImageMode = RotationInterval > 0;
            string modeTag = singleImageMode ? "single" : "photos";
            var groups = singleImageMode ? null : BuildMobilePhotoGroups(images);
            string key = BuildMobilePhotoStateKey(modeTag, seconds, images);
            EnsureMobilePhotoStateLoaded();

            long requiredEndUtcTicks = DateTimeOffset.UtcNow.UtcDateTime
                .AddSeconds((double)seconds * MobileMinRemainingScheduled).Ticks;
            bool stillActive = string.Equals(_mobilePhotoKey, key, StringComparison.Ordinal)
                && _mobilePhotoScheduleEndUtcTicks > requiredEndUtcTicks
                && (images.Count <= 1 || HasMobileSchedule(updater));
            if (stillActive)
            {
                Helpers.DebugLog.WriteAlways("TILE",
                    "mobile photo tile already active, skip rebuild, mode=" + modeTag + ", images=" + images.Count + ", interval=" + seconds + "s");
                return;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            ClearMobileSchedule(updater);
            updater.EnableNotificationQueue(false);
            updater.Clear();

            DateTimeOffset now = DateTimeOffset.Now;
            string firstXml = singleImageMode
                ? BuildSingleImageXml(images[0])
                : BuildPhotosXml(groups[0], images[0]);
            var first = CreateNotification(firstXml);
            first.ExpirationTime = now.AddDays(7);
            updater.Update(first);

            int scheduled = 0;
            long scheduleEndUtcTicks = 0;
            if (images.Count > 1)
            {
                // ScheduledTileNotification.Id 最长 16 字符；加批次前缀避免与残留的旧计划冲突。
                string batch = (DateTime.UtcNow.Ticks % 1000000000000L).ToString("D12");
                int groupCount = groups != null && groups.Count > 0 ? groups.Count : 1;
                for (int i = 1; i <= MobileScheduledNotificationCount; i++)
                {
                    try
                    {
                        string xml;
                        if (singleImageMode)
                        {
                            xml = BuildSingleImageXml(images[i % images.Count]);
                        }
                        else
                        {
                            // 小磁贴按全部图片单图轮换；Medium / Wide / Large 保持原有 Photos 分组。
                            string smallImage = images[i % images.Count];
                            int groupIndex = i % groupCount;
                            int groupOccurrence = i / groupCount;
                            var group = RotateGroupOrder(groups[groupIndex], groupOccurrence);
                            xml = BuildPhotosXml(group, smallImage);
                        }
                        var document = CreateXmlDocument(xml);
                        // 每次取当前时间，避免低端机循环耗时较长时首条预排时间落到过去导致失败。
                        DateTimeOffset delivery = DateTimeOffset.Now.AddSeconds((double)seconds * i);
                        var planned = new ScheduledTileNotification(document, delivery)
                        {
                            Id = batch + i.ToString("D3"),
                            ExpirationTime = delivery.AddDays(7)
                        };
                        updater.AddToSchedule(planned);
                        scheduled++;
                        scheduleEndUtcTicks = delivery.UtcDateTime.Ticks;
                    }
                    catch (Exception ex)
                    {
                        Helpers.DebugLog.WriteAlways("TILE",
                            "mobile schedule stopped at " + scheduled + "/" + MobileScheduledNotificationCount + ": " + ex.Message);
                        break;
                    }
                }
            }
            else
            {
                // 单图无需预排：记录到与当前磁贴 7 天有效期一致，重复应用时跳过无意义的重复推送。
                scheduleEndUtcTicks = now.AddDays(7).UtcDateTime.Ticks;
            }

            SaveMobilePhotoState(key, scheduleEndUtcTicks);
            sw.Stop();
            Helpers.DebugLog.WriteAlways("TILE",
                "mobile scheduled photo tile active, mode=" + modeTag + ", images=" + images.Count +
                ", groups=" + (groups != null ? groups.Count : 0) + ", interval=" + seconds +
                "s, scheduled=" + scheduled + ", endUtc=" + scheduleEndUtcTicks +
                ", elapsedMs=" + sw.ElapsedMilliseconds);
        }

        private static void EnsureMobilePhotoStateLoaded()
        {
            if (_mobilePhotoStateLoaded) return;
            _mobilePhotoStateLoaded = true;
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                if (values.TryGetValue(MobileScheduleKeySetting, out object keyRaw) && keyRaw is string key)
                {
                    _mobilePhotoKey = key;
                }
                if (values.TryGetValue(MobileScheduleEndSetting, out object endRaw) && endRaw is long end)
                {
                    _mobilePhotoScheduleEndUtcTicks = end;
                }
            }
            catch { }
        }

        private static void SaveMobilePhotoState(string key, long endUtcTicks)
        {
            _mobilePhotoKey = key;
            _mobilePhotoScheduleEndUtcTicks = endUtcTicks;
            _mobilePhotoStateLoaded = true;
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                values[MobileScheduleKeySetting] = key ?? string.Empty;
                values[MobileScheduleEndSetting] = endUtcTicks;
            }
            catch { }
        }

        private static bool HasMobileSchedule(TileUpdater updater)
        {
            try
            {
                return updater.GetScheduledTileNotifications().Count > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>清除移动端预排的后续磁贴更新（否则离开图片轮播后预排更新仍会覆盖当前磁贴）。
        /// 桌面端直接返回，保证不影响既有磁贴调度。</summary>
        private static void ClearMobileSchedule(TileUpdater updater)
        {
            if (!Helpers.UwpCompat.IsMobile) return;

            _mobilePhotoKey = null;
            _mobilePhotoScheduleEndUtcTicks = 0;
            _mobilePhotoStateLoaded = true;
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                values.Remove(MobileScheduleKeySetting);
                values.Remove(MobileScheduleEndSetting);
            }
            catch { }

            try
            {
                var scheduled = updater.GetScheduledTileNotifications();
                if (scheduled == null || scheduled.Count == 0) return;
                int removed = 0;
                int failed = 0;
                foreach (var item in scheduled.ToList())
                {
                    try
                    {
                        updater.RemoveFromSchedule(item);
                        removed++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Helpers.DebugLog.WriteAlways("TILE", "remove scheduled tile failed: " + ex.Message);
                    }
                }
                Helpers.DebugLog.WriteAlways("TILE",
                    "mobile schedule cleared, removed=" + removed + ", failed=" + failed);
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "clear mobile schedule failed: " + ex.Message);
            }
        }

        /// <summary>诊断用：推送一张包内已知可用的图片，验证磁贴通道本身。</summary>
        public static void PushTestTile()
        {
            try
            {
                // 测试磁贴应保持在屏幕上，先停掉轮换并作废在途推送，避免下一拍/迟到的推送覆盖它。
                StopTimedRotation();
                NextGeneration();
                _currentTileTitle = null;
                _currentTileArtist = null;
                _currentTilePlaying = null;
                string image = "ms-appx:///Assets/LargeTile.scale-100.png";
                var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                ClearMobileSchedule(updater);
                updater.EnableNotificationQueue(false);
                updater.Clear();
                // 移动端用单图模板验证磁贴通道与小磁贴渲染，避免 Photos 模板本身干扰诊断。
                string xml = Helpers.UwpCompat.IsMobile
                    ? BuildSingleImageXml(image)
                    : BuildPhotosXml(new[] { image });
                updater.Update(CreateNotification(xml));
                Helpers.DebugLog.WriteAlways("TILE", "test tile pushed, mobile=" + Helpers.UwpCompat.IsMobile);
            }
            catch (Exception ex)
            {
                Helpers.DebugLog.WriteAlways("TILE", "test tile failed: " + ex.Message);
            }
        }

        /// <summary>清除磁贴内容。</summary>
        public static void Clear()
        {
            try
            {
                StopTimedRotation();
                NextGeneration();
                _currentTileTitle = null;
                _currentTileArtist = null;
                _currentTilePlaying = null;
                var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                ClearMobileSchedule(updater);
                updater.EnableNotificationQueue(false);
                updater.Clear();
            }
            catch { }
        }

        private static string BuildXml(string image, bool isPlaying, bool includeLarge)
        {
            string status = isPlaying ? "正在播放" : "已暂停";
            string title = _currentTileTitle ?? string.Empty;
            string artist = _currentTileArtist ?? string.Empty;

            return "<tile><visual version=\"3\" branding=\"name\">" +
                "<binding template=\"TileSmall\">" +
                "  <image src=\"" + image + "\" placement=\"background\"/>" +
                "</binding>" +
                "<binding template=\"TileMedium\" hint-overlay=\"30\" hint-textStacking=\"top\">" +
                "  <image src=\"" + image + "\" placement=\"background\"/>" +
                "  <group><subgroup>" +
                "    <text hint-style=\"caption\">" + title + "</text>" +
                "    <text hint-style=\"captionSubtle\">" + artist + "</text>" +
                "    <text hint-style=\"captionSubtle\">" + status + "</text>" +
                "  </subgroup></group>" +
                "</binding>" +
                "<binding template=\"TileWide\" hint-overlay=\"30\" hint-textStacking=\"top\">" +
                "  <image src=\"" + image + "\" placement=\"background\"/>" +
                "  <group><subgroup>" +
                "    <text hint-style=\"caption\">" + title + "</text>" +
                "    <text hint-style=\"captionSubtle\">" + artist + " · " + status + "</text>" +
                "  </subgroup></group>" +
                "</binding>" +
                (includeLarge
                    ? "<binding template=\"TileLarge\" hint-overlay=\"35\" hint-textStacking=\"bottom\">" +
                      "  <image src=\"" + image + "\" placement=\"background\"/>" +
                      "  <group><subgroup hint-weight=\"1\">" +
                      "    <text hint-style=\"title\" hint-maxLines=\"1\">" + title + "</text>" +
                      "    <text hint-style=\"captionSubtle\" hint-maxLines=\"1\">" + artist + " · " + status + "</text>" +
                      "  </subgroup></group>" +
                      "</binding>"
                    : string.Empty) +
                "</visual></tile>";
        }

        private static string BuildSingleImageXml(string image)
        {
            return "<tile><visual version=\"3\" branding=\"none\">" +
                "<binding template=\"TileSmall\"><image src=\"" + image + "\" placement=\"background\"/></binding>" +
                "<binding template=\"TileMedium\"><image src=\"" + image + "\" placement=\"background\"/></binding>" +
                "<binding template=\"TileWide\"><image src=\"" + image + "\" placement=\"background\"/></binding>" +
                "<binding template=\"TileLarge\"><image src=\"" + image + "\" placement=\"background\"/></binding>" +
                "</visual></tile>";
        }

        private static string BuildPhotosXml(IEnumerable<string> images, string mobileSmallImage = null)
        {
            var list = images as IList<string> ?? new List<string>(images);
            string items = string.Empty;
            foreach (string image in list)
            {
                items += "<image src=\"" + image + "\"/>";
            }

            if (Helpers.UwpCompat.IsMobile)
            {
                // Windows 10 Mobile 的 TileSmall 不按 hint-presentation="photos" 渲染：
                // Photos 模板里的多个 <image> 会被当成普通自适应内联元素纵向堆叠。
                // 小磁贴单独发送单张 placement="background" 图片；系统预排时可通过
                // mobileSmallImage 指定当前小磁贴图片，Medium / Wide / Large 仍用 Photos 模板。
                string smallSource = !string.IsNullOrEmpty(mobileSmallImage)
                    ? mobileSmallImage
                    : (list.Count > 0 ? list[0] : null);
                string small = smallSource != null
                    ? "<binding template=\"TileSmall\"><image src=\"" + smallSource + "\" placement=\"background\"/></binding>"
                    : "<binding template=\"TileSmall\"/>";
                return "<tile><visual version=\"3\" branding=\"none\">" +
                    small +
                    "<binding template=\"TileMedium\" hint-presentation=\"photos\">" + items + "</binding>" +
                    "<binding template=\"TileWide\" hint-presentation=\"photos\">" + items + "</binding>" +
                    "<binding template=\"TileLarge\" hint-presentation=\"photos\">" + items + "</binding>" +
                    "</visual></tile>";
            }

            return "<tile><visual version=\"3\" branding=\"none\">" +
                "<binding template=\"TileSmall\" hint-presentation=\"photos\">" + items + "</binding>" +
                "<binding template=\"TileMedium\" hint-presentation=\"photos\">" + items + "</binding>" +
                "<binding template=\"TileWide\" hint-presentation=\"photos\">" + items + "</binding>" +
                "<binding template=\"TileLarge\" hint-presentation=\"photos\">" + items + "</binding>" +
                "</visual></tile>";
        }

        private static async Task<string> SaveThumbnailAsync(MediaItem item, string name)
        {
            var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
                TileImageFolder, CreationCollisionOption.OpenIfExists);
            var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);

            try
            {
                long size = await WriteShellThumbnailAsync(item, file);
                Helpers.DebugLog.WriteAlways("TILE", "thumbnail " + name + " size=" + size);
            }
            catch (Exception ex)
            {
                // 系统缩略图服务失败或返回空流时（Windows 10 Mobile 对图片并不总是可靠），
                // 直接解码原图重编码为 PNG，保证磁贴一定有可用图片。
                Helpers.DebugLog.WriteAlways("TILE",
                    "shell thumbnail failed (" + item.Title + "): " + ex.Message + ", falling back to decoder");
                await WriteDecodedImageAsync(item, file);
                Helpers.DebugLog.WriteAlways("TILE", "thumbnail " + name + " decoded from source");
            }
            return "ms-appdata:///local/" + TileImageFolder + "/" + name;
        }

        /// <summary>走系统缩略图服务取图。失败或空流时抛异常，由调用方走解码器兜底。</summary>
        private static async Task<long> WriteShellThumbnailAsync(MediaItem item, StorageFile file)
        {
            ThumbnailMode mode = item.Kind == MediaKind.Audio ? ThumbnailMode.MusicView
                : item.Kind == MediaKind.Video ? ThumbnailMode.VideosView : ThumbnailMode.PicturesView;

            using (var thumbnail = await item.File.GetThumbnailAsync(mode, 400, ThumbnailOptions.ResizeThumbnail))
            {
                // 移动端冷缩略图缓存下可能返回空流：0 字节文件会让磁贴渲染成空白，按失败处理。
                if (thumbnail == null || thumbnail.Size == 0)
                {
                    throw new InvalidOperationException("thumbnail unavailable");
                }
                using (var input = thumbnail.AsStreamForRead())
                using (var output = await file.OpenStreamForWriteAsync())
                {
                    output.SetLength(0);
                    await input.CopyToAsync(output);
                    if (output.Position == 0)
                    {
                        throw new InvalidOperationException("thumbnail stream empty");
                    }
                    return output.Position;
                }
            }
        }

        /// <summary>解码兜底：不依赖系统缩略图缓存，直接解码原文件并重编码为 ≤400px 的 PNG。</summary>
        private static async Task WriteDecodedImageAsync(MediaItem item, StorageFile file)
        {
            using (var source = await item.File.OpenAsync(FileAccessMode.Read))
            {
                var decoder = await BitmapDecoder.CreateAsync(source);
                uint width = decoder.OrientedPixelWidth;
                uint height = decoder.OrientedPixelHeight;
                uint targetWidth = width > 400 ? 400 : width;
                uint targetHeight = targetWidth == width
                    ? height
                    : Math.Max(1u, (uint)(height * targetWidth / Math.Max(1u, width)));
                var transform = new BitmapTransform
                {
                    ScaledWidth = targetWidth,
                    ScaledHeight = targetHeight,
                    InterpolationMode = BitmapInterpolationMode.Fant
                };
                var pixelData = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Rgba8, BitmapAlphaMode.Premultiplied, transform,
                    ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
                using (var output = await file.OpenAsync(FileAccessMode.ReadWrite))
                {
                    output.Size = 0;
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                    encoder.SetPixelData(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Premultiplied,
                        targetWidth, targetHeight, 96.0, 96.0, pixelData.DetachPixelData());
                    await encoder.FlushAsync();
                }
            }
        }

        private static Windows.Data.Xml.Dom.XmlDocument CreateXmlDocument(string xml)
        {
            var document = new Windows.Data.Xml.Dom.XmlDocument();
            document.LoadXml(xml);
            return document;
        }

        private static TileNotification CreateNotification(string xml)
        {
            return new TileNotification(CreateXmlDocument(xml));
        }

        private static string XmlEscape(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                .Replace("\"", "&quot;").Replace("'", "&apos;");
        }
    }
}
