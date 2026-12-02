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
        public const string Quilt = "quilt";
        public const string NeoForge = "neoforge";

        // ---------- Quilt（meta API，与 Fabric 同构） ----------

        public static async Task<List<string>> GetQuiltLoadersAsync(string mcVersion, CancellationToken ct = default)
        {
            var text = await Downloader.GetStringAsync($"https://meta.quiltmc.org/v3/versions/loader/{mcVersion}", ct).ConfigureAwait(false);
            var arr = JArray.Parse(text);
            return arr.Select(v => (string)v["version"] ?? (string)v["loader"]?["version"])
                      .Where(v => !string.IsNullOrEmpty(v))
                      .Distinct()
                      .ToList();
        }

        public static Task<string> InstallQuiltAsync(string mcVersion, string loaderVersion,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
            => InstallProfileAsync(
                $"https://meta.quiltmc.org/v3/versions/loader/{mcVersion}/{loaderVersion}/profile/json",
                "Quilt", "https://maven.quiltmc.org/repository/release/", progress, ct);

        /// <summary>下载「加载器 profile json → 逐库下载」这类同构安装流程（Fabric / Quilt 共用）。</summary>
        private static async Task<string> InstallProfileAsync(string profileUrl, string label, string defaultMaven,
            IProgress<InstallProgress> progress, CancellationToken ct)
        {
            progress?.Report(new InstallProgress { Stage = $"获取 {label} 配置", Percent = 0 });
            var text = await Downloader.GetStringAsync(profileUrl, ct).ConfigureAwait(false);
            var json = JObject.Parse(text);
            var id = (string)json["id"];
            if (string.IsNullOrEmpty(id)) throw new Exception($"{label} 返回的配置缺少版本 ID。");

            var dir = Paths.Versions + id + "\\";
            Directory.CreateDirectory(dir);
            File.WriteAllText(dir + id + ".json", json.ToString());

            var files = new List<(string, string, string, long)>();
            foreach (var lib in (json["libraries"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var name = (string)lib["name"];
                var path = McVersion.MavenToPath(name);
                if (string.IsNullOrEmpty(path)) continue;
                var baseUrl = ((string)lib["url"] ?? defaultMaven).TrimEnd('/');
                files.Add((baseUrl + "/" + path, Paths.Libraries + path.Replace('/', '\\'), null, -1));
            }
            progress?.Report(new InstallProgress { Stage = $"下载 {label} 依赖", Percent = 0.2, Detail = $"{files.Count} 个文件" });
            await Downloader.DownloadManyAsync(files, 8,
                new Progress<double>(p => progress?.Report(new InstallProgress { Stage = $"下载 {label} 依赖", Percent = 0.2 + p * 0.8 })), ct)
                .ConfigureAwait(false);
            progress?.Report(new InstallProgress { Stage = "安装完成", Percent = 1, Detail = id });
            Log.Info($"{label} 安装完成：{id}");
            return id;
        }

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

        // ---------- NeoForge ----------

        /// <summary>
        /// NeoForge 版本列表。1.20.1 线在 net/neoforged/forge，1.20.2 起在 net/neoforged/neoforge，
        /// 版本号前缀与 MC 版本对应（1.20.4 → 20.4.x，1.21 → 21.0.x）。
        /// </summary>
        public static async Task<List<string>> GetNeoForgeVersionsAsync(string mcVersion, CancellationToken ct = default)
        {
            var parts = (mcVersion ?? "").Split('.');
            if (parts.Length < 2) return new List<string>();

            string xml;
            string prefix;
            if (mcVersion == "1.20.1")
            {
                xml = await Downloader.GetStringAsync("https://maven.neoforged.net/releases/net/neoforged/forge/maven-metadata.xml", ct).ConfigureAwait(false);
                prefix = "47.";
            }
            else
            {
                xml = await Downloader.GetStringAsync("https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml", ct).ConfigureAwait(false);
                prefix = parts[1] + "." + (parts.Length > 2 ? parts[2] : "0") + ".";
            }

            return Regex.Matches(xml, @"<version>([^<]+)</version>")
                        .Cast<Match>()
                        .Select(m => m.Groups[1].Value)
                        .Where(v => v.StartsWith(prefix, StringComparison.Ordinal) && !v.Contains("-beta"))
                        .Distinct()
                        .Reverse()
                        .ToList();
        }

        /// <summary>
        /// NeoForge 安装。1.20.1 线（47.x）的产物在 net/neoforged/forge 下，
        /// 1.20.2 起改到 net/neoforged/neoforge；两者安装器用法一致。
        /// </summary>
        public static async Task<string> InstallNeoForgeAsync(string mcVersion, string neoVersion, JavaInfo java,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
        {
            if (java == null || java.Major < 8) throw new Exception("安装 NeoForge 需要 Java 8 或更高版本。");
            var artifact = neoVersion.StartsWith("47.", StringComparison.Ordinal) ? "forge" : "neoforge";
            var url = $"https://maven.neoforged.net/releases/net/neoforged/{artifact}/{neoVersion}/{artifact}-{neoVersion}-installer.jar";
            var tempDir = Paths.Data + "temp\\";
            Directory.CreateDirectory(tempDir);
            var jar = tempDir + $"neoforge-{neoVersion}-installer.jar";

            progress?.Report(new InstallProgress { Stage = "下载 NeoForge 安装器", Percent = 0.02 });
            await Downloader.DownloadAsync(url, jar, null, -1,
                new Progress<double>(p => progress?.Report(new InstallProgress { Stage = "下载 NeoForge 安装器", Percent = 0.02 + p * 0.18 })), ct)
                .ConfigureAwait(false);

            progress?.Report(new InstallProgress { Stage = "运行 NeoForge 安装器", Percent = 0.2 });
            var before = InstalledIds();
            await RunInstallerAsync(java.Path, jar, $"--installClient \"{Paths.McDir.TrimEnd('\\')}\"",
                10 * 60 * 1000, ct).ConfigureAwait(false);

            var created = InstalledIds().Except(before, StringComparer.OrdinalIgnoreCase).ToList();
            var newId = created.FirstOrDefault(id => id.IndexOf("neoforge", StringComparison.OrdinalIgnoreCase) >= 0)
                        ?? created.FirstOrDefault(id => id.IndexOf("forge", StringComparison.OrdinalIgnoreCase) >= 0);
            if (newId == null)
                throw new Exception("NeoForge 安装器运行结束，但没有找到新的版本目录。\n请查看日志了解安装器输出。");

            progress?.Report(new InstallProgress { Stage = "安装完成", Percent = 1, Detail = newId });
            Log.Info("NeoForge 安装完成：" + newId);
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
