using HyperMedia_Lite.Services;
using HyperMedia_Lite.ViewModels;
using System;
using System.Collections.Generic;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.ApplicationModel.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

namespace HyperMedia_Lite
{
    /// <summary>
    /// 提供特定于应用程序的行为，以补充默认的应用程序类。
    /// </summary>
    sealed partial class App : Application
    {
        private static MainViewModel _mainViewModel;

        /// <summary>从编辑器返回时需要恢复的图片灯箱项。</summary>
        public static Models.MediaItem PhotoToRestore { get; set; }

        /// <summary>进入编辑页的来源：true=图片查看页（返回时恢复灯箱），false=媒体库网格（返回时留在图片网格）。</summary>
        public static bool EditReturnToViewer { get; set; }

        /// <summary>从音乐信息编辑器返回时是否需要恢复播放浮层。</summary>
        public static bool ReturnToPlayer { get; set; }

        /// <summary>文件关联传入、等待主页加载并激活后处理的外部文件。</summary>
        public static IReadOnlyList<Windows.Storage.IStorageItem> PendingFileActivation { get; set; }

        /// <summary>页面离开期间完成的外部图片图集打开请求，返回主页时恢复灯箱。</summary>
        public static IReadOnlyList<Models.MediaItem> PendingPhotoCollection { get; set; }
        public static Models.MediaItem PendingPhotoStart { get; set; }

        /// <summary>页面离开期间完成的外部音视频打开请求，返回主页时恢复播放界面。</summary>
        public static Models.MediaItem PendingPlayerItem { get; set; }

        /// <summary>页面离开期间产生的外部文件处理提示，返回主页时显示。</summary>
        public static string PendingExternalNotice { get; set; }
        public static double PendingExternalNoticeSeconds { get; set; }

        /// <summary>新主页已激活时，通知其接管刚暂存的外部打开结果。</summary>
        public static event Action PendingExternalPresentationAvailable;

        public static void NotifyPendingExternalPresentation()
        {
            PendingExternalPresentationAvailable?.Invoke();
        }

        /// <summary>
        /// 全局共享的视图模型，保证在主页与设置页之间切换时媒体库和播放状态不丢失。
        /// </summary>
        public static MainViewModel MainViewModel =>
            _mainViewModel ?? (_mainViewModel = new MainViewModel());

        /// <summary>
        /// 初始化单一实例应用程序对象。这是执行的创作代码的第一行，
        /// 已执行，逻辑上等同于 main() 或 WinMain()。
        /// </summary>
        public App()
        {
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("App ctor begin");
            this.InitializeComponent();
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("App ctor InitializeComponent done");
            this.Suspending += OnSuspending;
            this.EnteredBackground += App_EnteredBackground;
            this.LeavingBackground += App_LeavingBackground;
            this.UnhandledException += OnUnhandledException;
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("UnhandledException subscribed");
        }

        private void OnUnhandledException(object sender, Windows.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            // 记录异常，便于定位低版本系统上的兼容性崩溃。
            try
            {
                var ex = e.Exception;
                HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("CRASH: " +
                    (ex == null ? "unknown" : ex.ToString()));
            }
            catch { }
        }

        /// <summary>
        /// 在应用程序由最终用户正常启动时进行调用。
        /// 将在启动应用程序以打开特定文件等情况下使用。
        /// </summary>
        /// <param name="e">有关启动请求和过程的详细信息。</param>
        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("OnLaunched entered");
            LogStartup("OnLaunched begin");

            Frame rootFrame = EnsureRootFrame();

            if (e.PrelaunchActivated == false)
            {
                if (rootFrame.Content == null)
                {
                    LogStartup("navigating to MainPage");
                    rootFrame.Navigate(typeof(MainPage), e.Arguments);
                    LogStartup("MainPage navigated");
                }
                Window.Current.Activate();
                LogStartup("window activated");
            }
        }

        /// <summary>通过文件关联打开媒体文件：把文件交给 MainPage 打开对应音频 / 视频 / 图片。</summary>
        protected override void OnFileActivated(FileActivatedEventArgs e)
        {
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("OnFileActivated entered files=" + e.Files.Count);
            LogStartup("OnFileActivated begin");

            Frame rootFrame = EnsureRootFrame();
            rootFrame.Navigate(typeof(MainPage), e.Files);
            Window.Current.Activate();
            HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep("OnFileActivated navigated with files");
        }

        private Frame EnsureRootFrame()
        {
            // 自定义标题栏只在启动时设置一次，运行时反复切换会导致布局错乱。
            try
            {
                CoreApplication.GetCurrentView().TitleBar.ExtendViewIntoTitleBar = true;
                LogStartup("title bar extended");
            }
            catch (Exception ex)
            {
                LogStartup("title bar extend failed: " + ex.Message);
            }

            Frame rootFrame = Window.Current.Content as Frame;
            if (rootFrame == null)
            {
                rootFrame = new Frame();
                rootFrame.NavigationFailed += OnNavigationFailed;
                rootFrame.CacheSize = 3;
                Window.Current.Content = rootFrame;
                LogStartup("frame created, applying theme");
                ThemeService.Load();
                LogStartup("theme applied");
            }
            return rootFrame;
        }

        private static void LogStartup(string step)
        {
            try
            {
                string info = $"{step} | os={Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamilyVersion}" +
                    $" | contractV2={HyperMedia_Lite.Helpers.UwpCompat.HasContractV2}" +
                    $" | mediaElement={HyperMedia_Lite.Helpers.UwpCompat.HasMediaPlayerElement}";
                HyperMedia_Lite.Helpers.DebugLog.WriteStartupStep(info);
            }
            catch { }
        }

        /// <summary>
        /// 导航到特定页失败时调用
        /// </summary>
        ///<param name="sender">导航失败的框架</param>
        ///<param name="e">有关导航失败的详细信息</param>
        void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            throw new Exception("Failed to load Page " + e.SourcePageType.FullName);
        }

        /// <summary>
        /// 在将要挂起应用程序执行时调用。  在不知道应用程序
        /// 无需知道应用程序会被终止还是会恢复，
        /// 并让内存内容保持不变。
        /// </summary>
        /// <param name="sender">挂起的请求的源。</param>
        /// <param name="e">有关挂起请求的详细信息。</param>
        private async void App_EnteredBackground(object sender, EnteredBackgroundEventArgs e)
        {
            // 后台音频由 manifest 的 backgroundMediaPlayback 能力维持，不暂停播放。
            // Windows 10 Mobile 通常没有桌面式“关闭应用”，离开前台后应用直接挂起/常驻后台；
            // 因此在 EnteredBackground 就用已缓存的图片执行「播放优先」的图片磁贴回落，
            // 不再只依赖 OnSuspending 的 5 秒挂起期限去现场解码缩略图。
            var deferral = e.GetDeferral();
            try
            {
                await MainViewModel.OnEnteredBackgroundAsync();
            }
            catch { }
            finally
            {
                deferral.Complete();
            }
        }

        private void App_LeavingBackground(object sender, LeavingBackgroundEventArgs e)
        {
            try
            {
                _ = MainViewModel.OnLeavingBackgroundAsync();
            }
            catch { }
        }

        private async void OnSuspending(object sender, SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            // 不要在这里暂停播放：声明了后台音频能力后，
            // 即使窗口最小化 / 应用挂起，音乐也应继续播放。
            // 播放优先模式下，退出时把磁贴切回图片（队列还在也要切）。
            try
            {
                await MainViewModel.OnSuspendingAsync();
            }
            catch { }
            deferral.Complete();
        }
    }
}
