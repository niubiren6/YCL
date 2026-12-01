using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>拼启动命令行并拉起游戏进程。</summary>
    public static class Launcher
    {
        /// <summary>游戏进程退出时触发（版本, 退出码）。</summary>
        public static event Action<McVersion, int> GameExited;
        public static Process Launch(McVersion version, Account account, JavaInfo java)
        {
            if (java == null) throw new Exception("没有找到可用的 Java，请先在设置里指定 java.exe。");
            Paths.EnsureMcDirs();

            var nativesDir = version.Folder + "natives";
            ExtractNatives(version, nativesDir);

            var classPath = new List<string>();
            foreach (var lib in version.Libraries)
            {
                var p = Paths.Libraries + lib.Path.Replace('/', '\\');
                if (File.Exists(p)) classPath.Add(p);
            }
            if (File.Exists(version.JarPath)) classPath.Add(version.JarPath);
            if (classPath.Count == 0) throw new Exception("这个版本缺少库文件或 jar，可能没有安装完整。");

            // 版本隔离：0 自动（有 mods 即隔离），1 关闭，2 强制开启
            var isolate = Config.Current.IsolateMode == 2
                          || (Config.Current.IsolateMode == 0 && Directory.Exists(System.IO.Path.Combine(version.Folder, "mods")));
            var gameDir = isolate ? version.Folder.TrimEnd('\\') : Paths.McDir.TrimEnd('\\');

            var placeholders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["auth_player_name"] = account.Name,
                ["auth_uuid"] = account.Uuid,
                ["auth_access_token"] = account.AccessToken,
                ["auth_session"] = "token:" + account.AccessToken + ":" + account.Uuid,
                ["user_type"] = account.IsMs ? "msa" : "legacy",
                ["version_name"] = version.Id,
                ["version_type"] = version.Type,
                ["game_directory"] = gameDir,
                ["assets_root"] = Paths.Assets.TrimEnd('\\'),
                ["assets_index_name"] = version.AssetsIndex ?? "legacy",
                ["natives_directory"] = nativesDir,
                ["clientid"] = "",
                ["auth_xuid"] = "",
                ["user_properties"] = "{}",
                ["launcher_name"] = "YCL",
                ["launcher_version"] = "0.1",
                ["classpath"] = string.Join(";", classPath),
                ["classpath_separator"] = ";",
                ["library_directory"] = Paths.Libraries.TrimEnd('\\')
            };

            var jvmArgs = new List<string>();
            var gameArgs = new List<string>();
            if (version.Json["arguments"] is JObject argsObj)
            {
                jvmArgs = ReadArgs(argsObj["jvm"] as JArray, placeholders);
                gameArgs = ReadArgs(argsObj["game"] as JArray, placeholders);
            }
            else if (version.Json["minecraftArguments"] != null)
            {
                gameArgs = SplitArgs((string)version.Json["minecraftArguments"])
                    .Select(a => Replace(a, placeholders)).ToList();
            }

            var memory = Config.Current.InstanceMemory.TryGetValue(version.Id, out var instanceMem) && instanceMem > 0
                ? instanceMem
                : Config.Current.MemoryMB;

            var result = new List<string>
            {
                "-Xmx" + memory + "M",
                "-Dfile.encoding=UTF-8",
                "-Dstdout.encoding=UTF-8",
                "-Dstderr.encoding=UTF-8",
                "-Dlog4j2.formatMsgNoLookups=true",
                "-XX:-OmitStackTraceInFastThrow"
            };

            // GC 策略（参考 PCL 的调优参数）
            var javaMajor = java.Major > 0 ? java.Major : 8;
            if (Config.Current.GcMode == 1)
            {
                result.AddRange(new[]
                {
                    "-XX:+UseG1GC", "-XX:+ParallelRefProcEnabled", "-XX:MaxGCPauseMillis=200",
                    "-XX:+UnlockExperimentalVMOptions", "-XX:+DisableExplicitGC", "-XX:+AlwaysPreTouch",
                    "-XX:G1NewSizePercent=20", "-XX:G1MaxNewSizePercent=40", "-XX:G1HeapRegionSize=8M",
                    "-XX:G1ReservePercent=15", "-XX:G1HeapWastePercent=5", "-XX:G1MixedGCCountTarget=4",
                    "-XX:InitiatingHeapOccupancyPercent=15", "-XX:G1MixedGCLiveThresholdPercent=90",
                    "-XX:G1RSetUpdatingPauseTimePercent=5", "-XX:SurvivorRatio=32", "-XX:MaxTenuringThreshold=1"
                });
            }
            else if (Config.Current.GcMode == 2 && javaMajor >= 15)
            {
                result.Add("-XX:+UseZGC");
                if (javaMajor >= 21) result.Add("-XX:+ZGenerational");
            }

            // 用户自定义 JVM 参数（全局 + 该版本）
            var customArgs = new List<string>();
            customArgs.AddRange(SplitArgs(Config.Current.JvmArgs));
            if (Config.Current.InstanceJvmArgs.TryGetValue(version.Id, out var instanceArgs))
                customArgs.AddRange(SplitArgs(instanceArgs));
            result.AddRange(customArgs.Where(a => !string.IsNullOrWhiteSpace(a)));
            if (jvmArgs.Count == 0)
            {
                result.Add("-Djava.library.path=" + nativesDir);
                result.Add("-cp");
                result.Add(string.Join(";", classPath));
            }
            else
            {
                result.AddRange(jvmArgs);
            }

            var logConfig = version.Json["logging"]?["client"]?["file"]?["id"];
            if (logConfig != null)
            {
                var logPath = Paths.Assets + "log_configs\\" + (string)logConfig;
                if (File.Exists(logPath)) result.Add("-Dlog4j.configurationFile=" + logPath);
            }

            // 窗口尺寸 / 全屏
            if (!gameArgs.Any(a => a.StartsWith("--width", StringComparison.OrdinalIgnoreCase)))
                gameArgs.AddRange(new[] { "--width", Math.Max(320, Config.Current.WindowWidth).ToString() });
            if (!gameArgs.Any(a => a.StartsWith("--height", StringComparison.OrdinalIgnoreCase)))
                gameArgs.AddRange(new[] { "--height", Math.Max(240, Config.Current.WindowHeight).ToString() });
            if (Config.Current.Fullscreen && !gameArgs.Any(a => a.StartsWith("--fullscreen", StringComparison.OrdinalIgnoreCase)))
                gameArgs.Add("--fullscreen");

            // 自动进入服务器（1.20+ 用 quickPlayMultiplayer，旧版用 --server/--port）
            if (Config.Current.InstanceServer.TryGetValue(version.Id, out var server) && !string.IsNullOrWhiteSpace(server))
            {
                var address = server.Trim();
                var ip = address;
                var port = "25565";
                var separator = address.LastIndexOf(':');
                if (separator > 0)
                {
                    ip = address.Substring(0, separator);
                    port = address.Substring(separator + 1);
                }
                if (SupportsQuickPlay(version.Id))
                    gameArgs.AddRange(new[] { "--quickPlayMultiplayer", ip + ":" + port });
                else
                    gameArgs.AddRange(new[] { "--server", ip, "--port", port });
            }

            // 清掉未展开的占位符（例如离线账号的 clientid/xuid），避免把 ${...} 传给游戏
            static string Clean(string arg) => Regex.Replace(arg ?? "", @"\$\{[^}]+\}", "");
            gameArgs = gameArgs.Select(Clean).ToList();

            result.Add(string.IsNullOrEmpty(version.MainClass) ? "net.minecraft.client.main.Main" : version.MainClass);
            result.AddRange(gameArgs);

            var psi = new ProcessStartInfo(java.Path)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = gameDir
            };
            foreach (var arg in result) psi.Arguments += Quote(arg) + " ";

            Log.Info("启动命令：" + java.Path + " " + psi.Arguments);
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (s, e) => { if (e.Data != null) Log.Info("[MC] " + e.Data); };
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) Log.Warn("[MC] " + e.Data); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            Log.Info("游戏进程已启动，PID=" + proc.Id);
            proc.Exited += (s, e) =>
            {
                try
                {
                    var code = proc.ExitCode;
                    Log.Info($"游戏进程退出，退出码 {code}");
                    GameExited?.Invoke(version, code);
                }
                catch (Exception ex)
                {
                    Log.Warn("读取游戏退出码失败：" + ex.Message);
                }
            };
            return proc;
        }

        /// <summary>1.20 及以上支持 quickPlayMultiplayer。</summary>
        private static bool SupportsQuickPlay(string versionId)
        {
            var match = Regex.Match(versionId ?? "", @"^(\d+)\.(\d+)");
            if (!match.Success) return false;
            var major = int.Parse(match.Groups[1].Value);
            var minor = int.Parse(match.Groups[2].Value);
            return major > 1 || (major == 1 && minor >= 20);
        }

        private static void ExtractNatives(McVersion version, string nativesDir)
        {
            var need = version.Libraries.Where(l => l.NativesClassifier != null && l.Path != null).ToList();
            if (need.Count == 0) return;
            Directory.CreateDirectory(nativesDir);
            foreach (var lib in need)
            {
                var jar = Paths.Libraries + lib.Path.Replace('/', '\\');
                if (!File.Exists(jar)) continue;
                try
                {
                    using (var zip = ZipFile.OpenRead(jar))
                    {
                        foreach (var entry in zip.Entries)
                        {
                            if (string.IsNullOrEmpty(entry.Name)) continue;
                            if (entry.FullName.StartsWith("META-INF", StringComparison.OrdinalIgnoreCase)) continue;
                            if (!entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                                !entry.Name.EndsWith(".so", StringComparison.OrdinalIgnoreCase) &&
                                !entry.Name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase)) continue;
                            var target = System.IO.Path.Combine(nativesDir, entry.Name);
                            if (!File.Exists(target) || new FileInfo(target).Length != entry.Length)
                                entry.ExtractToFile(target, true);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("解压原生库失败：" + jar + " → " + ex.Message);
                }
            }
        }

        private static List<string> ReadArgs(JArray array, Dictionary<string, string> map)
        {
            var list = new List<string>();
            if (array == null) return list;
            foreach (var item in array)
            {
                if (item.Type == JTokenType.String)
                {
                    list.Add(Replace((string)item, map));
                }
                else if (item is JObject obj)
                {
                    if (!McVersion.RuleAllowed(obj["rules"] as JArray)) continue;
                    var value = obj["value"];
                    if (value is JArray arr)
                        foreach (var v in arr) list.Add(Replace((string)v, map));
                    else if (value != null)
                        list.Add(Replace((string)value, map));
                }
            }
            return list;
        }

        private static string Replace(string text, Dictionary<string, string> map)
        {
            if (string.IsNullOrEmpty(text)) return text;
            foreach (var kv in map)
                text = text.Replace("${" + kv.Key + "}", kv.Value);
            return text;
        }

        private static IEnumerable<string> SplitArgs(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) yield break;
            foreach (var part in text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                yield return part;
        }

        private static string Quote(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            if (arg.IndexOf(' ') < 0 && arg.IndexOf('"') < 0) return arg;
            return "\"" + arg.Replace("\"", "\\\"") + "\"";
        }
    }
}
