using System;
using Windows.Storage;

namespace HyperMedia_Lite.Services
{
    /// <summary>左侧导航栏显示方式。Auto 会按设备形态与窗口宽度自动决定。</summary>
    public enum NavRailMode
    {
        Auto,
        Collapsed,
        Expanded
    }

    /// <summary>导航栏显示设置（本地保存）。</summary>
    public static class NavRailSettings
    {
        private const string ModeKey = "NavRailMode";

        public static NavRailMode Mode
        {
            get
            {
                try
                {
                    if (ApplicationData.Current.LocalSettings.Values.TryGetValue(ModeKey, out object value)
                        && value is string text
                        && Enum.TryParse(text, out NavRailMode mode))
                    {
                        return mode;
                    }
                }
                catch { }
                return NavRailMode.Auto;
            }
            set
            {
                try { ApplicationData.Current.LocalSettings.Values[ModeKey] = value.ToString(); }
                catch { }
            }
        }

        /// <summary>
        /// Auto：手机 / 极窄窗口收起，桌面默认展开；其余模式按用户选择固定。
        /// </summary>
        public static bool IsCollapsed(NavRailMode mode, double windowWidth, bool isMobile)
        {
            switch (mode)
            {
                case NavRailMode.Collapsed:
                    return true;
                case NavRailMode.Expanded:
                    return false;
                default:
                    return isMobile || windowWidth < 480;
            }
        }
    }
}
