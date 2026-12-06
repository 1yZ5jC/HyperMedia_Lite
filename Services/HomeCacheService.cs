using System;
using System.Collections.Generic;
using Windows.Storage;

namespace HyperMedia_Lite.Services
{
    /// <summary>
    /// 主页四区（最近播放 / 常听 / 收藏 / 最近添加）的轻量本地缓存。
    /// 启动时先用缓存占位渲染，后台扫描完成后再被真实数据替换。
    /// 每行格式：path|kind|title|subtitle（竖线会转义）。
    /// </summary>
    public static class HomeCacheService
    {
        private const string RecentKeyName = "HomeCacheRecent";
        private const string TopKeyName = "HomeCacheTop";
        private const string FavKeyName = "HomeCacheFav";
        private const string NewKeyName = "HomeCacheNew";

        public sealed class CachedItem
        {
            public string Path;
            public int Kind;      // MediaKind: 0=Audio 1=Video 2=Photo
            public string Title;
            public string Subtitle;
        }

        public static List<CachedItem> Load(string key)
        {
            var result = new List<CachedItem>();
            try
            {
                string raw = ApplicationData.Current.LocalSettings.Values[key] as string;
                if (string.IsNullOrEmpty(raw)) return result;

                foreach (string line in raw.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    // path|kind|title|subtitle
                    int p1 = line.IndexOf('|');
                    if (p1 < 0) continue;
                    int p2 = line.IndexOf('|', p1 + 1);
                    if (p2 < 0) continue;
                    int p3 = line.IndexOf('|', p2 + 1);
                    if (p3 < 0) continue;

                    var entry = new CachedItem
                    {
                        Path = line.Substring(0, p1),
                        Kind = int.TryParse(line.Substring(p1 + 1, p2 - p1 - 1), out int kind) ? kind : 0,
                        Title = line.Substring(p2 + 1, p3 - p2 - 1),
                        Subtitle = p3 + 1 < line.Length ? line.Substring(p3 + 1) : string.Empty
                    };
                    if (!string.IsNullOrEmpty(entry.Path)) result.Add(entry);
                }
            }
            catch { }
            return result;
        }

        public static void Save(string key, IEnumerable<CachedItem> items)
        {
            try
            {
                var lines = new List<string>();
                foreach (var item in items)
                {
                    lines.Add(
                        (item.Path ?? string.Empty).Replace('|', '_') + "|" +
                        item.Kind + "|" +
                        (item.Title ?? string.Empty).Replace('|', '_') + "|" +
                        (item.Subtitle ?? string.Empty).Replace('|', '_'));
                }
                ApplicationData.Current.LocalSettings.Values[key] = string.Join("\n", lines);
            }
            catch { }
        }

        public static string RecentKey => RecentKeyName;
        public static string TopKey => TopKeyName;
        public static string FavKey => FavKeyName;
        public static string NewKey => NewKeyName;
    }
}
