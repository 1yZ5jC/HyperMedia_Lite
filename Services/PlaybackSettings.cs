using Windows.Storage;

namespace HyperMedia_Lite.Services
{
    /// <summary>播放队列行为设置（本地保存）：点击播放时是否把库中同类内容带入队列。</summary>
    public static class PlaybackSettings
    {
        private const string ExpandRecentKey = "QueueExpandRecent";
        private const string ExpandLibraryKey = "QueueExpandLibrary";

        /// <summary>从主页「最近播放」点击时，是否把库中同类内容带入队列。默认否（只播这一条）。</summary>
        public static bool ExpandRecent
        {
            get => ApplicationData.Current.LocalSettings.Values.TryGetValue(ExpandRecentKey, out object value)
                && value is bool b ? b : false;
            set => ApplicationData.Current.LocalSettings.Values[ExpandRecentKey] = value;
        }

        /// <summary>从媒体库（音乐 / 视频列表等）点击时，是否把库中同类内容带入队列。默认是（保持原有行为）。</summary>
        public static bool ExpandLibrary
        {
            get => ApplicationData.Current.LocalSettings.Values.TryGetValue(ExpandLibraryKey, out object value)
                && value is bool b ? b : true;
            set => ApplicationData.Current.LocalSettings.Values[ExpandLibraryKey] = value;
        }
    }
}
