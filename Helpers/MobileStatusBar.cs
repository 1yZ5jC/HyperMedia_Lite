using System;
using System.Threading.Tasks;
using Windows.Foundation.Metadata;

namespace HyperMedia_Lite.Helpers
{
    /// <summary>
    /// Windows 10 Mobile 状态栏处理：沉浸模式下隐藏，普通模式显示；
    /// 标题栏行高需要叠加状态栏遮挡高度，避免顶部 UI 被压住。
    /// </summary>
    public static class MobileStatusBar
    {
        private static bool? _present;

        /// <summary>StatusBar 仅存在于 Windows 10 Mobile 上。</summary>
        public static bool IsPresent
        {
            get
            {
                if (_present == null)
                {
                    _present = ApiInformation.IsTypePresent("Windows.UI.ViewManagement.StatusBar");
                }
                return _present.Value;
            }
        }

        /// <summary>状态栏遮挡高度（Mobile 上标题栏行需叠加此高度）。</summary>
        public static double OccludedHeight
        {
            get
            {
                if (!IsPresent) return 0;
                try
                {
                    var bar = Windows.UI.ViewManagement.StatusBar.GetForCurrentView();
                    return bar != null ? bar.OccludedRect.Height : 0;
                }
                catch { return 0; }
            }
        }

        /// <summary>按沉浸状态显示 / 隐藏状态栏（immersive=true 隐藏）。</summary>
        public static async Task ApplyAsync(bool immersive)
        {
            if (!IsPresent) return;
            try
            {
                var bar = Windows.UI.ViewManagement.StatusBar.GetForCurrentView();
                if (bar == null) return;
                if (immersive)
                {
                    if (bar.OccludedRect.Height > 0) await bar.HideAsync();
                }
                else
                {
                    if (bar.OccludedRect.Height <= 0) await bar.ShowAsync();
                }
            }
            catch { }
        }
    }
}
