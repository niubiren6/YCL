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

        /// <summary>
        /// 下载「加载器 profile json → 逐库下载」这类同构安装流程（Fabric / Quilt 共用）。
        /// </summary>
        private static async Task<string> InstallProfileAsync(string profileUrl, string label, string defaultMaven,
            IProgress<InstallProgress> progress, CancellationToken ct)
        {
            progress?.Report(new InstallProgress { Stage = $"获取 {label} 配置", Percent = 0 });
            var text = await Downloader.GetStringAsync(profileUrl, ct).ConfigureAwait(false);
            var json = JObject.Parse(text);
            var id = (string)json["id"];
            if (string.IsNullOrEmpty(id)) throw new Exception($"{label} 返回的配置缺少版本 ID。");

            // profile json 普遍带 inheritsFrom，父版本缺失时装完也启动不了
            await EnsureVanillaAsync((string)json["inheritsFrom"], progress, ct).ConfigureAwait(false);

            var dir = Paths.Versions + id + "\\";
            Directory.CreateDirectory(dir);
            File.WriteAllText(dir + id + ".json", json.ToString());

            var files = CollectLibraryFiles(json, id, defaultMaven);
            progress?.Report(new InstallProgress { Stage = $"下载 {label} 依赖", Percent = 0.2, Detail = $"{files.Count} 个文件" });
            await Downloader.DownloadManyAsync(files, 8,
                new Progress<double>(p => progress?.Report(new InstallProgress { Stage = $"下载 {label} 依赖", Percent = 0.2 + p * 0.8 })), ct)
                .ConfigureAwait(false);
            progress?.Report(new InstallProgress { Stage = "安装完成", Percent = 1, Detail = id });
            Log.Info($"{label} 安装完成：{id}");
            return id;
        }

        /// <summary>
        /// 从 profile json 收集库文件。走 McVersion 的解析，rules / natives / 根 url 兜底
        /// 与启动时完全一致；原来手写遍历会漏掉带 rules 的库、也拿不到 natives。
        /// </summary>
        private static List<(string, string, string, long)> CollectLibraryFiles(JObject json, string id, string defaultMaven)
        {
            const string officialMaven = "https://libraries.minecraft.net/";

            // 记下每条库在 json 里显式写的根 url，用来区分「真给了地址」和「McVersion 兜底成官方源」
            var rootUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var lib in (json["libraries"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var name = (string)lib["name"];
                if (!string.IsNullOrEmpty(name)) rootUrls[name] = (string)lib["url"];
            }

            var version = McVersion.FromJson(json, id);
            var files = new List<(string, string, string, long)>();
            foreach (var lib in version.Libraries)
            {
                if (string.IsNullOrEmpty(lib.Path)) continue;
                var url = lib.Url;
                rootUrls.TryGetValue(lib.Name ?? "", out var rootUrl);

                // 加载器的库大多托管在自己的 maven 上，json 里没写 url 时不能用官方源
                if (string.IsNullOrEmpty(url) ||
                    (string.IsNullOrEmpty(rootUrl) && url.StartsWith(officialMaven, StringComparison.OrdinalIgnoreCase)))
                {
                    var baseUrl = (string.IsNullOrEmpty(rootUrl) ? defaultMaven : rootUrl).TrimEnd('/');
                    url = baseUrl + "/" + lib.Path;
                }
                files.Add((url, Paths.Libraries + lib.Path.Replace('/', '\\'), lib.Sha1, lib.Size));
            }
            return files
                .GroupBy(f => f.Item2, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }

        /// <summary>加载器依赖的原版：缺原版先装好，否则装完也启动不了。</summary>
        private static async Task EnsureVanillaAsync(string mc, IProgress<InstallProgress> progress, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(mc)) return;
            var dir = Paths.Versions + mc + "\\";
            if (File.Exists(dir + mc + ".json") && File.Exists(dir + mc + ".jar")) return;
            progress?.Report(new InstallProgress { Stage = "安装原版 " + mc, Percent = 0 });
            Log.Info($"加载器依赖原版 {mc}，先安装它");
            await Installer.InstallAsync(mc, progress, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// 为 Minecraft 目录预写 launcher_profiles.json（PCL ModMinecraft.vb:146-168）。
        /// Forge / NeoForge 的官方安装器会读写这个文件，缺失时部分版本会直接报错退出。
        /// </summary>
        private static void EnsureLauncherProfilesJson()
        {
            try
            {
                var path = Paths.McDir + "launcher_profiles.json";
                if (File.Exists(path)) return;
                Directory.CreateDirectory(Paths.McDir);
                var now = DateTime.Now;
                var json = "{\n" +
                           "    \"profiles\": {\n" +
                           "        \"YCL\": {\n" +
                           "            \"icon\": \"Grass\",\n" +
                           "            \"name\": \"YCL\",\n" +
                           "            \"lastVersionId\": \"latest-release\",\n" +
                           "            \"type\": \"latest-release\",\n" +
                           "            \"lastUsed\": \"" + now.ToString("yyyy-MM-dd") + "T" + now.ToString("HH:mm:ss") + ".0000Z\"\n" +
                           "        }\n" +
                           "    },\n" +
                           "    \"selectedProfile\": \"YCL\",\n" +
                           "    \"clientToken\": \"23323323323323323323323323323333\"\n" +
                           "}";
                File.WriteAllText(path, json, System.Text.Encoding.GetEncoding("GB18030"));
                Log.Info("已创建 launcher_profiles.json：" + path);
            }
            catch (Exception ex)
            {
                Log.Warn("创建 launcher_profiles.json 失败（安装器可能报错）：" + ex.Message);
            }
        }

        /// <summary>
        /// Java 9+ 运行旧安装器需要显式开放模块（PCL ModDownloadLib.vb:378、942）。
        /// 不加的话 Forge / OptiFine 安装器会在访问 bootstraplauncher 时抛 IllegalAccessError。
        /// </summary>
        private static string ModuleExportsPrefix(JavaInfo java)
            => java != null && java.Major >= 9
                ? "--add-exports cpw.mods.bootstraplauncher/cpw.mods.bootstraplauncher=ALL-UNNAMED "
                : "";

        // ---------- Fabric ----------

        public static async Task<List<string>> GetFabricLoadersAsync(string mcVersion, CancellationToken ct = default)
        {
            var text = await Downloader.GetStringAsync($"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}", ct).ConfigureAwait(false);
            var arr = JArray.Parse(text);
            return arr.Select(v => (string)v["loader"]?["version"])
                      .Where(v => !string.IsNullOrEmpty(v))
                      .ToList();
        }

        public static Task<string> InstallFabricAsync(string mcVersion, string loaderVersion,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
            => InstallProfileAsync(
                $"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}/{loaderVersion}/profile/json",
                "Fabric", "https://maven.fabricmc.net/", progress, ct);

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

            // 安装器会读写 launcher_profiles.json，缺失时部分版本直接报错退出
            EnsureLauncherProfilesJson();
            await EnsureVanillaAsync(mcVersion, progress, ct).ConfigureAwait(false);

            progress?.Report(new InstallProgress { Stage = "运行 Forge 安装器", Percent = 0.2 });
            var before = InstalledIds();
            await RunInstallerAsync(java, jar, $"--installClient \"{Paths.McDir.TrimEnd('\\')}\"",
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

            EnsureLauncherProfilesJson();
            await EnsureVanillaAsync(mcVersion, progress, ct).ConfigureAwait(false);

            progress?.Report(new InstallProgress { Stage = "运行 NeoForge 安装器", Percent = 0.2 });
            var before = InstalledIds();
            await RunInstallerAsync(java, jar, $"--installClient \"{Paths.McDir.TrimEnd('\\')}\"",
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

        /// <summary>
        /// 用本地下载好的 OptiFine 安装包安装。
        /// PCL ModDownloadLib.vb:376：OptiFine 的 jar 没有可用的 Main-Class 清单，
        /// 必须用 -cp 指定主类 optifine.Installer，直接 -jar 会报「no main manifest attribute」。
        /// </summary>
        public static async Task<string> InstallOptiFineAsync(string installerJar, JavaInfo java,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
        {
            if (!File.Exists(installerJar)) throw new Exception("找不到 OptiFine 安装包：" + installerJar);
            if (java == null) throw new Exception("安装 OptiFine 需要 Java。");
            EnsureLauncherProfilesJson();
            progress?.Report(new InstallProgress { Stage = "运行 OptiFine 安装器", Percent = 0.2 });
            var before = InstalledIds();
            await RunInstallerAsync(java, installerJar, "", 15 * 60 * 1000, ct, "optifine.Installer")
                .ConfigureAwait(false);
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

        /// <summary>
        /// 运行安装器。mainClass 非空时用 -cp + 主类（OptiFine），否则用 -jar（Forge / NeoForge）。
        /// Java 9+ 统一补 --add-exports（PCL ModDownloadLib.vb:378、942）。
        /// </summary>
        private static async Task RunInstallerAsync(JavaInfo java, string jar, string args, int timeoutMs,
            CancellationToken ct, string mainClass = null)
        {
            var prefix = ModuleExportsPrefix(java);
            var launch = string.IsNullOrEmpty(mainClass)
                ? $"-jar \"{jar}\" {args}"
                : $"-Duser.home=\"{Paths.McDir.TrimEnd('\\')}\" -cp \"{jar}\" {mainClass} {args}";

            var psi = new ProcessStartInfo(java.Path, (prefix + launch).Trim())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Paths.McDir,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            // PCL ModDownloadLib.vb:390-394：安装器按 APPDATA 定位 .minecraft，
            // 指向系统目录会让它把文件装到别处去
            psi.EnvironmentVariables["APPDATA"] = Paths.McDir.TrimEnd('\\');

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
