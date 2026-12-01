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

        /// <summary>把远程图片缓存到本地，返回本地路径（失败返回 null）。</summary>
        public static string GetImageFile(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            try
            {
                var dir = Dir + "img\\";
                Directory.CreateDirectory(dir);
                var file = dir + KeyToFile(url).Replace(Dir, "").Replace("\\", "") + ".png";
                if (File.Exists(file) && new FileInfo(file).Length > 0) return file;
                using (var client = new System.Net.WebClient())
                {
                    client.Headers.Add("User-Agent", "YCL/0.1");
                    client.DownloadFile(url, file);
                }
                return File.Exists(file) ? file : null;
            }
            catch
            {
                return null;
            }
        }
    }
}
