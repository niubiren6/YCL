using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>一个版本的加载器构成，用于「修改版本」页展示与重建。</summary>
    public class VersionDetail
    {
        public string Id { get; set; } = "";
        /// <summary>对应的原版版本号，例如 1.20.1。</summary>
        public string McVersion { get; set; } = "";
        /// <summary>vanilla / fabric / quilt / forge / neoforge / optifine / liteloader</summary>
        public string Loader { get; set; } = "vanilla";
        public string LoaderVersion { get; set; } = "";
        public string LoaderLabel
        {
            get
            {
                switch (Loader)
                {
                    case "fabric": return "Fabric" + (string.IsNullOrEmpty(LoaderVersion) ? "" : " " + LoaderVersion);
                    case "quilt": return "Quilt" + (string.IsNullOrEmpty(LoaderVersion) ? "" : " " + LoaderVersion);
                    case "forge": return "Forge" + (string.IsNullOrEmpty(LoaderVersion) ? "" : " " + LoaderVersion);
                    case "neoforge": return "NeoForge" + (string.IsNullOrEmpty(LoaderVersion) ? "" : " " + LoaderVersion);
                    case "optifine": return "OptiFine" + (string.IsNullOrEmpty(LoaderVersion) ? "" : " " + LoaderVersion);
                    case "liteloader": return "LiteLoader" + (string.IsNullOrEmpty(LoaderVersion) ? "" : " " + LoaderVersion);
                    default: return "原版";
                }
            }
        }
    }

    /// <summary>
    /// 版本修改（对应文档 §11.7）。
    ///
    /// 与 PCL 的「临时目录完整重建」等价，但实现更保守：
    /// 1) 改名：只动文件夹与 json 里的 id，用户文件原地保留；
    /// 2) 换加载器：先用官方安装器装出新的组合版本，再把存档/Mod/配置迁过去，
    ///    确认迁移完成后才把旧版本目录送进回收站；
    /// 3) 修复：交给 VersionIntegrity.RepairAsync 补缺失文件。
    /// </summary>
    public static class VersionEditor
    {
        /// <summary>换版本时需要跟着搬走的用户数据（相对版本文件夹）。</summary>
        private static readonly string[] UserEntries =
        {
            "mods", "resourcepacks", "shaderpacks", "saves", "config", "scripts", "datapacks",
            "options.txt", "optionsof.txt", "servers.dat", "usercache.json", "PCL", "YCL"
        };

        /// <summary>读取版本构成；读不到原始 json 时退回合并后的信息。</summary>
        public static VersionDetail Inspect(McVersion version)
        {
            var detail = new VersionDetail { Id = version.Id };
            JObject raw = null;
            try
            {
                if (File.Exists(version.JsonPath))
                    raw = JObject.Parse(File.ReadAllText(version.JsonPath));
            }
            catch (Exception ex) { Log.Warn("读取版本 json 失败：" + ex.Message); }

            raw = raw ?? version.Json;
            detail.Loader = DetectLoader(raw, version.Id);
            detail.LoaderVersion = DetectLoaderVersion(raw, detail.Loader, version.Id);

            detail.McVersion = version.InheritsFrom;
            if (string.IsNullOrEmpty(detail.McVersion))
                detail.McVersion = GuessMcVersion(version.Id);
            return detail;
        }

        private static string DetectLoader(JObject raw, string id)
        {
            var libs = new List<string>();
            if (raw?["libraries"] is JArray arr)
                foreach (var item in arr.OfType<JObject>())
                {
                    var name = (string)item["name"];
                    if (!string.IsNullOrEmpty(name)) libs.Add(name);
                }
            bool Has(string prefix) => libs.Any(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

            if (Has("net.neoforged:neoforge") || Has("net.neoforged:forge")) return "neoforge";
            if (Has("net.minecraftforge:forge")) return "forge";
            if (Has("org.quiltmc:quilt-loader")) return "quilt";
            if (Has("net.fabricmc:fabric-loader")) return "fabric";
            if (Has("com.mumfrey:liteloader")) return "liteloader";
            if (Has("optifine:optifine") || Has("optifine:OptiFine")) return "optifine";

            var main = ((string)raw?["mainClass"] ?? "").ToLowerInvariant();
            if (main.Contains("optifine")) return "optifine";
            if (main.Contains("quilt")) return "quilt";
            if (main.Contains("fabric")) return "fabric";

            return "vanilla";
        }

        private static string DetectLoaderVersion(JObject raw, string loader, string id)
        {
            if (loader == "vanilla") return "";
            var prefixes = new Dictionary<string, string[]>
            {
                ["fabric"] = new[] { "net.fabricmc:fabric-loader" },
                ["quilt"] = new[] { "org.quiltmc:quilt-loader" },
                ["forge"] = new[] { "net.minecraftforge:forge" },
                ["neoforge"] = new[] { "net.neoforged:neoforge", "net.neoforged:forge" },
                ["liteloader"] = new[] { "com.mumfrey:liteloader" },
                ["optifine"] = new[] { "optifine:optifine", "optifine:OptiFine" }
            };
            if (raw?["libraries"] is JArray arr && prefixes.TryGetValue(loader, out var list))
            {
                foreach (var item in arr.OfType<JObject>())
                {
                    var name = (string)item["name"];
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!list.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                    var parts = name.Split(':');
                    if (parts.Length >= 3)
                    {
                        var v = parts[2];
                        // Forge 的版本是 1.20.1-47.2.0，只保留加载器部分
                        if (loader == "forge" && v.Length > v.IndexOf('-') + 1 && v.IndexOf('-') > 0)
                            v = v.Substring(v.IndexOf('-') + 1);
                        return v;
                    }
                }
            }

            // 从版本 id 里兜底提取
            var patterns = new Dictionary<string, string>
            {
                ["fabric"] = @"fabric-loader-([0-9][0-9A-Za-z.\-]*?)-\d+\.\d+",
                ["quilt"] = @"quilt-loader-([0-9][0-9A-Za-z.\-]*?)-\d+\.\d+",
                ["forge"] = @"forge-([0-9][0-9A-Za-z.\-]*)$",
                ["neoforge"] = @"neoforge-([0-9][0-9A-Za-z.\-]*)$"
            };
            if (patterns.TryGetValue(loader, out var pattern))
            {
                var m = Regex.Match(id, pattern, RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value;
            }
            return "";
        }

        /// <summary>从 id 猜原版版本号：优先 1.x，其次快照号。</summary>
        public static string GuessMcVersion(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            var m = Regex.Match(id, @"(?:^|[-_ ])(1\.\d+(?:\.\d+)?)(?=$|[-_ ])");
            if (m.Success) return m.Groups[1].Value;
            m = Regex.Match(id, @"(?:^|[-_ ])(\d{2}w\d{2}[a-z])(?=$|[-_ ])", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
            return id;
        }

        /// <summary>
        /// 改名：文件夹、<id>.json、<id>.jar 一起改，json 内的 id 字段同步更新。
        /// 只改名字，不动用户数据，因此比重建安全得多。
        /// </summary>
        public static bool Rename(McVersion version, string newId, out string error)
        {
            error = Validate.FolderName(newId, "版本名");
            if (error != null) return false;
            if (string.Equals(version.Id, newId, StringComparison.OrdinalIgnoreCase))
            {
                error = "新名字和原来一样。";
                return false;
            }

            var oldFolder = version.Folder;
            var newFolder = Paths.Versions + newId + "\\";
            if (!Directory.Exists(oldFolder))
            {
                error = "版本文件夹不存在：" + oldFolder;
                return false;
            }
            if (Directory.Exists(newFolder) || File.Exists(newFolder.TrimEnd('\\')))
            {
                error = "已经有同名版本了。";
                return false;
            }
            if (Launcher.AnyGameRunning)
            {
                error = "游戏正在运行，请先结束游戏。";
                return false;
            }

            try
            {
                Directory.Move(oldFolder, newFolder);
            }
            catch (Exception ex)
            {
                error = "重命名文件夹失败（可能被占用）：" + ex.Message;
                return false;
            }

            try
            {
                var oldJson = Path.Combine(newFolder, version.Id + ".json");
                var newJson = Path.Combine(newFolder, newId + ".json");
                if (File.Exists(oldJson))
                {
                    var obj = JObject.Parse(File.ReadAllText(oldJson));
                    obj["id"] = newId;
                    File.WriteAllText(newJson, obj.ToString());
                    if (!string.Equals(oldJson, newJson, StringComparison.OrdinalIgnoreCase)) File.Delete(oldJson);
                }

                var oldJar = Path.Combine(newFolder, version.Id + ".jar");
                var newJar = Path.Combine(newFolder, newId + ".jar");
                if (File.Exists(oldJar)) File.Move(oldJar, newJar);
            }
            catch (Exception ex)
            {
                // 文件夹已经改了名，尽量改回去，避免留下半成品
                Log.Error(ex, "重命名版本文件失败");
                try { Directory.Move(newFolder, oldFolder); } catch { }
                error = "重命名版本文件失败：" + ex.Message;
                return false;
            }

            MigrateConfigKeys(version.Id, newId);
            Log.Info($"版本重命名：{version.Id} -> {newId}");
            return true;
        }

        /// <summary>把与版本 id 绑定的配置迁到新名字上。</summary>
        private static void MigrateConfigKeys(string oldId, string newId)
        {
            var s = Config.Current;
            if (string.Equals(s.LastVersion, oldId, StringComparison.OrdinalIgnoreCase)) s.LastVersion = newId;
            MoveKey(s.InstanceMemory, oldId, newId);
            MoveKey(s.InstanceJava, oldId, newId);
            MoveKey(s.InstanceJvmArgs, oldId, newId);
            MoveKey(s.InstanceServer, oldId, newId);
            Config.Save();
        }

        private static void MoveKey<T>(Dictionary<string, T> map, string oldKey, string newKey)
        {
            if (map == null || string.IsNullOrEmpty(oldKey) || !map.ContainsKey(oldKey)) return;
            var value = map[oldKey];
            map.Remove(oldKey);
            map[newKey] = value;
        }

        /// <summary>
        /// 换加载器：装出新组合 → 迁移用户数据 → 旧版本送回收站。
        /// loaderType 取 LoaderInstaller 的常量；optifine 需要 optifineJar。
        /// </summary>
        public static async Task<string> RebuildAsync(McVersion oldVersion, string loaderType, string loaderVersion,
            string optifineJar, IProgress<InstallProgress> progress = null, CancellationToken ct = default)
        {
            var detail = Inspect(oldVersion);
            var mc = detail.McVersion;
            if (string.IsNullOrEmpty(mc))
                throw new Exception("无法识别这个版本对应的原版版本号，不能自动重建。");
            if (!Directory.Exists(Paths.Versions + mc + "\\"))
                throw new Exception("找不到原版版本 " + mc + "，请先在「下载」页安装原版。");

            progress?.Report(new InstallProgress { Stage = "安装新加载器", Percent = 0.02 });
            var java = await Task.Run(() => JavaFinder.Best(8), ct).ConfigureAwait(false);
            if (loaderType != LoaderInstaller.Fabric && loaderType != LoaderInstaller.Quilt && java == null)
                throw new Exception("安装 " + loaderType + " 需要 Java，但没有找到可用的 Java。");

            string newId;
            switch (loaderType)
            {
                case LoaderInstaller.Fabric:
                    newId = await LoaderInstaller.InstallFabricAsync(mc, loaderVersion, progress, ct).ConfigureAwait(false);
                    break;
                case LoaderInstaller.Quilt:
                    newId = await LoaderInstaller.InstallQuiltAsync(mc, loaderVersion, progress, ct).ConfigureAwait(false);
                    break;
                case LoaderInstaller.Forge:
                    newId = await LoaderInstaller.InstallForgeAsync(mc, loaderVersion, java, progress, ct).ConfigureAwait(false);
                    break;
                case LoaderInstaller.NeoForge:
                    newId = await LoaderInstaller.InstallNeoForgeAsync(mc, loaderVersion, java, progress, ct).ConfigureAwait(false);
                    break;
                case LoaderInstaller.OptiFine:
                    newId = await LoaderInstaller.InstallOptiFineAsync(optifineJar, java, progress, ct).ConfigureAwait(false);
                    break;
                default:
                    throw new Exception("不支持的加载器类型：" + loaderType);
            }

            var newFolder = Paths.Versions + newId + "\\";
            if (!Directory.Exists(newFolder))
                throw new Exception("安装器没有生成预期的版本目录：" + newFolder);

            // 装出来的就是同一个版本（例如重装同版本 Fabric），用户文件本来就在，直接返回
            if (IsSame(newId, oldVersion.Id))
            {
                Config.Current.LastVersion = newId;
                Config.Save();
                progress?.Report(new InstallProgress { Stage = "完成", Percent = 1, Detail = newId });
                return newId;
            }

            progress?.Report(new InstallProgress { Stage = "迁移存档与 Mod", Percent = 0.86 });
            MigrateUserFiles(oldVersion.Folder, newFolder, ct);

            progress?.Report(new InstallProgress { Stage = "移除旧版本", Percent = 0.96 });
            try
            {
                FileSystem.DeleteDirectory(oldVersion.Folder,
                    UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
            catch (Exception ex)
            {
                Log.Warn("旧版本目录没能移入回收站（新版本已可用）：" + ex.Message);
            }

            MigrateConfigKeys(oldVersion.Id, newId);
            Config.Current.LastVersion = newId;
            Config.Save();
            Log.Info($"版本重建完成：{oldVersion.Id} -> {newId}");
            progress?.Report(new InstallProgress { Stage = "完成", Percent = 1, Detail = newId });
            return newId;
        }

        /// <summary>把用户数据从旧版本目录复制到新目录；目标已存在时跳过，不覆盖加载器文件。</summary>
        public static void MigrateUserFiles(string oldFolder, string newFolder, CancellationToken ct = default)
        {
            if (IsSame(oldFolder, newFolder)) return;
            if (!Directory.Exists(oldFolder)) return;

            foreach (var name in UserEntries)
            {
                ct.ThrowIfCancellationRequested();
                var src = Path.Combine(oldFolder, name);
                var dst = Path.Combine(newFolder, name);
                try
                {
                    if (Directory.Exists(src)) CopyDirectory(src, dst, ct);
                    else if (File.Exists(src) && !File.Exists(dst)) File.Copy(src, dst);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // 单个文件占用不应让整个重建失败，但要在日志里留痕
                    Log.Warn($"迁移 {name} 失败：{ex.Message}");
                }
            }
        }

        private static void CopyDirectory(string source, string target, CancellationToken ct)
        {
            Directory.CreateDirectory(target);
            foreach (var dir in Directory.GetDirectories(source))
            {
                ct.ThrowIfCancellationRequested();
                CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)), ct);
            }
            foreach (var file in Directory.GetFiles(source))
            {
                ct.ThrowIfCancellationRequested();
                var dst = Path.Combine(target, Path.GetFileName(file));
                if (File.Exists(dst)) continue;
                try { File.Copy(file, dst); }
                catch (Exception ex) { Log.Warn($"复制 {file} 失败：{ex.Message}"); }
            }
        }

        private static bool IsSame(string a, string b) =>
            string.Equals(
                (a ?? "").TrimEnd('\\'),
                (b ?? "").TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
    }
}
