using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>
    /// Java 版本要求。规则表与求值方式对齐 PCL ModJava.vb:142-272 的 GetJavaRequirement：
    /// 原版版本号 / 发布时间给下限，各加载器（OptiFine / Forge / NeoForge / Fabric / LiteLoader）
    /// 逐条叠加取交集，冲突时保留最后一条并记警告。
    /// 旧的实现用 else-if 只认一个加载器，且把 Forge ≤1.16.5 一刀切压到 Java 8，
    /// 机器上只有 17/21 时会直接崩。
    /// </summary>
    public static class JavaRequirement
    {
        public static (int Min, int Max) For(McVersion version)
        {
            if (version == null) return (8, 0);

            var json = version.Json;
            var vanilla = ParseVanilla(McVersion.VanillaVersionText(json));
            var release = version.ReleaseTime;

            var constraints = new List<(int Min, int Max, string Why)>();

            // ---------- 原版：按版本号 / 发布时间给下限 ----------
            if (vanilla == null || release >= new DateTime(2024, 4, 2) || vanilla >= new Version(20, 0, 5))
            {
                if (vanilla == null || vanilla >= new Version(20, 0, 5))
                    constraints.Add((21, 0, "原版 1.20.5+ / 2024-04-02 之后"));
            }
            if (vanilla == null || vanilla.Major >= 18 || release >= new DateTime(2021, 11, 16))
            {
                if (vanilla == null || vanilla.Major >= 18)
                    constraints.Add((17, 0, "原版 1.18+ / 2021-11-16 之后"));
            }
            if (vanilla == null || vanilla.Major >= 17 || release >= new DateTime(2021, 5, 11))
            {
                if (vanilla == null || vanilla.Major >= 17)
                    constraints.Add((16, 0, "原版 1.17+ / 2021-05-11 之后"));
            }
            if (release.Year >= 2017)
                constraints.Add((8, 0, "2017 年及之后的版本"));
            if (release != DateTime.MinValue && release <= new DateTime(2013, 5, 1) && release.Year >= 2001)
                constraints.Add((0, 8, "2013-05-01 之前的远古版本"));

            // 版本 JSON 自带的 javaVersion（PCL 只信任 >= 22 的声明）
            if (version.JavaVersion >= 22)
                constraints.Add((version.JavaVersion, 0, "版本 JSON 声明 javaVersion=" + version.JavaVersion));

            // ---------- OptiFine ----------
            var optiFine = HasOptiFine(json);
            if (optiFine && vanilla != null)
            {
                if (vanilla < new Version(7, 0, 0))
                    constraints.Add((0, 8, "OptiFine + 1.7 之前"));
                else if (vanilla >= new Version(8, 0, 0) && vanilla < new Version(12, 0, 0))
                    constraints.Add((8, 8, "OptiFine + 1.8~1.11"));
                else if (vanilla.Major == 12)
                    constraints.Add((0, 8, "OptiFine + 1.12"));
            }

            // ---------- Forge ----------
            var forge = ForgeVersion(json);
            if (forge != null)
            {
                if (vanilla != null && vanilla >= new Version(6, 0, 1) && vanilla <= new Version(7, 0, 2))
                    constraints.Add((7, 7, "Forge + 1.6.1~1.7.2"));
                else if (vanilla == null || vanilla.Major <= 12)
                    constraints.Add((0, 8, "Forge + 1.12 及之前"));
                else if (vanilla.Major >= 13 && vanilla.Major <= 14)
                    constraints.Add((8, 10, "Forge + 1.13~1.14"));
                else if (vanilla.Major == 15)
                    constraints.Add((8, 15, "Forge + 1.15"));

                if (forge >= new Version(34, 0, 0) && forge <= new Version(36, 2, 25))
                    constraints.Add((0, 8, "Forge 34.0.0~36.2.25（1.16.3~1.16.5）"));
                else if (forge >= new Version(36, 2, 26) && forge < new Version(37, 0, 0))
                    constraints.Add((0, 23, "Forge 36.2.26+（1.16.5）"));
                else if (forge >= new Version(37, 0, 0) && forge <= new Version(37, 0, 79))
                    constraints.Add((0, 16, "Forge 37.0.x（1.17.1）"));
                else if (forge >= new Version(45, 0, 21) && forge <= new Version(45, 0, 65))
                    constraints.Add((0, 19, "Forge 45.0.21~45.0.65（1.19.4）"));
                else if (forge >= new Version(45, 0, 66) && forge <= new Version(47, 4, 8))
                    constraints.Add((0, 21, "Forge 45.0.66~47.4.8（1.19.4~1.20.1）"));

                if (optiFine && vanilla != null && vanilla.Major == 18)
                    constraints.Add((0, 18, "Forge + OptiFine + 1.18"));
            }

            // ---------- NeoForge ----------
            var neoForge = NeoForgeVersion(json);
            if (neoForge != null && vanilla != null)
            {
                var is1201 = vanilla.Major == 20 && vanilla.Minor == 0 && vanilla.Build == 1;
                var is1202Early = vanilla.Major == 20 && vanilla.Minor == 0 && vanilla.Build == 2
                                  && neoForge < new Version(20, 2, 62);
                if (is1201 || is1202Early)
                    constraints.Add((0, 21, "NeoForge 1.20.1 / 1.20.2 早期"));
            }

            // ---------- Fabric / Quilt（PCL 把 Quilt 归为 Fabric） ----------
            var fabricLoader = FabricLoaderVersion(json);
            if (fabricLoader != null)
            {
                if (vanilla != null && vanilla.Major >= 15 && vanilla.Major <= 16)
                    constraints.Add((8, 0, "Fabric + 1.15~1.16"));
                else if (vanilla != null && vanilla.Major >= 18)
                    constraints.Add((17, 0, "Fabric + 1.18+"));

                // Fabric Loader < 0.17.0 的 Mixin/ASM 与 Java 25 不兼容
                if (fabricLoader < new Version(0, 17, 0))
                    constraints.Add((0, 24, "Fabric Loader " + fabricLoader + " < 0.17.0"));
            }

            // ---------- LiteLoader ----------
            if (HasLiteLoader(json))
                constraints.Add((0, 8, "LiteLoader"));

            return Intersect(constraints, version.Id);
        }

        /// <summary>按 PCL 的方式逐条求交集；冲突时保留最后一条并记警告。</summary>
        private static (int Min, int Max) Intersect(List<(int Min, int Max, string Why)> constraints, string id)
        {
            var min = 0;
            var max = 0;
            foreach (var c in constraints)
            {
                var newMin = Math.Max(min, c.Min);
                var newMax = max == 0 ? c.Max : (c.Max == 0 ? max : Math.Min(max, c.Max));
                if (newMax != 0 && newMin > newMax)
                {
                    Log.Warn($"版本 {id} 的 Java 版本要求冲突（{c.Why}），" +
                             "若启动失败请在版本设置里手动指定 Java");
                    min = c.Min;
                    max = c.Max;
                }
                else
                {
                    min = newMin;
                    max = newMax;
                }
            }
            // YCL 只支持 Java 8 及以上，低于 8 的下限统一抬到 8
            if (min < 8) min = 8;
            return (min, max);
        }

        /// <summary>把要求转成简短文案，用于报错与日志。</summary>
        public static string Describe(McVersion version)
        {
            var (min, max) = For(version);
            return max > 0 ? $"Java {min} ~ {max}" : $"Java {min} 或更高版本";
        }

        /// <summary>
        /// 解析原版版本号。对齐 PCL PCLCS/Minecraft/McVersion.cs 的 NameToVersion：
        /// 1.20.5 规范成 20.0.5，1.18 规范成 18.0.0，26.x 这类新版本号保持原样。
        /// </summary>
        private static Version ParseVanilla(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var m = Regex.Match(text, @"^(\d+)\.(\d+)(?:\.(\d+))?");
            if (!m.Success) return null;
            if (!int.TryParse(m.Groups[1].Value, out var major)) return null;
            if (!int.TryParse(m.Groups[2].Value, out var minor)) return null;
            var patch = m.Groups[3].Success && int.TryParse(m.Groups[3].Value, out var p) ? p : 0;
            if (major == 1) return new Version(minor, 0, patch);
            return new Version(major, minor, patch);
        }

        private static string ArgValue(JObject json, string name)
        {
            if (json == null) return null;
            if (json["arguments"]?["game"] is JArray game)
            {
                for (var i = 0; i < game.Count - 1; i++)
                    if (string.Equals(McVersion.StringToken(game[i]), name, StringComparison.OrdinalIgnoreCase))
                        return McVersion.StringToken(game[i + 1]);
            }
            var legacy = McVersion.StringToken(json["minecraftArguments"]);
            if (!string.IsNullOrEmpty(legacy))
            {
                var m = Regex.Match(legacy, Regex.Escape(name) + @"\s+(\S+)");
                if (m.Success) return m.Groups[1].Value;
            }
            return null;
        }

        private static string LibVersion(JObject json, string prefix)
        {
            if (json?["libraries"] is JArray libs)
            {
                foreach (var item in libs.OfType<JObject>())
                {
                    var name = McVersion.StringToken(item["name"]) ?? "";
                    if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var parts = name.Split(':');
                    if (parts.Length < 3) continue;
                    var version = parts[2];
                    // 形如 1.20.1-47.2.0 的旧式命名，取横线后的加载器版本
                    var dash = version.IndexOf('-');
                    if (dash > 0 && version.IndexOf('.') < dash) version = version.Substring(dash + 1);
                    return version;
                }
            }
            return null;
        }

        private static Version ParseLoose(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var m = Regex.Match(text, @"^(\d+)(?:\.(\d+))?(?:\.(\d+))?");
            if (!m.Success) return null;
            var major = int.Parse(m.Groups[1].Value);
            var minor = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;
            var patch = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
            return new Version(major, minor, patch);
        }

        private static Version ForgeVersion(JObject json)
        {
            var text = ArgValue(json, "--fml.forgeVersion")
                       ?? LibVersion(json, "net.minecraftforge:forge:");
            return ParseLoose(text);
        }

        private static Version NeoForgeVersion(JObject json)
        {
            var text = ArgValue(json, "--fml.neoForgeVersion")
                       ?? LibVersion(json, "net.neoforged:neoforge:");
            return ParseLoose(text);
        }

        private static Version FabricLoaderVersion(JObject json)
        {
            var text = LibVersion(json, "net.fabricmc:fabric-loader:")
                       ?? LibVersion(json, "org.quiltmc:quilt-loader:");
            return ParseLoose(text);
        }

        private static bool HasOptiFine(JObject json)
        {
            if (json == null) return false;
            if (json.ToString().IndexOf("HD_U_", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (json["libraries"] is JArray libs)
            {
                foreach (var item in libs.OfType<JObject>())
                {
                    var name = McVersion.StringToken(item["name"]) ?? "";
                    if (name.StartsWith("optifine:", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        private static bool HasLiteLoader(JObject json)
        {
            return json?["libraries"] is JArray libs &&
                   libs.OfType<JObject>().Any(i =>
                       (McVersion.StringToken(i["name"]) ?? "").StartsWith("com.mumfrey:liteloader", StringComparison.OrdinalIgnoreCase));
        }
    }
}
