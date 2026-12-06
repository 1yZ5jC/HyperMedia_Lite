using System;
using System.Reflection;
using System.Threading.Tasks;
using Windows.Foundation.Metadata;

namespace HyperMedia_Lite.Helpers
{
    /// <summary>
    /// Windows 10 Mobile 状态栏处理：沉浸模式下隐藏，普通模式显示。
    /// StatusBar 类型只在 Mobile 扩展里，编译期不可直接引用，这里全部走反射。
    /// </summary>
    public static class MobileStatusBar
    {
        private static bool? _present;
        private static bool _hidden;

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
                var bar = GetStatusBar();
                if (bar == null) return 0;
                try
                {
                    var prop = bar.GetType().GetRuntimeProperty("OccludedRect");
                    var rect = (Windows.Foundation.Rect)prop?.GetValue(bar);
                    return rect.Height;
                }
                catch { return 0; }
            }
        }

        /// <summary>按沉浸状态显示 / 隐藏状态栏（immersive=true 隐藏）。</summary>
        public static async Task ApplyAsync(bool immersive)
        {
            if (!IsPresent) return;
            if (immersive && _hidden) return;
            if (!immersive && !_hidden) return;

            var bar = GetStatusBar();
            if (bar == null) return;
            try
            {
                var name = immersive ? "HideAsync" : "ShowAsync";
                var method = bar.GetType().GetRuntimeMethod(name, Type.EmptyTypes);
                if (method != null)
                {
                    await (Task)method.Invoke(bar, null);
                    _hidden = immersive;
                }
            }
            catch { }
        }

        /// <summary>反射获取 StatusBar 实例；类型被转发到 Windows 投影程序集。</summary>
        private static object GetStatusBar()
        {
            try
            {
                var type = Type.GetType(
                    "Windows.UI.ViewManagement.StatusBar, Windows, ContentType=WindowsRuntime, " +
                    "Version=255.255.255.255, Culture=neutral, PublicKeyToken=null");
                if (type == null)
                {
                    var asm = typeof(Windows.UI.ViewManagement.ApplicationView).GetTypeInfo().Assembly;
                    type = asm.GetType("Windows.UI.ViewManagement.StatusBar");
                }
                if (type == null) return null;
                var method = type.GetMethod("GetForCurrentView", Type.EmptyTypes);
                return method?.Invoke(null, null);
            }
            catch { return null; }
        }
    }
}
