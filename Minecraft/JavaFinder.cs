using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using YCL.Core;

namespace YCL.Minecraft
{
    public class JavaInfo
    {
        public string Path { get; set; }
        public string Version { get; set; } = "";
        public int Major { get; set; }
        public bool Is64 { get; set; }
        public string ArchText => Is64 ? "64 位" : "32 位";
        public override string ToString() => $"{Path} (Java {Version}{(Is64 ? "" : ", 32 位")})";
    }

    /// <summary>查找本机可用的 Java。</summary>
    public static class JavaFinder
    {
        private static List<JavaInfo> _cache;

        /// <summary>返回所有探测到的 Java（已排序：版本高、64 位优先）。</summary>
        public static List<JavaInfo> Scan(bool force = false)
        {
            if (_cache != null && !force) return _cache;
            var found = new List<JavaInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAdd(string exe)
            {
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return;
                var full = System.IO.Path.GetFullPath(exe);
                if (!seen.Add(full)) return;
                var info = Probe(full);
                if (info != null) found.Add(info);
            }

            // 1. 设置里手动指定的
            TryAdd(Config.Current.JavaPath);

            // 2. JAVA_HOME
            var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
            if (!string.IsNullOrEmpty(javaHome)) TryAdd(System.IO.Path.Combine(javaHome, "bin", "java.exe"));

            // 3. PATH
            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathVar.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                TryAdd(System.IO.Path.Combine(dir.Trim('"'), "java.exe"));
            }

            // 4. Mojang 官方运行时（.minecraft\runtime，官方启动器下载的 Java）
            try
            {
                var runtimeRoot = System.IO.Path.Combine(Paths.McDir, "runtime");
                if (Directory.Exists(runtimeRoot))
                    foreach (var exe in Directory.GetFiles(runtimeRoot, "java.exe", SearchOption.AllDirectories).Take(10))
                        TryAdd(exe);
            }
            catch { }

            // 5. 常见安装目录（浅层扫描）
            var roots = new[]
            {
                @"C:\Program Files\Java", @"C:\Program Files (x86)\Java",
                @"C:\Program Files\Eclipse Adoptium", @"C:\Program Files\Microsoft",
                @"C:\Program Files\Zulu", @"C:\Program Files\BellSoft", @"C:\Program Files\Amazon Corretto",
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + @"\Programs\Eclipse Adoptium"
            };
            foreach (var root in roots)
            {
                try
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (var exe in Directory.GetFiles(root, "java.exe", SearchOption.AllDirectories).Take(20))
                        TryAdd(exe);
                }
                catch { }
            }

            _cache = found
                .OrderByDescending(j => j.Major)
                .ThenByDescending(j => j.Is64)
                .ToList();
            Log.Info("探测到 Java：" + (_cache.Count == 0 ? "无" : string.Join("；", _cache.Select(j => j.ToString()))));
            return _cache;
        }

        /// <summary>选一个能用的：设置指定的优先，否则取版本最高的 64 位。</summary>
        public static JavaInfo Best(int minimumMajor = 8, int maximumMajor = 0)
        {
            var list = Scan();
            bool InRange(JavaInfo j) => j.Major >= minimumMajor && (maximumMajor <= 0 || j.Major <= maximumMajor);

            var configured = list.FirstOrDefault(j => string.Equals(j.Path, Config.Current.JavaPath, StringComparison.OrdinalIgnoreCase));
            if (configured != null && InRange(configured)) return configured;

            var candidates = list.Where(InRange).ToList();
            var best = candidates.Where(j => j.Is64).OrderByDescending(j => j.Major).FirstOrDefault()
                       ?? candidates.OrderByDescending(j => j.Major).FirstOrDefault();
            if (best != null) return best;

            // 范围内没有可用的，退回只看下限（至少能启动，由游戏自己报错）
            return list.FirstOrDefault(j => j.Major >= minimumMajor && j.Is64)
                   ?? list.FirstOrDefault(j => j.Major >= minimumMajor);
        }

        /// <summary>运行 java -XshowSettings:properties -version 解析版本。</summary>
        public static JavaInfo Probe(string exe)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, "-XshowSettings:properties -version")
                {
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return null;
                    // 用异步读取 + 超时，避免 java 卡住时 ReadToEnd 永久阻塞 UI 线程池
                    var errTask = p.StandardError.ReadToEndAsync();
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(5000))
                    {
                        try { p.Kill(); } catch { }
                        return null;
                    }
                    var text = errTask.GetAwaiter().GetResult() + outTask.GetAwaiter().GetResult();
                    var version = Regex.Match(text, @"java\.version\s*=\s*([^\s]+)")?.Groups[1].Value ?? "";
                    var arch = Regex.Match(text, @"os\.arch\s*=\s*([^\s]+)")?.Groups[1].Value ?? "";
                    if (string.IsNullOrEmpty(version))
                        version = Regex.Match(text, "version \"([^\"]+)\"").Groups[1].Value;
                    if (string.IsNullOrEmpty(version)) return null;

                    var major = ParseMajor(version);
                    return new JavaInfo
                    {
                        Path = exe,
                        Version = version,
                        Major = major,
                        Is64 = arch.IndexOf("64", StringComparison.OrdinalIgnoreCase) >= 0
                    };
                }
            }
            catch
            {
                return null;
            }
        }

        private static int ParseMajor(string version)
        {
            var parts = version.Split('.');
            if (parts.Length > 0 && parts[0] == "1" && parts.Length > 1)
                return int.TryParse(parts[1], out var v8) ? v8 : 0;
            return int.TryParse(parts[0], out var v) ? v : 0;
        }
    }
}
