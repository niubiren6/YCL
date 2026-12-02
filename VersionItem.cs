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
            var extracted = IconService.GetIconPath(id);
            if (!string.IsNullOrEmpty(extracted)) return LoadFile(extracted);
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
