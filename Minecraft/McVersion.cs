using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace YCL.Minecraft
{
    /// <summary>一个库依赖。</summary>
    public class Library
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public string Url { get; set; }
        public string Sha1 { get; set; }
        public long Size { get; set; } = -1;
        /// <summary>为空表示 Windows 下允许。</summary>
        public bool Allowed { get; set; } = true;
        /// <summary>老版本的原生库压缩包（需要解压）。</summary>
        public string NativesClassifier { get; set; }
    }

    /// <summary>解析后的版本信息（含继承合并）。</summary>
    public class McVersion
    {
        public string Id { get; set; }
        public string Type { get; set; }
        public string MainClass { get; set; }
        public string AssetsIndex { get; set; }
        /// <summary>该版本要求的 Java 主版本（1.17+ 常见为 17/21），0 表示未标注。</summary>
        public int JavaVersion { get; set; }
        /// <summary>版本 JSON 里的 javaVersion.component（官方运行时组件名）。</summary>
        public string JavaComponent { get; set; }
        /// <summary>版本发布时间，用于 Java 版本要求与 quickPlay 判定。</summary>
        public DateTime ReleaseTime { get; set; }
        public string InheritsFrom { get; set; }
        public List<Library> Libraries { get; } = new List<Library>();
        /// <summary>合并后的 json（子版本覆盖父版本）。</summary>
        public JObject Json { get; set; }
        public string Folder => Core.Paths.Versions + Id + "\\";
        /// <summary>版本自己的 jar（不一定是真正要用的主 jar，见 ResolvedJarPath）。</summary>
        public string JarPath => Folder + Id + ".jar";
        public string JsonPath => Folder + Id + ".json";

        private string _resolvedJarPath;
        /// <summary>
        /// 真正要放进 classpath 的主 jar。按 PCL ModMinecraft.vb 的 McLibListGet 规则：
        /// 1) json 有 jar 字段 → 用它（Forge 1.17+ / NeoForge / 整合包常见）；
        /// 2) 否则沿 inheritsFrom 找最深层版本的 jar（Fabric / Quilt / 老 Forge）；
        /// 3) Forge / NeoForge 且原版主版本 >= 17 时不回溯，用自己的目录。
        /// </summary>
        public string ResolvedJarPath
        {
            get
            {
                if (_resolvedJarPath == null) _resolvedJarPath = ResolveJarPath(Id, Json);
                return _resolvedJarPath;
            }
            set => _resolvedJarPath = value;
        }

        public static McVersion FromJson(JObject json, string id)
        {
            var v = new McVersion { Id = id, Type = StringToken(json["type"]) ?? "release" };
            v.InheritsFrom = StringToken(json["inheritsFrom"]);
            v.Json = json;
            v.MainClass = StringToken(json["mainClass"]);
            v.AssetsIndex = StringToken(json["assetIndex"]?["id"]) ?? StringToken(json["assets"]);
            v.JavaVersion = (int?)json["javaVersion"]?["majorVersion"] ?? 0;
            v.JavaComponent = StringToken(json["javaVersion"]?["component"]);
            v.ReleaseTime = DateTime.TryParse(StringToken(json["releaseTime"]), out var rt) ? rt : DateTime.MinValue;
            LoadLibraries(v, json);
            return v;
        }

        private static void LoadLibraries(McVersion v, JObject json)
        {
            v.Libraries.Clear();
            var libs = json["libraries"] as JArray;
            if (libs == null) return;
            foreach (var item in libs.OfType<JObject>())
            {
                if (!RuleAllowed(item["rules"] as JArray)) continue;
                var lib = new Library { Name = (string)item["name"] };
                var downloads = item["downloads"] as JObject;
                var artifact = downloads?["artifact"] as JObject;
                // 根节点 url：Fabric / Forge / NeoForge / LiteLoader 的 profile json 大量使用它
                // 而不是 downloads.artifact.url（对照 PCL ModMinecraft.vb:1677-1680）
                var rootUrl = (string)item["url"];

                if (artifact != null)
                {
                    lib.Path = (string)artifact["path"];
                    lib.Url = (string)artifact["url"];
                    lib.Sha1 = (string)artifact["sha1"];
                    var size = (long?)artifact["size"];
                    lib.Size = size ?? -1;
                }

                // 老版本 natives：取 classifiers 里 windows 对应的包
                var natives = item["natives"] as JObject;
                if (natives != null)
                {
                    var rawKey = (string)natives["windows"];
                    // PCL：有 natives 但没有 windows 键 → 整条跳过，不进 classpath
                    if (string.IsNullOrEmpty(rawKey)) continue;

                    var arch = Environment.Is64BitOperatingSystem ? "64" : "32";
                    var winKey = rawKey.Replace("${arch}", arch);
                    // classifiers 的键可能是未替换的原始名，也可能是替换后的名字，两种都试
                    var cls = downloads?["classifiers"]?[rawKey] as JObject
                              ?? downloads?["classifiers"]?[winKey] as JObject;
                    if (cls != null)
                    {
                        lib.Path = (string)cls["path"];
                        lib.Url = (string)cls["url"];
                        lib.Sha1 = (string)cls["sha1"];
                        lib.Size = (long?)cls["size"] ?? -1;
                        lib.NativesClassifier = winKey;
                    }
                    else
                    {
                        // PCL ModMinecraft.vb:1719-1726：classifiers 里查不到时合成路径
                        var basePath = MavenToPath(lib.Name);
                        if (string.IsNullOrEmpty(basePath)) continue;
                        lib.Path = basePath.Replace(".jar", "-" + winKey + ".jar");
                        lib.Url = null;
                        lib.Sha1 = null;
                        lib.Size = -1;
                        lib.NativesClassifier = winKey;
                    }
                }

                if (string.IsNullOrEmpty(lib.Path))
                {
                    lib.Path = MavenToPath(lib.Name);
                }

                // URL 兜底顺序：downloads.artifact.url > 根 url + path > 官方源
                if (string.IsNullOrEmpty(lib.Url) && !string.IsNullOrEmpty(lib.Path))
                {
                    lib.Url = !string.IsNullOrEmpty(rootUrl)
                        ? rootUrl.TrimEnd('/') + "/" + lib.Path
                        : "https://libraries.minecraft.net/" + lib.Path;
                }

                if (!string.IsNullOrEmpty(lib.Path)) v.Libraries.Add(lib);
            }
        }

        /// <summary>把 group:artifact:version[:classifier] 转成 maven 仓库内的相对路径。</summary>
        public static string MavenToPath(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var parts = name.Split(':');
            if (parts.Length < 3) return null;
            var group = parts[0].Replace('.', '/');
            var artifact = parts[1];
            var version = parts[2];
            var classifier = parts.Length > 3 ? "-" + parts[3] : "";
            return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.jar";
        }

        /// <summary>
        /// 按 rules 判断当前平台是否允许。语义对齐 PCL ModMinecraft.vb:1562-1603 的 McJsonRuleCheck：
        /// 最后一条匹配的规则生效；默认不允许。
        /// </summary>
        public static bool RuleAllowed(JArray rules)
        {
            if (rules == null || rules.Count == 0) return true;
            var allowed = false;
            foreach (var rule in rules.OfType<JObject>())
            {
                var match = true;

                var os = rule["os"] as JObject;
                if (os != null)
                {
                    var name = (string)os["name"];
                    if (!string.IsNullOrEmpty(name))
                    {
                        if (name.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                        {
                            // PCL：unknown 视为匹配
                        }
                        else if (name.Equals("windows", StringComparison.OrdinalIgnoreCase))
                        {
                            // PCL：windows 下才检查 os.version，用正则匹配真实系统版本
                            var version = (string)os["version"];
                            if (!string.IsNullOrEmpty(version))
                            {
                                try
                                {
                                    if (!Regex.IsMatch(Environment.OSVersion.VersionString, version)) match = false;
                                }
                                catch { /* 正则写坏了就当不限制 */ }
                            }
                        }
                        else
                        {
                            match = false;
                        }
                    }

                    var arch = (string)os["arch"];
                    if (!string.IsNullOrEmpty(arch))
                    {
                        // PCL：排除 x86 与所有 arm 架构（x86_64 / amd64 才算通过）
                        if (arch.Equals("x86", StringComparison.OrdinalIgnoreCase) ||
                            arch.IndexOf("arm", StringComparison.OrdinalIgnoreCase) >= 0)
                            match = false;
                    }
                }

                var features = rule["features"] as JObject;
                if (features != null)
                {
                    // PCL：只看 is_demo_user 键是否存在，以及是否有任何 quick_play* 键，
                    // 不看值。其余 feature（如 has_custom_resolution）照常生效。
                    if (features["is_demo_user"] != null) match = false;
                    if (features.Properties().Any(p =>
                            p.Name.IndexOf("quick_play", StringComparison.OrdinalIgnoreCase) >= 0))
                        match = false;
                }

                if (match) allowed = (string)rule["action"] == "allow";
            }
            return allowed;
        }

        /// <summary>
        /// 合并父版本与子版本的 json。
        /// libraries / arguments 的顺序对齐 PCL：子版本在前、父版本追加在后。
        /// 原因（PCL 注释 5978#）：多个 jar 含相同类时，Java 8 及更早按 -cp 顺序取第一个，
        /// 子版本在前才能让整合包里的覆盖库生效。
        /// </summary>
        public static JObject Merge(JObject parent, JObject child)
        {
            var result = new JObject(parent);
            foreach (var prop in child.Properties())
            {
                if (prop.Name == "libraries")
                {
                    result[prop.Name] = MergeArray(result[prop.Name] as JArray, prop.Value as JArray);
                }
                else if (prop.Name == "arguments")
                {
                    // arguments 是 { jvm: [...], game: [...] } 的对象结构，要按子键合并
                    var parentArgs = result["arguments"] as JObject;
                    var childArgs = prop.Value as JObject;
                    if (parentArgs != null || childArgs != null)
                    {
                        var merged = new JObject();
                        foreach (var key in new[] { "game", "jvm" })
                        {
                            var arr = new JArray();
                            if (childArgs?[key] is JArray ca) foreach (var x in ca) arr.Add(x.DeepClone());
                            if (parentArgs?[key] is JArray pa) foreach (var x in pa) arr.Add(x.DeepClone());
                            merged[key] = arr;
                        }
                        result["arguments"] = merged;
                    }
                    else
                    {
                        result[prop.Name] = MergeArray(result[prop.Name] as JArray, prop.Value as JArray);
                    }
                }
                else if (prop.Name == "inheritsFrom")
                {
                    result["inheritsFrom"] = prop.Value;
                }
                else
                {
                    result[prop.Name] = prop.Value.DeepClone();
                }
            }
            return result;
        }

        /// <summary>子数组在前、父数组在后（PCL 顺序）。</summary>
        private static JArray MergeArray(JArray parent, JArray child)
        {
            var arr = new JArray();
            if (child != null) foreach (var t in child) arr.Add(t.DeepClone());
            if (parent != null) foreach (var t in parent) arr.Add(t.DeepClone());
            return arr;
        }

        private static readonly Regex ForgeLikeRegex =
            new Regex(@"(?<=net\.minecraftforge:forge:)[^"":/]+|(?<=net\.neoforged:neoforge:)[^"":/]+",
                RegexOptions.IgnoreCase);

        /// <summary>解析真正的主 jar 路径（PCL ModMinecraft.vb:1609-1657）。</summary>
        public static string ResolveJarPath(string id, JObject json)
        {
            var owner = ResolveJarOwner(id, json);
            return Core.Paths.Versions + owner + "\\" + owner + ".jar";
        }

        /// <summary>
        /// 解析主 jar 归属的版本 ID。安装器需要用它去读对应 json 的 downloads.client。
        /// </summary>
        public static string ResolveJarOwner(string id, JObject json)
        {
            var versions = Core.Paths.Versions;
            if (json == null) return id;

            // 1) json 显式给了 jar 字段
            var requiredJar = (string)json["jar"];
            if (!string.IsNullOrWhiteSpace(requiredJar))
                return requiredJar;

            // 2) 1.17+ 的 Forge / NeoForge 不回溯继承链
            if (IsForgeLike17Plus(json)) return id;

            // 3) 沿 inheritsFrom 找最深层版本
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = id;
            var currentJson = json;
            while (true)
            {
                if (!visited.Add(current)) break;                       // 循环继承
                var parentId = (string)currentJson["inheritsFrom"];
                if (string.IsNullOrWhiteSpace(parentId)) break;
                if (parentId.Equals(current, StringComparison.OrdinalIgnoreCase)) break; // 自引用
                var parentJsonPath = versions + parentId + "\\" + parentId + ".json";
                if (!File.Exists(parentJsonPath)) break;
                JObject parentJson;
                try { parentJson = JObject.Parse(File.ReadAllText(parentJsonPath)); }
                catch { break; }
                current = parentId;
                currentJson = parentJson;
            }
            return current;
        }

        /// <summary>Forge / NeoForge 且原版主版本 >= 17（PCL 的例外分支）。</summary>
        private static bool IsForgeLike17Plus(JObject json)
        {
            var text = json.ToString();
            var isForgeLike = text.IndexOf("net.minecraftforge:forge", StringComparison.OrdinalIgnoreCase) >= 0
                              || text.IndexOf("net.neoforged:neoforge", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!isForgeLike) return false;

            // 从 --fml.mcVersion 或 inheritsFrom 推断原版主版本
            var vanilla = VanillaVersionText(json);
            var match = Regex.Match(vanilla ?? "", @"^(\d+)\.(\d+)");
            if (!match.Success) return false;
            var major = int.Parse(match.Groups[1].Value);
            var minor = int.Parse(match.Groups[2].Value);
            // 1.17+ 记为 17；26.x 这类新版本号本身就是 17 以上
            return major > 1 || (major == 1 && minor >= 17);
        }

        /// <summary>取原版版本号文本（多级回退，对照 PCL PCLCS/Minecraft/McVersion.cs 的 GetVanillaName）。</summary>
        public static string VanillaVersionText(JObject json)
        {
            if (json == null) return null;

            // --fml.mcVersion 参数（game 数组里既有字符串，也有带 rules 的对象，必须按类型取）
            if (json["arguments"]?["game"] is JArray game)
            {
                for (var i = 0; i < game.Count - 1; i++)
                {
                    if (!string.Equals(StringToken(game[i]), "--fml.mcVersion", StringComparison.Ordinal)) continue;
                    var value = StringToken(game[i + 1]);
                    if (!string.IsNullOrWhiteSpace(value)) return value;
                }
            }

            var jar = StringToken(json["jar"]);
            if (!string.IsNullOrWhiteSpace(jar)) return jar;

            var inherits = StringToken(json["inheritsFrom"]);
            if (!string.IsNullOrWhiteSpace(inherits)) return inherits;

            // libraries 里的 net.minecraft:client / forge 版本
            if (json["libraries"] is JArray libs)
            {
                foreach (var item in libs.OfType<JObject>())
                {
                    var name = StringToken(item["name"]) ?? "";
                    if (name.StartsWith("net.minecraft:client:", StringComparison.OrdinalIgnoreCase))
                        return name.Split(':').Last();
                }
            }

            return StringToken(json["id"]);
        }

        /// <summary>JToken 安全转字符串：只有字符串类型的值才返回，对象/数组不会抛异常。</summary>
        public static string StringToken(JToken token)
        {
            if (token == null) return null;
            if (token.Type == JTokenType.String) return (string)token;
            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float || token.Type == JTokenType.Boolean)
                return token.ToString();
            return null;
        }
    }
}
