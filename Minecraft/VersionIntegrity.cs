using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>
    /// 启动前的文件完整性检查与按需补全（对应文档 §8.5 的 DlClientFix）。
    /// 检查 jar / 库 / 资源索引 / 资源对象 / 日志配置 / 前置版本，补全时只下载缺失或损坏的文件。
    /// </summary>
    public static class VersionIntegrity
    {
        private const int MaxDepth = 8;

        public static List<string> Check(McVersion version)
        {
            var missing = new List<string>();
            if (version == null) return missing;
            CheckVersion(version, missing, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase), true);
            return missing.Distinct().ToList();
        }

        private static void CheckVersion(McVersion version, List<string> missing, int depth,
            HashSet<string> visited, bool deep)
        {
            if (depth > MaxDepth || version == null || string.IsNullOrEmpty(version.Id)) return;
            if (!visited.Add(version.Id)) return;

            var folder = version.Folder.TrimEnd('\\');
            if (!Directory.Exists(folder))
            {
                missing.Add("版本目录 " + version.Id);
                return;
            }

            var jsonPath = Path.Combine(folder, version.Id + ".json");
            if (!File.Exists(jsonPath))
            {
                missing.Add("版本 JSON " + version.Id);
                return;
            }
            var json = TryParse(jsonPath);
            if (json == null)
            {
                missing.Add("版本 JSON 损坏 " + version.Id);
                return;
            }

            var client = json["downloads"]?["client"];
            // 主 jar 可能是父版本的（Fabric / Quilt / 老 Forge），也可能由 json 的 jar 字段指定
            CheckFile(missing, "客户端 jar " + version.Id, version.ResolvedJarPath,
                (string)client?["sha1"], (long?)client?["size"] ?? -1, client != null);

            if (deep)
            {
                foreach (var lib in version.Libraries.Where(l => !string.IsNullOrEmpty(l.Path)))
                {
                    var file = Paths.Libraries + lib.Path.Replace('/', '\\');
                    CheckFile(missing, "库 " + (lib.Name ?? Path.GetFileName(file)), file,
                        lib.Sha1, lib.Size, !string.IsNullOrEmpty(lib.Sha1));
                }
            }

            if (deep)
            {
                var indexToken = json["assetIndex"] ?? json["downloads"]?["assetIndex"];
                var indexId = (string)indexToken?["id"] ?? (string)json["assets"] ?? version.AssetsIndex;
                if (!string.IsNullOrEmpty(indexId))
                {
                    var indexPath = Paths.AssetIndexes + indexId + ".json";
                    if (!File.Exists(indexPath)) missing.Add("资源索引 " + indexId);
                    else
                    {
                        var index = TryParse(indexPath);
                        if (index == null) missing.Add("资源索引损坏 " + indexId);
                        else
                        {
                            var indieDir = Launcher.GameDirectory(version);
                            foreach (var obj in (index["objects"] as JObject ?? new JObject()).Properties())
                            {
                                var hash = (string)obj.Value?["hash"];
                                if (string.IsNullOrEmpty(hash) || hash.Length < 2) continue;
                                var path = AssetLocalPath(index, obj.Name, hash, indieDir);
                                // 资源数量可能有上万条，这里只查存在性与大小，补全时仍按 SHA1 校验
                                CheckFile(missing, "资源 " + obj.Name, path, null,
                                    (long?)obj.Value?["size"] ?? -1, false);
                            }
                        }
                    }
                }

                var logFile = json["logging"]?["client"]?["file"];
                if (logFile != null)
                {
                    var logId = (string)logFile["id"];
                    if (!string.IsNullOrEmpty(logId))
                        CheckFile(missing, "日志配置 " + logId, Paths.Assets + "log_configs\\" + logId,
                            (string)logFile["sha1"], (long?)logFile["size"] ?? -1, false);
                }
            }

            var parentId = version.InheritsFrom ?? (string)json["inheritsFrom"];
            if (!string.IsNullOrEmpty(parentId) && !visited.Contains(parentId))
            {
                var parentPath = Paths.Versions + parentId + "\\" + parentId + ".json";
                if (!File.Exists(parentPath)) missing.Add("前置版本 " + parentId);
                else
                {
                    var parent = VersionService.LoadInstalled(parentId);
                    if (parent == null) missing.Add("前置版本 JSON 损坏 " + parentId);
                    // 父版本的库/资源已经合并进子版本，避免重复扫描，只查父版本自身
                    else CheckVersion(parent, missing, depth + 1, visited, false);
                }
            }
        }

        private static void CheckFile(List<string> missing, string label, string path,
            string sha1, long size, bool verifyHash)
        {
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists)
                {
                    missing.Add(label);
                    return;
                }
                if (size >= 0 && file.Length != size)
                {
                    missing.Add(label + "（大小不符）");
                    return;
                }
                if (verifyHash && !string.IsNullOrEmpty(sha1) &&
                    !string.Equals(Downloader.Sha1Of(path), sha1, StringComparison.OrdinalIgnoreCase))
                    missing.Add(label + "（校验失败）");
            }
            catch (Exception ex)
            {
                missing.Add(label + "（" + ex.Message + "）");
            }
        }

        private static JObject TryParse(string path)
        {
            try { return JObject.Parse(File.ReadAllText(path)); }
            catch (Exception ex) { Log.Warn("解析 " + path + " 失败：" + ex.Message); return null; }
        }

        /// <summary>
        /// 资源文件的本地路径。按索引的 map_to_resources / virtual 决定落盘位置
        /// （PCL ModMinecraft.vb:2019-2047），否则走 objects/&lt;hash前2位&gt;/&lt;hash&gt;。
        /// 不处理这两个字段的话，pre-1.6 的 virtual 索引和 1.6~1.7 的 map_to_resources 索引
        /// 会把资源下到 objects/ 而游戏去别处找，结果是资源全缺（紫黑块、无声）。
        /// </summary>
        public static string AssetLocalPath(JObject index, string name, string hash, string indieDir)
        {
            if (index["map_to_resources"]?.Type == JTokenType.Boolean && (bool)index["map_to_resources"])
                return Path.Combine(indieDir, "resources", name.Replace('/', '\\'));
            if (index["virtual"]?.Type == JTokenType.Boolean && (bool)index["virtual"])
                return Path.Combine(Paths.Assets.TrimEnd('\\'), "virtual", "legacy", name.Replace('/', '\\'));
            return Paths.AssetObjects + hash.Substring(0, 2) + "\\" + hash;
        }

        /// <summary>返回简短描述，便于弹窗。</summary>
        public static string Describe(List<string> missing, int max = 3)
        {
            if (missing == null || missing.Count == 0) return "";
            var head = string.Join("、", missing.Take(max));
            return missing.Count > max ? head + $" 等 {missing.Count} 项" : head;
        }

        /// <summary>
        /// 按需补全：已完好的文件会被下载器直接跳过；带 inheritsFrom 的版本不会走原版安装流程。
        /// </summary>
        public static async Task RepairAsync(McVersion version, IProgress<InstallProgress> progress = null,
            CancellationToken ct = default)
        {
            if (version == null) throw new Exception("没有可补全的版本。");
            Paths.EnsureMcDirs();

            // 父版本 json 缺失时先尝试从官方清单补齐，再按完整继承链重新加载
            version = await EnsureParentChainAsync(version, progress, ct).ConfigureAwait(false);
            var json = version.Json ?? TryParse(version.JsonPath);
            if (json == null) throw new Exception("版本 JSON 读取失败，无法补全。");

            progress?.Report(new InstallProgress { Stage = "补全版本文件", Percent = 0, Detail = version.Id });

            var client = json["downloads"]?["client"];
            if (client == null || string.IsNullOrEmpty((string)client["url"]))
                throw new Exception("版本 JSON 里没有客户端下载地址，请先安装对应原版或缺失的前置版本。");
            await Downloader.DownloadAsync((string)client["url"], version.ResolvedJarPath,
                (string)client["sha1"], (long?)client["size"] ?? -1, null, ct).ConfigureAwait(false);
            progress?.Report(new InstallProgress { Stage = "补全版本文件", Percent = 0.1, Detail = "客户端 jar" });

            var libs = version.Libraries
                .Where(l => !string.IsNullOrEmpty(l.Path) && !string.IsNullOrEmpty(l.Url)).ToList();
            await Downloader.DownloadManyAsync(
                libs.Select(l => (l.Url, Paths.Libraries + l.Path.Replace('/', '\\'), l.Sha1, l.Size)),
                Math.Max(1, Config.Current.DownloadThreads),
                new Progress<double>(p => progress?.Report(new InstallProgress
                {
                    Stage = "补全依赖库", Percent = 0.1 + p * 0.3, Detail = $"{libs.Count} 个文件"
                })), ct).ConfigureAwait(false);

            var indexToken = json["assetIndex"] ?? json["downloads"]?["assetIndex"];
            if (indexToken != null && !string.IsNullOrEmpty((string)indexToken["url"]))
            {
                var indexId = (string)indexToken["id"] ?? version.AssetsIndex;
                progress?.Report(new InstallProgress { Stage = "补全资源索引", Percent = 0.4, Detail = indexId });
                var indexPath = Paths.AssetIndexes + indexId + ".json";
                await Downloader.DownloadAsync((string)indexToken["url"], indexPath,
                    (string)indexToken["sha1"], (long?)indexToken["size"] ?? -1, null, ct).ConfigureAwait(false);

                var index = TryParse(indexPath);
                if (index != null)
                {
                    var indieDir = Launcher.GameDirectory(version);
                    var files = new List<(string, string, string, long)>();
                    foreach (var obj in (index["objects"] as JObject ?? new JObject()).Properties())
                    {
                        var hash = (string)obj.Value?["hash"];
                        if (string.IsNullOrEmpty(hash) || hash.Length < 2) continue;
                        files.Add((
                            "https://resources.download.minecraft.net/" + hash.Substring(0, 2) + "/" + hash,
                            AssetLocalPath(index, obj.Name, hash, indieDir),
                            hash, (long?)obj.Value?["size"] ?? -1));
                    }
                    progress?.Report(new InstallProgress { Stage = "补全游戏资源", Percent = 0.5, Detail = $"{files.Count} 个文件" });
                    await Downloader.DownloadManyAsync(files, Math.Max(1, Config.Current.DownloadThreads * 2),
                        new Progress<double>(p => progress?.Report(new InstallProgress
                        {
                            Stage = "补全游戏资源", Percent = 0.5 + p * 0.45, Detail = $"{files.Count} 个文件"
                        })), ct).ConfigureAwait(false);
                }
            }

            // 日志配置缺失不影响启动，失败只记日志
            try
            {
                var logFile = json["logging"]?["client"]?["file"];
                if (logFile != null && !string.IsNullOrEmpty((string)logFile["url"]))
                {
                    await Downloader.DownloadAsync((string)logFile["url"],
                        Paths.Assets + "log_configs\\" + (string)logFile["id"],
                        (string)logFile["sha1"], (long?)logFile["size"] ?? -1, null, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) { Log.Warn("补全日志配置失败（不影响启动）：" + ex.Message); }

            var still = Check(version);
            if (still.Count > 0)
                throw new Exception("补全后仍有文件缺失：" + Describe(still));

            progress?.Report(new InstallProgress { Stage = "补全完成", Percent = 1, Detail = version.Id });
            Log.Info("版本文件补全完成：" + version.Id);
        }

        private static async Task<McVersion> EnsureParentChainAsync(McVersion version,
            IProgress<InstallProgress> progress, CancellationToken ct)
        {
            var id = version.Id;
            for (var i = 0; i < MaxDepth; i++)
            {
                var path = Paths.Versions + id + "\\" + id + ".json";
                if (!File.Exists(path)) throw new Exception("缺少版本 JSON：" + path);
                var json = TryParse(path);
                var parent = json == null ? null : (string)json["inheritsFrom"];
                if (string.IsNullOrEmpty(parent)) break;

                var parentPath = Paths.Versions + parent + "\\" + parent + ".json";
                if (File.Exists(parentPath)) { id = parent; continue; }

                progress?.Report(new InstallProgress
                {
                    Stage = "补全前置版本", Percent = 0.02, Detail = parent
                });
                try
                {
                    var parentJson = await VersionService.FetchVersionJsonAsync(parent, ct).ConfigureAwait(false);
                    Directory.CreateDirectory(Paths.Versions + parent);
                    File.WriteAllText(parentPath, parentJson.ToString());
                    Log.Info("已自动补齐前置版本 JSON：" + parent);
                    id = parent;
                }
                catch (Exception ex)
                {
                    throw new Exception($"缺少前置版本「{parent}」，且无法自动下载，请先安装它。", ex);
                }
            }

            return VersionService.LoadInstalled(version.Id) ?? version;
        }
    }
}
