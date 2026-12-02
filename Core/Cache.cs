using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace YCL.Core
{
    /// <summary>简单的磁盘 + 内存缓存，避免每次操作都联网。</summary>
    public static class Cache
    {
        private static readonly string Dir = Paths.Data + "cache\\";
        private static readonly Dictionary<string, (DateTime Time, string Text)> Memory = new Dictionary<string, (DateTime, string)>();
        private static readonly object Lock = new object();

        private static string KeyToFile(string key)
        {
            using (var sha = SHA1.Create())
            {
                var hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "").ToLowerInvariant();
                return Dir + hash;
            }
        }

        /// <summary>取缓存文本；未命中或过期返回 null。</summary>
        public static string GetText(string key, TimeSpan ttl)
        {
            lock (Lock)
            {
                if (Memory.TryGetValue(key, out var mem) && DateTime.UtcNow - mem.Time < ttl)
                    return mem.Text;
            }
            try
            {
                var file = KeyToFile(key);
                if (!File.Exists(file)) return null;
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > ttl) return null;
                var text = File.ReadAllText(file, Encoding.UTF8);
                lock (Lock) Memory[key] = (DateTime.UtcNow, text);
                return text;
            }
            catch
            {
                return null;
            }
        }

        public static void PutText(string key, string text)
        {
            if (text == null) return;
            lock (Lock) Memory[key] = (DateTime.UtcNow, text);
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(KeyToFile(key), text, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Log.Warn("写缓存失败：" + ex.Message);
            }
        }

        /// <summary>删掉一条文本缓存（内存 + 磁盘），用于换皮肤后强制重新查询。</summary>
        public static void Remove(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (Lock) Memory.Remove(key);
            try
            {
                var file = KeyToFile(key);
                if (File.Exists(file)) File.Delete(file);
            }
            catch { }
        }

        /// <summary>删掉一张图片的缓存文件（换皮肤后旧图不该再命中）。</summary>
        public static void RemoveImage(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            try
            {
                var file = Dir + "img\\" + Path.GetFileName(KeyToFile(url)) + ".png";
                if (File.Exists(file)) File.Delete(file);
            }
            catch { }
        }

        /// <summary>
        /// 把远程图片缓存到本地，返回本地路径（失败时返回已有的过期文件，没有则 null）。
        /// 默认 7 天有效（文档 §4.8），过期后重新下载；写入用临时文件再改名，避免半个文件。
        /// 注意：文件名固定 .png，实际格式可能是 WebP 等，读取时请用 MyBitmap 按内容嗅探。
        /// </summary>
        /// <summary>只查本地缓存，不联网（用于列表图标同步显示）。</summary>
        public static string GetCachedImagePath(string url, TimeSpan? ttl = null)
        {
            if (string.IsNullOrEmpty(url)) return null;
            try
            {
                var file = Dir + "img\\" + Path.GetFileName(KeyToFile(url)) + ".png";
                if (!File.Exists(file) || new FileInfo(file).Length == 0) return null;
                var life = ttl ?? TimeSpan.FromDays(7);
                return DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < life ? file : null;
            }
            catch
            {
                return null;
            }
        }

        public static string GetImageFile(string url, TimeSpan? ttl = null)
        {
            if (string.IsNullOrEmpty(url)) return null;
            var file = "";
            try
            {
                var dir = Dir + "img\\";
                Directory.CreateDirectory(dir);
                file = dir + Path.GetFileName(KeyToFile(url)) + ".png";
                var life = ttl ?? TimeSpan.FromDays(7);

                if (File.Exists(file) && new FileInfo(file).Length > 0)
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < life) return file;
                }

                var temp = file + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                try
                {
                    using (var client = new System.Net.WebClient())
                    {
                        client.Headers.Add("User-Agent", "YCL/0.1");
                        client.DownloadFile(url, temp);
                    }
                    if (File.Exists(temp) && new FileInfo(temp).Length > 0)
                    {
                        if (File.Exists(file)) File.Delete(file);
                        File.Move(temp, file);
                        return file;
                    }
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }

                return File.Exists(file) && new FileInfo(file).Length > 0 ? file : null;
            }
            catch (Exception ex)
            {
                Log.Warn("下载图片缓存失败：" + url + " → " + ex.Message);
                try
                {
                    return !string.IsNullOrEmpty(file) && File.Exists(file) && new FileInfo(file).Length > 0 ? file : null;
                }
                catch
                {
                    return null;
                }
            }
        }
    }
}
