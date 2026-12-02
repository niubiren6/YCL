using System;
using System.IO;
using System.IO.Compression;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>版本图标：优先从资源索引的 icons/icon_32x32.png 取，其次从客户端 jar 里找，结果缓存到 YCL\icons。</summary>
    public static class IconService
    {
        private static readonly string CacheDir = Paths.Data + "icons\\";
        private static readonly string[] JarEntries =
        {
            "assets/minecraft/icons/icon_32x32.png",
            "assets/minecraft/icons/icon_16x16.png",
            "icon_32x32.png",
            "icon.png"
        };

        /// <summary>
        /// 清理旧版本留下的重复图标：带加载器的实例直接用加载器图标，
        /// 不再从父版本复制一份 vanilla 图标到 YCL\icons。
        /// </summary>
        public static void CleanupLoaderIcons()
        {
            try
            {
                if (!Directory.Exists(CacheDir)) return;
                foreach (var file in Directory.GetFiles(CacheDir, "*.png"))
                {
                    var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                    if (name.Contains("fabric") || name.Contains("forge") || name.Contains("quilt") || name.Contains("optifine"))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("清理重复图标失败：" + ex.Message);
            }
        }

        public static string GetIconPath(string versionId)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                var cached = CacheDir + Sanitize(versionId) + ".png";
                if (File.Exists(cached)) return cached;

                if (TryFromAssets(versionId, cached)) return cached;
                if (TryFromJar(versionId, cached)) return cached;
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn("提取图标失败：" + versionId + " → " + ex.Message);
                return null;
            }
        }

        private static bool TryFromAssets(string versionId, string target)
        {
            var indexId = FindAssetIndex(versionId, 0);
            if (string.IsNullOrEmpty(indexId)) return false;
            var indexPath = Paths.AssetIndexes + indexId + ".json";
            if (!File.Exists(indexPath)) return false;

            var index = JObject.Parse(File.ReadAllText(indexPath));
            var icon = index["objects"]?["icons/icon_32x32.png"] ?? index["objects"]?["icons/icon_16x16.png"];
            var hash = (string)icon?["hash"];
            if (string.IsNullOrEmpty(hash) || hash.Length < 2) return false;

            var obj = Paths.AssetObjects + hash.Substring(0, 2) + "\\" + hash;
            if (!File.Exists(obj)) return false;
            File.Copy(obj, target, true);
            return true;
        }

        private static string FindAssetIndex(string versionId, int depth)
        {
            if (depth > 5) return null;
            var jsonPath = Paths.Versions + versionId + "\\" + versionId + ".json";
            if (!File.Exists(jsonPath)) return null;
            try
            {
                var json = JObject.Parse(File.ReadAllText(jsonPath));
                var index = (string)json["assetIndex"]?["id"] ?? (string)json["assets"];
                if (!string.IsNullOrEmpty(index)) return index;
                var parent = (string)json["inheritsFrom"];
                return string.IsNullOrEmpty(parent) ? null : FindAssetIndex(parent, depth + 1);
            }
            catch
            {
                return null;
            }
        }

        private static bool TryFromJar(string versionId, string target)
        {
            var jar = FindJar(versionId, 0);
            if (jar == null) return false;
            using (var zip = ZipFile.OpenRead(jar))
            {
                foreach (var name in JarEntries)
                {
                    var entry = zip.GetEntry(name);
                    if (entry == null) continue;
                    entry.ExtractToFile(target, true);
                    return true;
                }
            }
            return false;
        }

        private static string FindJar(string versionId, int depth)
        {
            if (depth > 5) return null;
            var jar = Paths.Versions + versionId + "\\" + versionId + ".jar";
            if (File.Exists(jar)) return jar;

            var jsonPath = Paths.Versions + versionId + "\\" + versionId + ".json";
            if (!File.Exists(jsonPath)) return null;
            try
            {
                var json = JObject.Parse(File.ReadAllText(jsonPath));
                var parent = (string)json["inheritsFrom"];
                return string.IsNullOrEmpty(parent) ? null : FindJar(parent, depth + 1);
            }
            catch
            {
                return null;
            }
        }

        private static string Sanitize(string id)
        {
            foreach (var c in Path.GetInvalidFileNameChars()) id = id.Replace(c, '_');
            return id;
        }
    }
}
