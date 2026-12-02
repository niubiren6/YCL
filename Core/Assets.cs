using System;
using System.IO;
using System.Reflection;
using System.Windows.Media.Imaging;
using YCL.Core;

namespace YCL.Core
{
    /// <summary>
    /// 读取 Assets 目录里的图片：优先磁盘文件（方便用户替换），
    /// 没有时回退到 exe 内嵌资源，保证单文件 exe 也能显示图标。
    /// </summary>
    public static class Assets
    {
        public static bool Exists(string relative)
        {
            if (File.Exists(FilePath(relative))) return true;
            return OpenEmbedded(relative) != null;
        }

        public static string FilePath(string relative) => Path.Combine(Paths.Base, "Assets", relative);

        public static Stream Open(string relative)
        {
            var file = FilePath(relative);
            if (File.Exists(file)) return File.OpenRead(file);
            return OpenEmbedded(relative);
        }

        public static BitmapImage Load(string relative)
        {
            try
            {
                using (var stream = Open(relative))
                {
                    if (stream == null) return null;
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = stream;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    return bitmap;
                }
            }
            catch
            {
                return null;
            }
        }

        private static Stream OpenEmbedded(string relative)
        {
            try
            {
                var name = "YCL.Assets." + relative.Replace('\\', '.').Replace('/', '.');
                return Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
            }
            catch
            {
                return null;
            }
        }
    }
}
