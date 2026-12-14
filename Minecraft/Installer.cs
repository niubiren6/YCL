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
    public class InstallProgress
    {
        public string Stage { get; set; } = "";
        public double Percent { get; set; }
        public string Detail { get; set; } = "";
        public override string ToString() => $"{Stage} {Percent:P0} {Detail}";
    }

    /// <summary>原版安装：版本 json → 客户端 jar → 库文件 → 资源文件。</summary>
    public static class Installer
    {
        private const int MaxInheritDepth = 8;

        /// <summary>
        /// PCL McAssetsGetIndex(ReturnLegacyOnError:=True) 的兜底索引：
        /// 版本 json 里既没有 assetIndex 也没有可用下载地址时，用 legacy 索引，
        /// 否则 pre-1.6 的版本会一个资源都下不到。
        /// </summary>
        private const string LegacyIndexUrl =
            "https://launchermeta.mojang.com/mc-staging/assets/legacy/c0fd82e8ce9fbc93119e40d96d5a4e62cfa3f729/legacy.json";

        public static Task InstallAsync(string id, IProgress<InstallProgress> progress = null,
            CancellationToken ct = default)
            => InstallCoreAsync(id, progress, ct, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        private static async Task InstallCoreAsync(string id, IProgress<InstallProgress> progress,
            CancellationToken ct, int depth, HashSet<string> visited)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new Exception("版本 ID 为空。");
            if (depth > MaxInheritDepth)
                throw new Exception($"版本 {id} 的继承链超过 {MaxInheritDepth} 层，已停止安装。");
            if (!visited.Add(id))
                throw new Exception($"版本继承链出现循环或重复：{id}");

            Paths.EnsureMcDirs();
            progress?.Report(new InstallProgress { Stage = "获取版本信息", Percent = 0, Detail = id });

            var versionDir = Paths.Versions + id + "\\";
            var jsonPath = versionDir + id + ".json";

            // 清单里没有的版本（例如整合包自带的父版本）用本地已有的 json
            JObject json = null;
            try
            {
                json = await VersionService.FetchVersionJsonAsync(id, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (File.Exists(jsonPath))
            {
                Log.Warn($"版本 {id} 不在官方清单中，改用本地已有的 JSON：{ex.Message}");
                json = TryReadJson(jsonPath);
            }
            if (json == null)
                throw new Exception($"无法获取版本 {id} 的 JSON：清单里找不到它，本地也没有对应文件。");

            Directory.CreateDirectory(versionDir);
            File.WriteAllText(jsonPath, json.ToString());
            progress?.Report(new InstallProgress { Stage = "获取版本信息", Percent = 0.05, Detail = id });

            // 继承链：先把父版本装好（PCL DlClientJarGet / McAssetsGetIndex 都沿继承链回溯，
            // 原来这里直接抛「暂不支持 inheritsFrom」，导致 Fabric / Forge / 整合包一个都装不上）
            var parentId = (string)json["inheritsFrom"];
            if (!string.IsNullOrWhiteSpace(parentId) && !parentId.Equals(id, StringComparison.OrdinalIgnoreCase))
            {
                var parentJsonPath = Paths.Versions + parentId + "\\" + parentId + ".json";
                if (!File.Exists(parentJsonPath))
                {
                    progress?.Report(new InstallProgress { Stage = "安装前置版本", Percent = 0.05, Detail = parentId });
                    Log.Info($"版本 {id} 依赖前置版本 {parentId}，先安装它");
                    await InstallCoreAsync(parentId, progress, ct, depth + 1, visited).ConfigureAwait(false);
                }
            }

            // 客户端 jar：归属版本按 PCL DlClientJarGet 的规则取继承链最深层，
            // 与 classpath 用的 ResolveJarPath（Forge 1.17+ 例外）不是同一套规则
            var ownerId = ResolveVanillaJarOwner(id, json);
            var ownerJson = ownerId.Equals(id, StringComparison.OrdinalIgnoreCase)
                ? json
                : TryReadJson(Paths.Versions + ownerId + "\\" + ownerId + ".json");
            var client = ownerJson?["downloads"]?["client"];
            if (client != null && !string.IsNullOrEmpty((string)client["url"]))
            {
                progress?.Report(new InstallProgress { Stage = "下载客户端", Percent = 0.05, Detail = ownerId });
                await Downloader.DownloadAsync((string)client["url"],
                    Paths.Versions + ownerId + "\\" + ownerId + ".jar",
                    (string)client["sha1"], (long?)client["size"] ?? -1,
                    new Progress<double>(p => progress?.Report(new InstallProgress
                    {
                        Stage = "下载客户端", Percent = 0.05 + p * 0.20, Detail = ownerId
                    })), ct).ConfigureAwait(false);
            }
            else
            {
                Log.Warn($"版本 {id}（归属 {ownerId}）的 JSON 里没有客户端下载地址，跳过主 jar");
            }

            // 库文件：用合并后的版本，rules / natives / 根 url 兜底都在 McVersion 里处理。
            // 原来这里按 Url 过滤，会静默丢掉没有 downloads.artifact 的库（Fabric / Forge 大量如此）。
            var version = VersionService.LoadInstalled(id) ?? McVersion.FromJson(json, id);
            var libs = version.Libraries
                .Where(l => !string.IsNullOrEmpty(l.Path))
                .GroupBy(l => l.Path.Replace('/', '\\'), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            foreach (var lib in libs.Where(l => string.IsNullOrEmpty(l.Url)))
                Log.Warn($"库 {lib.Name} 没有可用的下载地址，将无法补全：{lib.Path}");

            progress?.Report(new InstallProgress { Stage = "下载依赖库", Percent = 0.25, Detail = $"{libs.Count} 个文件" });
            await Downloader.DownloadManyAsync(
                libs.Where(l => !string.IsNullOrEmpty(l.Url))
                    .Select(l => (l.Url, Paths.Libraries + l.Path.Replace('/', '\\'), l.Sha1, l.Size)),
                Math.Max(1, Config.Current.DownloadThreads),
                new Progress<double>(p => progress?.Report(new InstallProgress
                {
                    Stage = "下载依赖库", Percent = 0.25 + p * 0.15
                })), ct).ConfigureAwait(false);

            // 资源索引：合并后的 json 已带上父版本的 assetIndex；仍然缺失就走 legacy 兜底
            var assetIndex = version.Json?["assetIndex"] ?? version.Json?["downloads"]?["assetIndex"];
            var indexUrl = (string)assetIndex?["url"];
            var indexId = (string)assetIndex?["id"] ?? version.AssetsIndex;
            if (string.IsNullOrEmpty(indexUrl))
            {
                Log.Warn($"版本 {id} 没有资源索引下载地址，改用 legacy 索引");
                indexUrl = LegacyIndexUrl;
                indexId = "legacy";
            }

            progress?.Report(new InstallProgress { Stage = "下载资源索引", Percent = 0.40, Detail = indexId });
            var indexPath = Paths.AssetIndexes + indexId + ".json";
            await Downloader.DownloadAsync(indexUrl, indexPath, (string)assetIndex?["sha1"],
                (long?)assetIndex?["size"] ?? -1, null, ct).ConfigureAwait(false);

            var index = TryReadJson(indexPath);
            if (index != null)
            {
                // 资源落盘位置必须按索引的 map_to_resources / virtual 分流（PCL ModMinecraft.vb:2019-2047），
                // 否则 1.6~1.7 的资源会下到 objects/ 而游戏去 versions/<id>/resources 找，结果是紫黑块 + 无声
                var indieDir = Launcher.GameDirectory(version);
                var files = new List<(string, string, string, long)>();
                foreach (var obj in (index["objects"] as JObject ?? new JObject()).Properties())
                {
                    var hash = (string)obj.Value?["hash"];
                    if (string.IsNullOrEmpty(hash) || hash.Length < 2) continue;
                    files.Add((
                        "https://resources.download.minecraft.net/" + hash.Substring(0, 2) + "/" + hash,
                        VersionIntegrity.AssetLocalPath(index, obj.Name, hash, indieDir),
                        hash, (long?)obj.Value?["size"] ?? -1));
                }
                progress?.Report(new InstallProgress { Stage = "下载游戏资源", Percent = 0.45, Detail = $"{files.Count} 个文件" });
                await Downloader.DownloadManyAsync(files, Math.Max(1, Config.Current.DownloadThreads * 2),
                    new Progress<double>(p => progress?.Report(new InstallProgress
                    {
                        Stage = "下载游戏资源", Percent = 0.45 + p * 0.50
                    })), ct).ConfigureAwait(false);
            }

            // 日志配置（1.12+），失败不影响游戏启动
            try
            {
                var logging = version.Json?["logging"]?["client"] as JObject;
                if (logging != null && logging["file"] != null)
                {
                    var logId = (string)logging["file"]["id"];
                    var logPath = Paths.Assets + "log_configs\\" + logId;
                    await Downloader.DownloadAsync((string)logging["file"]["url"], logPath,
                        (string)logging["file"]["sha1"], (long?)logging["file"]["size"] ?? -1, null, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("日志配置下载失败（不影响启动）：" + ex.Message);
            }

            progress?.Report(new InstallProgress { Stage = "安装完成", Percent = 1, Detail = id });
            Log.Info($"版本安装完成：{id}");
        }

        /// <summary>
        /// 下载主 jar 时归属哪个版本。PCL DlClientJarGet 的规则：一直沿 inheritsFrom 走到最深层，
        /// 不看 jar 字段、也没有 Forge 1.17+ 的例外（那是 classpath 用的规则）。
        /// </summary>
        private static string ResolveVanillaJarOwner(string id, JObject json)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = id;
            var currentJson = json;
            while (currentJson != null && visited.Add(current))
            {
                var parentId = (string)currentJson["inheritsFrom"];
                if (string.IsNullOrWhiteSpace(parentId)) break;
                if (parentId.Equals(current, StringComparison.OrdinalIgnoreCase)) break;
                var parentJson = TryReadJson(Paths.Versions + parentId + "\\" + parentId + ".json");
                if (parentJson == null) break;
                current = parentId;
                currentJson = parentJson;
            }
            return current;
        }

        private static JObject TryReadJson(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return JObject.Parse(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                Log.Warn($"解析 {path} 失败：{ex.Message}");
                return null;
            }
        }
    }
}
