using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace YCL.Core
{
    /// <summary>
    /// 标记替换（文档 §3.4 ArgumentReplace）。
    ///
    /// 支持：{pcl_version} {identify} {path} {path_temp} {pcl_md5} {pcl_sha1}
    ///       {date} {time} {java} {minecraft} {version} {forge} {fabric} {neoforge}
    ///       {quilt} {liteloader} {optifine} {user} {uuid} {login} {setup:键}
    ///       {varible:键:默认}（兼容 {variable:...}）
    ///
    /// 帮助正文、自定义主页、事件参数都走这里，保证各处行为一致。
    /// </summary>
    public static class Placeholders
    {
        /// <summary>程序版本号；帮助与自定义主页里的 {pcl_version} 用它。</summary>
        public static string Version => "0.1.0";

        private static string _identify;
        private static string _md5;
        private static string _sha1;

        public static string Replace(string text, bool xmlEscape = false)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            var s = Config.Current;
            var now = DateTime.Now;

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["pcl_version"] = Version,
                ["version_code"] = Version,
                ["identify"] = Identify,
                ["path"] = Paths.Base.TrimEnd('\\'),
                ["path_temp"] = Path.GetTempPath().TrimEnd('\\'),
                ["pcl_md5"] = ExeMd5,
                ["pcl_sha1"] = ExeSha1,
                ["date"] = now.ToString("yyyy-MM-dd"),
                ["time"] = now.ToString("HH:mm:ss"),
                ["java"] = ResolveJava(),
                ["minecraft"] = Paths.McDir.TrimEnd('\\'),
                ["version"] = s.LastVersion ?? "",
                ["user"] = Environment.UserName,
                ["login"] = s.Accounts?.FirstOrDefault()?.Name ?? "Steve",
                ["uuid"] = s.Accounts?.FirstOrDefault()?.Uuid ?? "",
                ["hint"] = "",
                ["cave"] = ""
            };

            // 加载器标记：当前版本名里带什么就给什么，省得用户自己判断
            var version = (s.LastVersion ?? "").ToLowerInvariant();
            foreach (var loader in new[] { "forge", "fabric", "neoforge", "quilt", "liteloader", "optifine" })
                map[loader] = version.Contains(loader) ? "true" : "";

            foreach (var pair in map)
                text = text.Replace("{" + pair.Key + "}", pair.Value ?? "");

            text = ReplaceSetup(text, s);
            text = ReplaceVariables(text, s);
            return xmlEscape ? Escape(text) : text;
        }

        private static string ReplaceSetup(string text, Settings s)
        {
            const string prefix = "{setup:";
            var index = text.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            while (index >= 0)
            {
                var end = text.IndexOf('}', index);
                if (end < 0) break;
                var key = text.Substring(index + prefix.Length, end - index - prefix.Length).Trim();
                var value = ReadSetting(s, key);
                text = text.Substring(0, index) + value + text.Substring(end + 1);
                index = text.IndexOf(prefix, index + value.Length + 1, StringComparison.OrdinalIgnoreCase);
            }
            return text;
        }

        /// <summary>按属性名读设置，找不到返回空串。</summary>
        public static string ReadSetting(Settings s, string key)
        {
            if (s == null || string.IsNullOrWhiteSpace(key)) return "";
            try
            {
                var prop = typeof(Settings).GetProperty(key,
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop == null) return "";
                var value = prop.GetValue(s, null);
                if (value == null) return "";
                if (value is bool b) return b ? "True" : "False";
                if (value is double d) return d.ToString("0.###", CultureInfo.InvariantCulture);
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            }
            catch { return ""; }
        }

        private static string ReplaceVariables(string text, Settings s)
        {
            foreach (var prefix in new[] { "{varible:", "{variable:" })
            {
                var index = text.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
                while (index >= 0)
                {
                    var end = text.IndexOf('}', index);
                    if (end < 0) break;
                    var body = text.Substring(index + prefix.Length, end - index - prefix.Length);
                    var parts = body.Split(new[] { ':' }, 2);
                    var key = parts[0].Trim();
                    var fallback = parts.Length > 1 ? parts[1] : "";
                    var value = fallback;
                    if (s.CustomVariables != null && s.CustomVariables.TryGetValue(key, out var stored))
                        value = stored ?? "";
                    text = text.Substring(0, index) + value + text.Substring(end + 1);
                    index = text.IndexOf(prefix, index + value.Length + 1, StringComparison.OrdinalIgnoreCase);
                }
            }
            return text;
        }

        public static string Escape(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                .Replace("\"", "&quot;").Replace("'", "&apos;");
        }

        private static string ResolveJava()
        {
            var java = Config.Current.JavaPath;
            return string.IsNullOrWhiteSpace(java) ? "" : java;
        }

        /// <summary>程序识别码：机器名 + 用户名 + 安装路径的稳定哈希。</summary>
        public static string Identify
        {
            get
            {
                if (_identify != null) return _identify;
                try
                {
                    var raw = Environment.MachineName + "|" + Environment.UserName + "|" + Paths.Base.ToLowerInvariant();
                    using (var md5 = MD5.Create())
                    {
                        var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(raw));
                        var hex = BitConverter.ToString(hash).Replace("-", "").ToUpperInvariant();
                        _identify = string.Join("-", Enumerable.Range(0, 4).Select(i => hex.Substring(i * 4, 4)));
                    }
                }
                catch { _identify = "0000-0000-0000-0000"; }
                return _identify;
            }
        }

        public static string ExeMd5 => _md5 ?? (_md5 = HashFile(false));
        public static string ExeSha1 => _sha1 ?? (_sha1 = HashFile(true));

        private static string HashFile(bool sha1)
        {
            try
            {
                var path = Assembly.GetEntryAssembly()?.Location;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
                using (var stream = File.OpenRead(path))
                using (HashAlgorithm algo = sha1 ? (HashAlgorithm)SHA1.Create() : MD5.Create())
                    return BitConverter.ToString(algo.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            }
            catch { return ""; }
        }

        // ---------- 短路径 ----------

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetShortPathName(string longPath, StringBuilder shortPath, int buffer);

        /// <summary>转 8.3 短路径；失败时原样返回。含空格的路径交给命令行时很有用。</summary>
        public static string ToShortPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path ?? "";
            try
            {
                var buffer = new StringBuilder(1024);
                var length = GetShortPathName(path, buffer, buffer.Capacity);
                return length > 0 ? buffer.ToString(0, length) : path;
            }
            catch { return path; }
        }
    }
}
