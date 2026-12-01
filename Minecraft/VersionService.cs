using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    public class VersionEntry
    {
        public string Id { get; set; }
        public string Type { get; set; }
        public string Url { get; set; }
        public DateTime ReleaseTime { get; set; }
    }

    /// <summary>版本清单与本地已安装版本的读取。</summary>
    public static class VersionService
    {
        private static readonly string[] ManifestUrls =
        {
            "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json",
            "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json",
            "https://launchermeta.mojang.com/mc/game/version_manifest.json"
        };

        private static List<VersionEntry> _manifest;

        /// <summary>拉取官方版本清单（带镜像替换），结果会缓存。</summary>
        public static async Task<List<VersionEntry>> GetManifestAsync(bool force = false, CancellationToken ct = default)
        {
            if (_manifest != null && !force) return _manifest;

            // 先读磁盘缓存（2 小时内有效），避免每次启动都重新拉
            if (!force)
            {
                var cachedJson = Cache.GetText("manifest_v2", TimeSpan.FromHours(2));
                if (cachedJson != null)
                {
                    try
                    {
                        var parsed = ParseManifest(JObject.Parse(cachedJson));
                        if (parsed.Count > 0)
                        {
                            Log.Info($"版本清单（本地缓存）：{parsed.Count} 个版本");
                            _manifest = parsed;
                            return parsed;
                        }
                    }
                    catch { }
                }
            }

            Exception last = null;
            var sw = Stopwatch.StartNew();
            foreach (var url in ManifestUrls)
            {
                try
                {
                    var json = await Downloader.GetJsonAsync(url, ct).ConfigureAwait(false);
                    var list = ParseManifest(json);
                    if (list.Count == 0) throw new Exception("版本清单为空");
                    Cache.PutText("manifest_v2", json.ToString());
                    Log.Info($"版本清单加载成功，共 {list.Count} 个版本（来源：{url}，耗时 {sw.ElapsedMilliseconds} ms）");
                    _manifest = list;
                    return list;
                }
                catch (Exception ex)
                {
                    last = ex;
                    Log.Warn("版本清单加载失败：" + url + " → " + ex.Message);
                }
            }
            throw new Exception("无法获取 Minecraft 版本清单，请检查网络。", last);
        }

        private static List<VersionEntry> ParseManifest(JObject json)
        {
            var list = new List<VersionEntry>();
            foreach (var v in (json["versions"] as JArray ?? new JArray()).OfType<JObject>())
            {
                list.Add(new VersionEntry
                {
                    Id = (string)v["id"],
                    Type = (string)v["type"],
                    Url = (string)v["url"],
                    ReleaseTime = DateTime.TryParse((string)v["releaseTime"], out var t) ? t : DateTime.MinValue
                });
            }
            return list;
        }

        /// <summary>扫描本地 versions 目录。</summary>
        public static List<McVersion> ScanInstalled()
        {
            var list = new List<McVersion>();
            try
            {
                if (!Directory.Exists(Paths.Versions)) return list;
                foreach (var dir in Directory.GetDirectories(Paths.Versions))
                {
                    var id = Path.GetFileName(dir);
                    if (string.IsNullOrEmpty(id)) continue;
                    var jsonPath = Path.Combine(dir, id + ".json");
                    if (!File.Exists(jsonPath)) continue;
                    try
                    {
                        var v = LoadInstalled(id);
                        if (v != null) list.Add(v);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"读取版本 {id} 失败：{ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "扫描本地版本失败");
            }
            return list.OrderByDescending(v => v.Id).ToList();
        }

        /// <summary>读取本地版本（会递归合并 inheritsFrom 的父版本）。</summary>
        public static McVersion LoadInstalled(string id)
        {
            var jsonPath = Paths.Versions + id + "\\" + id + ".json";
            if (!File.Exists(jsonPath)) return null;
            var json = JObject.Parse(File.ReadAllText(jsonPath));
            json = ResolveInherits(json, id);
            var v = McVersion.FromJson(json, id);
            v.InheritsFrom = (string)json["inheritsFrom"];
            return v;
        }

        private static JObject ResolveInherits(JObject json, string id, int depth = 0)
        {
            if (depth > 8) return json;
            var parentId = (string)json["inheritsFrom"];
            if (string.IsNullOrEmpty(parentId)) return json;
            var parentPath = Paths.Versions + parentId + "\\" + parentId + ".json";
            if (!File.Exists(parentPath)) return json;
            var parent = ResolveInherits(JObject.Parse(File.ReadAllText(parentPath)), parentId, depth + 1);
            return McVersion.Merge(parent, json);
        }

        /// <summary>从清单里取某个版本的 json（用于安装）。</summary>
        public static async Task<JObject> FetchVersionJsonAsync(string id, CancellationToken ct = default)
        {
            var manifest = await GetManifestAsync(false, ct).ConfigureAwait(false);
            var entry = manifest.FirstOrDefault(v => v.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (entry == null) throw new Exception("版本清单中找不到 " + id);
            return await Downloader.GetJsonAsync(entry.Url, ct).ConfigureAwait(false);
        }
    }
}
