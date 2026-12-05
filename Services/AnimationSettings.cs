using Windows.Storage;

namespace HyperMedia_Lite.Services
{
    /// <summary>界面动画设置（本地保存）。菜单过渡等 UI 动画的共用开关。</summary>
    public static class AnimationSettings
    {
        private const string MenuAnimationKey = "MenuAnimationMode";

        public static string MenuAnimationMode
        {
            get => ApplicationData.Current.LocalSettings.Values.TryGetValue(MenuAnimationKey, out object value)
                && value is string text ? text : "Fast";
            set => ApplicationData.Current.LocalSettings.Values[MenuAnimationKey] = value;
        }

        /// <summary>菜单弹出时长（毫秒）。</summary>
        public static int MenuOpenMilliseconds
        {
            get
            {
                switch (MenuAnimationMode)
                {
                    case "Off": return 0;
                    case "UltraFast": return 90;
                    default: return 140;
                }
            }
        }

        /// <summary>菜单收起时长（毫秒）。</summary>
        public static int MenuCloseMilliseconds
        {
            get
            {
                switch (MenuAnimationMode)
                {
                    case "Off": return 0;
                    case "UltraFast": return 70;
                    default: return 110;
                }
            }
        }


        /// <summary>是否播放菜单过渡动画。</summary>
        public static bool MenuAnimationEnabled => MenuAnimationMode != "Off";
    }
}
