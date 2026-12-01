using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>社区资源下载：Mod / 资源包 / 光影包直接进对应目录；整合包解压为独立实例。</summary>
    public static class ResourceInstaller
    {
        public static string TargetFolder(string projectType)
        {
            switch (projectType)
            {
                case "mod": return Paths.McDir + "mods\\";
                case "resourcepack": return Paths.McDir + "resourcepacks\\";
                case "shader": return Paths.McDir + "shaderpacks\\";
                default: return Paths.Data + "modpacks\\";
            }
        }

        public static async Task<string> DownloadAsync(ResourceProject project, ResourceVersion version,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
        {
            var folder = TargetFolder(project.ProjectType);
            Directory.CreateDirectory(folder);
            var name = Sanitize(version.FileName ?? (project.Slug + ".jar"));
            var path = Path.Combine(folder, name);
            progress?.Report(new InstallProgress { Stage = "下载 " + project.Title, Percent = 0 });
            await Downloader.DownloadAsync(version.DownloadUrl, path, version.Sha1, version.Size,
                new Progress<double>(p => progress?.Report(new InstallProgress { Stage = "下载 " + project.Title, Percent = p })), ct)
                .ConfigureAwait(false);
            Log.Info($"已下载 [{project.Title}] {version.VersionNumber} → {path}");
            return path;
        }

        /// <summary>下载 Mod 并自动补齐必需依赖。</summary>
        public static async Task<List<string>> DownloadWithDependenciesAsync(ResourceProject project, ResourceVersion version,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
        {
            var saved = new List<string>();
            var folder = TargetFolder(project.ProjectType);
            Directory.CreateDirectory(folder);

            progress?.Report(new InstallProgress { Stage = "下载 " + project.Title, Percent = 0 });
            saved.Add(await DownloadAsync(project, version, Clone(progress, 0, 0.55), ct).ConfigureAwait(false));

            var deps = version.Dependencies?.Where(d => d.Type == "required").ToList() ?? new List<ResourceDependency>();
            var index = 0;
            foreach (var dep in deps)
            {
                index++;
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (string.IsNullOrEmpty(dep.ProjectId)) continue;
                    ResourceVersion depVersion = null;
                    if (!string.IsNullOrEmpty(dep.VersionId))
                        depVersion = await Modrinth.GetVersionByIdAsync(dep.VersionId, ct).ConfigureAwait(false);
                    if (depVersion == null)
                    {
                        var gameVersion = version.GameVersions.FirstOrDefault();
                        var loader = version.Loaders.FirstOrDefault(l => !string.Equals(l, "minecraft", StringComparison.OrdinalIgnoreCase));
                        depVersion = await Modrinth.GetBestVersionAsync(dep.ProjectId, gameVersion, loader, ct).ConfigureAwait(false);
                    }
                    if (depVersion == null) continue;

                    var depPath = Path.Combine(folder, Sanitize(depVersion.FileName));
                    if (File.Exists(depPath))
                    {
                        Log.Info("依赖已存在，跳过：" + Path.GetFileName(depPath));
                        continue;
                    }
                    progress?.Report(new InstallProgress { Stage = "下载依赖", Percent = 0.55 + 0.4 * index / Math.Max(1, deps.Count), Detail = depVersion.Name });
                    await Downloader.DownloadAsync(depVersion.DownloadUrl, depPath, depVersion.Sha1, depVersion.Size, null, ct).ConfigureAwait(false);
                    saved.Add(depPath);
                    Log.Info("已下载依赖：" + Path.GetFileName(depPath));
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    Log.Warn("依赖下载失败：" + dep.ProjectId + " → " + ex.Message);
                }
            }

            progress?.Report(new InstallProgress { Stage = "安装完成", Percent = 1, Detail = $"{saved.Count} 个文件" });
            return saved;
        }

        /// <summary>安装整合包：装好对应加载器，再把 mods/config 解到新的独立实例目录。</summary>
        public static async Task<string> InstallModpackAsync(ResourceProject project, ResourceVersion version,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
        {
            var tempDir = Paths.Data + "temp\\";
            Directory.CreateDirectory(tempDir);
            var packFile = tempDir + Sanitize(version.FileName ?? (project.Slug + ".mrpack"));

            progress?.Report(new InstallProgress { Stage = "下载整合包", Percent = 0.02 });
            await Downloader.DownloadAsync(version.DownloadUrl, packFile, version.Sha1, version.Size,
                new Progress<double>(p => progress?.Report(new InstallProgress { Stage = "下载整合包", Percent = 0.02 + p * 0.18 })), ct)
                .ConfigureAwait(false);

            string mc = null;
            using (var zip = ZipFile.OpenRead(packFile))
            {
                var indexEntry = zip.GetEntry("modrinth.index.json");
                if (indexEntry == null) throw new Exception("这不是有效的 Modrinth 整合包（缺少 modrinth.index.json）。");
                JObject index;
                using (var reader = new StreamReader(indexEntry.Open()))
                    index = JObject.Parse(reader.ReadToEnd());

                mc = (string)index["dependencies"]?["minecraft"];
                var fabric = (string)index["dependencies"]?["fabric-loader"];
                var forge = (string)index["dependencies"]?["forge"];
                if (string.IsNullOrEmpty(mc)) throw new Exception("整合包没有标注 Minecraft 版本。");

                progress?.Report(new InstallProgress { Stage = "准备加载器", Percent = 0.2 });
                var java = JavaFinder.Best(8);
                string loaderId;
                if (!string.IsNullOrEmpty(fabric))
                    loaderId = await LoaderInstaller.InstallFabricAsync(mc, fabric, Clone(progress, 0.2, 0.1), ct).ConfigureAwait(false);
                else if (!string.IsNullOrEmpty(forge))
                    loaderId = await LoaderInstaller.InstallForgeAsync(mc, forge, java, Clone(progress, 0.2, 0.1), ct).ConfigureAwait(false);
                else
                    throw new Exception("暂不支持这个整合包的加载器（只支持 Fabric / Forge）。");

                // 复制加载器配置，生成整合包独立版本
                var packId = Sanitize(project.Slug + "-" + mc);
                var packDir = Paths.Versions + packId + "\\";
                Directory.CreateDirectory(packDir);
                var loaderJson = JObject.Parse(File.ReadAllText(Paths.Versions + loaderId + "\\" + loaderId + ".json"));
                loaderJson["id"] = packId;
                File.WriteAllText(packDir + packId + ".json", loaderJson.ToString());

                // 下载整合包内的文件（mods、config、资源等）
                var files = index["files"] as JArray ?? new JArray();
                var list = new List<(string, string, string, long)>();
                foreach (var f in files.OfType<JObject>())
                {
                    var path = (string)f["path"];
                    var urls = f["downloads"] as JArray;
                    var url = urls?.FirstOrDefault()?.ToString();
                    if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(url)) continue;
                    var sha1 = (string)f["hashes"]?["sha1"];
                    list.Add((url, packDir + path.Replace('/', '\\'), sha1, (long?)f["fileSize"] ?? -1));
                }
                progress?.Report(new InstallProgress { Stage = "下载整合包内容", Percent = 0.3, Detail = $"{list.Count} 个文件" });
                await Downloader.DownloadManyAsync(list, 8, CloneDouble(progress, 0.3, 0.6), ct).ConfigureAwait(false);

                // 解压 overrides
                progress?.Report(new InstallProgress { Stage = "解压覆盖文件", Percent = 0.9 });
                foreach (var entry in zip.Entries)
                {
                    if (!entry.FullName.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var rel = entry.FullName.Substring("overrides/".Length);
                    var target = Path.Combine(packDir, rel.Replace('/', '\\'));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, true);
                }
            }

            var packResult = Sanitize(project.Slug + "-" + mc);
            progress?.Report(new InstallProgress { Stage = "整合包安装完成", Percent = 1, Detail = packResult });
            Log.Info("整合包安装完成：" + project.Title + " → " + packResult);
            return packResult;
        }

        private static IProgress<double> CloneDouble(IProgress<InstallProgress> parent, double from, double span)
        {
            if (parent == null) return null;
            return new Progress<double>(p => parent.Report(new InstallProgress
            {
                Stage = "下载整合包内容",
                Percent = from + p * span
            }));
        }

        private static IProgress<InstallProgress> Clone(IProgress<InstallProgress> parent, double from, double span)
        {
            if (parent == null) return null;
            return new Progress<InstallProgress>(p => parent.Report(new InstallProgress
            {
                Stage = p.Stage,
                Detail = p.Detail,
                Percent = from + p.Percent * span
            }));
        }

        private static string Sanitize(string name)
        {
            if (string.IsNullOrEmpty(name)) return "resource";
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }
    }
}
