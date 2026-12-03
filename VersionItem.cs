using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using Newtonsoft.Json.Linq;
using YCL.Core;
using YCL.Minecraft;

namespace YCL.UI
{
    /// <summary>版本列表的显示项（卡片用）。</summary>
    public class VersionItem
    {
        public string Id { get; set; }
        public string Type { get; set; }

        /// <summary>右侧的小标签，如 "Fabric" / "Forge" / "已安装"。</summary>
        public string Badge { get; set; }

        public BitmapImage Icon { get; set; }
        public McVersion Version { get; set; }

        /// <summary>是否收藏（收藏的版本在标题前加 ★）。</summary>
        public bool IsFavorite { get; set; }

        /// <summary>列表显示的标题：收藏版本带星标。</summary>
        public string Title => (IsFavorite ? "★ " : "") + Id;

        /// <summary>类型的中文显示（release → 正式版）。</summary>
        public string TypeText
        {
            get
            {
                if (string.IsNullOrEmpty(Type)) return "";
                if (string.Equals(Type, "release", StringComparison.OrdinalIgnoreCase)) return "正式版";
                if (string.Equals(Type, "snapshot", StringComparison.OrdinalIgnoreCase)) return "快照";
                if (Type.StartsWith("old", StringComparison.OrdinalIgnoreCase)) return "旧版本";
                return Type;
            }
        }

        /// <summary>列表副标题：正式版 1.21.7, Fabric 0.16.14（PCL 同款）。</summary>
        public string Subtitle
        {
            get
            {
                var loader = LoaderOf(Id, Version);
                var mc = MinecraftVersionOf(Id, Version);
                var loaderVersion = string.IsNullOrEmpty(loader) ? "" : LoaderVersionOf(Id, loader, Version);

                // Forge 的版本号形如 1.16.5-36.2.39，前面就是 MC 版本
                if (string.IsNullOrEmpty(mc) && loader == "Forge" && !string.IsNullOrEmpty(loaderVersion))
                {
                    var dash = loaderVersion.IndexOf('-');
                    if (dash > 0 && Regex.IsMatch(loaderVersion.Substring(0, dash), @"^\d+\.\d+"))
                        mc = loaderVersion.Substring(0, dash);
                }

                var text = TypeText + (string.IsNullOrEmpty(mc) ? "" : " " + mc);
                if (!string.IsNullOrEmpty(loader))
                    text += (string.IsNullOrEmpty(mc) ? " " : ", ") + loader + (string.IsNullOrEmpty(loaderVersion) ? "" : " " + loaderVersion);
                return text;
            }
        }

        public static VersionItem FromVersion(McVersion version, bool installed)
        {
            var loader = LoaderOf(version.Id, version);
            var badge = loader;
            if (installed && string.IsNullOrEmpty(badge)) badge = "已安装";
            return new VersionItem
            {
                Id = version.Id,
                Type = string.IsNullOrEmpty(version.Type) ? "release" : version.Type,
                Badge = badge,
                Version = version,
                IsFavorite = Config.Current.FavoriteVersions != null && Config.Current.FavoriteVersions.Contains(version.Id),
                Icon = ResolveIcon(version.Id, loader, version.Type)
            };
        }

        public static VersionItem FromRemote(VersionEntry entry)
        {
            var loader = LoaderOf(entry.Id);
            return new VersionItem
            {
                Id = entry.Id,
                Type = entry.Type,
                Badge = loader,
                Icon = ResolveIcon(entry.Id, loader, entry.Type)
            };
        }

        // ---------- 加载器识别 ----------

