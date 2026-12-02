using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using YCL.Minecraft;
using YCL.UI;

namespace YCL.Core
{
    /// <summary>
    /// .minecraft 多目录管理（对应文档 §7.7）。
    /// 列表存在 config.json 的 LaunchFolders，当前目录仍是 McDir，切换后 Paths 立即跟随。
    ///
    /// 约定：
    /// - 路径里出现 ! 或 ; 一律视为不可用（启动器拼命令行会炸）。
    /// - 增删目录前必须确认没有游戏在跑、没有下载任务（<see cref="BusyReason"/>）。
    /// - 权限用「写一个临时文件再删」探测，比 ACL 判断可靠。
    /// </summary>
    public static class McFolders
    {
        private const string ProfileTemplate =
            "{\r\n" +
            "  \"profiles\": {},\r\n" +
            "  \"selectedProfile\": \"\",\r\n" +
            "  \"clientToken\": \"\",\r\n" +
            "  \"authenticationDatabase\": {},\r\n" +
            "  \"launcherVersion\": { \"name\": \"1.0\", \"format\": 21 }\r\n" +
            "}\r\n";

        /// <summary>%APPDATA%\.minecraft：仅作兼容与兜底，不再是默认目录。</summary>
        public static string DefaultPath => Paths.SystemMcDir;

        /// <summary>便携优先的默认游戏目录（跟随启动器 exe）。</summary>
        public static string PreferredPath => Paths.ResolveDefaultMcDir();

        public static string Current => Normalize(Config.Current.McDir);

        /// <summary>列表（已规范化、去重、去掉空项），保证当前目录一定在里面。</summary>
        public static List<string> List
        {
            get
            {
                EnsureInitialized();
                return Config.Current.LaunchFolders;
            }
        }

        /// <summary>规范化：去引号、去尾部斜杠、绝对路径。</summary>
        public static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            var p = path.Trim().Trim('"');
            try { p = Path.GetFullPath(p); }
            catch { return p; }
            if (p.Length > 3 && (p.EndsWith("\\", StringComparison.Ordinal) || p.EndsWith("/", StringComparison.Ordinal)))
                p = p.TrimEnd('\\', '/');
            return p;
        }

        public static bool Same(string a, string b) =>
            !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
            string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

        /// <summary>只自动扫盘一次；之后的调用只做轻量整理，避免每次读列表都扫磁盘。</summary>
        private static bool _discovered;

        /// <summary>本次启动是否把旧的系统默认目录切到了启动器目录（用于给用户一次提示）。</summary>
        public static bool MigratedToPortable { get; private set; }

        /// <summary>启动时调用一次：把当前目录与自动发现的目录补进列表。</summary>
        public static void EnsureInitialized()
        {
            var s = Config.Current;
            var changed = false;
            if (s.LaunchFolders == null)
            {
                s.LaunchFolders = new List<string>();
                changed = true;
            }
            var cleaned = new List<string>();
            foreach (var item in s.LaunchFolders)
            {
                var full = Normalize(item);
                if (string.IsNullOrEmpty(full)) { changed = true; continue; }
                if (cleaned.Any(x => Same(x, full))) { changed = true; continue; }
                cleaned.Add(full);
            }
            if (cleaned.Count != s.LaunchFolders.Count) changed = true;
            s.LaunchFolders = cleaned;

            if (!s.McDirUserSet)
            {
                // 老版本启动器会把 %APPDATA%\.minecraft 写进配置。用户没手动选过目录时，
                // 一律按便携规则重算：启动器同目录有版本就直接用，没有且可写就建在启动器旁边。
                var preferred = PreferredPath;
                if (!Same(s.McDir, preferred))
                {
                    if (!string.IsNullOrWhiteSpace(s.McDir) && Same(s.McDir, Paths.SystemMcDir))
                        MigratedToPortable = true;
                    s.McDir = preferred;
                    changed = true;
                }
            }
            if (string.IsNullOrWhiteSpace(s.McDir))
            {
                s.McDir = PreferredPath;
                changed = true;
            }
            var cur = Normalize(s.McDir);
            if (!string.IsNullOrEmpty(cur) && !s.LaunchFolders.Any(x => Same(x, cur)))
            {
                s.LaunchFolders.Add(cur);
                changed = true;
            }

            if (!_discovered)
            {
                _discovered = true;
                foreach (var found in Discover())
                {
                    if (s.LaunchFolders.Any(x => Same(x, found))) continue;
                    s.LaunchFolders.Add(found);
                    changed = true;
                }
            }

            if (changed)
            {
                try { Config.Save(); } catch { }
            }
        }

        /// <summary>重新扫描磁盘上的 .minecraft（设置页「刷新」用）。</summary>
        public static void Rescan()
        {
            _discovered = false;
            EnsureInitialized();
        }

