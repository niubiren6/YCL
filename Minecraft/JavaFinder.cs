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
        /// <summary>完整四段版本号，能表达 8.0.320 这类 build 级边界。</summary>
        public Version FullVersion { get; set; }
        public bool Is64 { get; set; }
        /// <summary>file.encoding 属性（Java 17- 用它）。</summary>
        public string FileEncodingName { get; set; }
        /// <summary>native.encoding 属性（Java 18+ 用它）。</summary>
        public string NativeEncodingName { get; set; }
        public string ArchText => Is64 ? "64 位" : "32 位";
        public override string ToString() => $"{Path} (Java {Version}{(Is64 ? "" : ", 32 位")})";
    }

    /// <summary>查找本机可用的 Java。</summary>
    public static class JavaFinder
    {
        private static List<JavaInfo> _cache;

        /// <summary>
        /// 返回所有探测到的 Java。排序对齐 PCL PCLCS/Java.cs:116-129：
        /// 主版本号最接近 21 的排最前（不是版本最高的排最前）。
        /// 这样新装的 Java 25 不会挤掉 Java 21，Fabric 老 Loader 才不会炸。
        /// </summary>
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

            void TryAddBin(string root)
            {
                if (string.IsNullOrWhiteSpace(root)) return;
                try { TryAdd(System.IO.Path.Combine(root.TrimEnd('\\', '/'), "bin", "java.exe")); } catch { }
            }

            void ScanTree(string root, string pattern = "java.exe")
            {
                if (string.IsNullOrWhiteSpace(root)) return;
                try
                {
                    if (!Directory.Exists(root)) return;
                    foreach (var exe in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                    {
                        // PCL Java.cs:204-240：排除 Oracle 的 javapath shim、临时目录与 system32
                        if (IsSpecialPath(exe)) continue;
                        TryAdd(exe);
                    }
                }
                catch { /* 目录无权限等，直接跳过 */ }
            }

            // 1. 设置里手动指定的
            TryAdd(Config.Current.JavaPath);

            // 2. 环境变量（PCL 同时读 JDK_HOME 与 JAVA_HOME）
            TryAddBin(Environment.GetEnvironmentVariable("JDK_HOME"));
            TryAddBin(Environment.GetEnvironmentVariable("JAVA_HOME"));

            // 3. Mojang 官方运行时（.minecraft\runtime，官方启动器下载的 Java）
            try
            {
                var runtimeRoot = System.IO.Path.Combine(Paths.McDir, "runtime");
                ScanTree(runtimeRoot);
            }
            catch { }

            // 4. 其他启动器 / 启动器生态的运行时目录（对照 PCL Java.cs:136-168 的候选列表）
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            var candidateFolders = new[]
            {
                appData + @"\.minecraft\runtime",
                appData + @"\.hmcl\java",
                appData + @"\ATLauncher\runtimes\minecraft",
                appData + @"\ModrinthApp\meta\java_versions",
                appData + @"\PrismLauncher\java",
                userProfile + @"\curseforge\minecraft\Install\runtime",
                userProfile + @"\.jdks",
                userProfile + @"\.sdkman\candidates\java",
                localAppData + @"\.ftba\bin\runtime",
                localAppData + @"\Packages\Microsoft.4297127D64EC6_8wekyb3d8bbwe\LocalCache\Local\runtime",
                programFilesX86 + @"\Minecraft Launcher\runtime",
                programFilesX86 + @"\Minecraft\runtime",
                documents + @"\Curse\Minecraft\Install\runtime",
                // 常见 JDK 发行版安装目录
                programFiles + @"\Java",
                programFiles + @"\Eclipse Adoptium",
                programFiles + @"\Amazon Corretto",
                programFiles + @"\Zulu",
                programFiles + @"\BellSoft",
                programFilesX86 + @"\Java",
                localAppData + @"\Programs\Eclipse Adoptium"
            };
            foreach (var folder in candidateFolders) ScanTree(folder);

            // Microsoft\jdk-* 这类带版本号的目录
            try
            {
                var msRoot = programFiles + @"\Microsoft";
                if (Directory.Exists(msRoot))
                    foreach (var dir in Directory.EnumerateDirectories(msRoot, "jdk-*"))
                        TryAddBin(dir);
            }
            catch { }

            _cache = found
                .OrderBy(j => j.Major > 0 ? Math.Abs(j.Major - 21) : int.MaxValue)
                .ThenByDescending(j => j.Is64)
                .ToList();
            Log.Info("探测到 Java：" + (_cache.Count == 0 ? "无" : string.Join("；", _cache.Select(j => j.ToString()))));
            return _cache;
        }

        /// <summary>
        /// 选一个符合区间要求的 Java。
        /// 对齐 PCL ModJava.vb:337-372：区间内没有就返回 null，
        /// 绝不为了"至少能启动"而突破上限（那会让 Forge 1.12 被塞 Java 21 直接崩）。
        /// </summary>
        public static JavaInfo Best(int minimumMajor = 8, int maximumMajor = 0)
        {
            var list = Scan();
            bool InRange(JavaInfo j) =>
                j.Major >= minimumMajor && (maximumMajor <= 0 || j.Major <= maximumMajor);

            var configured = list.FirstOrDefault(j =>
                string.Equals(j.Path, Config.Current.JavaPath, StringComparison.OrdinalIgnoreCase));
            if (configured != null && InRange(configured)) return configured;

            // Scan() 已经按「最接近 21」排好序，取第一个落在区间内的即可
            var best = list.FirstOrDefault(InRange);
            if (best != null) return best;

            Log.Warn($"没有找到 Java {minimumMajor}{(maximumMajor > 0 ? " ~ " + maximumMajor : "+")}，" +
                     $"现有：{(list.Count == 0 ? "无" : string.Join("、", list.Select(j => "Java " + j.Major)))}");
            return null;
        }

        /// <summary>清掉缓存，下次重新扫描。</summary>
        public static void Invalidate() => _cache = null;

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
                    // 用异步读取 + 超时，避免 java 卡住时 ReadToEnd 永久阻塞线程池
                    var errTask = p.StandardError.ReadToEndAsync();
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    // PCL 用 15s；冷启动的 JRE 用 5s 容易误杀
                    if (!p.WaitForExit(15000))
                    {
                        try { p.Kill(); } catch { }
                        Log.Warn("探测 Java 超时（15s）：" + exe);
                        return null;
                    }
                    var text = (errTask.GetAwaiter().GetResult() + outTask.GetAwaiter().GetResult()).ToLowerInvariant();
                    if (text.Length == 0)
                    {
                        Log.Warn("尝试运行该 Java 失败（无输出）：" + exe);
                        return null;
                    }

                    // PCL Java.cs:43-50：几类典型错误特征
                    if (text.Contains("/lib/ext exists"))
                    {
                        Log.Warn("无法运行该 Java，请在删除 Java 文件夹中的 /lib/ext 文件夹后再试：" + exe);
                        return null;
                    }
                    if (text.Contains("a fatal error") || text.Contains("error: "))
                    {
                        Log.Warn("无法运行该 Java，该 Java 或系统存在问题：" + exe);
                        return null;
                    }

                    var version = Regex.Match(text, @"java\.version\s*=\s*([^\s]+)").Groups[1].Value;
                    if (string.IsNullOrEmpty(version))
                        version = Regex.Match(text, "version \"([^\"]+)\"").Groups[1].Value;
                    if (string.IsNullOrEmpty(version)) return null;

                    var full = ParseFullVersion(version);
                    if (full == null)
                    {
                        Log.Warn($"分析 Java 详细信息失败（版本串 {version} 不合理）：{exe}");
                        return null;
                    }

                    // PCL Java.cs:57：32 位 Java 直接判为不可用
                    if (!text.Contains("64-bit"))
                    {
                        Log.Warn("该 Java 为 32 位版本，请安装 64 位的 Java：" + exe);
                        return null;
                    }

                    var arch = Regex.Match(text, @"os\.arch\s*=\s*([^\s]+)").Groups[1].Value;
                    return new JavaInfo
                    {
                        Path = exe,
                        Version = version,
                        Major = full.Major,
                        FullVersion = full,
                        Is64 = arch.Equals("amd64", StringComparison.OrdinalIgnoreCase)
                               || arch.Equals("x86_64", StringComparison.OrdinalIgnoreCase)
                               || arch.Equals("aarch64", StringComparison.OrdinalIgnoreCase),
                        FileEncodingName = Property(text, "file.encoding"),
                        NativeEncodingName = Property(text, "native.encoding") ?? Property(text, "file.encoding")
                    };
                }
            }
            catch (Exception ex)
            {
                Log.Warn("探测 Java 异常：" + exe + " → " + ex.Message);
                return null;
            }
        }

        private static string Property(string text, string key)
        {
            var m = Regex.Match(text, Regex.Escape(key) + @"\s*=\s*([^\s]+)");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>
        /// 解析完整四段版本号。对齐 PCL Java.cs:48-54：
        /// 1.8.0_321 → 8.0.321.0，17.0.8.1 → 17.0.8.1，并拒绝 &lt;=4 或 >=100 的离谱值。
        /// </summary>
        private static Version ParseFullVersion(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) return null;
            var s = version.Replace("_", ".").Replace("+", ".");
            var dash = s.IndexOf('-');
            if (dash > 0) s = s.Substring(0, dash);
            if (s.StartsWith("1.")) s = s.Substring(2);
            var segments = s.Split('.').ToList();
            while (segments.Count < 4) segments.Add("0");
            if (!int.TryParse(segments[0], out var major) ||
                !int.TryParse(segments[1], out var minor) ||
                !int.TryParse(segments[2], out var build) ||
                !int.TryParse(segments[3], out var revision))
                return null;
            if (major <= 4 || major >= 100) return null;
            return new Version(major, minor, build, revision);
        }

        /// <summary>Oracle javapath shim / 临时目录 / system32（PCL Java.cs:228-240）。</summary>
        private static bool IsSpecialPath(string path)
        {
            var lower = path.ToLowerInvariant();
            return lower.Contains("java8path_target_")
                   || lower.Contains("javapath_target_")
                   || lower.Contains("javatmp")
                   || lower.Contains("\\system32\\");
        }
    }
}
