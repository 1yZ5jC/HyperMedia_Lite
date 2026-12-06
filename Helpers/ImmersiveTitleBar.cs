using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace HyperMedia_Lite.Helpers
{
    /// <summary>
    /// 窗口全屏模式下隐藏各页面的自绘标题栏，退出全屏后恢复。
    /// 播放页 / 图片查看器 / 设置 / 元数据 / 编辑页共用，避免行为不一致。
    /// </summary>
    public static class ImmersiveTitleBar
    {
        /// <summary>窗口是否处于真正的全屏模式（ApplicationView 级别）。</summary>
        public static bool IsWindowFullScreen
        {
            get
            {
                try
                {
                    return ApplicationView.GetForCurrentView().IsFullScreenMode;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>按当前全屏状态同步标题栏可见性与所在行高。</summary>
        public static void Apply(FrameworkElement titleBar, RowDefinition row)
        {
            if (titleBar == null)
            {
                return;
            }

            // Mobile 没有标题栏概念：标题文本整体隐藏，
            // 行高仅保留状态栏遮挡高度，防止顶部内容被状态栏压住。
            if (UwpCompat.IsMobile)
            {
                titleBar.Visibility = Visibility.Collapsed;
                if (row != null)
                {
                    row.Height = new GridLength(MobileStatusBar.OccludedHeight);
                }
                return;
            }

            bool fullscreen = IsWindowFullScreen;
            titleBar.Visibility = fullscreen ? Visibility.Collapsed : Visibility.Visible;
            if (row != null)
            {
                row.Height = fullscreen ? new GridLength(0) : new GridLength(32);
            }
        }

        /// <summary>订阅视图边界变化（进/出全屏时触发），并立即同步一次。</summary>
        public static void Attach(Page page, FrameworkElement titleBar, RowDefinition row)
        {
            if (page == null)
            {
                return;
            }
            Apply(titleBar, row);
            var view = ApplicationView.GetForCurrentView();
            view.VisibleBoundsChanged -= OnVisibleBoundsChanged;
            view.VisibleBoundsChanged += OnVisibleBoundsChanged;
        }

        /// <summary>页面离开时退订，避免持有已卸载页面的引用。</summary>
        public static void Detach()
        {
            try
            {
                ApplicationView.GetForCurrentView().VisibleBoundsChanged -= OnVisibleBoundsChanged;
            }
            catch
            {
            }
        }

        private static void OnVisibleBoundsChanged(ApplicationView sender, object args)
        {
            // 由各页面在处理器里调用 Apply（需要访问各自的控件引用）。
            PageVisibleBoundsChanged?.Invoke(sender, args);
        }

        /// <summary>供页面订阅的转发事件（VisibleBoundsChanged 在非 UI 线程触发，页面需自行调度）。</summary>
        public static event Windows.Foundation.TypedEventHandler<ApplicationView, object> PageVisibleBoundsChanged;
    }
}
