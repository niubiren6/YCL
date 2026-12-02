using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;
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

        /// <summary>去掉 .disabled / .old 后的文件名，用来把同一 Mod 的不同状态归为一项。</summary>
        public string EnabledName
        {
            get
            {
                var name = FileName ?? "";
                foreach (var suffix in new[] { ".disabled", ".old" })
                    if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        name = name.Substring(0, name.Length - suffix.Length);
                return name;
            }
        }

        /// <summary>去掉扩展名后的显示名。</summary>
        public string DisplayName
        {
            get
            {
                var name = EnabledName;
                foreach (var suffix in new[] { ".jar", ".litemod", ".zip" })
                    if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        name = name.Substring(0, name.Length - suffix.Length);
                return name;
            }
        }

        public string Name => DisplayName;
        public string SizeText => Size > 1024 * 1024 ? $"{Size / 1024.0 / 1024.0:F1} MB" : $"{Math.Max(1, Size / 1024)} KB";
        /// <summary>jar 的 SHA1，按需计算并缓存 6 小时。</summary>
        public string Sha1 { get; set; }
        /// <summary>检查更新后填写的可更新版本。</summary>
        public ModUpdate Update { get; private set; }
        public string StateText => Update != null ? "可更新 " + Update.VersionNumber
            : Enabled ? "已启用" : FileName.EndsWith(".old", StringComparison.OrdinalIgnoreCase) ? "旧版本" : "已禁用";

        public void SetUpdate(ModUpdate update)
        {
            Update = update;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StateText)));
        }
    }

    /// <summary>本地 mods 目录的读取、搜索、启用/禁用、更新与删除。</summary>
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

        private static bool IsModFile(string name)
        {
            foreach (var suffix in new[] { ".jar", ".jar.disabled", ".jar.old", ".litemod", ".litemod.disabled", ".litemod.old" })
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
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
                    if (!IsModFile(name)) continue;
                    var enabled = name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                                  name.EndsWith(".litemod", StringComparison.OrdinalIgnoreCase);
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

            // 同一个 Mod 的启用/禁用/旧版文件只显示一项，优先级：启用 > 禁用 > 旧版
            var groups = list.GroupBy(m => m.EnabledName, StringComparer.OrdinalIgnoreCase);
            var result = new List<LocalMod>();
            foreach (var group in groups)
            {
                var pick = group.OrderByDescending(m => m.Enabled ? 2 : m.FileName.EndsWith(".old", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(m => m.FileName, StringComparer.OrdinalIgnoreCase).First();
                result.Add(pick);
            }
            return result.OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>按显示名/文件名/版本加权搜索（文档 §12 本地 Mod）。</summary>
        public static List<LocalMod> Search(IEnumerable<LocalMod> mods, string query)
        {
            if (mods == null) return new List<LocalMod>();
            var q = (query ?? "").Trim();
            if (q.Length == 0) return mods.ToList();
            var terms = q.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return mods.Select(m => new
                {
                    Mod = m,
                    Score = terms.Sum(t =>
                        (m.DisplayName.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0 ? 1.0 : 0) +
                        (m.FileName.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0 ? 0.6 : 0) +
                        (ExtractVersion(m.FileName).IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0 ? 0.2 : 0))
                })
                .Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Mod.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Mod).ToList();
        }

        private static string ExtractVersion(string fileName)
        {
            var match = System.Text.RegularExpressions.Regex.Match(fileName ?? "", @"\d+(?:\.\d+){1,3}");
            return match.Success ? match.Value : "";
        }

        private static string ComputeHash(string path, string algorithm)
        {
            try
            {
                using (var hash = algorithm == "SHA256" ? (HashAlgorithm)SHA256.Create() : SHA1.Create())
                using (var stream = File.OpenRead(path))
                    return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            }
            catch { return null; }
        }

        /// <summary>SHA1 缓存 6 小时，避免每次检查更新都重读所有 jar。</summary>
        private static string CachedSha1(string path)
        {
            var key = "modsha|" + path + "|" + File.GetLastWriteTimeUtc(path).Ticks;
            var cached = Cache.GetText(key, TimeSpan.FromHours(6));
            if (!string.IsNullOrEmpty(cached)) return cached;
            var sha = ComputeHash(path, "SHA1");
            if (!string.IsNullOrEmpty(sha)) Cache.PutText(key, sha);
            return sha;
        }

        public static string ComputeSha1(string path) => CachedSha1(path);

        /// <summary>按 SHA1 批量检查更新（每批 100 个，走 /version_files/update）。</summary>
        public static async Task<int> CheckUpdatesAsync(List<LocalMod> mods, string gameVersion, string loader,
            CancellationToken ct = default)
        {
            var candidates = mods.Where(m => IsModFile(m.FileName)).ToList();
            foreach (var mod in candidates) mod.Sha1 = mod.Sha1 ?? CachedSha1(mod.FullPath);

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
            var folder = Path.GetDirectoryName(mod.FullPath);
            var enabledName = mod.EnabledName;

            // 同名不同文件同时启用时，若内容不同则拒绝，避免两个版本一起加载
            if (enabled)
            {
                var duplicates = Directory.GetFiles(folder)
                    .Where(f => !string.Equals(f, mod.FullPath, StringComparison.OrdinalIgnoreCase))
                    .Where(f => string.Equals(Path.GetFileName(f), enabledName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var other in duplicates)
                {
                    var left = ComputeHash(mod.FullPath, "SHA256");
                    var right = ComputeHash(other, "SHA256");
                    if (!string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("同名的 Mod 已有另一个版本且内容不同：" + Path.GetFileName(other) + "。\n请先删除或改名其中一个。");
                }
            }

            var target = enabled
                ? Path.Combine(folder, enabledName)
                : mod.FullPath + ".disabled";
            if (File.Exists(target) && !string.Equals(target, mod.FullPath, StringComparison.OrdinalIgnoreCase))
                throw new Exception("目标文件已存在：" + Path.GetFileName(target));
            File.Move(mod.FullPath, target);
            Log.Info((enabled ? "启用" : "禁用") + " Mod：" + Path.GetFileName(target));
        }

        /// <summary>删除一个 Mod 的所有状态变体（jar / disabled / old）。</summary>
        public static void Delete(LocalMod mod, bool permanent = false)
        {
            if (mod == null) return;
            var folder = Path.GetDirectoryName(mod.FullPath);
            var enabledName = mod.EnabledName;
            var variants = Directory.Exists(folder)
                ? Directory.GetFiles(folder).Where(f =>
                    string.Equals(Path.GetFileName(f), enabledName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(f), enabledName + ".disabled", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(f), enabledName + ".old", StringComparison.OrdinalIgnoreCase))
                    .ToList()
                : new List<string>();
            if (!variants.Any() && File.Exists(mod.FullPath)) variants.Add(mod.FullPath);

            foreach (var file in variants)
            {
                try
                {
                    if (permanent) File.Delete(file);
                    else FileSystem.DeleteFile(file, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    Log.Info((permanent ? "永久删除" : "删除") + " Mod：" + Path.GetFileName(file));
                }
                catch (Exception ex) { Log.Warn("删除 Mod 失败：" + file + " → " + ex.Message); }
            }
        }

        /// <summary>
        /// 更新 Mod：先下到临时文件，校验通过后再替换旧文件。
        /// 这样下载失败或文件名与旧文件相同时都不会丢掉原文件（文档 §12 边界）。
        /// </summary>
        public static async Task UpdateAsync(LocalMod mod, ModUpdate update,
            IProgress<string> progress = null, CancellationToken ct = default)
        {
            if (mod == null || update == null || string.IsNullOrEmpty(update.DownloadUrl)) return;
            var folder = Path.GetDirectoryName(mod.FullPath);
            Directory.CreateDirectory(folder);
            var fileName = string.IsNullOrEmpty(update.FileName) ? mod.EnabledName : update.FileName;
            var target = Path.Combine(folder, Path.GetFileName(fileName));
            var temp = target + ".yclupdate.tmp";

            try
            {
                progress?.Report("下载 " + mod.DisplayName + " → " + update.VersionNumber);
                await Downloader.DownloadAsync(update.DownloadUrl, temp, update.Sha1, update.Size,
                    ct: ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                // 校验通过才替换：删旧文件的全部变体，再把临时文件移到正式路径
                Delete(mod, true);
                if (File.Exists(target) && !string.Equals(target, mod.FullPath, StringComparison.OrdinalIgnoreCase))
                    File.Delete(target);
                File.Move(temp, target);
                Log.Info("Mod 已更新：" + Path.GetFileName(target));
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        /// <summary>安装本地 jar / litemod 到 mods 目录，返回实际安装数。</summary>
        public static int InstallFiles(IEnumerable<string> files, McVersion version)
        {
            var folder = ModsFolder(version);
            Directory.CreateDirectory(folder);
            var count = 0;
            foreach (var file in files ?? Enumerable.Empty<string>())
            {
                if (!IsModFile(Path.GetFileName(file)) && !file.EndsWith(".litemod", StringComparison.OrdinalIgnoreCase)) continue;
                if (!File.Exists(file)) continue;
                var target = Path.Combine(folder, Path.GetFileName(file));
                if (File.Exists(target)) { Log.Warn("Mod 已存在，跳过：" + Path.GetFileName(file)); continue; }
                File.Copy(file, target);
                count++;
            }
            return count;
        }
    }
}
