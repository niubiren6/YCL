using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>模组加载器安装：Fabric（meta API）、Forge（maven + 运行安装器）、OptiFine（导入本地安装包）。</summary>
    public static class LoaderInstaller
    {
        public const string Fabric = "fabric";
        public const string Forge = "forge";
        public const string OptiFine = "optifine";

        // ---------- Fabric ----------

        public static async Task<List<string>> GetFabricLoadersAsync(string mcVersion, CancellationToken ct = default)
        {
            var text = await Downloader.GetStringAsync($"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}", ct).ConfigureAwait(false);
            var arr = JArray.Parse(text);
            return arr.Select(v => (string)v["loader"]?["version"])
                      .Where(v => !string.IsNullOrEmpty(v))
                      .ToList();
        }

        public static async Task<string> InstallFabricAsync(string mcVersion, string loaderVersion,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
        {
            progress?.Report(new InstallProgress { Stage = "获取 Fabric 配置", Percent = 0 });
            var text = await Downloader.GetStringAsync(
                $"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}/{loaderVersion}/profile/json", ct).ConfigureAwait(false);
            var json = JObject.Parse(text);
            var id = (string)json["id"];
            if (string.IsNullOrEmpty(id)) throw new Exception("Fabric 返回的配置缺少版本 ID。");

            var dir = Paths.Versions + id + "\\";
            Directory.CreateDirectory(dir);
            File.WriteAllText(dir + id + ".json", json.ToString());

            var files = new List<(string, string, string, long)>();
            foreach (var lib in (json["libraries"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var name = (string)lib["name"];
                var path = McVersion.MavenToPath(name);
                if (string.IsNullOrEmpty(path)) continue;
                var baseUrl = ((string)lib["url"] ?? "https://maven.fabricmc.net/").TrimEnd('/');
                files.Add((baseUrl + "/" + path, Paths.Libraries + path.Replace('/', '\\'), null, -1));
            }
            progress?.Report(new InstallProgress { Stage = "下载 Fabric 依赖", Percent = 0.2, Detail = $"{files.Count} 个文件" });
            await Downloader.DownloadManyAsync(files, 8,
                new Progress<double>(p => progress?.Report(new InstallProgress { Stage = "下载 Fabric 依赖", Percent = 0.2 + p * 0.8 })), ct)
                .ConfigureAwait(false);
            progress?.Report(new InstallProgress { Stage = "安装完成", Percent = 1, Detail = id });
            Log.Info("Fabric 安装完成：" + id);
            return id;
        }

        // ---------- Forge ----------

        public static async Task<List<string>> GetForgeVersionsAsync(string mcVersion, CancellationToken ct = default)
        {
            // Forge 的 maven-metadata.xml 有几 MB，必须缓存（24 小时）
            var xml = Cache.GetText("forge_maven_metadata", TimeSpan.FromHours(24));
            if (xml == null)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                xml = await Downloader.GetStringAsync("https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml", ct).ConfigureAwait(false);
                Cache.PutText("forge_maven_metadata", xml);
                Log.Info($"Forge 版本列表已更新，耗时 {sw.ElapsedMilliseconds} ms");
            }
            var list = new List<string>();
            foreach (Match m in Regex.Matches(xml, "<version>([^<]+)</version>"))
            {
                var v = m.Groups[1].Value;
                if (v.StartsWith(mcVersion + "-", StringComparison.OrdinalIgnoreCase))
                    list.Add(v.Substring(mcVersion.Length + 1));
            }
            // 让推荐/较新的版本排在前面
            return list.OrderByDescending(v => v).ToList();
        }

        public static async Task<string> InstallForgeAsync(string mcVersion, string forgeVersion, JavaInfo java,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
        {
            if (java == null || java.Major < 8) throw new Exception("安装 Forge 需要 Java 8 或更高版本。");
            var ver = mcVersion + "-" + forgeVersion;
            var url = $"https://maven.minecraftforge.net/net/minecraftforge/forge/{ver}/forge-{ver}-installer.jar";
            var tempDir = Paths.Data + "temp\\";
            Directory.CreateDirectory(tempDir);
            var jar = tempDir + $"forge-{ver}-installer.jar";

            progress?.Report(new InstallProgress { Stage = "下载 Forge 安装器", Percent = 0.02 });
            await Downloader.DownloadAsync(url, jar, null, -1,
                new Progress<double>(p => progress?.Report(new InstallProgress { Stage = "下载 Forge 安装器", Percent = 0.02 + p * 0.18 })), ct)
                .ConfigureAwait(false);

            progress?.Report(new InstallProgress { Stage = "运行 Forge 安装器", Percent = 0.2 });
            var before = InstalledIds();
            await RunInstallerAsync(java.Path, jar, $"--installClient \"{Paths.McDir.TrimEnd('\\')}\"",
                10 * 60 * 1000, ct).ConfigureAwait(false);

            var after = InstalledIds();
            var newId = after.Except(before, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(id => id.IndexOf("forge", StringComparison.OrdinalIgnoreCase) >= 0);
            if (newId == null)
                newId = after.FirstOrDefault(id => id.IndexOf("forge", StringComparison.OrdinalIgnoreCase) >= 0);
            if (newId == null) throw new Exception("Forge 安装器运行结束，但没有找到新的版本目录。");

            progress?.Report(new InstallProgress { Stage = "安装完成", Percent = 1, Detail = newId });
            Log.Info("Forge 安装完成：" + newId);
            return newId;
        }

        // ---------- OptiFine ----------

        /// <summary>用本地下载好的 OptiFine 安装包安装（官方安装器带界面，无法静默）。</summary>
        public static async Task<string> InstallOptiFineAsync(string installerJar, JavaInfo java,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
        {
            if (!File.Exists(installerJar)) throw new Exception("找不到 OptiFine 安装包：" + installerJar);
            if (java == null) throw new Exception("安装 OptiFine 需要 Java。");
            progress?.Report(new InstallProgress { Stage = "运行 OptiFine 安装器", Percent = 0.2 });
            var before = InstalledIds();
            await RunInstallerAsync(java.Path, installerJar, "", 15 * 60 * 1000, ct).ConfigureAwait(false);
            var after = InstalledIds();
            var newId = after.Except(before, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (newId == null) throw new Exception("OptiFine 安装器没有生成新版本，可能你在安装器里取消了。");
            progress?.Report(new InstallProgress { Stage = "安装完成", Percent = 1, Detail = newId });
            return newId;
        }

        // ---------- 工具 ----------

        private static List<string> InstalledIds()
        {
            try
            {
                if (!Directory.Exists(Paths.Versions)) return new List<string>();
                return Directory.GetDirectories(Paths.Versions).Select(Path.GetFileName).ToList();
            }
            catch { return new List<string>(); }
        }

        private static async Task RunInstallerAsync(string javaPath, string jar, string args, int timeoutMs, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(javaPath, $"-jar \"{jar}\" {args}".Trim())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Paths.McDir,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (s, e) => { if (e.Data != null) Log.Info("[Installer] " + e.Data); };
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) Log.Warn("[Installer] " + e.Data); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!proc.HasExited)
            {
                ct.ThrowIfCancellationRequested();
                if (DateTime.UtcNow > deadline)
                {
                    try { proc.Kill(); } catch { }
                    throw new TimeoutException("安装器运行超时。");
                }
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            if (proc.ExitCode != 0)
                throw new Exception($"安装器退出码 {proc.ExitCode}，请查看日志了解详情。");
        }
    }
}
