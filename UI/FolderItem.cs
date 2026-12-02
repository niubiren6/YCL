using System;
using System.IO;

namespace YCL.UI
{
    /// <summary>版本选择左栏的 .minecraft 文件夹项（对应 PCL 的「文件夹列表」）。</summary>
    public class FolderItem
    {
        public string Path { get; set; }
        public string Title { get; set; }
        public string Subtitle => Path;
        public bool IsCurrent { get; set; }

        public static FolderItem Create(string path, string current, string defaultPath)
        {
            var isCurrent = Same(path, current);
            var title = isCurrent
                ? "当前文件夹"
                : Same(path, defaultPath) ? "官方启动器文件夹" : NameOf(path);
            return new FolderItem { Path = path, Title = title, IsCurrent = isCurrent };
        }

        private static string NameOf(string path)
        {
            try
            {
                var name = new DirectoryInfo(path).Name;
                return string.IsNullOrEmpty(name) ? path : name;
            }
            catch
            {
                return path;
            }
        }

        private static bool Same(string a, string b) =>
            !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
            string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }
}
