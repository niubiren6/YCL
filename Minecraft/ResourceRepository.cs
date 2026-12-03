using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>
    /// 统一资源仓库（§12）：把 Modrinth 与 CurseForge 双平台聚合，
    /// 并行请求、单源失败降级、跨源去重、中文别名模糊匹配与加权排序。
    /// 上层 UI 只依赖本类，不直接调用具体平台。
    /// </summary>
    public static class ResourceRepository
    {
        /// <summary>当前启用的平台集合（来自设置）。</summary>
        private static List<string> EnabledPlatforms()
        {
            var pref = (Config.Current.ResourcePlatform ?? "all").ToLowerInvariant();
            if (pref == "modrinth") return new List<string> { "modrinth" };
            if (pref == "curseforge") return new List<string> { "curseforge" };
            return new List<string> { "modrinth", "curseforge" };
        }

        /// <summary>支持的资源大类（五类，vanilla 走原版安装页不在此列）。</summary>
        public static readonly string[] Types = { "mod", "modpack", "datapack", "resourcepack", "shader" };

        /// <summary>
        /// 双平台并行搜索。任一平台失败（无 Key / 网络错误）都只记录日志，
        /// 仍返回另一平台结果；结果按相关度与下载量统一排序、跨源去重。
        /// </summary>
        /// <summary>最近一次搜索中某个源失败的原因，供界面提示（null 表示全部正常）。</summary>
        public static string LastWarning { get; private set; }

        /// <summary>最近一次中文搜索的翻译说明（供界面提示）。</summary>
        public static string LastChineseTranslation { get; private set; }

        /// <summary>CurseForge 关键词搜索被 403 拒绝后的静默期：避免每次切分类都白打一次请求。</summary>
        private static DateTime _cfSearchBlockedUntil = DateTime.MinValue;
        private const string CfBlockedMessage = "CurseForge 拒绝关键词搜索（403，可改用项目 ID 直查）";

        /// <summary>Key 自检通过后调用，让下一次搜索立刻重新尝试 CurseForge。</summary>
        public static void ResetCurseForgeSearchBlock() { _cfSearchBlockedUntil = DateTime.MinValue; }

        public static async Task<List<ResourceProject>> SearchAsync(string projectType, string query, int limit = 20,
            string sortIndex = "relevance", string gameVersion = null, string loader = null, string category = null,
            int offset = 0, CancellationToken ct = default)
        {
            // 中文搜索：用内置词库把中文名翻成英文关键词，两个平台都用英文查，
            // 再把命中的项目按 slug 置顶（与 PCL 的做法一致）。
            var chineseSlug = (string)null;
            LastChineseTranslation = null;
            if (WikiSearch.ContainsChinese(query) &&
                (string.Equals(projectType, "mod", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(projectType, "datapack", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(projectType, "modpack", StringComparison.OrdinalIgnoreCase)))
            {
                if (WikiSearch.TryTranslate(query, out var slug, out var english, out var chineseName))
                {
                    Log.Info($"中文搜索「{query}」→ {chineseName}（{slug}），英文关键词「{english}」");
                    LastChineseTranslation = $"「{query}」→ {chineseName}（{slug}）";
                    query = english;
                    chineseSlug = slug;
                }
                else
                {
                    Log.Warn($"中文搜索「{query}」在词库里没有匹配项，按原词搜索");
                }
            }

            var platforms = EnabledPlatforms();
            LastWarning = null;
            var tasks = new List<Task<List<ResourceProject>>>();
            // 从每个平台抓取足够覆盖 [offset, offset+limit) 的条数，再在合并去重后统一分页。
            var fetchCount = Math.Max(limit + offset, 40);
            foreach (var platform in platforms)
            {
                tasks.Add(SearchOneAsync(platform, projectType, query, sortIndex, gameVersion, loader, category,
                    fetchCount, 0, ct));
            }

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            var merged = new List<ResourceProject>();
            foreach (var batch in results) merged.AddRange(batch);

            var queryWords = ExtractWords(query);
            if (queryWords.Count > 0)
            {
                // 中文别名扩展：把中文词映射为常见英文项目名再匹配一次
                var aliases = ExpandAliases(queryWords);
                merged = merged.Where(p => Matches(p, queryWords, aliases)).ToList();
            }

            merged = Dedupe(merged);
            merged = Rank(merged, query, sortIndex);

            // 中文命中的项目按 slug 精确取出并置顶
            if (!string.IsNullOrEmpty(chineseSlug) && !merged.Any(p => string.Equals(p.Slug, chineseSlug, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    var direct = await Modrinth.GetProjectAsync(chineseSlug, ct).ConfigureAwait(false);
                    if (direct != null) merged.Insert(0, direct);
                }
                catch (Exception ex) { Log.Warn("中文搜索按 slug 获取项目失败：" + ex.Message); }
            }

            // 搜索词是纯数字时，额外按 CurseForge 项目 ID 直查一条并置顶。
            // 搜索接口被 403（Key 无搜索权限）时，这是 CurseForge 唯一可用的通道。
            // 放在过滤/排序之后，避免被关键词匹配规则剔除。
            if (platforms.Contains("curseforge") && CurseForge.LooksLikeId(query))
            {
                try
                {
                    var direct = await CurseForge.GetProjectAsync(query.Trim(), projectType, ct).ConfigureAwait(false);
                    if (direct != null)
                    {
                        merged.RemoveAll(p => p.Platform == "curseforge" && p.Id == direct.Id);
                        merged.Insert(0, direct);
                        LastWarning = null; // ID 直查成功，不再提示搜索接口 403
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Log.Warn($"CurseForge 按 ID 直查 {query} 失败：{ex.Message}"); }
            }

            // 每平台按 offset 取回一页：这里统一按合并后数量裁剪到 limit
            var page = merged.Skip(offset).Take(limit).ToList();
            return page;
        }

        private static async Task<List<ResourceProject>> SearchOneAsync(string platform, string projectType, string query,
            string sortIndex, string gameVersion, string loader, string category, int limit, int offset,
            CancellationToken ct)
        {
            try
            {
                if (platform == "curseforge" && !CurseForge.Supports(projectType))
                    return new List<ResourceProject>();
                if (platform == "modrinth" && !Modrinth.Categories.ContainsKey(projectType))
                    return new List<ResourceProject>();

                // Key 格式明显不对（如 cfc_ 开头的 Token）就不发请求了，直接给出可操作提示。
                if (platform == "curseforge" && !CurseForge.HasValidKey)
                {
                    LastWarning = "CurseForge Key 格式不对（应 60 位 $2a$10$ 开头）";
                    return new List<ResourceProject>();
                }

                // 已知被拒期间直接跳过 CurseForge，省一次必然失败的请求（仅关键词搜索受影响，ID 直查照常）。
                if (platform == "curseforge" && DateTime.UtcNow < _cfSearchBlockedUntil)
                {
                    LastWarning = CfBlockedMessage;
                    return new List<ResourceProject>();
                }

                return platform == "curseforge"
                    ? await CurseForge.SearchAsync(projectType, query, limit, sortIndex, gameVersion, loader, category, offset, ct).ConfigureAwait(false)
                    : await Modrinth.SearchAsync(projectType, query, limit, sortIndex, gameVersion, loader, category, offset, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Warn($"{platform} 搜索失败（已降级）：{ex.Message}");
                var msg = ex.Message ?? "";
                if (platform == "curseforge" && msg.Contains("403"))
                    _cfSearchBlockedUntil = DateTime.UtcNow.AddMinutes(10);
                LastWarning = platform == "curseforge"
                    ? (msg.Contains("403") ? CfBlockedMessage
                        : msg.Contains("API Key") ? "CurseForge 未配置可用的 API Key"
                        : "CurseForge 搜索失败")
                    : "Modrinth 搜索失败";
                return new List<ResourceProject>();
            }
        }

        /// <summary>按项目所属平台获取版本列表（详情路由）。</summary>
        public static async Task<List<ResourceVersion>> GetVersionsAsync(ResourceProject project, string gameVersion = null,
            CancellationToken ct = default)
        {
            if (project == null) return new List<ResourceVersion>();
            try
            {
                return project.Platform == "curseforge"
                    ? await CurseForge.GetVersionsAsync(project.Id, gameVersion, ct).ConfigureAwait(false)
                    : await Modrinth.GetVersionsAsync(project.Id, gameVersion, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Warn($"读取 {project.Title} 版本列表失败：{ex.Message}");
                return new List<ResourceVersion>();
            }
        }

        /// <summary>按版本所属平台获取单个版本（依赖路由）。</summary>
        public static async Task<ResourceVersion> GetVersionByIdAsync(string platform, string projectId, string versionId,
            CancellationToken ct = default)
        {
            try
            {
                return platform == "curseforge"
                    ? await CurseForge.GetVersionByIdAsync(projectId, versionId, ct).ConfigureAwait(false)
                    : await Modrinth.GetVersionByIdAsync(versionId, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"读取版本失败：{ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 把依赖项解析成项目对象（详情页展示前置名称用）。
        /// CurseForge 的依赖只给数字 modId，Modrinth 给 project id/slug，两边都支持直查。
        /// </summary>
        public static async Task<ResourceProject> GetProjectByDependencyAsync(string platform, ResourceDependency dep,
            CancellationToken ct = default)
        {
            if (dep == null || string.IsNullOrWhiteSpace(dep.ProjectId)) return null;
            try
            {
                return platform == "curseforge"
                    ? await CurseForge.GetProjectAsync(dep.ProjectId, "mod", ct).ConfigureAwait(false)
                    : await Modrinth.GetProjectAsync(dep.ProjectId, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"解析前置 {dep.ProjectId} 失败：{ex.Message}");
                return null;
            }
        }

        /// <summary>按平台获取项目最新兼容版本（依赖回退）。</summary>
        public static async Task<ResourceVersion> GetBestVersionAsync(string platform, string projectId, string gameVersion,
            string loader, CancellationToken ct = default)
        {
            try
            {
                return platform == "curseforge"
                    ? await CurseForge.GetBestVersionAsync(projectId, gameVersion, loader, ct).ConfigureAwait(false)
                    : await Modrinth.GetBestVersionAsync(projectId, gameVersion, loader, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"获取最新兼容版本失败：{ex.Message}");
                return null;
            }
        }

        // ---------------- 去噪 / 排序 / 中文别名 ----------------

        private static readonly Dictionary<string, string> AliasMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // 常见中文别名 → 英文关键词（用空格分隔，逐词参与匹配）
            ["机器人"] = "bot", ["影子"] = "shadows", ["光影"] = "shader", ["材质"] = "resourcepack texture",
            ["拔刀剑"] = "slayer", ["暮色"] = "twilight forest", ["暮色森林"] = "twilight forest",
            ["工业"] = "industrialcraft ic2", ["热力"] = "thermal", ["能源"] = "energy",
            ["魔法"] = "magic", ["科技"] = "technology tech", ["冒险"] = "adventure",
            ["装饰"] = "decoration", ["实用"] = "utility", ["地图"] = "map journeymap",
            ["小地图"] = "journeymap xaero", ["背包"] = "inventory", ["任务"] = "quest",
            ["优化"] = "optimization sodium lithium", ["帧数"] = "fps sodium", ["内存"] = "memory",
            ["矿石"] = "ore", ["动物"] = "mob animal", ["生物"] = "mob", ["数据包"] = "datapack",
            ["整合"] = "modpack", ["等价交换"] = "projecte", ["神秘"] = "thaumcraft",
            ["植物"] = "botania", ["匠魂"] = "tinkers", ["匠魂2"] = "tinkers construct",
            ["流体"] = "fluid", ["农业"] = "farming", ["建筑"] = "build", ["向导"] = "guide",
            ["中文"] = "chinese lang", ["汉化"] = "chinese localization", ["语言"] = "language",
            ["史蒂夫"] = "steve", ["苦力怕"] = "creeper", ["末影"] = "ender", ["下界"] = "nether"
        };

        private static readonly Dictionary<char, char> TraditionalToSimplified = new Dictionary<char, char>
        {
            // 少量高频繁简对照（够用即可，完整映射可后续扩充）
            ['餘'] = '余', ['製'] = '制', ['動'] = '动', ['環'] = '环', ['處'] = '处',
            ['質'] = '质', ['數'] = '数', ['資'] = '资', ['訊'] = '讯', ['顯'] = '显', ['隱'] = '隐',
            ['萊'] = '莱', ['蘭'] = '兰', ['裝'] = '装', ['飾'] = '饰', ['應'] = '应', ['開'] = '开',
            ['關'] = '关', ['職'] = '职', ['業'] = '业', ['實'] = '实', ['體'] = '体', ['遠'] = '远',
            ['優'] = '优', ['萬'] = '万', ['與'] = '与'
        };

        private static string ToSimplified(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var sb = new StringBuilder(text.Length);
            foreach (var c in text)
                sb.Append(TraditionalToSimplified.TryGetValue(c, out var s) ? s : c);
            return sb.ToString();
        }

        /// <summary>抽取用于匹配的英文/数字词，去掉停用词与纯数字。</summary>
        private static List<string> ExtractWords(string query)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(query)) return result;
            var simplified = ToSimplified(query);
            foreach (Match m in Regex.Matches(simplified, @"[\w\u4e00-\u9fff]+"))
            {
                var w = m.Value.ToLowerInvariant();
                if (w.Length < 2 && !IsChinese(w)) continue;
                if (new[] { "the", "of", "and", "for", "mod", "a", "my" }.Contains(w)) continue;
                if (!result.Contains(w)) result.Add(w);
            }
            return result;
        }

        private static bool IsChinese(string s) => Regex.IsMatch(s, @"[\u4e00-\u9fff]");

        private static List<string> ExpandAliases(List<string> words)
        {
            var extra = new List<string>();
            foreach (var w in words)
            {
                if (!IsChinese(w)) continue;
                // 整词别名（如「暮色森林」）优先
                var joined = string.Join("", words);
                if (AliasMap.TryGetValue(joined, out var full) && !extra.Contains(full)) extra.Add(full);
                if (AliasMap.TryGetValue(w, out var mapped))
                    foreach (var part in mapped.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                        if (!extra.Contains(part)) extra.Add(part);
            }
            return extra;
        }

        private static bool Matches(ResourceProject p, List<string> words, List<string> aliases)
        {
            var hay = $"{p.Title} {p.Slug} {p.Description}".ToLowerInvariant();
            // 任一原词或别名命中即可（模糊：包含关系）
            foreach (var w in words.Concat(aliases))
            {
                if (w.Length >= 2 && hay.Contains(w)) return true;
                if (IsChinese(w) && hay.Contains(w)) return true;
            }
            // 标题相似度兜底（编辑距离归一化）
            var title = Normalize(p.Title);
            foreach (var w in words.Where(w => !IsChinese(w)))
                if (Similarity(title, Normalize(w)) >= 0.72) return true;
            return false;
        }

        private static string Normalize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var normalized = Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9\u4e00-\u9fff]+", "");
            return normalized;
        }

        private static double Similarity(string a, string b)
        {
            if (a == b) return 1;
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
            var max = Math.Max(a.Length, b.Length);
            var prev = Enumerable.Range(0, b.Length + 1).ToArray();
            for (var i = 1; i <= a.Length; i++)
            {
                var cur = new int[b.Length + 1];
                cur[0] = i;
                for (var j = 1; j <= b.Length; j++)
                    cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                prev = cur;
            }
            return 1.0 - (double)prev[b.Length] / max;
        }

        private static bool IsLike(ResourceProject a, ResourceProject b)
        {
            var ta = Normalize(a.Title);
            var tb = Normalize(b.Title);
            if (ta == tb) return true;
            if (ta.Length >= 6 && tb.Length >= 6 && (ta.Contains(tb) || tb.Contains(ta))) return true;
            return Similarity(ta, tb) >= 0.88;
        }

        private static List<ResourceProject> Dedupe(List<ResourceProject> list)
        {
            var result = new List<ResourceProject>();
            foreach (var p in list.OrderByDescending(x => x.Downloads))
            {
                if (result.Any(x => IsLike(x, p))) continue;
                result.Add(p);
            }
            return result;
        }

        private static List<ResourceProject> Rank(List<ResourceProject> list, string query, string sortIndex)
        {
            var hasQuery = !string.IsNullOrWhiteSpace(query);
            var words = ExtractWords(query);
            var title = Normalize(query);

            return list.OrderByDescending(p =>
            {
                // 下载量基准：取对数避免头部项目碾压；Modrinth ×5、CurseForge 数据包 ×10（规格权重）
                var weight = p.Platform == "modrinth" ? 5.0 : (p.ProjectType == "datapack" ? 10.0 : 1.0);
                var downloads = Math.Log10(Math.Max(1, p.Downloads)) * weight;
                if (!hasQuery) return downloads + (sortIndex == "newest" ? 0 : downloads);

                // 有搜索词：相似度 + 下载量对数 + 中文名加分
                var score = Similarity(Normalize(p.Title), title) * 30 + downloads * 0.4;
                var hay = p.Title ?? "";
                if (IsChinese(hay) && words.Any(w => IsChinese(w) && hay.Contains(w))) score += 12;
                foreach (var w in words.Concat(ExpandAliases(words)))
                    if (!string.IsNullOrEmpty(w) && hay.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) score += 5;
                return score;
            }).ToList();
        }
    }
}
