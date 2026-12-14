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

            var nativesDir = GetNativesFolder(version);
            ExtractNatives(version, nativesDir);

            // 类路径去重：同一个 group:artifact 只保留最高版本（PCL 的做法）。
            // 否则整合包 JSON 里同时出现 asm-9.6 与 asm-9.8 时，Fabric 会报
            // "duplicate ASM classes found on classpath" 直接崩溃。
            // 版本相同时取后者（PCL ModMinecraft.vb:1740-1768 用 CompareVersionGE）。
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
                else if (CompareVersions(libVersion, existing.Version) >= 0)
                {
                    byKey[key] = (lib, libVersion);
                }
            }

            var duplicates = version.Libraries.Count(l => l.Path != null && l.NativesClassifier == null) - order.Count;
            if (duplicates > 0) Log.Info($"类路径去重：移除 {duplicates} 个重复库");

            // OptiFine 必须放在倒数第二位（主 jar 之前），否则会被原版同名类盖掉
            // （PCL ModLaunch.vb:1585-1594）
            string optiFineCp = null;
            foreach (var key in order)
            {
                var lib = byKey[key].Lib;
                var p = Paths.Libraries + lib.Path.Replace('/', '\\');
                if (!File.Exists(p))
                {
                    missingLibs.Add(lib.Name ?? p);
                    continue;
                }
                if (string.Equals(lib.Name, "optifine:OptiFine", StringComparison.OrdinalIgnoreCase))
                    optiFineCp = p;
                else
                    classPath.Add(p);
            }

            var mainJar = version.ResolvedJarPath;
            if (!File.Exists(mainJar))
            {
                throw new Exception($"客户端 jar 缺失：{mainJar}。请在版本页点「检查并补全」后重试。");
            }
            classPath.Add(mainJar);
            if (optiFineCp != null && classPath.Count >= 2)
                classPath.Insert(classPath.Count - 2, optiFineCp);

            if (missingLibs.Count > 0)
                throw new Exception($"缺少 {missingLibs.Count} 个依赖库：" +
                    string.Join("、", missingLibs.Take(3)) + (missingLibs.Count > 3 ? " 等" : "") +
                    "。请在版本页点「检查并补全」后重试。");

            var gameDir = GameDirectory(version);

            // §8.8 预启动环境：语言/全屏、launcher_profiles、离线皮肤包、独立显卡
            Prelaunch.Prepare(version, account, gameDir, java);

            // 纯净目录：放外置登录 agent 等需要解包的文件，路径里不能有空格以外的怪字符
            var pureDir = Path.Combine(Paths.Data, "pure");
            try { Directory.CreateDirectory(pureDir); } catch { }

            var placeholders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["auth_player_name"] = account.Name,
                ["auth_uuid"] = account.Uuid,
                ["auth_access_token"] = account.AccessToken,
                // PCL ModLaunch.vb:1522-1594：auth_session 直接就是 token，access_token 是同一个值
                ["auth_session"] = account.AccessToken,
                ["access_token"] = account.AccessToken,
                // PCL #1221：固定 msa，离线账号也用 msa，否则部分 Mod / 服务端会拒绝
                ["user_type"] = "msa",
                ["version_name"] = version.Id,
                ["version_type"] = version.Type,
                ["game_directory"] = gameDir,
                ["assets_root"] = Paths.Assets.TrimEnd('\\'),
                ["assets_index_name"] = version.AssetsIndex ?? "legacy",
                // pre-1.6 的 virtual 资源索引用这个目录
                ["game_assets"] = Path.Combine(Paths.Assets.TrimEnd('\\'), "virtual", "legacy"),
                ["natives_directory"] = nativesDir,
                ["clientid"] = "",
                ["auth_xuid"] = "",
                ["user_properties"] = "{}",
                ["resolution_width"] = Math.Max(320, Config.Current.WindowWidth).ToString(),
                ["resolution_height"] = Math.Max(240, Config.Current.WindowHeight).ToString(),
                ["launcher_name"] = "YCL",
                ["launcher_version"] = "0.1.0",
                ["classpath"] = string.Join(";", classPath),
                ["classpath_separator"] = ";",
                ["library_directory"] = Paths.Libraries.TrimEnd('\\'),
                ["libraries_directory"] = Paths.Libraries.TrimEnd('\\'),
                ["primary_jar"] = mainJar,
                ["pure_directory"] = pureDir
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

            var javaMajor = java.Major > 0 ? java.Major : 8;

            // ---------- JVM 参数：顺序对齐 PCL ModLaunch.vb:1237-1418 ----------
            // 1) 版本 JSON 的 arguments.jvm 放最前；旧版没有就手动补 HeapDumpPath / library.path / -cp
            var jvm = new List<string>();
            if (jvmArgs.Count > 0)
            {
                jvm.AddRange(jvmArgs);
            }
            else
            {
                jvm.Add("-XX:HeapDumpPath=MojangTricksIntelDriversForPerformance_javaw.exe_minecraft.exe.heapdump");
                jvm.Add("-Djava.library.path=" + nativesDir);
                jvm.Add("-cp");
                jvm.Add(string.Join(";", classPath));
            }

            // 2) 用户自定义 JVM 参数（全局 + 该版本）
            jvm.AddRange(SplitArgs(Config.Current.JvmArgs));
            if (Config.Current.InstanceJvmArgs.TryGetValue(version.Id, out var instanceArgs))
                jvm.AddRange(SplitArgs(instanceArgs));

            // 3) §8.4 外置登录 agent 必须先于 -cp / mainClass
            if (account != null && account.IsExternal)
                AuthlibService.AppendJvmArgs(jvm, account);

            // 4) 内存
            jvm.Add("-Xmx" + memory + "M");

            // 5) GC：加之前先移除 JSON 里已有的 GC 参数，避免两个 GC 收集器同时生效
            // （PCL ModLaunch.vb:1351-1353）
            jvm = jvm.Where(a => !GcArgRegex.IsMatch(a)).ToList();
            if (Config.Current.GcMode == 1)
            {
                jvm.AddRange(new[]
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
                jvm.Add("-XX:+UseZGC");
                if (javaMajor >= 21) jvm.Add("-XX:+ZGenerational");
            }

            // 6) log4j 与编码（PCL ModLaunch.vb:1389-1409）
            //    - stdout/stderr 参数名在 Java 19 之前是 sun.* ，之后才是 stdout.*/stderr.*
            //    - Java 18+ 用 -Dfile.encoding=COMPAT，避免老 Mod 与 UTF-8 不兼容
            jvm.Add("-Dlog4j2.formatMsgNoLookups=true");
            var useCompatEncoding = javaMajor >= 18;
            var rawEncodingName = useCompatEncoding
                ? (java.NativeEncodingName ?? java.FileEncodingName)
                : java.FileEncodingName;
            if (string.IsNullOrWhiteSpace(rawEncodingName)) rawEncodingName = "UTF-8";
            var encodingName = rawEncodingName.Equals("GBK", StringComparison.OrdinalIgnoreCase)
                ? "GB18030"
                : rawEncodingName;
            Encoding launchEncoding;
            try { launchEncoding = Encoding.GetEncoding(encodingName); }
            catch { launchEncoding = Encoding.Default; encodingName = Encoding.Default.WebName; }

            var stdoutArg = javaMajor < 19 ? "sun.stdout.encoding" : "stdout.encoding";
            var stderrArg = javaMajor < 19 ? "sun.stderr.encoding" : "stderr.encoding";
            if (!jvm.Any(a => a.StartsWith("-D" + stdoutArg + "=", StringComparison.OrdinalIgnoreCase)))
                jvm.Add($"-D{stdoutArg}={encodingName}");
            if (!jvm.Any(a => a.StartsWith("-D" + stderrArg + "=", StringComparison.OrdinalIgnoreCase)))
                jvm.Add($"-D{stderrArg}={encodingName}");
            if (useCompatEncoding && !jvm.Any(a => a.StartsWith("-Dfile.encoding=", StringComparison.OrdinalIgnoreCase)))
                jvm.Add("-Dfile.encoding=COMPAT");

            // 7) log4j 配置文件
            var logConfig = version.Json["logging"]?["client"]?["file"]?["id"];
            if (logConfig != null)
            {
                var logPath = Paths.Assets + "log_configs\\" + (string)logConfig;
                if (File.Exists(logPath)) jvm.Add("-Dlog4j.configurationFile=" + logPath);
            }

            // 8) 去重，并移除会限制 NIO 直接内存的参数（PCL #3511，大整合包容易 OOM）
            var result = DeduplicateArgs(jvm, true);
            result.Remove("-XX:MaxDirectMemorySize=256M");

            // 窗口尺寸 / 全屏
            if (!gameArgs.Any(a => a.StartsWith("--width", StringComparison.OrdinalIgnoreCase)))
                gameArgs.AddRange(new[] { "--width", Math.Max(100, Config.Current.WindowWidth).ToString() });
            if (!gameArgs.Any(a => a.StartsWith("--height", StringComparison.OrdinalIgnoreCase)))
                gameArgs.AddRange(new[] { "--height", Math.Max(100, Config.Current.WindowHeight).ToString() });
            if (Config.Current.Fullscreen && !gameArgs.Any(a => a.StartsWith("--fullscreen", StringComparison.OrdinalIgnoreCase)))
                gameArgs.Add("--fullscreen");

            // 自动进入服务器（PCL ModLaunch.vb:1497-1516）
            // 用版本发布时间判定是否支持 quickPlay，而不是版本号正则——快照版（23w45a）
            // 和整合包自定义 ID 用正则都会误判成不支持，给 1.20+ 传已移除的 --server/--port。
            var server = options?.ServerIp;
            if (string.IsNullOrWhiteSpace(server) &&
                Config.Current.InstanceServer.TryGetValue(version.Id, out var configuredServer))
                server = configuredServer;
            if (!string.IsNullOrWhiteSpace(server))
            {
                var address = server.Trim();
                if (version.ReleaseTime > new DateTime(2023, 4, 4))
                {
                    // quickPlay 直接传原始地址，不拼端口
                    gameArgs.AddRange(new[] { "--quickPlayMultiplayer", address });
                }
                else
                {
                    var ip = address;
                    var port = "25565";
                    var separator = address.LastIndexOf(':');
                    if (separator > 0)
                    {
                        ip = address.Substring(0, separator);
                        port = address.Substring(separator + 1);
                    }
                    gameArgs.AddRange(new[] { "--server", ip, "--port", port });
                }
            }

            if (!string.IsNullOrWhiteSpace(options?.ExtraGameArgs))
                gameArgs.AddRange(SplitArgs(options.ExtraGameArgs).Select(a => Replace(a, placeholders)));
            if (options?.Demo == true) gameArgs.Add("--demo");

            // 清掉未展开的占位符（例如离线账号的 clientid/xuid），避免把 ${...} 传给游戏。
            // 注意：像 --height ${resolution_height} 这种「选项 + 值」的组合，
            // 值被清空后必须把前面的 --height 也一起丢掉，否则 MC 会报
            // OptionMissingRequiredArgumentException: Option height requires an argument。
            var cleanedArgs = new List<string>();
            foreach (var raw in gameArgs)
            {
                var value = Regex.Replace(raw ?? "", @"\$\{[^}]+\}", "");
                if (value.Length == 0)
                {
                    if (cleanedArgs.Count > 0 && cleanedArgs[cleanedArgs.Count - 1].StartsWith("--", StringComparison.Ordinal))
                        cleanedArgs.RemoveAt(cleanedArgs.Count - 1);
                    continue;
                }
                cleanedArgs.Add(value);
            }
            gameArgs = cleanedArgs;
            // 关键参数重复会让两个都失效（PCL 注释），所以游戏参数也要去重
            gameArgs = DeduplicateArgs(gameArgs, false);

            if (string.IsNullOrEmpty(version.MainClass))
                throw new Exception("版本 JSON 缺少 mainClass，版本状态异常，无法启动。请重新安装该版本。");
            result.Add(version.MainClass);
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
                // 必须与 JVM 的编码参数一致，否则中文系统上游戏日志全是乱码
                StandardOutputEncoding = launchEncoding,
                StandardErrorEncoding = launchEncoding,
                WorkingDirectory = gameDir
            };

            // §8.10 环境变量（PCL ModLaunch.vb:2114-2121）
            // appdata 直接指向 .minecraft 目录本身（不是它的父目录），部分 Mod 会读 %APPDATA%
            try
            {
                var pathParts = new List<string>();
                var pathEnv = psi.EnvironmentVariables["PATH"] ?? "";
                if (!string.IsNullOrEmpty(pathEnv))
                    pathParts.AddRange(pathEnv.Split(';').Where(p => !string.IsNullOrWhiteSpace(p)));
                var javaDir = Path.GetDirectoryName(java.Path);
                if (!string.IsNullOrEmpty(javaDir)) pathParts.Add(javaDir);
                psi.EnvironmentVariables["PATH"] = string.Join(";", pathParts.Distinct(StringComparer.OrdinalIgnoreCase));
                psi.EnvironmentVariables["appdata"] = Paths.McDir.TrimEnd('\\');
            }
            catch (Exception ex) { Log.Warn("设置游戏环境变量失败：" + ex.Message); }

            foreach (var arg in result) psi.Arguments += Quote(arg) + " ";

            // 日志中不能出现 AccessToken / auth_session（文档 §8.11）
            var safeArgs = string.Join(" ", result.Select(a => Sanitize(a, account)));
            Log.Info("启动命令：" + java.Path + " " + safeArgs);
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (s, e) => { if (e.Data != null) Log.Info("[MC] " + Sanitize(e.Data, account)); };
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) Log.Warn("[MC] " + Sanitize(e.Data, account)); };
            proc.Start();

            // PCL ModLaunch.vb:2135-2140：启动过程中被取消时，强制结束刚拉起的游戏进程
            if (options != null && options.CancelToken.IsCancellationRequested)
            {
                try { proc.Kill(); } catch { }
                Log.Info("由于取消启动，已强制结束游戏进程");
                throw new OperationCanceledException(options.CancelToken);
            }

            try
            {
                proc.PriorityBoostEnabled = true;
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

        /// <summary>已有的 GC 相关参数，加自定义 GC 前要先剔除（PCL ModLaunch.vb:1351-1353）。</summary>
        private static readonly Regex GcArgRegex = new Regex(
            @"^-XX:[+-]?(Use\w+GC|ZGenerational|UseCompactObjectHeaders|G1\w+Percent|G1\w+Size|(Max|Min)(GCPauseMillis|HeapFreeRatio))",
            RegexOptions.IgnoreCase);

        /// <summary>
        /// 参数去重（PCL ModLaunch.vb:1633-1671）。
        /// 单参数重复直接丢弃；键值对在游戏参数下用新值覆盖旧值，JVM 参数只在键值完全相同时丢弃。
        /// PCL 注释：如果包含多个相同 --width 或 --uuid，两个都会直接失效，发生在关键参数上会导致崩溃。
        /// </summary>
        private static List<string> DeduplicateArgs(List<string> args, bool isJvm)
        {
            var result = new List<string>();
            var i = 0;
            while (i < args.Count)
            {
                var key = args[i];
                // 单参数判定：不是以 - 开头，或没有下一个参数，
                // 或下一个参数「以 - 开头且后面不是数字」（避免 -xPos 23 -xPos -50 里的 -50 被当成参数）
                var isSingle = !key.StartsWith("-", StringComparison.Ordinal)
                               || i + 1 >= args.Count
                               || (args[i + 1].StartsWith("-", StringComparison.Ordinal)
                                   && !StartsWithNonZeroNumber(args[i + 1]));
                if (isSingle)
                {
                    i += 1;
                    if (result.Contains(key, StringComparer.Ordinal))
                    {
                        Log.Info($"已去重单个{(isJvm ? " JVM " : "游戏")}参数：{key}");
                        continue;
                    }
                    result.Add(key);
                }
                else
                {
                    var value = args[i + 1];
                    i += 2;
                    var handled = false;
                    for (var j = 0; j <= result.Count - 2; j++)
                    {
                        if (!string.Equals(result[j], key, StringComparison.Ordinal)) continue;
                        // 仅当是游戏参数且不是 tweakClass 时，用新的值覆盖旧的值
                        if (!isJvm && !string.Equals(key, "--tweakClass", StringComparison.Ordinal))
                        {
                            Log.Info($"已覆盖重复的{(isJvm ? " JVM " : "游戏")}参数：{key} {result[j + 1]} → {key} {value}");
                            result[j + 1] = value;
                            handled = true;
                            break;
                        }
                        // 键和值完全相同，直接抛弃
                        if (string.Equals(result[j + 1], value, StringComparison.Ordinal))
                        {
                            Log.Info($"已去重{(isJvm ? " JVM " : "游戏")}参数对：{key} {value}");
                            handled = true;
                            break;
                        }
                    }
                    if (handled) continue;
                    result.Add(key);
                    result.Add(value);
                }
            }
            return result;
        }

        /// <summary>去掉开头的 - 后是否跟着非零数字（PCL 用 Val(...) = 0 判断）。</summary>
        private static bool StartsWithNonZeroNumber(string text)
        {
            if (string.IsNullOrEmpty(text) || !text.StartsWith("-", StringComparison.Ordinal)) return false;
            var rest = text.Substring(1);
            var m = Regex.Match(rest, @"^\d+(\.\d+)?");
            if (!m.Success) return false;
            return double.TryParse(m.Value, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var v) && v != 0;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll",
            CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern uint GetShortPathName(string longPath, StringBuilder shortPath, uint bufferLength);

        /// <summary>转成 8.3 短路径。超长路径下不转会让首次启动 Forge 崩溃（PCL 注释）。</summary>
        private static string ToShortPath(string path)
        {
            try
            {
                var sb = new StringBuilder(1024);
                var len = GetShortPathName(path, sb, (uint)sb.Capacity);
                if (len > 0 && len < sb.Capacity) return sb.ToString();
            }
            catch { }
            return path;
        }

        private static bool IsAsciiOnly(string text)
        {
            if (string.IsNullOrEmpty(text)) return true;
            foreach (var c in text) if (c > 127) return false;
            return true;
        }

        private static bool IsGbkEncoding()
        {
            try { return Encoding.Default.CodePage == 936; }
            catch { return false; }
        }

        /// <summary>
        /// natives 目录（PCL ModLaunch.vb:1742-1753）：版本目录下 &lt;版本名&gt;-natives\，
        /// 转短路径；非 GBK 系统上路径含非 ASCII 时回退到 %APPDATA%\.minecraft\bin\natives\，
        /// 再不行退到系统盘 ProgramData。
        /// </summary>
        private static string GetNativesFolder(McVersion version)
        {
            var result = version.Folder + version.Id + "-natives\\";
            try { Directory.CreateDirectory(result); } catch { }
            result = ToShortPath(result);

            if (!IsGbkEncoding() && !IsAsciiOnly(result))
            {
                result = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
                         + @"\.minecraft\bin\natives\";
                if (!IsAsciiOnly(result))
                    result = Path.GetPathRoot(Environment.SystemDirectory) + @"ProgramData\YCL\natives\";
                try { Directory.CreateDirectory(result); } catch { }
                result = ToShortPath(result);
            }
            return result.EndsWith("\\", StringComparison.Ordinal) ? result : result + "\\";
        }

        /// <summary>
        /// 解压 natives。逻辑对齐 PCL ModLaunch.vb:1677-1738：
        /// 只解 .dll、文件大小相同则跳过、完成后删除不在本次清单里的多余文件
        /// （升级 LWJGL 后残留的旧 dll 会导致崩溃）、压缩包损坏时删掉并明确报错。
        /// </summary>
        private static void ExtractNatives(McVersion version, string nativesDir)
        {
            var need = version.Libraries.Where(l => l.NativesClassifier != null && l.Path != null).ToList();
            if (need.Count == 0) return;

            var existFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var anyMissing = false;

            foreach (var lib in need)
            {
                var jar = Paths.Libraries + lib.Path.Replace('/', '\\');
                if (!File.Exists(jar))
                {
                    anyMissing = true;
                    Log.Warn("原生库文件缺失，跳过解压：" + jar);
                    continue;
                }
                try
                {
                    using (var zip = ZipFile.OpenRead(jar))
                    {
                        foreach (var entry in zip.Entries)
                        {
                            if (string.IsNullOrEmpty(entry.Name)) continue;
                            // PCL 只解压 .dll；.so / .dylib 在 Windows 上没有意义
                            if (!entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;

                            var target = Path.Combine(nativesDir, entry.Name);
                            existFiles.Add(target);
                            var original = new FileInfo(target);
                            if (original.Exists)
                            {
                                if (original.Length == entry.Length) continue;
                                try { original.Delete(); }
                                catch (UnauthorizedAccessException)
                                {
                                    Log.Warn("删除原 dll 访问被拒绝，这通常代表有一个 MC 正在运行，跳过解压：" + target);
                                    return;
                                }
                            }
                            entry.ExtractToFile(target, true);
                        }
                    }
                }
                catch (InvalidDataException ex)
                {
                    Log.Warn("打开 Natives 文件失败：" + jar + " → " + ex.Message);
                    try { File.Delete(jar); } catch { }
                    throw new Exception("无法打开 Natives 文件（" + jar + "），该文件可能已损坏，请重新尝试启动游戏。");
                }
                catch (Exception ex)
                {
                    Log.Warn("解压原生库失败：" + jar + " → " + ex.Message);
                }
            }

            // 有原生库缺失时不清目录，避免把还能用的 dll 删掉
            if (anyMissing) return;

            try
            {
                foreach (var file in Directory.EnumerateFiles(nativesDir))
                {
                    if (existFiles.Contains(file)) continue;
                    try
                    {
                        File.Delete(file);
                        Log.Info("删除多余 natives 文件：" + file);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        Log.Warn("删除多余文件访问被拒绝，跳过删除步骤");
                        return;
                    }
                }
            }
            catch { }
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

        /// <summary>
        /// 分割参数字符串，支持引号与 \" 转义（PCL ModLaunch.vb:1600-1629）。
        /// 简单按空格切会把 -Dfoo="C:\a b" 这种带引号的路径切碎。
        /// </summary>
        private static IEnumerable<string> SplitArgs(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) yield break;
            var current = new StringBuilder();
            var inQuote = false;
            var started = false;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\\' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    current.Append('"');
                    started = true;
                    i++;
                    continue;
                }
                if (c == '"')
                {
                    inQuote = !inQuote;
                    started = true;
                    continue;
                }
                if (!inQuote && (c == ' ' || c == '\t' || c == '\r' || c == '\n'))
                {
                    if (started || current.Length > 0)
                    {
                        yield return current.ToString();
                        current.Clear();
                        started = false;
                    }
                    continue;
                }
                current.Append(c);
                started = true;
            }
            if (started || current.Length > 0) yield return current.ToString();
        }

        /// <summary>
        /// 按 Windows CRT 规则转义参数（结尾反斜杠必须加倍，否则引号会被吞掉）。
        /// 判定是否需要加引号时把 &amp; | &lt; &gt; ^ 也算进去——导出的 bat 里这些字符会被 cmd 截断。
        /// </summary>
        private static string Quote(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            if (arg.IndexOfAny(new[] { ' ', '\t', '"', '&', '|', '<', '>', '^' }) < 0) return arg;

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
