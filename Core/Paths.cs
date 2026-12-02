using System;
using System.IO;
using System.Linq;

namespace YCL.Core
{
    /// <summary>
    /// 程序用到的各种路径。
    /// 便携优先：游戏文件默认跟着启动器 exe 走，不再往 %APPDATA%（C 盘）里塞。
    /// </summary>
    public static class Paths
    {
        /// <summary>程序所在目录，以 \ 结尾。</summary>
        public static string Base { get; } = AppDomain.CurrentDomain.BaseDirectory;

        /// <summary>YCL 自己的数据目录（配置、日志、缓存、联机模块），以 \ 结尾。</summary>
        public static string Data { get; } = Path.Combine(Base, "YCL") + "\\";

        /// <summary>启动器同目录下的 .minecraft（便携模式默认位置）。</summary>
        public static string PortableMcDir => Path.Combine(Base, ".minecraft");

        /// <summary>系统默认位置，仅当启动器目录不可写时兜底。</summary>
        public static string SystemMcDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

        /// <summary>
        /// 决定默认 .minecraft 目录：
        /// 1) 启动器同目录已有游戏版本（.minecraft\versions 或启动器根 versions）→ 直接复用；
        /// 2) 启动器目录可写 → 在启动器同目录新建 .minecraft，之后下载的游戏都落在这里；
        /// 3) 启动器目录不可写（例如放进 Program Files）→ 才回退到系统默认位置。
        /// </summary>
        public static string ResolveDefaultMcDir()
        {
            try
            {
                if (HasVersions(PortableMcDir)) return PortableMcDir;
                if (HasVersions(Base)) return Base.TrimEnd('\\', '/');
                if (CanWrite(Base)) return PortableMcDir;
            }
            catch { }
            return SystemMcDir;
        }

        /// <summary>目录下是否已有安装好的版本（versions 里有 .json）。</summary>
        public static bool HasVersions(string mcDir)
        {
            try
            {
                var versions = Path.Combine(mcDir, "versions");
                return Directory.Exists(versions) &&
                       Directory.EnumerateFiles(versions, "*.json", SearchOption.AllDirectories).Any();
            }
            catch { return false; }
        }

        /// <summary>写一个临时文件再删，比 ACL 判断可靠。</summary>
        private static bool CanWrite(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, ".ycl_write_" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }

        /// <summary>.minecraft 目录，来自设置；为空时使用便携优先的默认位置。</summary>
        public static string McDir
        {
            get
            {
                var dir = Config.Current.McDir;
                if (string.IsNullOrWhiteSpace(dir)) dir = ResolveDefaultMcDir();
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