        /// <summary>自动发现常见位置：默认目录、程序目录、程序目录的一级子目录、固定磁盘根目录。</summary>
        public static IEnumerable<string> Discover()
        {
            var result = new List<string>();
            void Probe(string path)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(path)) return;
                    if (!Directory.Exists(path)) return;
                    var full = Normalize(path);
                    if (!result.Any(x => Same(x, full))) result.Add(full);
                }
                catch { }
            }

            // 便携目录排在最前：设置页里默认选中的就是它
            Probe(Paths.PortableMcDir);
            if (Paths.HasVersions(Paths.Base)) Probe(Paths.Base);
            Probe(DefaultPath);

            // 程序目录下的二级目录（例如 D:\Games\HMCL\.minecraft）
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(Paths.Base))
                    Probe(Path.Combine(dir, ".minecraft"));
            }
            catch { }

            // 各固定磁盘根目录（跳过光驱、U 盘与未就绪的分区）
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                        Probe(Path.Combine(drive.RootDirectory.FullName, ".minecraft"));
                    }
                    catch { }
                }
            }
            catch { }

            return result;
        }

        /// <summary>校验目录是否可用；返回 null 表示通过，否则是中文原因。</summary>
        public static string Check(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "路径不能为空。";
            if (path.IndexOf('!') >= 0 || path.IndexOf(';') >= 0)
                return "路径不能包含 ! 或 ;（启动器拼命令行时无法处理）。";
            string full;
            try { full = Path.GetFullPath(path.Trim().Trim('"')); }
            catch (Exception ex) { return "路径不合法：" + ex.Message; }
            if (!Path.IsPathRooted(full)) return "请填写完整路径（例如 D:\\Games\\.minecraft）。";
            if (File.Exists(full)) return "这是一个文件，不是文件夹。";
            if (!Directory.Exists(full))
            {
                var parent = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                    return "文件夹不存在：" + full;
                return null; // 父目录存在，可以新建
            }
            try
            {
                var probe = Path.Combine(full, ".ycl_perm_" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
            }
            catch (Exception ex)
            {
                return "没有写入权限：" + full + "\n" + ex.Message;
            }
            return null;
        }

        /// <summary>加入列表（目录不存在会自动创建）。</summary>
        public static bool Add(string path, out string error)
        {
            error = Check(path);
            if (error != null) return false;
            var full = Normalize(path);
            EnsureInitialized();
            if (Config.Current.LaunchFolders.Any(x => Same(x, full)))
            {
                error = "这个文件夹已经在列表里了。";
                return false;
            }
            try { Directory.CreateDirectory(full); }
            catch (Exception ex) { error = "创建文件夹失败：" + ex.Message; return false; }
            Config.Current.LaunchFolders.Add(full);
            Config.Save();
            return true;
        }

        /// <summary>在 parent 下新建目录，建 versions\ 与 launcher_profiles.json，并加入列表。</summary>
        public static bool Create(string parent, string name, out string path, out string error)
        {
            path = null;
            error = Validate.FolderName(name, "文件夹名");
            if (error != null) return false;
            parent = Normalize(parent);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            {
                error = "父文件夹不存在：" + parent;
                return false;
            }
            var full = Normalize(Path.Combine(parent, name));
            try
            {
                if (Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any())
                {
                    error = "同名文件夹已存在且不为空，请换个名字。";
                    return false;
                }
                Directory.CreateDirectory(Path.Combine(full, "versions"));
                var profile = Path.Combine(full, "launcher_profiles.json");
                if (!File.Exists(profile)) File.WriteAllText(profile, ProfileTemplate, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                error = "新建失败：" + ex.Message;
                return false;
            }
            if (!Add(full, out error)) return false;
            path = full;
            return true;
        }

        /// <summary>重命名目录并同步列表与当前目录。</summary>
        public static bool Rename(string oldPath, string newName, out string newPath, out string error)
        {
            newPath = null;
            var oldFull = Normalize(oldPath);
            error = Validate.FolderName(newName, "文件夹名");
            if (error != null) return false;
            if (!Directory.Exists(oldFull))
            {
                error = "文件夹不存在：" + oldFull;
                return false;
            }
            var parent = Path.GetDirectoryName(oldFull);
            if (string.IsNullOrEmpty(parent))
            {
                error = "不能重命名磁盘根目录。";
                return false;
            }
            var target = Normalize(Path.Combine(parent, newName));
            if (Same(target, oldFull))
            {
                error = "新名字和原来一样。";
                return false;
            }
            if (Directory.Exists(target) || File.Exists(target))
            {
                error = "目标位置已经有同名文件或文件夹。";
                return false;
            }
            try { Directory.Move(oldFull, target); }
            catch (Exception ex) { error = "重命名失败（文件夹可能被占用）：" + ex.Message; return false; }

            EnsureInitialized();
            var list = Config.Current.LaunchFolders;
            for (var i = 0; i < list.Count; i++)
                if (Same(list[i], oldFull)) list[i] = target;
            if (Same(Config.Current.McDir, oldFull)) Config.Current.McDir = target;
            Config.Save();
            newPath = target;
            return true;
        }

        /// <summary>移出列表；移出的若是当前目录则自动切到列表首项（列表空了就补回默认目录）。</summary>
        public static void Remove(string path)
        {
            EnsureInitialized();
            var full = Normalize(path);
            var list = Config.Current.LaunchFolders;
            // 至少保留一个目录，避免界面出现空列表
            if (list.Count <= 1) return;
            list.RemoveAll(x => Same(x, full));
            if (Same(Config.Current.McDir, full))
                Config.Current.McDir = list[0];
            Config.Save();
        }

        /// <summary>切换当前目录。调用前请先检查 <see cref="BusyReason"/>。</summary>
        public static void Switch(string path)
        {
            var full = Normalize(path);
            if (Same(full, Config.Current.McDir)) return;
            Config.Current.McDir = full;
            Config.Current.McDirUserSet = true; // 用户手动选过，之后不再被便携规则覆盖
            Config.Save();
        }

        /// <summary>彻底删除目录（调用方必须已完成两次确认 + 输入 Potato）。</summary>
        public static bool Delete(string path, out string error)
        {
            error = null;
            var full = Normalize(path);
            if (!Directory.Exists(full)) { error = "文件夹已经不存在了。"; return false; }
            if (string.IsNullOrEmpty(Path.GetFileName(full)))
            {
                error = "不能删除磁盘根目录。";
                return false;
            }
            if (Same(full, Paths.Base.TrimEnd('\\')) || full.StartsWith(Paths.Data, StringComparison.OrdinalIgnoreCase))
            {
                error = "不能删除启动器自身所在的目录。";
                return false;
            }
            if (Same(full, DefaultPath) || Same(full, Paths.PortableMcDir))
            {
                error = "这是启动器默认的游戏目录，请改用「移出列表」。";
                return false;
            }
            try
            {
                Directory.Delete(full, true);
            }
            catch (Exception ex)
            {
                error = "删除失败（文件可能被游戏或其它程序占用）：" + ex.Message;
                return false;
            }

            EnsureInitialized();
            Config.Current.LaunchFolders.RemoveAll(x => Same(x, full));
            if (Same(Config.Current.McDir, full))
                Config.Current.McDir = Config.Current.LaunchFolders.FirstOrDefault() ?? DefaultPath;
            Config.Save();
            return true;
        }

        /// <summary>有游戏运行或下载任务时返回原因，可用于拒绝切换/增删；空闲返回 null。</summary>
        public static string BusyReason()
        {
            try
            {
                if (Launcher.AnyGameRunning) return "游戏正在运行，请先结束游戏再操作游戏目录。";
            }
            catch { }
            try
            {
                if (TaskCenter.RunningCount > 0) return "还有下载或安装任务在进行，请先在「任务」页等待完成或取消。";
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 发现根目录散装 Mod 时自动开版本隔离（§7.7 末条）：
        /// 根 mods 里 ≥3 个 jar、versions 下 ≤3 个版本、且没有任何版本自带 mods。
        /// </summary>
        public static bool AutoEnableIsolation(string path)
        {
            var s = Config.Current;
            if (s.IsolateMode != 0) return false;
            var full = Normalize(path);
            var modsDir = Path.Combine(full, "mods");
            var versionsDir = Path.Combine(full, "versions");
            if (!Directory.Exists(modsDir) || !Directory.Exists(versionsDir)) return false;

            int modCount;
            try
            {
                modCount = Directory.GetFiles(modsDir)
                    .Count(f =>
                    {
                        var ext = Path.GetExtension(f).ToLowerInvariant();
                        return ext == ".jar" || ext == ".litemod";
                    });
            }
            catch { return false; }
            if (modCount < 3) return false;

            string[] versions;
            try { versions = Directory.GetDirectories(versionsDir); }
            catch { return false; }
            if (versions.Length == 0 || versions.Length > 3) return false;

            // 已经隔离过的目录不再提示
            if (versions.Any(v => Directory.Exists(Path.Combine(v, "mods")))) return false;

            s.IsolateMode = 2;
            Config.Save();
            return true;
        }

        /// <summary>统计目录里的版本数量（读不到就返回 0）。</summary>
        public static int CountVersions(string path)
        {
            try
            {
                var dir = Path.Combine(Normalize(path), "versions");
                return Directory.Exists(dir) ? Directory.GetDirectories(dir).Length : 0;
            }
            catch { return 0; }
        }
    }
}
