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
        public static async Task InstallAsync(string id, IProgress<InstallProgress> progress = null,
            CancellationToken ct = default)
        {
            Paths.EnsureMcDirs();
            progress?.Report(new InstallProgress { Stage = "获取版本信息", Percent = 0 });

            var json = await VersionService.FetchVersionJsonAsync(id, ct).ConfigureAwait(false);
            if (json["inheritsFrom"] != null)
                throw new Exception("暂不支持安装带 inheritsFrom 的版本（如 Forge/Fabric），请先安装原版。");

            var versionDir = Paths.Versions + id + "\\";
            Directory.CreateDirectory(versionDir);
            File.WriteAllText(versionDir + id + ".json", json.ToString());
            progress?.Report(new InstallProgress { Stage = "获取版本信息", Percent = 0.05 });

            // 客户端 jar
            var client = json["downloads"]?["client"];
            if (client != null)
            {
                progress?.Report(new InstallProgress { Stage = "下载客户端", Percent = 0.05 });
                await Downloader.DownloadAsync((string)client["url"], versionDir + id + ".jar",
                    (string)client["sha1"], (long?)client["size"] ?? -1,
                    new Progress<double>(p => progress?.Report(new InstallProgress { Stage = "下载客户端", Percent = 0.05 + p * 0.20 })), ct)
                    .ConfigureAwait(false);
            }

            // 库文件
            var version = McVersion.FromJson(json, id);
            var libs = version.Libraries.Where(l => !string.IsNullOrEmpty(l.Url) && string.IsNullOrEmpty(l.NativesClassifier)
                                                   || (l.NativesClassifier != null && !string.IsNullOrEmpty(l.Url))).ToList();
            progress?.Report(new InstallProgress { Stage = "下载依赖库", Percent = 0.25, Detail = $"{libs.Count} 个文件" });
            await Downloader.DownloadManyAsync(libs.Select(l => (l.Url, Paths.Libraries + l.Path.Replace('/', '\\'), l.Sha1, l.Size)),
                Math.Max(1, Config.Current.DownloadThreads), new Progress<double>(p => progress?.Report(new InstallProgress { Stage = "下载依赖库", Percent = 0.25 + p * 0.15 })), ct)
                .ConfigureAwait(false);

            // 资源索引
            var assetIndex = json["assetIndex"] ?? json["downloads"]?["assetIndex"];
            if (assetIndex != null)
            {
                progress?.Report(new InstallProgress { Stage = "下载资源索引", Percent = 0.40 });
                var indexId = (string)assetIndex["id"] ?? id;
                var indexPath = Paths.AssetIndexes + indexId + ".json";
                await Downloader.DownloadAsync((string)assetIndex["url"], indexPath, (string)assetIndex["sha1"],
                    (long?)assetIndex["size"] ?? -1, null, ct).ConfigureAwait(false);

                var index = JObject.Parse(File.ReadAllText(indexPath));
                var files = new List<(string, string, string, long)>();
                foreach (var obj in (index["objects"] as JObject ?? new JObject()).Properties())
                {
                    var hash = (string)obj.Value["hash"];
                    if (string.IsNullOrEmpty(hash) || hash.Length < 2) continue;
                    var path = Paths.AssetObjects + hash.Substring(0, 2) + "\\" + hash;
                    var url = "https://resources.download.minecraft.net/" + hash.Substring(0, 2) + "/" + hash;
                    files.Add((url, path, hash, (long?)obj.Value["size"] ?? -1));
                }
                progress?.Report(new InstallProgress { Stage = "下载游戏资源", Percent = 0.45, Detail = $"{files.Count} 个文件" });
                await Downloader.DownloadManyAsync(files, Math.Max(1, Config.Current.DownloadThreads * 2),
                    new Progress<double>(p => progress?.Report(new InstallProgress { Stage = "下载游戏资源", Percent = 0.45 + p * 0.50 })), ct)
                    .ConfigureAwait(false);
            }

            // 日志配置（1.12+），失败不影响游戏启动
            try
            {
                var logging = json["logging"]?["client"] as JObject;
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
            Log.Info($"原版安装完成：{id}");
        }
    }
}
