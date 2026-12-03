using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    public class ResourceProject : INotifyPropertyChanged
    {
        private string _iconUrl;
        public event PropertyChangedEventHandler PropertyChanged;

        public string Id { get; set; }
        public string Slug { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        /// <summary>图标地址：远程 URL 或本地缓存路径，加载完本地缓存后会替换。</summary>
        public string IconUrl
        {
            get => _iconUrl;
            set
            {
                _iconUrl = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconUrl)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
            }
        }
        /// <summary>列表行绑定的图标字段（Logo="{Binding Icon}"）。</summary>
        public string Icon => _iconUrl;
        public string Author { get; set; }
        public long Downloads { get; set; }
        public string ProjectType { get; set; }
        /// <summary>来源平台：modrinth / curseforge。</summary>
        public string Platform { get; set; } = "modrinth";
        /// <summary>CurseForge 搜索结果里附带的主文件版本信息，供筛选与展示。</summary>
        public List<string> GameVersions { get; set; } = new List<string>();
        public List<string> Loaders { get; set; } = new List<string>();
        /// <summary>平台徽标文本，绑定在列表行上。</summary>
        public string PlatformLabel => Platform == "curseforge" ? "CurseForge" : "Modrinth";
    }

    public class ModUpdate
    {
        public string ProjectId { get; set; }
        public string VersionId { get; set; }
        public string VersionNumber { get; set; }
        public string FileName { get; set; }
        public string DownloadUrl { get; set; }
        public string Sha1 { get; set; }
        public long Size { get; set; }
    }

    public class ResourceDependency
    {
        public string ProjectId { get; set; }
        public string VersionId { get; set; }
        /// <summary>required / optional / incompatible / embedded</summary>
        public string Type { get; set; }
    }

    public class ResourceVersion
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string VersionNumber { get; set; }
        public List<string> GameVersions { get; set; } = new List<string>();
        public List<string> Loaders { get; set; } = new List<string>();
        public string DownloadUrl { get; set; }
        public string FileName { get; set; }
        public string Sha1 { get; set; }
        public long Size { get; set; }
        public DateTime Published { get; set; }
        /// <summary>release / beta / alpha</summary>
        public string VersionType { get; set; }
        public List<ResourceDependency> Dependencies { get; set; } = new List<ResourceDependency>();
        /// <summary>来源平台：modrinth / curseforge。</summary>
        public string Platform { get; set; } = "modrinth";
        /// <summary>CurseForge 文件所属 mod 的数字 ID，用于按 ID 取依赖版本。</summary>
        public string ProjectId { get; set; }
        public string Display => $"{VersionNumber}  ({string.Join("/", GameVersions.Take(3))}{(GameVersions.Count > 3 ? "…" : "")}{(Loaders.Count > 0 ? " · " + string.Join("/", Loaders.Where(l => l != "minecraft")) : "")}{(string.IsNullOrEmpty(VersionType) || VersionType == "release" ? "" : " · " + VersionType)}){(Platform == "curseforge" ? " · CF" : "")}";

        private static readonly string[] LoaderNames = { "forge", "fabric", "neoforge", "quilt", "liteloader", "rift" };

        /// <summary>该文件所属加载器（用于详情页分组）。</summary>
        public string LoaderLabel
        {
            get
            {
                var loader = Loaders?.FirstOrDefault(l => !string.Equals(l, "minecraft", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(loader)) return loader.ToLowerInvariant();
                var fromVersions = GameVersions?.FirstOrDefault(g =>
                    LoaderNames.Contains((g ?? "").ToLowerInvariant()));
                return string.IsNullOrEmpty(fromVersions) ? "通用" : fromVersions.ToLowerInvariant();
            }
        }

        /// <summary>该文件适配的游戏版本（取第一个像版本号的条目）。</summary>
        public string GameLabel
        {
            get
            {
                var gv = GameVersions?.FirstOrDefault(g => !string.IsNullOrEmpty(g) && char.IsDigit(g[0]));
                return string.IsNullOrEmpty(gv) ? "未标注版本" : gv;
            }
        }

        /// <summary>详情页分组标题：「1.20.1 · forge」。</summary>
        public string GroupKey => GameLabel + " · " + LoaderLabel;

        /// <summary>详情页第二行：日期 · 大小 · 平台。</summary>
        public string MetaText
        {
            get
            {
                var parts = new List<string>();
                if (Published > DateTime.MinValue) parts.Add(Published.ToLocalTime().ToString("yyyy-MM-dd"));
                parts.Add(Size > 0 ? FormatSize(Size) : "大小未知");
                if (Platform == "curseforge") parts.Add("CurseForge");
                return string.Join(" · ", parts);
            }
        }

        /// <summary>非正式版才显示角标（release 不显示）。</summary>
        public string TypeBadge =>
            string.Equals(VersionType, "beta", StringComparison.OrdinalIgnoreCase) ? "Beta"
            : string.Equals(VersionType, "alpha", StringComparison.OrdinalIgnoreCase) ? "Alpha"
            : "";

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
            return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
        }

    }

    /// <summary>Modrinth 开放 API：搜索项目、取版本、下载文件。</summary>
    public static class Modrinth
    {
        private const string Base = "https://api.modrinth.com/v2";

        public static readonly Dictionary<string, string> Categories = new Dictionary<string, string>
        {
            ["mod"] = "Mod",
            ["modpack"] = "整合包",
            ["datapack"] = "数据包",
            ["resourcepack"] = "资源包",
            ["shader"] = "光影包"
        };

        /// <summary>最近一次中文搜索的翻译说明（供界面显示）。</summary>
        public static string LastChineseTranslation { get; private set; }

        public static async Task<List<ResourceProject>> SearchAsync(string projectType, string query, int limit = 20,
            string sortIndex = "relevance", string gameVersion = null, string loader = null, string category = null,
            int offset = 0, CancellationToken ct = default)
        {
            // 中文搜索：先查内置词库翻成英文关键词（PCL 的做法），再用英文去请求
            var directSlug = (string)null;
            LastChineseTranslation = null;
            if (WikiSearch.ContainsChinese(query) && string.Equals(projectType, "mod", StringComparison.OrdinalIgnoreCase))
            {
                if (WikiSearch.TryTranslate(query, out var slug, out var english, out var chineseName))
                {
                    Log.Info($"中文搜索「{query}」→ {chineseName}（{slug}），英文关键词「{english}」");
                    LastChineseTranslation = $"「{query}」→ {chineseName}";
                    query = english;
                    directSlug = slug;
                }
                else
                {
                    Log.Warn($"中文搜索「{query}」在词库里没有匹配项");
                }
            }

            var cacheKey = $"search|{projectType}|{query}|{sortIndex}|{limit}|{offset}|{gameVersion}|{loader}|{category}";
            var sw = Stopwatch.StartNew();
            var cached = Cache.GetText(cacheKey, TimeSpan.FromMinutes(10));
            var json = cached != null ? JObject.Parse(cached) : null;
            if (json != null)
            {
                Log.Info($"Modrinth 搜索「{query}」({projectType})：命中缓存");
            }
            else
            {
                var q = Uri.EscapeDataString(query ?? "");
                var facetList = new List<string> { $"[\"project_type:{projectType}\"]" };
                if (!string.IsNullOrEmpty(gameVersion)) facetList.Add($"[\"versions:{gameVersion}\"]");
                if (!string.IsNullOrEmpty(loader)) facetList.Add($"[\"categories:{loader}\"]");
                if (!string.IsNullOrEmpty(category)) facetList.Add($"[\"categories:{category}\"]");
                var facets = Uri.EscapeDataString("[" + string.Join(",", facetList) + "]");
                var url = $"{Base}/search?query={q}&facets={facets}&limit={limit}&offset={offset}&index={sortIndex}";
                json = await Downloader.GetJsonAsync(url, ct).ConfigureAwait(false);
                Cache.PutText(cacheKey, json.ToString());
            }
            var list = new List<ResourceProject>();
            foreach (var hit in (json["hits"] as JArray ?? new JArray()).OfType<JObject>())
            {
                list.Add(new ResourceProject
                {
                    Id = (string)hit["project_id"],
                    Slug = (string)hit["slug"],
                    Title = (string)hit["title"],
                    Description = (string)hit["description"],
                    IconUrl = (string)hit["icon_url"],
                    Author = (string)hit["author"],
                    Downloads = (long?)hit["downloads"] ?? 0,
                    ProjectType = projectType
                });
            }
            // 中文命中的那个项目直接按 slug 取出来置顶（即使英文关键词没搜到它）
            if (!string.IsNullOrEmpty(directSlug) && !list.Any(p => string.Equals(p.Slug, directSlug, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    var direct = await GetProjectAsync(directSlug, ct).ConfigureAwait(false);
                    if (direct != null) list.Insert(0, direct);
                }
                catch (Exception ex)
                {
                    Log.Warn("按 slug 获取项目失败：" + ex.Message);
                }
            }

            Log.Info($"Modrinth 搜索「{query}」({projectType})：{list.Count} 个结果，耗时 {sw.ElapsedMilliseconds} ms");
            return list;
        }

        /// <summary>按项目 ID 或 slug 读取单个项目（依赖名称展示用）。</summary>
        public static async Task<ResourceProject> GetProjectAsync(string idOrSlug, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(idOrSlug)) return null;
            var cacheKey = $"project|{idOrSlug}";
            var cached = Cache.GetText(cacheKey, TimeSpan.FromMinutes(30));
            JObject json;
            if (cached != null) json = JObject.Parse(cached);
            else
            {
                json = await Downloader.GetJsonAsync($"{Base}/project/{Uri.EscapeDataString(idOrSlug.Trim())}", ct)
                    .ConfigureAwait(false);
                Cache.PutText(cacheKey, json.ToString());
            }
            var type = (string)json["project_type"];
            if (type == "modpack" || type == "resourcepack" || type == "shader" || type == "datapack") { }
            return new ResourceProject
            {
                Id = (string)json["id"],
                Slug = (string)json["slug"],
                Title = (string)json["title"],
                Description = (string)json["description"],
                IconUrl = (string)json["icon_url"],
                Downloads = (long?)json["downloads"] ?? 0,
                ProjectType = string.IsNullOrEmpty(type) ? "mod" : type,
                Platform = "modrinth"
            };
        }

        public static async Task<List<ResourceVersion>> GetVersionsAsync(string projectId, string gameVersion = null,
            CancellationToken ct = default)
        {
            var cacheKey = $"versions|{projectId}|{gameVersion}";
            var cached = Cache.GetText(cacheKey, TimeSpan.FromMinutes(10));
            JArray arr;
            if (cached != null)
            {
                arr = JArray.Parse(cached);
            }
            else
            {
                var url = $"{Base}/project/{projectId}/version";
                if (!string.IsNullOrEmpty(gameVersion))
                    url += "?game_versions=" + Uri.EscapeDataString($"[\"{gameVersion}\"]");
                var text = await Downloader.GetStringAsync(url, ct).ConfigureAwait(false);
                arr = JArray.Parse(text);
                Cache.PutText(cacheKey, text);
            }
            var list = new List<ResourceVersion>();
            foreach (var v in arr.OfType<JObject>())
            {
                var parsed = ParseVersion(v);
                if (parsed != null) list.Add(parsed);
            }
            return list.OrderByDescending(v => v.Published).ToList();
        }

        private static ResourceVersion ParseVersion(JObject v)
        {
            var files = v["files"] as JArray;
            if (files == null || files.Count == 0) return null;
            var file = files.OfType<JObject>().FirstOrDefault(f => (bool?)f["primary"] == true) ?? files.OfType<JObject>().First();
            var version = new ResourceVersion
            {
                Id = (string)v["id"],
                Name = (string)v["name"],
                VersionNumber = (string)v["version_number"],
                GameVersions = (v["game_versions"] as JArray)?.Select(x => (string)x).ToList() ?? new List<string>(),
                Loaders = (v["loaders"] as JArray)?.Select(x => (string)x).ToList() ?? new List<string>(),
                DownloadUrl = (string)file["url"],
                FileName = (string)file["filename"],
                Sha1 = (string)file["hashes"]?["sha1"],
                Size = (long?)file["size"] ?? -1,
                Published = DateTime.TryParse((string)v["date_published"], out var d) ? d : DateTime.MinValue,
                VersionType = (string)v["version_type"] ?? "release"
            };
            foreach (var dep in (v["dependencies"] as JArray ?? new JArray()).OfType<JObject>())
            {
                version.Dependencies.Add(new ResourceDependency
                {
                    ProjectId = (string)dep["project_id"],
                    VersionId = (string)dep["version_id"],
                    Type = (string)dep["dependency_type"] ?? "required"
                });
            }
            return version;
        }

        public static async Task<ResourceVersion> GetVersionByIdAsync(string versionId, CancellationToken ct = default)
        {
            var json = await Downloader.GetJsonAsync($"{Base}/version/{versionId}", ct).ConfigureAwait(false);
            return ParseVersion(json);
        }

        /// <summary>批量查询哈希对应的版本（Modrinth /version_files）。</summary>
        public static async Task<Dictionary<string, ModUpdate>> PostVersionFilesAsync(IEnumerable<string> hashes,
            CancellationToken ct = default)
        {
            var json = new JObject
            {
                ["hashes"] = new JArray(hashes),
                ["algorithm"] = "sha1"
            };
            var response = await Downloader.PostJsonAsync(Base + "/version_files", json.ToString(), ct).ConfigureAwait(false);
            return ParseVersionFileMap(response);
        }

        /// <summary>批量查询哈希对应的最新兼容版本（Modrinth /version_files/update）。</summary>
        public static async Task<Dictionary<string, ModUpdate>> PostVersionFilesUpdateAsync(IEnumerable<string> hashes,
            IEnumerable<string> loaders, IEnumerable<string> gameVersions, CancellationToken ct = default)
        {
            var json = new JObject
            {
                ["hashes"] = new JArray(hashes),
                ["algorithm"] = "sha1"
            };
            var loaderList = loaders?.Where(l => !string.IsNullOrEmpty(l)).ToList();
            if (loaderList != null && loaderList.Count > 0) json["loaders"] = new JArray(loaderList);
            var versionList = gameVersions?.Where(v => !string.IsNullOrEmpty(v)).ToList();
            if (versionList != null && versionList.Count > 0) json["game_versions"] = new JArray(versionList);

            var response = await Downloader.PostJsonAsync(Base + "/version_files/update", json.ToString(), ct).ConfigureAwait(false);
            return ParseVersionFileMap(response);
        }

        private static Dictionary<string, ModUpdate> ParseVersionFileMap(JObject response)
        {
            var map = new Dictionary<string, ModUpdate>(StringComparer.OrdinalIgnoreCase);
            if (response == null) return map;
            foreach (var property in response.Properties())
            {
                if (!(property.Value is JObject version)) continue;
                var files = version["files"] as JArray;
                var file = files?.OfType<JObject>().FirstOrDefault(f => (bool?)f["primary"] == true)
                           ?? files?.OfType<JObject>().FirstOrDefault();
                map[property.Name.Replace("-", "").ToLowerInvariant()] = new ModUpdate
                {
                    ProjectId = (string)version["project_id"],
                    VersionId = (string)version["id"],
                    VersionNumber = (string)version["version_number"],
                    FileName = (string)file?["filename"],
                    DownloadUrl = (string)file?["url"],
                    Sha1 = (string)file?["hashes"]?["sha1"],
                    Size = (long?)file?["size"] ?? -1
                };
            }
            return map;
        }
        /// <summary>取项目最新、且适配指定游戏版本/加载器的版本。</summary>
        public static async Task<ResourceVersion> GetBestVersionAsync(string projectId, string gameVersion = null,
            string loader = null, CancellationToken ct = default)
        {
            var versions = await GetVersionsAsync(projectId, gameVersion, ct).ConfigureAwait(false);
            if (versions.Count == 0) return null;
            var filtered = versions.Where(v =>
                (string.IsNullOrEmpty(loader) || v.Loaders.Contains(loader))).ToList();
            if (filtered.Count == 0) filtered = versions;
            return filtered.FirstOrDefault(v => v.VersionType == "release") ?? filtered.First();
        }
    }
}
