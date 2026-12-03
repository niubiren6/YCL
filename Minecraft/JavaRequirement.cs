using System;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace YCL.Minecraft
{
    /// <summary>
    /// Java 版本要求（照抄 PCL ModMinecraft.vb 的 GetJavaRequirement 思路）：
    /// 原版按游戏版本给下限，加载器/优化模组再给上限。
    /// </summary>
    public static class JavaRequirement
    {
        public static (int Min, int Max) For(McVersion version)
        {
            if (version == null) return (8, 0);

            var (major, minor, patch) = MinecraftVersion(version);
            var loader = Loader(version);

            var min = 8;
            if (AtLeast(major, minor, patch, 1, 20, 5)) min = 21;
            else if (AtLeast(major, minor, patch, 1, 18, 0)) min = 17;
            else if (AtLeast(major, minor, patch, 1, 17, 0)) min = 16;

            // 版本 JSON 自带的 javaVersion 优先
            if (version.JavaVersion > min) min = version.JavaVersion;

            var max = 0;
            if (loader == "Forge" || loader == "NeoForge")
            {
                if (AtMost(major, minor, patch, 1, 16, 5)) max = 8;
                else if (major == 1 && minor == 17 && patch == 1) max = 16;
                else if (major == 1 && minor == 19 && patch == 4) max = 19;
                else if (major == 1 && minor == 20 && patch == 1) max = 21;
            }
            else if (loader == "OptiFine")
            {
                if (major == 1 && minor >= 8 && minor <= 11) max = 8;
            }
            else if (loader == "LiteLoader")
            {
                max = 8;
            }

            // 低于下限的上限没有意义（PCL 遇到冲突也是以启动为准）
            if (max > 0 && max < min) max = 0;
            return (min, max);
        }

        /// <summary>把要求转成简短文案，用于报错与日志。</summary>
        public static string Describe(McVersion version)
        {
            var (min, max) = For(version);
            return max > 0 ? $"Java {min} ~ {max}" : $"Java {min}+";
        }

        private static bool AtLeast(int major, int minor, int patch, int major2, int minor2, int patch2)
        {
            if (major != major2) return major > major2;
            if (minor != minor2) return minor > minor2;
            return patch >= patch2;
        }

        private static bool AtMost(int major, int minor, int patch, int major2, int minor2, int patch2)
            => AtLeast(major2, minor2, patch2, major, minor, patch);

        private static readonly Regex VersionRegex = new Regex(@"(\d+)\.(\d+)(?:\.(\d+))?");

        /// <summary>取出这个实例的 Minecraft 版本（原版版本号）。</summary>
        private static (int Major, int Minor, int Patch) MinecraftVersion(McVersion version)
        {
            string text = null;

            var libraries = version.Json?["libraries"] as JArray;
            if (libraries != null)
            {
                foreach (var item in libraries.OfType<JObject>())
                {
                    var name = (string)item["name"] ?? "";
                    if (name.StartsWith("net.minecraft:client:", StringComparison.OrdinalIgnoreCase))
                    {
                        text = name.Split(':').Last();
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(text)) text = version.InheritsFrom;
            if (string.IsNullOrEmpty(text))
            {
                // Fabric/Quilt 的 ID 形如 fabric-loader-<加载器>-<MC>，MC 版本在最后
                var id = version.Id ?? "";
                if (id.IndexOf("fabric-loader-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("quilt-loader-", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var dash = id.LastIndexOf('-');
                    if (dash > 0 && Regex.IsMatch(id.Substring(dash + 1), @"^\d+(\.\d+)*$"))
                        text = id.Substring(dash + 1);
                }
                if (string.IsNullOrEmpty(text)) text = id;
            }

            var match = VersionRegex.Match(text ?? "");
            if (!match.Success) return (0, 0, 0);
            var major = int.Parse(match.Groups[1].Value);
            var minor = int.Parse(match.Groups[2].Value);
            var patch = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
            return (major, minor, patch);
        }

        private static string Loader(McVersion version)
        {
            var id = (version.Id ?? "").ToLowerInvariant();
            if (id.Contains("fabric")) return "Fabric";
            if (id.Contains("neoforge")) return "NeoForge";
            if (id.Contains("forge")) return "Forge";
            if (id.Contains("quilt")) return "Quilt";
            if (id.Contains("optifine")) return "OptiFine";
            if (id.Contains("liteloader")) return "LiteLoader";

            var inherit = (version.InheritsFrom ?? "").ToLowerInvariant();
            if (inherit.Contains("fabric")) return "Fabric";
            if (inherit.Contains("neoforge")) return "NeoForge";
            if (inherit.Contains("forge")) return "Forge";
            if (inherit.Contains("quilt")) return "Quilt";
            if (inherit.Contains("optifine")) return "OptiFine";

            var mainClass = (version.MainClass ?? "").ToLowerInvariant();
            if (mainClass.Contains("fabricmc")) return "Fabric";
            if (mainClass.Contains("neoforged")) return "NeoForge";
            if (mainClass.Contains("minecraftforge")) return "Forge";
            if (mainClass.Contains("quiltmc")) return "Quilt";

            var libraries = version.Json?["libraries"] as JArray;
            if (libraries != null)
            {
                foreach (var item in libraries.OfType<JObject>())
                {
                    var name = ((string)item["name"] ?? "").ToLowerInvariant();
                    if (name.StartsWith("net.fabricmc:fabric-loader")) return "Fabric";
                    if (name.StartsWith("net.neoforged:neoforge")) return "NeoForge";
                    if (name.StartsWith("net.minecraftforge:forge")) return "Forge";
                    if (name.StartsWith("org.quiltmc:quilt-loader")) return "Quilt";
                }
            }
            return null;
        }
    }
}
