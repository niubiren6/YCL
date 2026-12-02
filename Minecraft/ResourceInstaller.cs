using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>社区资源下载：Mod / 资源包 / 光影包直接进对应目录；整合包解压为独立实例。</summary>
    public static class ResourceInstaller
    {
        /// <summary>整合包里可选文件（env.client=optional）的询问回调，返回 false 表示跳过。</summary>
        public static Func<string, bool> AskOptionalFile { get; set; }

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
                    // 依赖与原版本同平台：CurseForge 文件用 (modId,fileId)，Modrinth 用 versionId。
                    var platform = version.Platform;
                    ResourceVersion depVersion = null;
                    if (!string.IsNullOrEmpty(dep.VersionId))
                        depVersion = await ResourceRepository.GetVersionByIdAsync(platform, dep.ProjectId, dep.VersionId, ct).ConfigureAwait(false);
                    if (depVersion == null)
                    {
                        var gameVersion = version.GameVersions.FirstOrDefault();
                        var loader = version.Loaders.FirstOrDefault(l => !string.Equals(l, "minecraft", StringComparison.OrdinalIgnoreCase));
                        depVersion = await ResourceRepository.GetBestVersionAsync(platform, dep.ProjectId, gameVersion, loader, ct).ConfigureAwait(false);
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
            var packFile = tempDir + Sanitize(version.FileName ?? (project.Slug + ".zip"));

            progress?.Report(new InstallProgress { Stage = "下载整合包", Percent = 0.02 });
            await Downloader.DownloadAsync(version.DownloadUrl, packFile, version.Sha1, version.Size,
                new Progress<double>(p => progress?.Report(new InstallProgress { Stage = "下载整合包", Percent = 0.02 + p * 0.16 })), ct)
                .ConfigureAwait(false);

            string packId;
            var format = DetectFormat(packFile);
            packId = await DispatchPackAsync(project, version, packFile, format, progress, ct).ConfigureAwait(false);

            try { File.Delete(packFile); } catch { }
            progress?.Report(new InstallProgress { Stage = "整合包安装完成", Percent = 1, Detail = packId });
            Log.Info("整合包安装完成：" + project.Title + " → " + packId);
            return packId;
        }

        /// <summary>
        /// 从本地文件安装整合包（拖入窗口或手动选择）。格式自动判别，规则与下载安装一致（文档 §12.6）。
        /// </summary>
        public static async Task<string> InstallLocalPackAsync(string packFile,
            IProgress<InstallProgress> progress = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(packFile) || !File.Exists(packFile))
                throw new Exception("整合包文件不存在：" + packFile);

            var name = Path.GetFileNameWithoutExtension(packFile);
            if (string.IsNullOrWhiteSpace(name)) name = "本地整合包";

            var project = new ResourceProject
            {
                Id = "local",
                Slug = Sanitize(name),
                Title = name,
                Platform = "local",
                ProjectType = "modpack"
            };
            var version = new ResourceVersion
            {
                Id = "local",
                FileName = Path.GetFileName(packFile),
                Platform = "local"
            };

            var format = DetectFormat(packFile);
            var packId = await DispatchPackAsync(project, version, packFile, format, progress, ct).ConfigureAwait(false);
            progress?.Report(new InstallProgress { Stage = "整合包安装完成", Percent = 1, Detail = packId });
            Log.Info("本地整合包安装完成：" + name + " → " + packId);
            return packId;
        }

        /// <summary>按压缩包格式分派到具体安装流程。</summary>
        private static async Task<string> DispatchPackAsync(ResourceProject project, ResourceVersion version,
            string packFile, string format, IProgress<InstallProgress> progress, CancellationToken ct)
        {
            switch (format)
            {
                case "modrinth":
                    return await InstallModrinthPackAsync(project, packFile, progress, ct).ConfigureAwait(false);
                case "curseforge":
                    return await InstallCurseForgePackAsync(project, packFile, progress, ct).ConfigureAwait(false);
                case "mmc":
                case "hmcl":
                case "mcbbs":
                case "raw":
                    return await InstallPortablePackAsync(project, version, packFile, format, progress, ct).ConfigureAwait(false);
                default:
                    throw new Exception("无法识别这个整合包的格式（支持的格式：Modrinth .mrpack、CurseForge manifest.json、" +
                                        "MultiMC/Prism mmc-pack.json、HMCL modpack.json、MCBBS packmeta）。\n" +
                                        "压缩包内既没有 manifest.json 也没有 modrinth.index.json，请确认下载的是完整整合包。");
            }
        }

        // ---------- Modrinth（modrinth.index.json） ----------

        private static async Task<string> InstallModrinthPackAsync(ResourceProject project, string packFile,
            IProgress<InstallProgress> progress, CancellationToken ct)
        {
            string mc;
            var packId = "";

            using (var zip = ZipFile.OpenRead(packFile))
            {
                var indexEntry = zip.GetEntry("modrinth.index.json");
                if (indexEntry == null) throw new Exception("这不是有效的 Modrinth 整合包（缺少 modrinth.index.json）。");
                JObject index;
                using (var reader = new StreamReader(indexEntry.Open()))
                    index = JObject.Parse(reader.ReadToEnd());

                mc = (string)index["dependencies"]?["minecraft"];
                var fabric = (string)index["dependencies"]?["fabric-loader"];
                var quilt = (string)index["dependencies"]?["quilt-loader"];
                var forge = (string)index["dependencies"]?["forge"];
                var neoforge = (string)index["dependencies"]?["neoforge"];
                if (string.IsNullOrEmpty(mc)) throw new Exception("整合包没有标注 Minecraft 版本。");

                progress?.Report(new InstallProgress { Stage = "准备加载器", Percent = 0.2 });
                await EnsureVanillaAsync(mc, Clone(progress, 0.2, 0.1), ct).ConfigureAwait(false);

                var java = JavaFinder.Best(8);
                string loaderId;
                if (!string.IsNullOrEmpty(fabric))
                {
                    loaderId = await LoaderInstaller.InstallFabricAsync(mc, fabric, Clone(progress, 0.3, 0.1), ct).ConfigureAwait(false);
                }
                else if (!string.IsNullOrEmpty(quilt))
                {
                    loaderId = await LoaderInstaller.InstallQuiltAsync(mc, quilt, Clone(progress, 0.3, 0.1), ct).ConfigureAwait(false);
                }
                else if (!string.IsNullOrEmpty(forge))
                {
                    if (java == null || java.Major < 8)
                        throw new Exception("安装 Forge 需要 Java 8 或更高版本，但没有找到可用 Java。\n请安装 Java 后到设置页指定 java.exe。");
                    loaderId = await LoaderInstaller.InstallForgeAsync(mc, forge, java, Clone(progress, 0.3, 0.1), ct).ConfigureAwait(false);
                }
                else if (!string.IsNullOrEmpty(neoforge))
                {
                    if (java == null || java.Major < 8)
                        throw new Exception("安装 NeoForge 需要 Java 8 或更高版本，但没有找到可用 Java。\n请安装 Java 后到设置页指定 java.exe。");
                    loaderId = await LoaderInstaller.InstallNeoForgeAsync(mc, neoforge, java, Clone(progress, 0.3, 0.1), ct).ConfigureAwait(false);
                }
                else
                {
                    loaderId = mc; // 纯原版整合包
                }

                packId = UniquePackId(Sanitize(project.Slug + "-" + mc));
                var packDir = Paths.Versions + packId + "\\";
                Directory.CreateDirectory(packDir);
                CopyLoaderJson(loaderId, packId, packDir);

                // 下载整合包内的文件（mods、config、资源等）
                var files = index["files"] as JArray ?? new JArray();
                var list = new List<(string, string, string, long)>();
                foreach (var f in files.OfType<JObject>())
                {
                    var path = (string)f["path"];
                    var urls = f["downloads"] as JArray;
                    var url = urls?.FirstOrDefault()?.ToString();
                    if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(url)) continue;

                    // env.client：unsupported 直接跳过，optional 逐项询问（文档 §12.6）
                    var clientEnv = (string)f["env"]?["client"];
                    if (string.Equals(clientEnv, "unsupported", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Info("整合包标记为不支持的客户端文件，已跳过：" + path);
                        continue;
                    }
                    if (string.Equals(clientEnv, "optional", StringComparison.OrdinalIgnoreCase) && AskOptionalFile != null
                        && !AskOptionalFile(path))
                    {
                        Log.Info("用户选择跳过可选文件：" + path);
                        continue;
                    }

                    var target = Path.Combine(packDir, path.Replace('/', '\\'));
                    if (!IsInside(packDir, target)) { Log.Warn("整合包包含越界路径，已跳过：" + path); continue; }
                    var sha1 = (string)f["hashes"]?["sha1"];
                    list.Add((url, target, sha1, (long?)f["fileSize"] ?? -1));
                }
                progress?.Report(new InstallProgress { Stage = "下载整合包内容", Percent = 0.4, Detail = $"{list.Count} 个文件" });
                await Downloader.DownloadManyAsync(list, 8, CloneDouble(progress, 0.4, 0.5), ct).ConfigureAwait(false);

                // 解压 overrides
                progress?.Report(new InstallProgress { Stage = "解压覆盖文件", Percent = 0.9 });
                ExtractOverrides(zip, "overrides/", packDir);
            }

            return packId;
        }

        // ---------- CurseForge（manifest.json） ----------

        private static async Task<string> InstallCurseForgePackAsync(ResourceProject project, string packFile,
            IProgress<InstallProgress> progress, CancellationToken ct)
        {
            string mc = null;
            string loaderName = null;
            string loaderVersion = null;
            var manifestFiles = new List<(string ProjectId, string FileId, bool Required)>();

            using (var zip = ZipFile.OpenRead(packFile))
            {
                var entry = zip.GetEntry("manifest.json");
                if (entry == null)
                    throw new Exception("这不是有效的 CurseForge 整合包（缺少 manifest.json）。\n" +
                                        "如果这是 HMCL / MMC / MCBBS 格式的整合包，请解压后放入版本目录手动运行。");

                JObject manifest;
                using (var reader = new StreamReader(entry.Open()))
                    manifest = JObject.Parse(reader.ReadToEnd());

                var minecraft = manifest["minecraft"] as JObject;
                mc = (string)minecraft?["version"];
                if (string.IsNullOrEmpty(mc)) throw new Exception("整合包没有标注 Minecraft 版本。");

                var loaders = minecraft?["modLoaders"] as JArray;
                var primary = loaders?.OfType<JObject>().FirstOrDefault(x => (bool?)x["primary"] == true)
                              ?? loaders?.OfType<JObject>().FirstOrDefault();
                var loaderFull = (string)primary?["id"];   // 形如 forge-47.2.0 / fabric-0.15.11
                if (!string.IsNullOrEmpty(loaderFull))
                {
                    var dash = loaderFull.IndexOf('-');
                    if (dash > 0)
                    {
                        loaderName = loaderFull.Substring(0, dash).ToLowerInvariant();
                        loaderVersion = loaderFull.Substring(dash + 1);
                    }
                }

                foreach (var f in (manifest["files"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    var projectId = (string)f["projectID"];
                    var fileId = (string)f["fileID"];
                    if (string.IsNullOrEmpty(projectId) || string.IsNullOrEmpty(fileId)) continue;
                    manifestFiles.Add((projectId, fileId, (bool?)f["required"] ?? true));
                }

                progress?.Report(new InstallProgress { Stage = "准备加载器", Percent = 0.2 });
                await EnsureVanillaAsync(mc, Clone(progress, 0.2, 0.08), ct).ConfigureAwait(false);

                var java = JavaFinder.Best(8);
                string loaderId;
                switch (loaderName)
                {
                    case "fabric":
                        loaderId = await LoaderInstaller.InstallFabricAsync(mc, loaderVersion, Clone(progress, 0.3, 0.08), ct).ConfigureAwait(false);
                        break;
                    case "quilt":
                        loaderId = await LoaderInstaller.InstallQuiltAsync(mc, loaderVersion, Clone(progress, 0.3, 0.08), ct).ConfigureAwait(false);
                        break;
                    case "forge":
                        if (java == null || java.Major < 8)
                            throw new Exception("安装 Forge 需要 Java 8 或更高版本，但没有找到可用 Java。\n请安装 Java 后到设置页指定 java.exe。");
                        loaderId = await LoaderInstaller.InstallForgeAsync(mc, loaderVersion, java, Clone(progress, 0.3, 0.08), ct).ConfigureAwait(false);
                        break;
                    case "neoforge":
                        if (java == null || java.Major < 8)
                            throw new Exception("安装 NeoForge 需要 Java 8 或更高版本，但没有找到可用 Java。\n请安装 Java 后到设置页指定 java.exe。");
                        loaderId = await LoaderInstaller.InstallNeoForgeAsync(mc, loaderVersion, java, Clone(progress, 0.3, 0.08), ct).ConfigureAwait(false);
                        break;
                    case null:
                        loaderId = mc; // 纯原版整合包
                        break;
                    default:
                        throw new Exception($"暂不支持 {loaderName} 加载器（当前支持 Fabric / Forge / NeoForge）。\n" +
                                            "请先在「下载 → 安装新版本」里手动装好加载器，再把整合包的 overrides 解压进去。");
                }

                var packId = UniquePackId(Sanitize(project.Slug + "-" + mc));
                var packDir = Paths.Versions + packId + "\\";
                Directory.CreateDirectory(packDir);
                CopyLoaderJson(loaderId, packId, packDir);

                // manifest 只记 projectID/fileID，逐个查下载地址
                progress?.Report(new InstallProgress { Stage = "解析 Mod 列表", Percent = 0.4, Detail = $"{manifestFiles.Count} 个文件" });
                var modsDir = packDir + "mods\\";
                var list = new List<(string, string, string, long)>();
                var missing = new List<string>();
                var done = 0;
                var gate = new SemaphoreSlim(6);

                var lookups = manifestFiles.Select(async f =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var file = await CurseForge.GetVersionByIdAsync(f.ProjectId, f.FileId, ct).ConfigureAwait(false);
                        if (file == null || string.IsNullOrEmpty(file.DownloadUrl))
                        {
                            lock (missing) missing.Add($"{f.ProjectId}/{f.FileId}");
                            return;
                        }
                        var target = Path.Combine(modsDir, Sanitize(file.FileName));
                        if (!IsInside(packDir, target)) return;
                        lock (list) list.Add((file.DownloadUrl, target, file.Sha1, file.Size));
                        if (!f.Required) Log.Info("可选文件（仍按默认安装）：" + file.FileName);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        Log.Warn($"整合包文件查询失败 {f.ProjectId}/{f.FileId}：{ex.Message}");
                        lock (missing) missing.Add($"{f.ProjectId}/{f.FileId}");
                    }
                    finally
                    {
                        var n = Interlocked.Increment(ref done);
                        progress?.Report(new InstallProgress
                        {
                            Stage = "解析 Mod 列表",
                            Percent = 0.4 + 0.1 * n / Math.Max(1, manifestFiles.Count),
                            Detail = $"{n}/{manifestFiles.Count}"
                        });
                        gate.Release();
                    }
                }).ToList();
                await Task.WhenAll(lookups).ConfigureAwait(false);

                progress?.Report(new InstallProgress { Stage = "下载 Mod", Percent = 0.5, Detail = $"{list.Count} 个文件" });
                await Downloader.DownloadManyAsync(list, 8, CloneDouble(progress, 0.5, 0.4, "下载 Mod"), ct).ConfigureAwait(false);

                progress?.Report(new InstallProgress { Stage = "解压覆盖文件", Percent = 0.92 });
                ExtractOverrides(zip, "overrides/", packDir);

                if (missing.Count > 0)
                {
                    Log.Warn($"整合包有 {missing.Count} 个文件无法自动下载（作者可能禁止第三方下载）：" +
                             string.Join(", ", missing.Take(20)));
                    progress?.Report(new InstallProgress
                    {
                        Stage = "部分文件需手动下载",
                        Percent = 1,
                        Detail = $"{missing.Count} 个：{string.Join(", ", missing.Take(5))}"
                    });
                }

                return packId;
            }
        }

        // ---------- 便携格式（HMCL / MultiMC / MCBBS / 裸压缩包） ----------

        /// <summary>按压缩包内的标志文件判断格式（文档 §12.6 的 7 类整合包判别）。</summary>
        /// <summary>识别整合包格式：modrinth / curseforge / mmc / hmcl / mcbbs / raw / null（不是整合包）。</summary>
        public static string DetectFormat(string packFile)
        {
            using (var zip = ZipFile.OpenRead(packFile))
            {
                bool HasLoose(string name) => zip.Entries.Any(e =>
                    string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase) ||
                    e.FullName.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase));

                if (HasLoose("modrinth.index.json")) return "modrinth";
                if (HasLoose("manifest.json")) return "curseforge";
                if (HasLoose("mmc-pack.json") || HasLoose("instance.cfg")) return "mmc";
                if (HasLoose("mcbbs.packmeta")) return "mcbbs";
                if (HasLoose("modpack.json")) return "hmcl";
                // 没有任何清单：只要能看到 mods/ 或 config/ 就当作裸整合包处理
                if (zip.Entries.Any(e => e.FullName.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) ||
                                         e.FullName.StartsWith(".minecraft/", StringComparison.OrdinalIgnoreCase)))
                    return "raw";
                return null;
            }
        }

        /// <summary>
        /// 安装 HMCL / MultiMC / MCBBS / 裸压缩包：尽力推断游戏版本与加载器，
        /// 装好依赖后把游戏文件铺进独立实例目录。清单里没写的加载器会给出警告而不是直接失败。
        /// </summary>
        private static async Task<string> InstallPortablePackAsync(ResourceProject project, ResourceVersion version,
            string packFile, string format, IProgress<InstallProgress> progress, CancellationToken ct)
        {
            string mc = null;
            string loaderName = null;
            string loaderVersion = null;
            string prefix = ".minecraft/";
            string packId;

            using (var zip = ZipFile.OpenRead(packFile))
            {
                switch (format)
                {
                    case "mmc":
                    {
                        var pack = ReadJson(zip, "mmc-pack.json");
                        foreach (var component in (pack?["components"] as JArray ?? new JArray()).OfType<JObject>())
                        {
                            var uid = ((string)component["uid"] ?? "").ToLowerInvariant();
                            var ver = (string)component["version"];
                            if (uid == "net.minecraft") mc = ver;
                            else if (uid == "net.minecraftforge") { loaderName = "forge"; loaderVersion = ver; }
                            else if (uid == "net.neoforged") { loaderName = "neoforge"; loaderVersion = ver; }
                            else if (uid == "net.fabricmc.fabric-loader") { loaderName = "fabric"; loaderVersion = ver; }
                            else if (uid == "org.quiltmc.quilt-loader") { loaderName = "quilt"; loaderVersion = ver; }
                        }
                        prefix = ".minecraft/";
                        break;
                    }
                    case "mcbbs":
                    {
                        var meta = ReadJson(zip, "mcbbs.packmeta");
                        foreach (var addon in (meta?["addons"] as JArray ?? new JArray()))
                        {
                            var text = addon.Type == JTokenType.String ? addon.ToString() : (string)addon["id"];
                            if (string.IsNullOrEmpty(text)) continue;
                            var lower = text.ToLowerInvariant();
                            var sep = text.IndexOf(':') >= 0 ? ':' : '-';
                            var parts = text.Split(sep);
                            var ver = parts.Length > 1 ? parts[parts.Length - 1] : null;
                            if (lower.Contains("minecraftforge")) { loaderName = "forge"; loaderVersion = ver; }
                            else if (lower.Contains("neoforge")) { loaderName = "neoforge"; loaderVersion = ver; }
                            else if (lower.Contains("fabric")) { loaderName = "fabric"; loaderVersion = ver; }
                            else if (lower.Contains("quilt")) { loaderName = "quilt"; loaderVersion = ver; }
                            else if (lower.StartsWith("net.minecraft") && ver != null) mc = ver;
                        }
                        prefix = "overrides/";
                        break;
                    }
                    case "hmcl":
                    {
                        // HMCL 的 modpack.json 不写游戏版本，游戏文件在 .minecraft/ 或 minecraft/ 下
                        prefix = zip.Entries.Any(e => e.FullName.StartsWith(".minecraft/", StringComparison.OrdinalIgnoreCase))
                            ? ".minecraft/"
                            : zip.Entries.Any(e => e.FullName.StartsWith("minecraft/", StringComparison.OrdinalIgnoreCase))
                                ? "minecraft/" : "";
                        break;
                    }
                    default:
                        prefix = zip.Entries.Any(e => e.FullName.StartsWith(".minecraft/", StringComparison.OrdinalIgnoreCase))
                            ? ".minecraft/"
                            : zip.Entries.Any(e => e.FullName.StartsWith("minecraft/", StringComparison.OrdinalIgnoreCase))
                                ? "minecraft/" : "";
                        break;
                }

                // 清单没写就翻包里的 versions/<id>/<id>.json
                var nested = FindNestedVersion(zip);
                if (string.IsNullOrEmpty(mc) && nested != null) mc = nested.Item1;
                if (string.IsNullOrEmpty(loaderName) && nested != null)
                {
                    var (name, ver) = GuessLoader(nested.Item2);
                    loaderName = name;
                    loaderVersion = ver;
                }
                if (string.IsNullOrEmpty(mc))
                {
                    mc = version.GameVersions?.FirstOrDefault(v => Regex.IsMatch(v, @"^\d+\.\d+(\.\d+)?$"));
                }
                if (string.IsNullOrEmpty(mc))
                    throw new Exception("这个整合包没有写清楚 Minecraft 版本，无法自动安装。\n" +
                                        "请先手动安装对应版本和加载器，再把压缩包内的 mods / config 解压到版本目录。");

                progress?.Report(new InstallProgress { Stage = "准备加载器", Percent = 0.2, Detail = mc + (loaderName != null ? " · " + loaderName : "") });
                await EnsureVanillaAsync(mc, Clone(progress, 0.2, 0.1), ct).ConfigureAwait(false);

                var java = JavaFinder.Best(8);
                string loaderId = mc;
                try
                {
                    switch (loaderName)
                    {
                        case "fabric" when !string.IsNullOrEmpty(loaderVersion):
                            loaderId = await LoaderInstaller.InstallFabricAsync(mc, loaderVersion, Clone(progress, 0.3, 0.1), ct).ConfigureAwait(false);
                            break;
                        case "quilt" when !string.IsNullOrEmpty(loaderVersion):
                            loaderId = await LoaderInstaller.InstallQuiltAsync(mc, loaderVersion, Clone(progress, 0.3, 0.1), ct).ConfigureAwait(false);
                            break;
                        case "forge" when !string.IsNullOrEmpty(loaderVersion) && java != null && java.Major >= 8:
                            loaderId = await LoaderInstaller.InstallForgeAsync(mc, loaderVersion, java, Clone(progress, 0.3, 0.1), ct).ConfigureAwait(false);
                            break;
                        case "neoforge" when !string.IsNullOrEmpty(loaderVersion) && java != null && java.Major >= 8:
                            loaderId = await LoaderInstaller.InstallNeoForgeAsync(mc, loaderVersion, java, Clone(progress, 0.3, 0.1), ct).ConfigureAwait(false);
                            break;
                        default:
                            if (loaderName != null)
                                Log.Warn($"整合包标注了 {loaderName} {loaderVersion}，但没有足够信息自动安装，将按原版安装");
                            break;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Log.Warn($"整合包加载器安装失败（继续解压文件）：{ex.Message}");
                    progress?.Report(new InstallProgress { Stage = "加载器安装失败，仅解压文件", Percent = 0.4, Detail = ex.Message });
                }

                packId = UniquePackId(Sanitize(project.Slug + "-" + mc));
                var packDir = Paths.Versions + packId + "\\";
                Directory.CreateDirectory(packDir);
                if (!string.Equals(loaderId, mc, StringComparison.OrdinalIgnoreCase))
                    CopyLoaderJson(loaderId, packId, packDir);
                else if (File.Exists(Paths.Versions + mc + "\\" + mc + ".json"))
                    CopyLoaderJson(mc, packId, packDir);

                progress?.Report(new InstallProgress { Stage = "解压整合包文件", Percent = 0.55 });
                ExtractGameFiles(zip, prefix, packDir);

                // MCBBS 的 packmeta 可能带下载列表（部分包只有清单没有文件）
                if (format == "mcbbs") await InstallMcbbsFilesAsync(zip, packDir, progress, ct).ConfigureAwait(false);
            }

            progress?.Report(new InstallProgress { Stage = "整合包文件已解压", Percent = 0.95, Detail = packId });
            return packId;
        }

        private static JObject ReadJson(ZipArchive zip, string name)
        {
            var entry = zip.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase) ||
                e.FullName.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return null;
            using (var reader = new StreamReader(entry.Open()))
                return JObject.Parse(reader.ReadToEnd());
        }

        /// <summary>找压缩包内的 versions/&lt;id&gt;/&lt;id&gt;.json，用来推断版本与加载器。</summary>
        private static Tuple<string, JObject> FindNestedVersion(ZipArchive zip)
        {
            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                var match = Regex.Match(name, @"(?:^|/)versions/([^/]+)/\1\.json$", RegexOptions.IgnoreCase);
                if (!match.Success) continue;
                try
                {
                    using (var reader = new StreamReader(entry.Open()))
                        return Tuple.Create(match.Groups[1].Value, JObject.Parse(reader.ReadToEnd()));
                }
                catch { }
            }
            return null;
        }

        /// <summary>从版本 json 猜加载器：看 inheritsFrom / id / libraries 里的加载器库。</summary>
        private static Tuple<string, string> GuessLoader(JObject json)
        {
            var hint = ((string)json["inheritsFrom"] ?? "") + " " + ((string)json["id"] ?? "");
            foreach (var lib in (json["libraries"] as JArray ?? new JArray()).OfType<JObject>())
                hint += " " + ((string)lib["name"] ?? "");
            var lower = hint.ToLowerInvariant();

            // 版本号只取点分数字，避免把后面的 MC 版本（-1.20.1）一起吃进来
            string Pick(string pattern)
            {
                var match = Regex.Match(lower, pattern);
                return match.Success ? match.Groups[1].Value : null;
            }

            if (lower.Contains("neoforge")) return Tuple.Create("neoforge", Pick(@"neoforge[-:]?(\d+(?:\.\d+){1,3})"));
            if (lower.Contains("quilt")) return Tuple.Create("quilt", Pick(@"(?:quilt-loader|quilt)[-:]?(\d+(?:\.\d+){1,3})"));
            if (lower.Contains("fabric")) return Tuple.Create("fabric", Pick(@"(?:fabric-loader|fabric)[-:]?(\d+(?:\.\d+){1,3})"));
            if (lower.Contains("forge")) return Tuple.Create("forge", Pick(@"forge[-:]?(\d+(?:\.\d+){1,3})"));
            return Tuple.Create<string, string>(null, null);
        }

        /// <summary>把游戏文件铺进实例目录，跳过 libraries/assets/versions 与启动器清单文件。</summary>
        private static void ExtractGameFiles(ZipArchive zip, string prefix, string packDir)
        {
            var skipTop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "versions", "libraries", "assets", "logs", "crash-reports", "usercache.json", "launcher_profiles.json",
                "modpack.json", "mmc-pack.json", "instance.cfg", "mcbbs.packmeta", "manifest.json", "modrinth.index.json"
            };

            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var full = entry.FullName.Replace('\\', '/');
                if (!string.IsNullOrEmpty(prefix) && !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

                var rel = string.IsNullOrEmpty(prefix) ? full : full.Substring(prefix.Length);
                if (string.IsNullOrEmpty(rel)) continue;
                var top = rel.Split('/')[0];
                if (skipTop.Contains(top)) continue;

                var target = Path.Combine(packDir, rel.Replace('/', '\\'));
                if (!IsInside(packDir, target))
                {
                    Log.Warn("整合包包含越界路径，已跳过：" + entry.FullName);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                try { entry.ExtractToFile(target, true); }
                catch (Exception ex) { Log.Warn($"解压失败 {entry.FullName}：{ex.Message}"); }
            }
        }

        /// <summary>MCBBS 的 files 列表（带 urls），清单里给了就顺带下载。</summary>
        private static async Task InstallMcbbsFilesAsync(ZipArchive zip, string packDir, IProgress<InstallProgress> progress, CancellationToken ct)
        {
            var meta = ReadJson(zip, "mcbbs.packmeta");
            var files = meta?["files"] as JArray;
            if (files == null || files.Count == 0) return;

            var list = new List<(string, string, string, long)>();
            foreach (var item in files.OfType<JObject>())
            {
                var path = (string)item["path"];
                var url = (string)item["urls"]?[0] ?? (string)item["url"];
                if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(url)) continue;
                var target = Path.Combine(packDir, path.Replace('/', '\\'));
                if (!IsInside(packDir, target)) continue;
                list.Add((url, target, (string)item["hash"], (long?)item["size"] ?? -1));
            }
            if (list.Count == 0) return;
            progress?.Report(new InstallProgress { Stage = "下载清单文件", Percent = 0.7, Detail = $"{list.Count} 个" });
            await Downloader.DownloadManyAsync(list, 6, CloneDouble(progress, 0.7, 0.25, "下载清单文件"), ct).ConfigureAwait(false);
        }

        // ---------- 公共辅助 ----------

        /// <summary>整合包的加载器依赖原版：缺原版先装好，否则启动必然失败。</summary>
        private static async Task EnsureVanillaAsync(string mc, IProgress<InstallProgress> progress, CancellationToken ct)
        {
            var dir = Paths.Versions + mc + "\\";
            if (File.Exists(dir + mc + ".json") && File.Exists(dir + mc + ".jar")) return;
            progress?.Report(new InstallProgress { Stage = "安装原版 " + mc, Percent = 0 });
            Log.Info("整合包依赖原版 " + mc + "，开始安装");
            await Installer.InstallAsync(mc, progress, ct).ConfigureAwait(false);
        }

        /// <summary>把加载器的版本 json 复制成整合包自己的版本（不改动全局加载器配置）。</summary>
        private static void CopyLoaderJson(string loaderId, string packId, string packDir)
        {
            var source = Paths.Versions + loaderId + "\\" + loaderId + ".json";
            if (!File.Exists(source))
                throw new Exception("加载器配置缺失：" + source + "\n请先在版本页重新安装该加载器。");
            var json = JObject.Parse(File.ReadAllText(source));
            json["id"] = packId;
            File.WriteAllText(packDir + packId + ".json", json.ToString());
        }

        /// <summary>解压 overrides 目录，带路径越界校验。目录不存在时静默跳过。</summary>
        private static void ExtractOverrides(ZipArchive zip, string prefix, string packDir)
        {
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var rel = entry.FullName.Substring(prefix.Length).Replace('/', '\\');
                var target = Path.Combine(packDir, rel);
                if (!IsInside(packDir, target))
                {
                    Log.Warn("整合包 overrides 包含越界路径，已跳过：" + entry.FullName);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                entry.ExtractToFile(target, true);
            }
        }

        /// <summary>整合包版本目录重名时自动加后缀，避免覆盖已有实例（存档/配置）。</summary>
        private static string UniquePackId(string baseId)
        {
            var id = baseId;
            var suffix = 2;
            while (Directory.Exists(Paths.Versions + id + "\\"))
                id = baseId + "-" + suffix++;
            return id;
        }

        private static IProgress<double> CloneDouble(IProgress<InstallProgress> parent, double from, double span,
            string stage = "下载整合包内容")
        {
            if (parent == null) return null;
            return new Progress<double>(p => parent.Report(new InstallProgress
            {
                Stage = stage,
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

        /// <summary>防止整合包里的 ../ 路径写到版本目录之外（Zip Slip）。</summary>
        private static bool IsInside(string root, string path)
        {
            try
            {
                var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                               + Path.DirectorySeparatorChar;
                return Path.GetFullPath(path).StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static string Sanitize(string name)
        {
            if (string.IsNullOrEmpty(name)) return "resource";
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }
    }
}
