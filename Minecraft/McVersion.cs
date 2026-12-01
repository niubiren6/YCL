using System;
using System.Collections.Generic;
using System.Linq;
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
        public string InheritsFrom { get; set; }
        public List<Library> Libraries { get; } = new List<Library>();
        /// <summary>合并后的 json（子版本覆盖父版本）。</summary>
        public JObject Json { get; set; }
        public string Folder => Core.Paths.Versions + Id + "\\";
        public string JarPath => Folder + Id + ".jar";
        public string JsonPath => Folder + Id + ".json";

        public static McVersion FromJson(JObject json, string id)
        {
            var v = new McVersion { Id = id, Type = (string)json["type"] ?? "release" };
            v.InheritsFrom = (string)json["inheritsFrom"];
            v.Json = json;
            v.MainClass = (string)json["mainClass"];
            v.AssetsIndex = (string)json["assetIndex"]?["id"] ?? (string)json["assets"];
            v.JavaVersion = (int?)json["javaVersion"]?["majorVersion"] ?? 0;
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
                    var winKey = (string)natives["windows"];
                    if (!string.IsNullOrEmpty(winKey))
                    {
                        winKey = winKey.Replace("${arch}", Environment.Is64BitProcess ? "64" : "32");
                        var cls = downloads?["classifiers"]?[winKey] as JObject;
                        if (cls != null)
                        {
                            lib.Path = (string)cls["path"];
                            lib.Url = (string)cls["url"];
                            lib.Sha1 = (string)cls["sha1"];
                            lib.Size = (long?)cls["size"] ?? -1;
                            lib.NativesClassifier = winKey;
                        }
                    }
                }

                if (string.IsNullOrEmpty(lib.Path))
                {
                    lib.Path = MavenToPath(lib.Name);
                    if (string.IsNullOrEmpty(lib.Url) && !string.IsNullOrEmpty(lib.Path))
                        lib.Url = "https://libraries.minecraft.net/" + lib.Path;
                }

                if (!string.IsNullOrEmpty(lib.Path)) v.Libraries.Add(lib);
            }
        }

        /// <summary>把 group:artifact:version 转成 maven 仓库内的相对路径。</summary>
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

        /// <summary>按 rules 判断当前平台是否允许。</summary>
        public static bool RuleAllowed(JArray rules)
        {
            if (rules == null || rules.Count == 0) return true;
            var allowed = false;
            foreach (var rule in rules.OfType<JObject>())
            {
                var action = (string)rule["action"];
                var os = rule["os"] as JObject;
                var features = rule["features"] as JObject;
                var match = true;
                if (features != null)
                {
                    // 我们只支持"没有特性"的普通启动：任何要求开启特性的规则都不匹配
                    foreach (var f in features.Properties())
                    {
                        var expected = f.Value.Type == JTokenType.Boolean && (bool)f.Value;
                        if (expected) match = false;
                    }
                }
                if (os != null)
                {
                    var name = (string)os["name"];
                    if (!string.IsNullOrEmpty(name) && !name.Equals("windows", StringComparison.OrdinalIgnoreCase))
                        match = false;
                    var arch = (string)os["arch"];
                    if (match && !string.IsNullOrEmpty(arch))
                    {
                        var is64 = Environment.Is64BitProcess;
                        if (arch.Contains("64") != is64) match = false;
                    }
                }
                if (match)
                    allowed = action == "allow";
            }
            return allowed;
        }

        /// <summary>合并父版本与子版本的 json（子版本优先，libraries 父在前）。</summary>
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
                            if (parentArgs?[key] is JArray pa) foreach (var x in pa) arr.Add(x.DeepClone());
                            if (childArgs?[key] is JArray ca) foreach (var x in ca) arr.Add(x.DeepClone());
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

        private static JArray MergeArray(JArray parent, JArray child)
        {
            var arr = new JArray();
            if (parent != null) foreach (var t in parent) arr.Add(t.DeepClone());
            if (child != null) foreach (var t in child) arr.Add(t.DeepClone());
            return arr;
        }
    }
}
