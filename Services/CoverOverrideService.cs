using HyperMedia_Lite.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.UI.Xaml.Media.Imaging;

namespace HyperMedia_Lite.Services
{
    /// <summary>
    /// 封面覆盖：UWP 无法把专辑图写回音频文件，改为把用户选的图片
    /// 保存到 LocalState\CoverOverrides，并按媒体路径哈希关联。
    /// </summary>
    public static class CoverOverrideService
    {
        private const string FolderName = "CoverOverrides";

        // 覆盖目录中的文件名索引：绝大多数文件没有替换封面，
        // 先用内存集合快速排除，避免每个缩略图都触发一次 GetFolder/GetFile 异常。
        private static readonly object IndexLock = new object();
        private static HashSet<string> _index;
        private static Task _indexTask;

        private static Task EnsureIndexAsync()
        {
            lock (IndexLock)
            {
                return _indexTask ?? (_indexTask = LoadIndexAsync());
            }
        }

        private static async Task LoadIndexAsync()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var folderItem = await ApplicationData.Current.LocalFolder.TryGetItemAsync(FolderName);
                if (folderItem is StorageFolder folder)
                {
                    var files = await folder.GetFilesAsync();
                    foreach (var file in files)
                    {
                        names.Add(file.Name);
                    }
                }
            }
            catch { }
            lock (IndexLock)
            {
                _index = names;
            }
        }

        private static string KeyFor(MediaItem item)
        {
            uint hash = 2166136261;
            foreach (char c in item?.Path ?? string.Empty)
            {
                unchecked { hash ^= c; hash *= 16777619; }
            }
            return hash.ToString("X8") + ".png";
        }

        public static async Task<BitmapImage> SaveAsync(MediaItem item, StorageFile imageFile)
        {
            if (item == null || imageFile == null) return null;

            var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
                FolderName, CreationCollisionOption.OpenIfExists);
            string name = KeyFor(item);
            var target = await imageFile.CopyAsync(folder, name, NameCollisionOption.ReplaceExisting);
            await EnsureIndexAsync();
            lock (IndexLock)
            {
                _index?.Add(name);
            }
            return await LoadBitmapAsync(target);
        }

        public static async Task<BitmapImage> TryLoadAsync(MediaItem item)
        {
            if (item == null) return null;
            string name = KeyFor(item);
            await EnsureIndexAsync();
            lock (IndexLock)
            {
                if (_index == null || !_index.Contains(name))
                {
                    return null;
                }
            }

            try
            {
                var folderItem = await ApplicationData.Current.LocalFolder.TryGetItemAsync(FolderName);
                if (!(folderItem is StorageFolder folder))
                {
                    lock (IndexLock) { _index?.Remove(name); }
                    return null;
                }
                var fileItem = await folder.TryGetItemAsync(name);
                if (!(fileItem is StorageFile file))
                {
                    lock (IndexLock) { _index?.Remove(name); }
                    return null;
                }
                return await LoadBitmapAsync(file);
            }
            catch
            {
                return null;
            }
        }

        public static async Task ClearAsync(MediaItem item)
        {
            if (item == null) return;
            string name = KeyFor(item);
            try
            {
                var folderItem = await ApplicationData.Current.LocalFolder.TryGetItemAsync(FolderName);
                if (folderItem is StorageFolder folder)
                {
                    var fileItem = await folder.TryGetItemAsync(name);
                    if (fileItem is StorageFile file)
                    {
                        await file.DeleteAsync();
                    }
                }
            }
            catch { }
            await EnsureIndexAsync();
            lock (IndexLock)
            {
                _index?.Remove(name);
            }
        }

        private static async Task<BitmapImage> LoadBitmapAsync(StorageFile file)
        {
            using (var stream = await file.OpenAsync(FileAccessMode.Read))
            {
                var bitmap = new BitmapImage();
                bitmap.DecodePixelWidth = 600;
                await bitmap.SetSourceAsync(stream);
                return bitmap;
            }
        }
    }
}
