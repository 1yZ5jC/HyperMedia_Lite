using Windows.Storage;

namespace HyperMedia_Lite.Services
{
    /// <summary>拖拽打开文件的行为设置（本地保存）。</summary>
    public static class DragDropSettings
    {
        private const string ImportToLibraryKey = "DragDropImportToLibrary";

        /// <summary>
        /// 拖入并通过验证的媒体是否加入媒体库并记住访问权限。默认开启。
        /// 关闭时仅本次临时打开，不写入媒体库，也不写入 FutureAccessList。
        /// </summary>
        public static bool ImportToLibrary
        {
            get
            {
                try
                {
                    if (ApplicationData.Current.LocalSettings.Values.TryGetValue(ImportToLibraryKey, out object raw)
                        && raw is bool value)
                    {
                        return value;
                    }
                }
                catch { }
                return true;
            }
            set
            {
                try { ApplicationData.Current.LocalSettings.Values[ImportToLibraryKey] = value; }
                catch { }
            }
        }
    }
}
