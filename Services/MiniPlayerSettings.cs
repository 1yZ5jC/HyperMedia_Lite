using System;
using Windows.Storage;

namespace HyperMedia_Lite.Services
{
    /// <summary>迷你播放条信息优先级。Auto 会在窄屏优先显示音量。</summary>
    public enum MiniPlayerInfoMode
    {
        Auto,
        Title,
        Volume
    }

    /// <summary>迷你播放条显示设置（本地保存）。</summary>
    public static class MiniPlayerSettings
    {
        private const string ModeKey = "MiniPlayerInfoMode";

        public static MiniPlayerInfoMode Mode
        {
            get
            {
                try
                {
                    if (ApplicationData.Current.LocalSettings.Values.TryGetValue(ModeKey, out object value)
                        && value is string text
                        && Enum.TryParse(text, out MiniPlayerInfoMode mode))
                    {
                        return mode;
                    }
                }
                catch { }
                return MiniPlayerInfoMode.Auto;
            }
            set
            {
                try { ApplicationData.Current.LocalSettings.Values[ModeKey] = value.ToString(); }
                catch { }
            }
        }

        /// <summary>
        /// 窄屏（&lt;641）下是否优先显示音量滑杆、隐藏曲名与艺人。
        /// Auto 选择音量优先；宽屏空间足够，由调用方同时显示两者。
        /// </summary>
        public static bool PreferVolume(MiniPlayerInfoMode mode, double windowWidth)
        {
            switch (mode)
            {
                case MiniPlayerInfoMode.Title:
                    return false;
                case MiniPlayerInfoMode.Volume:
                    return true;
                default:
                    return windowWidth < 641;
            }
        }
    }
}
