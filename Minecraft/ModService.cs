using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using YCL.Core;

namespace YCL.Minecraft
{
    public class LocalMod : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        public string FullPath { get; set; }
        public string FileName { get; set; }
        public bool Enabled { get; set; }
        public long Size { get; set; }
        public string Name => FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? FileName.Substring(0, FileName.Length - ".disabled".Length)
            : FileName;
        public string SizeText => Size > 1024 * 1024 ? $"{Size / 1024.0 / 1024.0:F1} MB" : $"{Math.Max(1, Size / 1024)} KB";
        /// <summary>jar 的 SHA1，按需计算。</summary>
        public string Sha1 { get; set; }
        /// <summary>检查更新后填写的可更新版本。</summary>
        public ModUpdate Update { get; private set; }
        public string StateText => Update != null ? "可更新 " + Update.VersionNumber : (Enabled ? "已启用" : "已禁用");

        public void SetUpdate(ModUpdate update)
        {
            Update = update;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StateText)));
        }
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

        public static string ComputeSha1(string path)
        {
            try
            {
                using (var sha = SHA1.Create())
                using (var stream = File.OpenRead(path))
                    return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>按 SHA1 批量检查更新（每批 100 个，走 /version_files/update）。</summary>
        public static async Task<int> CheckUpdatesAsync(List<LocalMod> mods, string gameVersion, string loader,
            System.Threading.CancellationToken ct = default)
        {
            var candidates = mods.Where(m => m.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var mod in candidates) mod.Sha1 = mod.Sha1 ?? ComputeSha1(mod.FullPath);

            var hashes = candidates.Select(m => m.Sha1).Where(h => !string.IsNullOrEmpty(h)).Distinct().ToList();
            var latest = new Dictionary<string, ModUpdate>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < hashes.Count; i += 100)
            {
                var chunk = hashes.Skip(i).Take(100).ToList();
                var part = await Modrinth.PostVersionFilesUpdateAsync(chunk,
                    string.IsNullOrEmpty(loader) ? null : new[] { loader },
                    string.IsNullOrEmpty(gameVersion) ? null : new[] { gameVersion }, ct).ConfigureAwait(false);
                foreach (var kv in part) latest[kv.Key] = kv.Value;
            }

            var count = 0;
            foreach (var mod in candidates)
            {
                if (string.IsNullOrEmpty(mod.Sha1) || !latest.TryGetValue(mod.Sha1, out var update)) continue;
                if (string.Equals(update.Sha1, mod.Sha1, StringComparison.OrdinalIgnoreCase)) continue;
                mod.SetUpdate(update);
                count++;
            }
            return count;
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