        /// <summary>
        /// 先按版本 ID 猜；猜不出来再看版本 JSON（mainClass / libraries / inheritsFrom）。
        /// 整合包实例的 ID 往往是中文名，只看 ID 会误判成原版。
        /// </summary>
        private static string LoaderOf(string id, McVersion version = null)
        {
            var byId = LoaderOfId(id);
            if (!string.IsNullOrEmpty(byId)) return byId;
            if (version == null) return null;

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
                    if (name.StartsWith("org.quiltmc:quilt-loader")) return "Quilt";
                    if (name.StartsWith("net.minecraftforge:forge")) return "Forge";
                }
            }
            return null;
        }

        private static string LoaderOfId(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (id.IndexOf("optifabric", StringComparison.OrdinalIgnoreCase) >= 0) return "OptiFabric";
            if (id.IndexOf("fabric", StringComparison.OrdinalIgnoreCase) >= 0) return "Fabric";
            if (id.IndexOf("neoforge", StringComparison.OrdinalIgnoreCase) >= 0) return "NeoForge";
            if (id.IndexOf("forge", StringComparison.OrdinalIgnoreCase) >= 0) return "Forge";
            if (id.IndexOf("quilt", StringComparison.OrdinalIgnoreCase) >= 0) return "Quilt";
            if (id.IndexOf("optifine", StringComparison.OrdinalIgnoreCase) >= 0) return "OptiFine";
            return null;
        }

        // ---------- 版本号解析 ----------

        private static readonly Regex McVersionRegex = new Regex(@"(?:^|-)(\d+\.\d+(?:\.\d+)?)(?:-|$)");

        private static string MinecraftVersionOf(string id, McVersion version = null)
        {
            if (!string.IsNullOrEmpty(version?.InheritsFrom)) return version.InheritsFrom;

            // 从 libraries 的 net.minecraft:client:<mc> 推断
            var libraries = version?.Json?["libraries"] as JArray;
            if (libraries != null)
            {
                foreach (var item in libraries.OfType<JObject>())
                {
                    var name = (string)item["name"] ?? "";
                    if (name.StartsWith("net.minecraft:client:", StringComparison.OrdinalIgnoreCase))
                        return name.Split(':').Last();
                }
            }

            if (string.IsNullOrEmpty(id)) return "";
            if (id.IndexOf("fabric-loader-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("quilt-loader-", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var dash = id.LastIndexOf('-');
                if (dash > 0)
                {
                    var tail = id.Substring(dash + 1);
                    if (Regex.IsMatch(tail, @"^\d+(\.\d+)*$")) return tail;
                }
            }
            var match = McVersionRegex.Match(id);
            return match.Success ? match.Groups[1].Value : "";
        }

        private static string LoaderVersionOf(string id, string loader, McVersion version = null)
        {
            var fromId = LoaderVersionFromId(id, loader);
            if (!string.IsNullOrEmpty(fromId)) return fromId;

            // 从 libraries 里读加载器版本（中文命名的整合包只能靠这个）
            var libraries = version?.Json?["libraries"] as JArray;
            if (libraries != null)
            {
                foreach (var item in libraries.OfType<JObject>())
                {
                    var name = (string)item["name"] ?? "";
                    var lower = name.ToLowerInvariant();
                    string versionPart = null;
                    if (loader == "Fabric" && lower.StartsWith("net.fabricmc:fabric-loader:"))
                        versionPart = name.Split(':').Last();
                    else if (loader == "Quilt" && lower.StartsWith("org.quiltmc:quilt-loader:"))
                        versionPart = name.Split(':').Last();
                    else if (loader == "NeoForge" && lower.StartsWith("net.neoforged:neoforge:"))
                        versionPart = name.Split(':').Last();
                    else if (loader == "Forge" && lower.StartsWith("net.minecraftforge:forge:"))
                        versionPart = name.Split(':').Last();
                    if (!string.IsNullOrEmpty(versionPart)) return versionPart;
                }
            }
            return "";
        }

        private static string LoaderVersionFromId(string id, string loader)
        {
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(loader)) return "";
            var lower = id.ToLowerInvariant();
            switch (loader)
            {
                case "Fabric":
                {
                    const string prefix = "fabric-loader-";
                    var index = lower.IndexOf(prefix, StringComparison.Ordinal);
                    if (index < 0) return "";
                    var rest = id.Substring(index + prefix.Length);
                    var dash = rest.LastIndexOf('-');
                    if (dash > 0)
                    {
                        var tail = rest.Substring(dash + 1);
                        if (Regex.IsMatch(tail, @"^\d+(\.\d+)*$")) rest = rest.Substring(0, dash);
                    }
                    return rest;
                }
                case "Forge":
                {
                    var index = lower.IndexOf("forge-", StringComparison.Ordinal);
                    return index < 0 ? "" : id.Substring(index + "forge-".Length);
                }
                case "NeoForge":
                {
                    var index = lower.IndexOf("neoforge-", StringComparison.Ordinal);
                    return index < 0 ? "" : id.Substring(index + "neoforge-".Length);
                }
                case "OptiFine":
                {
                    var index = lower.IndexOf("optifine_", StringComparison.Ordinal);
                    return index < 0 ? "" : id.Substring(index + "optifine_".Length);
                }
                case "Quilt":
                {
                    var index = lower.IndexOf("quilt-loader-", StringComparison.Ordinal);
                    return index < 0 ? "" : id.Substring(index + "quilt-loader-".Length);
                }
                default:
                    return "";
            }
        }

        // ---------- 图标 ----------

        /// <summary>
        /// 1. 整合包自带图标（按 URL 共享缓存，不复制到每个实例）
        /// 2. 加载器图标（Fabric / Forge / NeoForge / OptiFine / Quilt）
        /// 3. 原版用 PCL 同款方块图（草方块 / 命令方块 / 圆石）
        /// </summary>
        private static BitmapImage ResolveIcon(string id, string loader, string type)
        {
            if (!string.IsNullOrEmpty(id) && Config.Current.InstanceIcon != null &&
                Config.Current.InstanceIcon.TryGetValue(id, out var iconUrl) && !string.IsNullOrEmpty(iconUrl))
            {
                var cached = Cache.GetCachedImagePath(iconUrl);
                if (!string.IsNullOrEmpty(cached))
                {
                    var custom = LoadFile(cached);
                    if (custom != null) return custom;
                }
                else
                {
                    var url = iconUrl;
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try { Cache.GetImageFile(url); } catch { }
                    });
                }
            }

            if (!string.IsNullOrEmpty(loader))
            {
                var loaderIcon = Core.Assets.Load("Blocks\\" + LoaderBlockFile(loader));
                if (loaderIcon != null) return loaderIcon;
            }

            return Core.Assets.Load("Blocks\\" + TypeBlockFile(type));
        }

        private static string LoaderBlockFile(string loader)
        {
            switch (loader)
            {
                // 与 PCL ModMinecraft.vb 的 State → Blocks 映射保持一致
                case "Fabric": return "Fabric.png";
                case "OptiFabric": return "OptiFabric.png";
                case "Forge": return "Anvil.png";
                case "NeoForge": return "NeoForge.png";
                case "OptiFine": return "GrassPath.png";
                case "Quilt": return "Egg.png";
                case "LiteLoader": return "Egg.png";
                default: return "RedstoneBlock.png";
            }
        }

        private static string TypeBlockFile(string type)
        {
            if (string.Equals(type, "snapshot", StringComparison.OrdinalIgnoreCase)) return "CommandBlock.png";
            if (type != null && type.StartsWith("old", StringComparison.OrdinalIgnoreCase)) return "CobbleStone.png";
            if (string.Equals(type, "fool", StringComparison.OrdinalIgnoreCase)) return "GoldBlock.png";
            return "Grass.png";
        }

        private static BitmapImage LoadFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }
    }
}
