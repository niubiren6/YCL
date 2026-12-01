using System;
using System.IO;
using System.Windows.Media.Imaging;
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
        /// <summary>没有图标时显示的首字母。</summary>
        public string Initial => string.IsNullOrEmpty(Id) ? "?" : Id.Substring(0, 1).ToUpperInvariant();
        public McVersion Version { get; set; }

        public static VersionItem FromVersion(McVersion v, bool installed)
        {
            var badge = LoaderOf(v.Id);
            if (installed && badge == null) badge = "已安装";
            return new VersionItem
            {
                Id = v.Id,
                Type = string.IsNullOrEmpty(v.Type) ? "release" : v.Type,
                Badge = badge,
                Version = v,
                Icon = LoadIcon(v.Id)
            };
        }

        public static VersionItem FromRemote(VersionEntry e)
        {
            return new VersionItem
            {
                Id = e.Id,
                Type = e.Type,
                Badge = LoaderOf(e.Id),
                Icon = LoadIcon(e.Id)
            };
        }

        private static string LoaderOf(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (id.IndexOf("fabric", StringComparison.OrdinalIgnoreCase) >= 0) return "Fabric";
            if (id.IndexOf("neoforge", StringComparison.OrdinalIgnoreCase) >= 0) return "NeoForge";
            if (id.IndexOf("forge", StringComparison.OrdinalIgnoreCase) >= 0) return "Forge";
            if (id.IndexOf("quilt", StringComparison.OrdinalIgnoreCase) >= 0) return "Quilt";
            if (id.IndexOf("optifine", StringComparison.OrdinalIgnoreCase) >= 0) return "OptiFine";
            return null;
        }

        private static BitmapImage LoadIcon(string id)
        {
            try
            {
                var path = IconService.GetIconPath(id);
                if (path == null || !File.Exists(path)) return null;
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
