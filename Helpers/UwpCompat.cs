using Windows.Foundation.Metadata;

namespace HyperMedia_Lite.Helpers
{
    /// <summary>
    /// API 版本守卫：部分 XAML / WinRT API 是 14393+ 才引入，编译不报错但低版本运行会崩溃。
    /// </summary>
    public static class UwpCompat
    {
        public static bool HasContractV2 =>
            ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 2);

        public static bool HasContractV3 =>
            ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 3);

        /// <summary>CompactOverlay 画中画模式（14393+）。</summary>
        public static bool HasCompactOverlay =>
            HasContractV3 && ApiInformation.IsEnumNamedValuePresent(
                "Windows.UI.ViewManagement.ApplicationViewMode", "CompactOverlay");

        public static bool HasContractV4 =>
            ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 4);

        /// <summary>
        /// MediaPlayerElement / MediaPlaybackSession 均随 UniversalApiContract v2 (14393) 引入。
        /// 10240 上 XAML 里不能出现 MediaPlayerElement，播放状态需走 MediaPlayer 的旧 API。
        /// </summary>
        public static bool HasModernPlayback => HasContractV2;

        public static bool HasMediaPlayerElement =>
            HasContractV2 && ApiInformation.IsTypePresent("Windows.UI.Xaml.Controls.MediaPlayerElement");

        /// <summary>
        /// Windows 10 Mobile 设备族判定：StatusBar 仅存在于 Mobile 上。
        /// </summary>
        public static bool IsMobile =>
            ApiInformation.IsTypePresent("Windows.UI.ViewManagement.StatusBar");

        /// <summary>桌面设备族：窗口管理 / 拖拽 / 打印等桌面能力的载体。</summary>
        public static bool IsDesktop => !IsMobile;

        // ---- 平台能力开关：功能入口按此逐一显示 / 隐藏，不要在调用点散落设备族判断。 ----

        /// <summary>能否从资源管理器向应用窗口拖放文件（手机没有此类输入来源）。</summary>
        public static bool SupportsExplorerDragDrop => IsDesktop;

        /// <summary>
        /// 能否调整应用窗口视图模式（全屏 / 画中画）：视图模式是桌面窗口概念，
        /// Windows 10 Mobile 上没有可调窗口，即便 API 合同存在也不生效。
        /// </summary>
        public static bool SupportsWindowViewModes => IsDesktop;

        /// <summary>画中画（CompactOverlay，14393+）：API 合同可用且仅在桌面有效。</summary>
        public static bool SupportsPictureInPicture => IsDesktop && HasCompactOverlay;

        /// <summary>窗口全屏模式（TryEnterFullScreenMode）：仅桌面有窗口 chrome 可退出。</summary>
        public static bool SupportsWindowFullscreen => IsDesktop;

        /// <summary>打印入口（PrintManager）：仅桌面提供打印 UI。</summary>
        public static bool SupportsPrint => IsDesktop;

        /// <summary>设置桌面壁纸（UserProfilePersonalizationSettings）：仅桌面存在壁纸。</summary>
        public static bool SupportsWallpaper => IsDesktop;

        /// <summary>桌面歌词悬浮窗（独立窗口 / 多视图）：手机不支持多窗口。</summary>
        public static bool SupportsDesktopLyrics => IsDesktop;
    }
}
