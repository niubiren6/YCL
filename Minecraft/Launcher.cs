using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>拼启动命令行并拉起游戏进程。</summary>
    public static class Launcher
    {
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

            // 版本目录里有 mods 时视为独立实例（类似 PCL 的版本隔离）
            var gameDir = Directory.Exists(System.IO.Path.Combine(version.Folder, "mods"))
                ? version.Folder.TrimEnd('\\')
                : Paths.McDir.TrimEnd('\\');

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
                "-Dstderr.encoding=UTF-8"
            };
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
            return proc;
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
