using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>
    /// CurseForge API v1 客户端（§12 双平台资源搜索）。
    /// 游戏 gameId=432（Minecraft）；所有请求需带 x-api-key。
    /// 无 API Key 时抛出明确异常，由上层 ResourceRepository 降级为「仅 Modrinth」。
    /// </summary>
    public static class CurseForge
    {
        private const string Base = "https://api.curseforge.com/v1";
        public const int GameId = 432;

        /// <summary>资源类型 → CurseForge classId。</summary>
        private static readonly Dictionary<string, int> ClassIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["mod"] = 6,
            ["modpack"] = 4471,
            ["datapack"] = 6945,
            ["resourcepack"] = 12,
            ["shader"] = 6552
        };

        /// <summary>加载器名 → CurseForge modLoaderType。</summary>
        private static readonly Dictionary<string, int> LoaderTypes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["forge"] = 1,
            ["fabric"] = 4,
            ["quilt"] = 5,
            ["neoforge"] = 6
        };

        private static IDictionary<string, string> Headers()
        {
            var key = ApiKey();
            if (string.IsNullOrWhiteSpace(key))
                throw new Exception("未配置 CurseForge API Key，无法使用 CurseForge 源（可在设置页填写，或设置环境变量 PCL_CURSEFORGE_API_KEY）。");
            return AuthHeaders(key.Trim());
        }

        /// <summary>
        /// 按 Key 形态选择认证头：
        ///   $2a$10$…（旧版 60 位 API Key）→ x-api-key
        ///   cfc_…（CurseForge for Studios 组织/个人令牌）→ Authorization: Key …
        /// 两种都带上容易触发 WAF，所以按前缀二选一。
        /// </summary>
        public static IDictionary<string, string> AuthHeaders(string key, bool forceAuthorization = false)
        {
            var headers = new Dictionary<string, string> { ["Accept"] = "application/json" };
            var k = (key ?? "").Trim();
            if (forceAuthorization || k.StartsWith("cfc_", StringComparison.OrdinalIgnoreCase))
                headers["Authorization"] = "Key " + k;
            else
                headers["x-api-key"] = k;
            return headers;
        }


        private static string ApiKey()
        {
            var env = Environment.GetEnvironmentVariable("PCL_CURSEFORGE_API_KEY");
            if (!string.IsNullOrWhiteSpace(env)) return env;
            return Config.Current.CurseForgeApiKey;
        }

        /// <summary>是否配置了可用的 API Key。</summary>
        public static bool HasKey => !string.IsNullOrWhiteSpace(ApiKey());

        /// <summary>Key 的格式问题（null 表示格式没问题，不代表一定能搜）。</summary>
        public static string KeyProblem => ValidateKeyFormat(ApiKey());

        /// <summary>Key 格式正确，值得发起请求。</summary>
        public static bool HasValidKey => KeyProblem == null;

        /// <summary>资源类型是否为 CurseForge 支持的类型。</summary>
        public static bool Supports(string projectType) => projectType != null && ClassIds.ContainsKey(projectType);

        private static int SortField(string index)
        {
            // 0 Featured, 1 LastUpdated, 2 Name, 3 Popularity, 4 TotalDownloads, 7 NewestCreationDate
            if (index == "downloads") return 4;
            if (index == "newest") return 1;
            return 3; // relevance → 人气
        }

        public static async Task<List<ResourceProject>> SearchAsync(string projectType, string query, int limit = 20,
            string sortIndex = "relevance", string gameVersion = null, string loader = null, string category = null,
            int offset = 0, CancellationToken ct = default)
        {
            if (!ClassIds.TryGetValue(projectType ?? "", out var classId))
                return new List<ResourceProject>();

            var sw = Stopwatch.StartNew();
            var cacheKey = $"cfsearch|{projectType}|{query}|{sortIndex}|{limit}|{offset}|{gameVersion}|{loader}|{category}";
            var cached = Cache.GetText(cacheKey, TimeSpan.FromMinutes(10));
            JObject json;
            if (cached != null)
            {
                json = JObject.Parse(cached);
                Log.Info($"CurseForge 搜索「{query}」({projectType})：命中缓存");
            }
            else
            {
                var url = $"{Base}/mods/search?gameId={GameId}&classId={classId}&pageSize={limit}&index={offset}"
                          + "&sortField=" + SortField(sortIndex) + "&sortOrder=desc";
                // v1 的搜索参数名是 searchFilter（关键词匹配项目名/作者），历史上曾用 searchQuery。
                if (!string.IsNullOrWhiteSpace(query)) url += "&searchFilter=" + Uri.EscapeDataString(query.Trim());
                if (!string.IsNullOrWhiteSpace(gameVersion)) url += "&gameVersion=" + Uri.EscapeDataString(gameVersion);
                if (!string.IsNullOrWhiteSpace(loader) && LoaderTypes.TryGetValue(loader, out var lt))
                    url += "&modLoaderType=" + lt;
                // category 传入的是 Modrinth 分类名，CurseForge 分类 ID 需另查；这里仅做关键词兜底，避免误过滤。
                json = await Downloader.GetJsonAsync(url, ct, Headers()).ConfigureAwait(false);
                Cache.PutText(cacheKey, json.ToString());
            }

            var list = new List<ResourceProject>();
            foreach (var hit in (json["data"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var links = hit["links"] as JObject;
                var primary = hit["primaryFile"] as JObject;
                var gameVersions = primary?["gameVersions"] as JArray ?? new JArray();
                var project = new ResourceProject
                {
                    Id = (string)hit["id"],
                    Slug = (string)hit["slug"] ?? (string)hit["name"],
                    Title = (string)hit["name"],
                    Description = (string)hit["summary"],
                    IconUrl = (string)links?["iconUrl"],
                    Author = AuthorOf(hit),
                    Downloads = (long?)hit["downloadCount"] ?? 0,
                    ProjectType = projectType,
                    Platform = "curseforge",
                    GameVersions = gameVersions.Select(x => (string)x).Where(x => !string.IsNullOrEmpty(x)).ToList(),
                    ChineseName = WikiSearch.ChineseNameOf((string)hit["slug"]),
                    Tags = (hit["categories"] as JArray)?.OfType<JObject>().Select(c => (string)c["name"]).Where(n => !string.IsNullOrEmpty(n)).ToList() ?? new List<string>(),
                    UpdatedAt = DateTime.TryParse((string)hit["dateModified"], out var cfUpdated) ? cfUpdated : (DateTime?)null
                };
                // 把主文件的加载器信息带入，供筛选/详情展示（从 fileName 或 sortableGameVersions 推断）。
                project.Loaders = InferLoaders(hit, primary);
                list.Add(project);
            }
            Log.Info($"CurseForge 搜索「{query}」({projectType})：{list.Count} 个结果，耗时 {sw.ElapsedMilliseconds} ms");
            return list;
        }

        public static async Task<List<ResourceVersion>> GetVersionsAsync(string projectId, string gameVersion = null,
            CancellationToken ct = default)
        {
            var cacheKey = $"cfversions|{projectId}|{gameVersion}";
            var cached = Cache.GetText(cacheKey, TimeSpan.FromMinutes(10));
            JArray arr;
            if (cached != null)
            {
                arr = JArray.Parse(cached);
            }
            else
            {
                var url = $"{Base}/mods/{Uri.EscapeDataString(projectId)}/files?pageSize=50&index=0";
                var text = await Downloader.GetStringAsync(url, ct, Headers()).ConfigureAwait(false);
                var json = JObject.Parse(text);
                arr = json["data"] as JArray ?? new JArray();
                Cache.PutText(cacheKey, arr.ToString());
            }

            var list = new List<ResourceVersion>();
            foreach (var f in arr.OfType<JObject>())
            {
                if (!(bool?)f["isAvailable"] ?? false) continue;
                var version = ParseFile(f);
                if (version != null) list.Add(version);
            }
            // 有 gameVersion 时优先展示适配版本，其余版本仍保留在末尾作为回退。
            if (!string.IsNullOrEmpty(gameVersion))
                list = list.OrderByDescending(v => v.GameVersions.Contains(gameVersion)).ThenByDescending(v => v.Published).ToList();
            else
                list = list.OrderByDescending(v => v.Published).ToList();
            return list;
        }

        public static async Task<ResourceVersion> GetVersionByIdAsync(string projectId, string fileId,
            CancellationToken ct = default)
        {
            var url = $"{Base}/mods/{Uri.EscapeDataString(projectId)}/files/{Uri.EscapeDataString(fileId)}";
            var json = await Downloader.GetJsonAsync(url, ct, Headers()).ConfigureAwait(false);
            return ParseFile(json["data"] as JObject);
        }

        private static ResourceVersion ParseFile(JObject f)
        {
            if (f == null) return null;
            var hashes = f["hashes"] as JArray ?? new JArray();
            var sha1 = hashes.OfType<JObject>().FirstOrDefault(h => (int?)h["algo"] == 1)?["value"];
            var gameVersions = f["gameVersions"] as JArray ?? new JArray();
            var sortable = f["sortableGameVersions"] as JArray ?? new JArray();
            var loaders = new List<string>();
            foreach (var gv in sortable.OfType<JObject>())
            {
                var loader = (string)gv["gameModLoader"];
                if (!string.IsNullOrEmpty(loader)) loaders.Add(loader.ToLowerInvariant());
            }
            if (loaders.Count == 0) loaders = InferLoadersFromName((string)f["fileName"]);

            var version = new ResourceVersion
            {
                Id = (string)f["id"],
                Name = (string)f["displayName"] ?? (string)f["fileName"],
                VersionNumber = (string)f["displayName"] ?? (string)f["fileName"],
                FileName = (string)f["fileName"],
                DownloadUrl = (string)f["downloadUrl"],
                Sha1 = (string)sha1,
                Size = (long?)f["fileLength"] ?? -1,
                Published = DateTime.TryParse((string)f["fileDate"], out var d) ? d : DateTime.MinValue,
                VersionType = ((int?)f["releaseType"]) == 2 ? "beta" : ((int?)f["releaseType"]) == 3 ? "alpha" : "release",
                GameVersions = gameVersions.Select(x => (string)x).Where(x => !string.IsNullOrEmpty(x)).ToList(),
                Loaders = loaders.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Platform = "curseforge",
                ProjectId = (string)f["modId"]
            };

            foreach (var dep in (f["dependencies"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var relation = (int?)dep["relationType"] ?? 3;
                version.Dependencies.Add(new ResourceDependency
                {
                    ProjectId = (string)dep["modId"],
                    Type = relation == 3 ? "required" : relation == 2 ? "optional" : "other"
                });
            }
            return string.IsNullOrEmpty(version.DownloadUrl) ? null : version;
        }

        /// <summary>
        /// 先做格式预检，避免明知无效还去联网。
        /// 认可两种形态：旧版 $2a$10$ 开头的 60 位 API Key，以及 cfc_ 开头的 Studios 令牌
        /// （后者改用 Authorization: Key 头）。
        /// </summary>
        public static string ValidateKeyFormat(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return "未填写 API Key。";
            var k = key.Trim();
            if (k.StartsWith("cfc_", StringComparison.OrdinalIgnoreCase))
                return k.Length < 30 ? "格式不对：cfc_ 开头的令牌似乎没复制完整。" : null;
            if (!k.StartsWith("$2a$10$", StringComparison.Ordinal))
                return "格式不对：API Key 应以 $2a$10$ 或 cfc_ 开头，当前是「" + k.Substring(0, Math.Min(8, k.Length)) + "…」。";
            if (k.Length != 60)
                return $"格式不对：Key 应为 60 位，当前 {k.Length} 位，可能复制时少了字符。";
            return null;
        }

        /// <summary>
        /// 测试 Key 是否真的能用。先做格式预检，再分两步打基础接口与搜索接口：
        /// 现实中存在「Key 有效、能读项目详情，但搜索接口被单独 403」的情况，
        /// 两步分别报告才能让使用者知道问题出在哪一层。
        /// </summary>
        public static async Task<string> TestKeyAsync(string key, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(key)) return "请先填写 API Key。";
            var formatError = ValidateKeyFormat(key);
            if (formatError != null) return formatError;

            var trimmed = key.Trim();
            // 两种认证头都试一遍，以实际能通的那一种为准（不同账号拿到的令牌类型不同）。
            var schemes = trimmed.StartsWith("cfc_", StringComparison.OrdinalIgnoreCase)
                ? new[] { true, false }
                : new[] { false, true };

            string lastError = null;
            foreach (var useAuthorization in schemes)
            {
                var headers = AuthHeaders(trimmed, useAuthorization);
                var schemeName = useAuthorization ? "Authorization: Key" : "x-api-key";
                try
                {
                    await Downloader.GetStringAsync($"{Base}/games/{GameId}", ct, headers).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    lastError = ex.Message ?? "";
                    continue;
                }

                // 基础接口通了，再看搜索接口
                try
                {
                    await Downloader.GetStringAsync($"{Base}/mods/search?gameId={GameId}&classId=6&pageSize=1&sortField=3&sortOrder=desc", ct, headers).ConfigureAwait(false);
                    return $"可用（{schemeName}，搜索正常）";
                }
                catch (Exception ex)
                {
                    var msg = ex.Message ?? "";
                    if (msg.Contains("403") || msg.Contains("401"))
                        return $"Key 有效（{schemeName}），但搜索接口被拒（403）：仍可用「项目 ID」直接搜索并安装，关键词搜索暂不可用。";
                    return $"Key 有效（{schemeName}），搜索接口异常：" + msg;
                }
            }

            var m = lastError ?? "";
            if (m.Contains("401")) return "401：Key 无效或已被吊销。";
            if (m.Contains("403"))
                return "403：这把 Key 被服务端拒绝（基础接口也不通）。"
                       + "请确认填的是「组织 API 密钥」（API 密钥页那行带复制按钮的），而不是 Profile 里的个人密钥。";
            return "失败：" + m;
        }

        /// <summary>搜索词是否是 CurseForge 项目 ID（纯数字）。</summary>
        public static bool LooksLikeId(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return false;
            var q = query.Trim();
            if (q.Length > 9) return false;
            foreach (var c in q) if (c < '0' || c > '9') return false;
            return true;
        }

        /// <summary>
        /// 按项目 ID 直接读取项目信息（不经过搜索接口）。
        /// 用途：搜索接口 403 时，仍可让用户粘贴 CurseForge 项目 ID 完成"搜索→安装"。
        /// </summary>
        public static async Task<ResourceProject> GetProjectAsync(string projectId, string projectType = "mod",
            CancellationToken ct = default)
        {
            if (!LooksLikeId(projectId)) return null;
            if (!HasValidKey) return null;
            var cacheKey = $"cfproject|{projectId}";
            JObject hit;
            var cached = Cache.GetText(cacheKey, TimeSpan.FromMinutes(30));
            if (cached != null) hit = JObject.Parse(cached);
            else
            {
                var json = await Downloader.GetJsonAsync($"{Base}/mods/{Uri.EscapeDataString(projectId.Trim())}", ct, Headers())
                    .ConfigureAwait(false);
                hit = json["data"] as JObject;
                if (hit == null) return null;
                Cache.PutText(cacheKey, hit.ToString());
            }

            var classId = (int?)hit["classId"] ?? 6;
            var type = ClassIds.FirstOrDefault(kv => kv.Value == classId).Key ?? projectType;
            var links = hit["links"] as JObject;
            var versions = new List<string>();
            foreach (var idx in (hit["latestFilesIndexes"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var gv = (string)idx["gameVersion"];
                if (!string.IsNullOrEmpty(gv) && !versions.Contains(gv)) versions.Add(gv);
            }

            return new ResourceProject
            {
                Id = (string)hit["id"],
                Slug = (string)hit["slug"] ?? (string)hit["name"],
                Title = (string)hit["name"],
                Description = (string)hit["summary"],
                IconUrl = (string)links?["iconUrl"],
                Author = AuthorOf(hit),
                Downloads = (long?)hit["downloadCount"] ?? 0,
                ProjectType = type,
                Platform = "curseforge",
                GameVersions = versions,
                Loaders = new List<string>()
            };
        }


        /// <summary>取项目最新、且适配指定游戏版本/加载器的文件。</summary>
        public static async Task<ResourceVersion> GetBestVersionAsync(string projectId, string gameVersion = null,
            string loader = null, CancellationToken ct = default)
        {
            var versions = await GetVersionsAsync(projectId, gameVersion, ct).ConfigureAwait(false);
            if (versions.Count == 0) return null;
            var filtered = versions.Where(v =>
                (string.IsNullOrEmpty(loader) || v.Loaders.Contains(loader, StringComparer.OrdinalIgnoreCase))).ToList();
            if (filtered.Count == 0) filtered = versions;
            return filtered.FirstOrDefault(v => v.VersionType == "release") ?? filtered.First();
        }

        private static string AuthorOf(JObject hit)
        {
            var authors = hit["authors"] as JArray;
            var first = authors?.OfType<JObject>().FirstOrDefault();
            return (string)first?["name"] ?? "";
        }

        private static List<string> InferLoaders(JObject hit, JObject primary)
        {
            var result = new List<string>();
            var sortable = primary?["sortableGameVersions"] as JArray ?? new JArray();
            foreach (var gv in sortable.OfType<JObject>())
            {
                var loader = (string)gv["gameModLoader"];
                if (!string.IsNullOrEmpty(loader)) result.Add(loader.ToLowerInvariant());
            }
            if (result.Count == 0) result.AddRange(InferLoadersFromName((string)primary?["fileName"]));
            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static List<string> InferLoadersFromName(string fileName)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(fileName)) return result;
            var lower = fileName.ToLowerInvariant();
            if (lower.Contains("fabric")) result.Add("fabric");
            if (lower.Contains("forge") && !lower.Contains("neoforge")) result.Add("forge");
            if (lower.Contains("neoforge")) result.Add("neoforge");
            if (lower.Contains("quilt")) result.Add("quilt");
            return result;
        }
    }
}
