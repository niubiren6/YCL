using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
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

        private static int _runningGames;
        /// <summary>是否有游戏正在运行；重命名/删除版本前必须检查（对应 McInstanceLock）。</summary>
        public static bool AnyGameRunning => Volatile.Read(ref _runningGames) > 0;

        private static readonly List<Process> Running = new List<Process>();

        /// <summary>结束所有由启动器拉起的游戏进程（文档 §9.1 / §9.5 Kill）。</summary>
        public static int KillAll()
        {
            var killed = 0;
            List<Process> snapshot;
            lock (Running) snapshot = Running.Where(p => { try { return !p.HasExited; } catch { return false; } }).ToList();
            foreach (var proc in snapshot)
            {
                try
                {
                    proc.Kill();
                    killed++;
                    Log.Info("已强制结束游戏进程 PID=" + proc.Id);
                }
                catch (Exception ex)
                {
                    Log.Warn($"结束进程 {proc.Id} 失败：{ex.Message}");
                }
            }
            return killed;
        }

        public static Process Launch(McVersion version, Account account, JavaInfo java, LaunchOptions options = null)
        {
            if (java == null) throw new Exception("没有找到可用的 Java，请先在设置里指定 java.exe。");
            Paths.EnsureMcDirs();

            var nativesDir = version.Folder + "natives";
            ExtractNatives(version, nativesDir);

            // 类路径去重：同一个 group:artifact 只保留最高版本（PCL 的做法）。
            // 否则整合包 JSON 里同时出现 asm-9.6 与 asm-9.8 时，Fabric 会报
            // "duplicate ASM classes found on classpath" 直接崩溃。
            var classPath = new List<string>();
            var missingLibs = new List<string>();
            var byKey = new Dictionary<string, (Library Lib, string Version)>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            foreach (var lib in version.Libraries)
            {
                if (string.IsNullOrEmpty(lib.Path)) continue;
                if (lib.NativesClassifier != null) continue; // 原生库只解压，不进 classpath

                var key = LibraryKey(lib.Name) ?? lib.Path;
                var libVersion = LibraryVersion(lib.Name) ?? "";
                if (!byKey.TryGetValue(key, out var existing))
                {
                    byKey[key] = (lib, libVersion);
                    order.Add(key);
                }
                else if (CompareVersions(libVersion, existing.Version) > 0)
                {
                    byKey[key] = (lib, libVersion);
                }
            }

            var duplicates = version.Libraries.Count(l => l.Path != null && l.NativesClassifier == null) - order.Count;
            if (duplicates > 0) Log.Info($"类路径去重：移除 {duplicates} 个重复库");

            foreach (var key in order)
            {
                var lib = byKey[key].Lib;
                var p = Paths.Libraries + lib.Path.Replace('/', '\\');
                if (File.Exists(p)) classPath.Add(p);
                else missingLibs.Add(lib.Name ?? p);
            }
            if (File.Exists(version.JarPath)) classPath.Add(version.JarPath);
            if (missingLibs.Count > 0)
                throw new Exception($"缺少 {missingLibs.Count} 个依赖库：" +
                    string.Join("、", missingLibs.Take(3)) + (missingLibs.Count > 3 ? " 等" : "") +
                    "。请在版本页点「检查并补全」后重试。");
            if (!File.Exists(version.JarPath))
                throw new Exception("客户端 jar 缺失，请在版本页点「检查并补全」后重试。");

            var gameDir = GameDirectory(version);

            // §8.8 预启动环境：语言/全屏、launcher_profiles、离线皮肤包、独立显卡
            Prelaunch.Prepare(version, account, gameDir, java);

            var placeholders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["auth_player_name"] = account.Name,
                ["auth_uuid"] = account.Uuid,
                ["auth_access_token"] = account.AccessToken,
                ["auth_session"] = "token:" + account.AccessToken + ":" + account.Uuid,
                ["user_type"] = account != null && (account.IsMs || account.IsExternal) ? "msa" : "legacy",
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

            // §8.4 外置登录 agent 必须先于 -cp / mainClass
            if (account != null && account.IsExternal)
                AuthlibService.AppendJvmArgs(result, account);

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
            var server = options?.ServerIp;
            if (string.IsNullOrWhiteSpace(server) &&
                Config.Current.InstanceServer.TryGetValue(version.Id, out var configuredServer))
                server = configuredServer;
            if (!string.IsNullOrWhiteSpace(server))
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

            if (!string.IsNullOrWhiteSpace(options?.ExtraGameArgs))
                gameArgs.AddRange(SplitArgs(options.ExtraGameArgs).Select(a => Replace(a, placeholders)));
            if (options?.Demo == true) gameArgs.Add("--demo");

            // 清掉未展开的占位符（例如离线账号的 clientid/xuid），避免把 ${...} 传给游戏
            static string Clean(string arg) => Regex.Replace(arg ?? "", @"\$\{[^}]+\}", "");
            gameArgs = gameArgs.Select(Clean).ToList();

            result.Add(string.IsNullOrEmpty(version.MainClass) ? "net.minecraft.client.main.Main" : version.MainClass);
            result.AddRange(gameArgs);

            if (!string.IsNullOrWhiteSpace(options?.SaveBatch))
            {
                WriteLaunchBatch(version, java.Path, gameDir, result, options.SaveBatch);
                return null;
            }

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

            // §8.10 环境变量：java 目录进 PATH，APPDATA 指向选中的 .minecraft 所在目录
            try
            {
                var javaDir = Path.GetDirectoryName(java.Path);
                if (!string.IsNullOrEmpty(javaDir))
                    psi.EnvironmentVariables["PATH"] = javaDir + ";" + (psi.EnvironmentVariables["PATH"] ?? "");
                var mc = Paths.McDir.TrimEnd('\\');
                var parent = Path.GetDirectoryName(mc);
                var systemAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrEmpty(parent) &&
                    !string.Equals(parent, systemAppData, StringComparison.OrdinalIgnoreCase))
                    psi.EnvironmentVariables["APPDATA"] = parent;
            }
            catch (Exception ex) { Log.Warn("设置游戏环境变量失败：" + ex.Message); }

            foreach (var arg in result) psi.Arguments += Quote(arg) + " ";

            // 日志中不能出现 AccessToken / auth_session（文档 §8.11）
            var safeArgs = string.Join(" ", result.Select(a => Sanitize(a, account)));
            Log.Info("启动命令：" + java.Path + " " + safeArgs);
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (s, e) => { if (e.Data != null) Log.Info("[MC] " + e.Data); };
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) Log.Warn("[MC] " + e.Data); };
            proc.Start();
            try
            {
                if (Config.Current.ProcessPriority == 1) proc.PriorityClass = ProcessPriorityClass.AboveNormal;
                else if (Config.Current.ProcessPriority == 2) proc.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception ex) { Log.Warn("设置游戏进程优先级失败：" + ex.Message); }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            Log.Info("游戏进程已启动，PID=" + proc.Id + "，进程名=" + proc.ProcessName);
            Interlocked.Increment(ref _runningGames);
            lock (Running) Running.RemoveAll(p => { try { return p.HasExited; } catch { return true; } });
            lock (Running) Running.Add(proc);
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
                finally
                {
                    lock (Running) Running.Remove(proc);
                    Interlocked.Decrement(ref _runningGames);
                }
            };
            return proc;
        }

        /// <summary>版本隔离：0 自动（有 mods 即隔离），1 关闭，2 强制开启。</summary>
        public static string GameDirectory(McVersion version)
        {
            var isolate = Config.Current.IsolateMode == 2
                          || (Config.Current.IsolateMode == 0 && Directory.Exists(System.IO.Path.Combine(version.Folder, "mods")));
            return isolate ? version.Folder.TrimEnd('\\') : Paths.McDir.TrimEnd('\\');
        }

        private static string Sanitize(string arg, Account account)
        {
            var text = arg ?? "";
            var token = account?.AccessToken;
            if (!string.IsNullOrEmpty(token) && token.Length > 8)
                text = text.Replace(token, "<token>");
            return text;
        }

        /// <summary>导出 YCL\LatestLaunch.bat（文档 §8.9）。</summary>
        private static void WriteLaunchBatch(McVersion version, string javaPath, string gameDir,
            List<string> result, string saveBatch)
        {
            var target = saveBatch.Trim();
            if (!Path.IsPathRooted(target)) target = Path.Combine(Core.Paths.Data, target);
            if (Directory.Exists(target) || !target.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                target = Path.Combine(target, "LatestLaunch.bat");
            Directory.CreateDirectory(Path.GetDirectoryName(target));

            var command = "\"" + javaPath + "\" " + string.Join(" ", result.Select(Quote));
            var lines = new[]
            {
                "@echo off",
                "chcp 65001 >nul",
                "title YCL - " + version.Id,
                "cd /d \"" + gameDir + "\"",
                command.Replace("%", "%%"),
                "echo.",
                "echo 游戏已退出，按任意键关闭窗口。",
                "pause >nul"
            };
            File.WriteAllLines(target, lines, new UTF8Encoding(false));
            Log.Info("启动脚本已导出：" + target);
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

        /// <summary>库名 group:artifact:version[:classifier] → group:artifact[:classifier]。</summary>
        private static string LibraryKey(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var parts = name.Split(':');
            if (parts.Length < 2) return name;
            return parts.Length >= 4 ? parts[0] + ":" + parts[1] + ":" + parts[3] : parts[0] + ":" + parts[1];
        }

        private static string LibraryVersion(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var parts = name.Split(':');
            return parts.Length >= 3 ? parts[2] : null;
        }

        /// <summary>版本比较：能解析成数字段就按数字比，否则退回字符串比较。</summary>
        private static int CompareVersions(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return string.IsNullOrEmpty(b) ? 0 : -1;
            if (string.IsNullOrEmpty(b)) return 1;

            var numberA = System.Text.RegularExpressions.Regex.Match(a, @"^\d+(?:\.\d+)*");
            var numberB = System.Text.RegularExpressions.Regex.Match(b, @"^\d+(?:\.\d+)*");
            if (numberA.Success && numberB.Success)
            {
                var va = new Version(numberA.Value);
                var vb = new Version(numberB.Value);
                var result = va.CompareTo(vb);
                if (result != 0) return result;
            }
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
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

        /// <summary>按 Windows CRT 规则转义参数（结尾反斜杠必须加倍，否则引号会被吞掉）。</summary>
        private static string Quote(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            if (arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;

            var sb = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    if (backslashes > 0) sb.Append('\\', backslashes);
                    sb.Append(c);
                }
                backslashes = 0;
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            return sb.Append('"').ToString();
        }
    }
}
