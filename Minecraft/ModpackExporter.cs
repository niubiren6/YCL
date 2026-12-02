using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YCL.Core;
using YCL.UI;

namespace YCL.Minecraft
{
    /// <summary>
    /// 把当前实例导出成 Modrinth 整合包（.mrpack）：
    /// modrinth.index.json + overrides/，能在 Modrinth 代码里找到的 Mod 走下载地址，找不到的放进 overrides。
    /// 对应提示词文档 §13 的核心流程（个人使用裁剪版）。
    /// </summary>
    public static class ModpackExporter
    {
        public static async Task<string> ExportAsync(McVersion version, string outputPath, string packName, string packVersion,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
        {
            if (version == null) throw new Exception("没有选择版本。");
            if (string.IsNullOrWhiteSpace(outputPath)) throw new Exception("没有指定导出路径。");

            progress?.Report(new InstallProgress { Stage = "准备导出", Percent = 0 });
            var temp = Path.Combine(Paths.Data, "export", Guid.NewGuid().ToString("N"));
            var overridesDir = Path.Combine(temp, "overrides");
            Directory.CreateDirectory(overridesDir);

            try
            {
                var gameDir = GameDir(version);
                var modsFolder = ModService.ModsFolder(version);
                var files = new JArray();

                // 1. mods：先算哈希，再去 Modrinth 反查下载地址
                var jars = Directory.Exists(modsFolder)
                    ? Directory.GetFiles(modsFolder).Where(f => f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                                                             || f.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)).ToList()
                    : new List<string>();
                var hashByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var jar in jars) hashByPath[jar] = ModService.ComputeSha1(jar);

                var lookup = new Dictionary<string, ModUpdate>(StringComparer.OrdinalIgnoreCase);
                var hashes = hashByPath.Values.Where(h => !string.IsNullOrEmpty(h)).Distinct().ToList();
                for (var i = 0; i < hashes.Count; i += 100)
                {
                    ct.ThrowIfCancellationRequested();
                    var part = await Modrinth.PostVersionFilesAsync(hashes.Skip(i).Take(100).ToList(), ct).ConfigureAwait(false);
                    foreach (var kv in part) lookup[kv.Key] = kv.Value;
                }

                var hosted = 0;
                var fallback = 0;
                foreach (var jar in jars)
                {
                    ct.ThrowIfCancellationRequested();
                    var sha1 = hashByPath[jar];
                    var fileName = Path.GetFileName(jar);
                    if (sha1 != null && lookup.TryGetValue(sha1, out var info) && !string.IsNullOrEmpty(info.DownloadUrl))
                    {
                        files.Add(new JObject
                        {
                            ["path"] = "mods/" + fileName.Replace(".disabled", ""),
                            ["hashes"] = new JObject
                            {
                                ["sha1"] = sha1,
                                ["sha512"] = Sha512(jar)
                            },
                            ["downloads"] = new JArray(info.DownloadUrl),
                            ["fileSize"] = new FileInfo(jar).Length
                        });
                        hosted++;
                    }
                    else
                    {
                        var destination = Path.Combine(overridesDir, "mods", fileName);
                        Directory.CreateDirectory(Path.GetDirectoryName(destination));
                        File.Copy(jar, destination, true);
                        fallback++;
                    }
                }

                progress?.Report(new InstallProgress { Stage = "复制配置", Percent = 0.4, Detail = $"已托管 {hosted} 个，随包 {fallback} 个" });

                // 2. 配置、资源包、光影、选项
                foreach (var name in new[] { "config", "resourcepacks", "shaderpacks", "defaultconfigs", "kubejs" })
                {
                    var source = Path.Combine(gameDir, name);
                    if (Directory.Exists(source)) CopyDirectory(source, Path.Combine(overridesDir, name));
                }
                foreach (var name in new[] { "options.txt", "servers.dat" })
                {
                    var source = Path.Combine(gameDir, name);
                    if (File.Exists(source)) File.Copy(source, Path.Combine(overridesDir, name), true);
                }

                progress?.Report(new InstallProgress { Stage = "写入清单", Percent = 0.7 });

                // 3. modrinth.index.json
                var index = new JObject
                {
                    ["formatVersion"] = 1,
                    ["game"] = "minecraft",
                    ["versionId"] = string.IsNullOrWhiteSpace(packVersion) ? "1.0.0" : packVersion,
                    ["name"] = string.IsNullOrWhiteSpace(packName) ? version.Id : packName,
                    ["files"] = files,
                    ["dependencies"] = BuildDependencies(version)
                };
                File.WriteAllText(Path.Combine(temp, "modrinth.index.json"),
                    index.ToString(Formatting.Indented), new UTF8Encoding(false));

                progress?.Report(new InstallProgress { Stage = "压缩整合包", Percent = 0.85 });

                // 4. 打包
                var folder = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                if (File.Exists(outputPath)) File.Delete(outputPath);
                ZipFile.CreateFromDirectory(temp, outputPath, CompressionLevel.Optimal, false);

                progress?.Report(new InstallProgress { Stage = "导出完成", Percent = 1, Detail = outputPath });
                Log.Info($"整合包已导出：{outputPath}（托管 {hosted}，随包 {fallback}）");
                return outputPath;
            }
            finally
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
            }
        }

        private static JObject BuildDependencies(McVersion version)
        {
            var dependencies = new JObject();
            var id = version.Id ?? "";
            var lower = id.ToLowerInvariant();

            if (lower.Contains("fabric-loader-"))
            {
                var tail = lower.Substring(lower.IndexOf("fabric-loader-", StringComparison.Ordinal) + "fabric-loader-".Length);
                dependencies["fabric-loader"] = tail.Split('-')[0];
            }
            else if (lower.Contains("neoforge-"))
            {
                var index = lower.IndexOf("neoforge-", StringComparison.Ordinal);
                // 版本名形如 1.20.1-neoforge-47.1.0，只取加载器版本部分
                dependencies["neoforge"] = index >= 0 ? id.Substring(index + "neoforge-".Length).Split('-').Last() : "";
            }
            else if (lower.Contains("forge-"))
            {
                var index = lower.IndexOf("forge-", StringComparison.Ordinal);
                // 版本名形如 1.20.1-forge-47.2.0，不能把 Minecraft 版本也带进去
                dependencies["forge"] = index >= 0 ? id.Substring(index + "forge-".Length).Split('-').Last() : "";
            }
            else if (lower.Contains("quilt"))
            {
                dependencies["quilt-loader"] = "";
            }

            dependencies["minecraft"] = BaseMinecraftVersion(version);
            return dependencies;
        }

        /// <summary>取原版 Minecraft 版本号：优先 inheritsFrom，否则从版本名开头解析。</summary>
        private static string BaseMinecraftVersion(McVersion version)
        {
            if (!string.IsNullOrWhiteSpace(version.InheritsFrom)) return version.InheritsFrom;
            var match = System.Text.RegularExpressions.Regex.Match(version.Id ?? "", @"\b\d+\.\d+(?:\.\d+)?\b");
            return match.Success ? match.Value : version.Id;
        }

        private static string GameDir(McVersion version)
        {
            var isolated = Path.Combine(version.Folder, "mods");
            return Directory.Exists(isolated) ? version.Folder.TrimEnd('\\') : Paths.McDir.TrimEnd('\\');
        }

        private static string Sha512(string path)
        {
            try
            {
                using (var sha = SHA512.Create())
                using (var stream = File.OpenRead(path))
                    return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            }
            catch
            {
                return "";
            }
        }

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
            foreach (var dir in Directory.GetDirectories(source))
                CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }
}
