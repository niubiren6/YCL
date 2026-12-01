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
            }
        }
        public string Author { get; set; }
        public long Downloads { get; set; }
        public string ProjectType { get; set; }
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
        public string Display => $"{VersionNumber}  ({string.Join("/", GameVersions.Take(3))}{(GameVersions.Count > 3 ? "…" : "")}{(Loaders.Count > 0 ? " · " + string.Join("/", Loaders.Where(l => l != "minecraft")) : "")}{(string.IsNullOrEmpty(VersionType) || VersionType == "release" ? "" : " · " + VersionType)})";
    }

    /// <summary>Modrinth 开放 API：搜索项目、取版本、下载文件。</summary>
    public static class Modrinth
    {
        private const string Base = "https://api.modrinth.com/v2";

        public static readonly Dictionary<string, string> Categories = new Dictionary<string, string>
        {
            ["mod"] = "Mod",
            ["modpack"] = "整合包",
            ["resourcepack"] = "资源包",
            ["shader"] = "光影包"
        };

        public static async Task<List<ResourceProject>> SearchAsync(string projectType, string query, int limit = 20,
            string sortIndex = "relevance", string gameVersion = null, string loader = null, string category = null,
            int offset = 0, CancellationToken ct = default)
        {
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
            Log.Info($"Modrinth 搜索「{query}」({projectType})：{list.Count} 个结果，耗时 {sw.ElapsedMilliseconds} ms");
            return list;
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
