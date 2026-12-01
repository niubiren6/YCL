using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;
using YCL.UI;

namespace YCL.Minecraft
{
    /// <summary>
    /// 缺 Java 时自动下载 Mojang 官方运行时（个人使用裁剪版，对应文档 §7.3 的自动分支）。
    /// </summary>
    public static class JavaRuntime
    {
        private const string AllUrl =
            "https://launchermeta.mojang.com/v1/products/java-runtime/2ec0cc96c44e5a76b9c8b7c39df7210883d12871/all.json";

        public static string ComponentFor(int major)
        {
            if (major >= 21) return "java-runtime-delta";
            if (major >= 17) return "java-runtime-gamma";
            if (major >= 8) return "java-runtime-beta";
            return "jre-legacy";
        }

        /// <summary>确保指定大版本的运行时存在，返回 java.exe 路径；失败返回 null。</summary>
        public static async Task<string> EnsureAsync(int requiredMajor, IProgress<InstallProgress> progress = null,
            CancellationToken ct = default)
        {
            var component = ComponentFor(requiredMajor);
            var existing = FindJava(component);
            if (existing != null)
            {
                Log.Info($"已存在 Java 运行时：{component}");
                return existing;
            }

            try
            {
                progress?.Report(new InstallProgress { Stage = "获取 Java 运行时清单", Percent = 0.02 });
                var all = await Downloader.GetJsonAsync(AllUrl, ct).ConfigureAwait(false);
                var platform = all["windows-x64"] as JObject;
                var entry = platform?[component] as JArray;
                if (entry == null || entry.Count == 0)
                {
                    Log.Warn("没有找到适用于 windows-x64 的 Java 运行时：" + component);
                    return null;
                }

                var manifestUrl = (string)entry[0]["manifest"]?["url"];
                if (string.IsNullOrEmpty(manifestUrl)) return null;

                progress?.Report(new InstallProgress { Stage = "读取 Java 文件列表", Percent = 0.05 });
                var manifest = await Downloader.GetJsonAsync(manifestUrl, ct).ConfigureAwait(false);
                var files = manifest["files"] as JObject;
                if (files == null) return null;

                var root = Path.Combine(Paths.McDir, "runtime", component);
                var downloads = new List<(string Url, string Path, string Sha1, long Size)>();
                foreach (var property in files.Properties())
                {
                    if (!(property.Value is JObject info)) continue;
                    if ((string)info["type"] != "file") continue;
                    var raw = info["downloads"]?["raw"] as JObject;
                    if (raw == null) continue;
                    var url = (string)raw["url"];
                    if (string.IsNullOrEmpty(url)) continue;
                    downloads.Add((url, Path.Combine(root, property.Name.Replace('/', '\\')),
                        (string)raw["sha1"], (long?)raw["size"] ?? -1));
                }

                var done = 0;
                var total = downloads.Count;
                var gate = new SemaphoreSlim(6);
                var tasks = downloads.Select(async file =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await Downloader.DownloadAsync(file.Url, file.Path, file.Sha1, file.Size, null, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                        var current = Interlocked.Increment(ref done);
                        progress?.Report(new InstallProgress
                        {
                            Stage = "下载 Java 运行时",
                            Percent = 0.05 + 0.9 * current / Math.Max(1, total),
                            Detail = $"{current}/{total}"
                        });
                    }
                }).ToList();
                await Task.WhenAll(tasks).ConfigureAwait(false);

                var java = FindJava(component);
                if (java == null)
                {
                    Log.Warn("Java 运行时下载完成，但没有找到 java.exe");
                    return null;
                }
                progress?.Report(new InstallProgress { Stage = "Java 运行时就绪", Percent = 1, Detail = java });
                Log.Info("Java 运行时安装完成：" + java);
                return java;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Error(ex, "自动下载 Java 运行时失败");
                return null;
            }
        }

        private static string FindJava(string component)
        {
            var root = Path.Combine(Paths.McDir, "runtime", component);
            if (!Directory.Exists(root)) return null;
            try
            {
                return Directory.GetFiles(root, "java.exe", SearchOption.AllDirectories).FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }
    }
}
