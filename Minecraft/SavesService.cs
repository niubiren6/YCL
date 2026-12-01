using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    public class LocalSave
    {
        public string Name { get; set; }
        public string FullPath { get; set; }
        public long Size { get; set; }
        public DateTime LastPlayed { get; set; }
        public string SizeText => Size > 1024 * 1024 ? $"{Size / 1024.0 / 1024.0:F1} MB" : $"{Math.Max(1, Size / 1024)} KB";
        public string LastPlayedText => LastPlayed == DateTime.MinValue ? "-" : LastPlayed.ToString("yyyy-MM-dd HH:mm");
    }

    /// <summary>存档管理：列出、备份为 zip、导入 zip、删除。</summary>
    public static class SavesService
    {
        public static string SavesFolder(McVersion version)
        {
            var gameDir = GameDir(version);
            return Path.Combine(gameDir, "saves");
        }

        public static string GameDir(McVersion version)
        {
            if (version == null) return Paths.McDir.TrimEnd('\\');
            var isolated = Path.Combine(version.Folder, "mods");
            return Directory.Exists(isolated) ? version.Folder.TrimEnd('\\') : Paths.McDir.TrimEnd('\\');
        }

        public static List<LocalSave> List(McVersion version)
        {
            var result = new List<LocalSave>();
            var folder = SavesFolder(version);
            try
            {
                if (!Directory.Exists(folder)) return result;
                foreach (var dir in Directory.GetDirectories(folder))
                {
                    var level = Path.Combine(dir, "level.dat");
                    if (!File.Exists(level)) continue;
                    result.Add(new LocalSave
                    {
                        Name = Path.GetFileName(dir),
                        FullPath = dir,
                        Size = SizeOf(dir),
                        LastPlayed = File.GetLastWriteTime(level)
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取存档失败：" + ex.Message);
            }
            return result.OrderByDescending(s => s.LastPlayed).ToList();
        }

        /// <summary>把存档目录压缩到备份目录，返回 zip 路径。</summary>
        public static string Backup(LocalSave save)
        {
            var backupDir = Path.Combine(Paths.Data, "backups");
            Directory.CreateDirectory(backupDir);
            var target = Path.Combine(backupDir, $"{save.Name}-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
            if (File.Exists(target)) File.Delete(target);
            ZipFile.CreateFromDirectory(save.FullPath, target, CompressionLevel.Optimal, false);
            Log.Info("存档已备份：" + target);
            return target;
        }

        /// <summary>把 zip 解压进 saves 目录（新文件夹名取 zip 文件名）。</summary>
        public static string Import(McVersion version, string zipPath)
        {
            var folder = SavesFolder(version);
            Directory.CreateDirectory(folder);
            var name = Path.GetFileNameWithoutExtension(zipPath);
            var target = Path.Combine(folder, name);
            var index = 1;
            while (Directory.Exists(target) || File.Exists(target))
                target = Path.Combine(folder, name + "-" + index++);
            Directory.CreateDirectory(target);
            ZipFile.ExtractToDirectory(zipPath, target);
            Log.Info("存档已导入：" + target);
            return target;
        }

        public static void Delete(LocalSave save)
        {
            if (save == null) return;
            if (Directory.Exists(save.FullPath)) Directory.Delete(save.FullPath, true);
        }

        private static long SizeOf(string folder)
        {
            try
            {
                return Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Sum(f =>
                {
                    try { return new FileInfo(f).Length; } catch { return 0L; }
                });
            }
            catch
            {
                return 0;
            }
        }
    }
}
