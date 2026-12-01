using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    public class LocalMod
    {
        public string FullPath { get; set; }
        public string FileName { get; set; }
        public bool Enabled { get; set; }
        public long Size { get; set; }
        public string Name => FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? FileName.Substring(0, FileName.Length - ".disabled".Length)
            : FileName;
        public string SizeText => Size > 1024 * 1024 ? $"{Size / 1024.0 / 1024.0:F1} MB" : $"{Math.Max(1, Size / 1024)} KB";
        public string StateText => Enabled ? "已启用" : "已禁用";
    }

    /// <summary>本地 mods 目录的读取、启用/禁用、删除。</summary>
    public static class ModService
    {
        public static string ModsFolder(McVersion version)
        {
            if (version != null)
            {
                var isolated = Path.Combine(version.Folder, "mods");
                if (Directory.Exists(isolated)) return isolated;
            }
            return Paths.McDir + "mods";
        }

        public static List<LocalMod> List(McVersion version)
        {
            var folder = ModsFolder(version);
            var list = new List<LocalMod>();
            try
            {
                if (!Directory.Exists(folder)) return list;
                foreach (var file in Directory.GetFiles(folder))
                {
                    var name = Path.GetFileName(file);
                    var enabled = name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
                    var disabled = name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase);
                    if (!enabled && !disabled) continue;
                    list.Add(new LocalMod
                    {
                        FullPath = file,
                        FileName = name,
                        Enabled = enabled,
                        Size = new FileInfo(file).Length
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "读取 mods 目录失败");
            }
            return list.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static void SetEnabled(LocalMod mod, bool enabled)
        {
            if (mod == null || enabled == mod.Enabled) return;
            var target = enabled
                ? mod.FullPath.Substring(0, mod.FullPath.Length - ".disabled".Length)
                : mod.FullPath + ".disabled";
            if (File.Exists(target) && !string.Equals(target, mod.FullPath, StringComparison.OrdinalIgnoreCase))
                throw new Exception("目标文件已存在：" + Path.GetFileName(target));
            File.Move(mod.FullPath, target);
            Log.Info((enabled ? "启用" : "禁用") + " Mod：" + Path.GetFileName(target));
        }

        public static void Delete(LocalMod mod)
        {
            if (mod != null && File.Exists(mod.FullPath)) File.Delete(mod.FullPath);
        }
    }
}
