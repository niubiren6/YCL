using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Windows.Media.Imaging;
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

        /// <summary>类型的中文显示（release → 正式版），避免列表里出现英文枚举。</summary>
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

        /// <summary>列表副标题：正式版 1.21.7, Fabric 0.16.14（PCL 版本选择同款）。</summary>
        public string Subtitle
        {
            get
            {
                var mc = Version?.InheritsFrom;
                if (string.IsNullOrEmpty(mc)) mc = MinecraftVersionOf(Id);
                var text = TypeText + (string.IsNullOrEmpty(mc) ? "" : " " + mc);
                var loader = LoaderOf(Id);
                if (!string.IsNullOrEmpty(loader))
                {
                    var loaderVersion = LoaderVersionOf(Id, loader);
                    text += ", " + loader + (string.IsNullOrEmpty(loaderVersion) ? "" : " " + loaderVersion);
                }
                return text;
            }
        }

        private static readonly System.Text.RegularExpressions.Regex McVersionRegex =
            new System.Text.RegularExpressions.Regex(@"(?:^|-)(\d+\.\d+(?:\.\d+)?)(?:-|$)");

        private static string MinecraftVersionOf(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            // Fabric 的 id 是 fabric-loader-<加载器版本>-<MC 版本>，MC 版本在最后
            if (id.IndexOf("fabric-loader-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("quilt-loader-", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var dash = id.LastIndexOf('-');
                if (dash > 0)
                {
                    var tail = id.Substring(dash + 1);
                    if (System.Text.RegularExpressions.Regex.IsMatch(tail, @"^\d+(\.\d+)*$")) return tail;
                }
            }
            var match = McVersionRegex.Match(id);
            return match.Success ? match.Groups[1].Value : "";
        }

        private static string LoaderVersionOf(string id, string loader)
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
                    // 形如 fabric-loader-<loader>-<mc>：末尾是纯版本号就当 MC 版本去掉
                    var dash = rest.LastIndexOf('-');
                    if (dash > 0)
                    {
                        var tail = rest.Substring(dash + 1);
                        if (System.Text.RegularExpressions.Regex.IsMatch(tail, @"^\d+(\.\d+)*$"))
                            rest = rest.Substring(0, dash);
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

        public static VersionItem FromVersion(McVersion v, bool installed)
        {
            var loader = LoaderOf(v.Id);
            var badge = loader;
            if (installed && badge == null) badge = "已安装";
            return new VersionItem
            {
                Id = v.Id,
                Type = string.IsNullOrEmpty(v.Type) ? "release" : v.Type,
                Badge = badge,
                Version = v,
                IsFavorite = Config.Current.FavoriteVersions != null && Config.Current.FavoriteVersions.Contains(v.Id),
                Icon = ResolveIcon(v.Id, loader, v.Type)
            };
        }

        public static VersionItem FromRemote(VersionEntry e)
        {
            return new VersionItem
            {
                Id = e.Id,
                Type = e.Type,
                Badge = LoaderOf(e.Id),
                Icon = ResolveIcon(e.Id, LoaderOf(e.Id), e.Type)
            };
        }

        private static string LoaderOf(string id)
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

        /// <summary>优先用从游戏资源里提取的真实图标，其次加载器图标，最后按版本类型选方块图。</summary>
        private static BitmapImage ResolveIcon(string id, string loader, string type)
        {
            // 1. 整合包自带图标：按 URL 走共享缓存（cache\img），不再给每个实例存一份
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
                    // 还没缓存过：后台补下载，下次刷新列表就能显示
                    var url = iconUrl;
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try { Cache.GetImageFile(url); } catch { }
                    });
                }
            }

            // 2. 加载器图标：Fabric → Fabric 图标，Forge → 铁砧，依此类推
            if (!string.IsNullOrEmpty(loader))
            {
                var loaderIcon = Core.Assets.Load("Blocks\\" + LoaderBlockFile(loader));
                if (loaderIcon != null) return loaderIcon;
            }

            // 3. 原版：从资源索引 / jar 提取真实图标
            var extracted = IconService.GetIconPath(id);
            if (!string.IsNullOrEmpty(extracted)) return LoadFile(extracted);

            // 4. 兜底
            return Core.Assets.Load("Blocks\\" + TypeBlockFile(type));
        }

        private static string LoaderBlockFile(string loader)
        {
            switch (loader)
            {
                case "Fabric": return "Fabric.png";
                case "OptiFabric": return "OptiFabric.png";
                case "Forge": return "Anvil.png";
                case "NeoForge": return "NeoForge.png";
                case "Quilt": return "Egg.png";
                default: return "GoldBlock.png";
            }
        }

        private static string TypeBlockFile(string type)
        {
            if (string.Equals(type, "snapshot", StringComparison.OrdinalIgnoreCase)) return "CommandBlock.png";
            if (type != null && type.StartsWith("old", StringComparison.OrdinalIgnoreCase)) return "CobbleStone.png";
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
