using System;
using System.IO;

namespace YCL.Core
{
    /// <summary>程序用到的各种路径。</summary>
    public static class Paths
    {
        /// <summary>程序所在目录，以 \ 结尾。</summary>
        public static string Base { get; } = AppDomain.CurrentDomain.BaseDirectory;

        /// <summary>YCL 自己的数据目录（配置、日志、缓存），以 \ 结尾。</summary>
        public static string Data { get; } = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "YCL") + "\\";

        /// <summary>.minecraft 目录，来自设置；为空时使用默认位置。</summary>
        public static string McDir
        {
            get
            {
                var dir = Config.Current.McDir;
                if (string.IsNullOrWhiteSpace(dir))
                    dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
                if (!dir.EndsWith("\\")) dir += "\\";
                return dir;
            }
        }

        public static string Versions => McDir + "versions\\";
        public static string Libraries => McDir + "libraries\\";
        public static string Assets => McDir + "assets\\";
        public static string AssetIndexes => Assets + "indexes\\";
        public static string AssetObjects => Assets + "objects\\";

        public static void EnsureDataDir()
        {
            Directory.CreateDirectory(Data);
        }

        public static void EnsureMcDirs()
        {
            Directory.CreateDirectory(McDir);
            Directory.CreateDirectory(Versions);
            Directory.CreateDirectory(Libraries);
            Directory.CreateDirectory(Assets);
            Directory.CreateDirectory(AssetIndexes);
            Directory.CreateDirectory(AssetObjects);
        }
    }
}
