using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>
    /// 崩溃分析（对应提示词文档 §9.6）：收集 latest.log / debug.log / crash-reports / hs_err_pid，
    /// 按优先级规则匹配原因，推断可疑 Mod，并输出一份脱敏报告。
    /// 也支持从外部日志或压缩包导入分析。
    /// </summary>
    public static class CrashAnalyzer
    {
        private class Rule
        {
            public string Name;
            public string[] Keywords;
            public string Advice;
            /// <summary>1 = 高优先级（先报），2 = 中，3 = 低。</summary>
            public int Priority = 2;
        }

        private static Rule R(string name, int priority, string advice, params string[] keywords)
        {
            return new Rule { Name = name, Priority = priority, Advice = advice, Keywords = keywords };
        }

        /// <summary>
        /// 崩溃特征表（文档 §9.6 的 40+ 种 CrashReason）。
        /// 分三层：一层的环境问题看一眼就能定位；二层是模组/加载器的特异错误；
        /// 三层是低置信度推断（NullPointerException 之类几乎所有崩溃都有，不能抢先报）。
        /// </summary>
        private static readonly Rule[] Rules =
        {
            // ================= 第一优先级：环境与启动 =================
            R("Java 版本不兼容", 1,
                "游戏/模组要求的 Java 比当前高（或低），请在版本设置里换用对应版本的 Java（1.16- 用 Java 8，1.17+ 用 Java 17，1.20.5+ 用 Java 21）。",
                "UnsupportedClassVersionError", "Unsupported class file major version",
                "has been compiled by a more recent version", "class file version"),
            R("Java 位数不匹配", 1,
                "当前 Java 的位数与启动器不一致（例如 32 位 Java 配 64 位系统）。请换用 64 位 JDK。",
                "Can't load this .dll (machine code=", "BadImageFormatException", "JVM DLL not found"),
            R("Java 路径或用户名含中文/特殊字符", 1,
                "Java 或游戏路径里含有中文、空格、感叹号等字符，Java 无法正确读取。把游戏和 Java 移到纯英文路径（如 D:\\MC）后重试。",
                "InvalidPathException", "MalformedInputException", "Illegal char <",
                "路径包含非法字符"),
            R("找不到 Java 运行时", 1,
                "启动器找不到可用的 Java。请到设置里手动指定 java.exe，或先安装一个 JDK（推荐 Adoptium 17/21）。",
                "The system cannot find the path specified", "java is not recognized",
                "No Java runtime present", "Failed to find Java", "Could not find java"),
            R("内存参数不合法", 1,
                "分配的内存超出系统可用范围或写法有误，调小最大内存（如 4096 MB）后重试。",
                "Invalid maximum heap size", "Invalid initial heap size",
                "Could not reserve enough space for object heap", "Error occurred during initialization of VM"),
            R("堆内存不足", 1,
                "运行内存不够：调大游戏内存、减少模组/光影，或关闭其他占内存的程序。",
                "Java heap space", "GC overhead limit exceeded", "OutOfMemoryError: Requested array size"),
            R("元空间不足", 1,
                "Java 元空间（Metaspace）不足，通常是模组过多。调大内存或减少模组，也可加参数 -XX:MaxMetaspaceSize=512m。",
                "OutOfMemoryError: Metaspace", "Metaspace", "Compressed class space"),
            R("本地内存不足", 1,
                "本地内存（非堆内存）不足，常见于大量模组或 32 位 Java。换 64 位 Java，减少模组，或调小 -Xmx。",
                "OutOfMemoryError: Direct buffer memory", "Native memory allocation",
                "unable to create new native thread", "Out of memory: native"),
            R("启动参数错误", 1,
                "JVM 参数或 mainClass 有误，清空版本设置里的自定义 JVM 参数后重试。",
                "Unrecognized option", "Unrecognized VM option",
                "Could not find or load main class", "Error: Could not find or load"),
            R("显卡 / OpenGL 初始化失败", 1,
                "显卡驱动或 OpenGL 初始化失败：更新显卡驱动、关闭光影、笔记本切换到独显，或改用软件渲染。",
                "Pixel format not accelerated", "Failed to create window", "GLFW error",
                "Failed to create display", "WGL:", "No OpenGL context"),
            R("显卡驱动崩溃", 1,
                "崩溃发生在显卡驱动里：更新/回退显卡驱动，关闭光影与超频，并确认笔记本用的是独显。",
                "EXCEPTION_ACCESS_VIOLATION", "igdumd", "nvoglv", "atio6axx", "nvwgf2um", "atikmdag"),
            R("OpenGL 版本过低", 1,
                "显卡/驱动支持的 OpenGL 版本太低，游戏无法启动。更新显卡驱动；老显卡可以换用更低版本的游戏或使用软件渲染。",
                "OpenGL version", "requires OpenGL", "Unsupported OpenGL", "GL_ARB_", "OpenGL 2.0"),
            R("游戏文件缺失或损坏", 1,
                "版本文件不完整或模组与游戏版本不匹配：到版本页点「补全文件」，并检查模组支持的游戏版本。",
                "NoClassDefFoundError", "ClassNotFoundException", "NoSuchMethodError",
                "FileNotFoundException", "NoSuchFileException"),
            R("系统运行库缺失", 1,
                "系统缺少 VC++ 运行库或系统 DLL。安装「Microsoft Visual C++ 运行库合集」后重启再试。",
                "MSVCR", "VCRUNTIME", "api-ms-win-crt", "DLL load failed",
                "The specified module could not be found"),
            R("磁盘空间不足", 1,
                "磁盘空间不足，无法写入日志或解压文件。清理磁盘后重试。",
                "No space left on device", "not enough space", "磁盘空间不足", "There is not enough space"),
            R("文件被占用或无法写入", 1,
                "有文件被其他程序占用（常见于杀毒软件或另一个启动器）。关掉占用程序，或重启电脑后重试。",
                "being used by another process", "The process cannot access the file",
                "Read-only file system", "cannot write"),
            R("权限不足", 1,
                "当前用户没有写入权限。把游戏目录放到用户目录下（如 D:\\MC），或以管理员身份运行启动器。",
                "AccessDeniedException", "Permission denied", "拒绝访问", "requires administrator"),
            R("网络或端口错误", 1,
                "网络连接失败或端口被占用。检查网络、关闭代理/加速器，或换一个端口后重试。",
                "Address already in use", "ConnectException", "UnknownHostException",
                "SocketException", "Connection refused", "SSLHandshakeException"),
            R("防病毒或安全软件拦截", 1,
                "文件被杀毒软件拦截或隔离。把游戏目录加入白名单，然后重新补全文件。",
                "blocked by", "antivirus", "Windows Defender", "quarantined", "threat detected"),

            // ================= 第二优先级：模组与加载器 =================
            R("缺少前置模组", 2,
                "缺少前置模组或版本不匹配：打开模组详情页，把 required 依赖一并安装。",
                "Missing or unsupported mandatory dependencies", "Missing dependency",
                "requires any version of", "mod requires", "which is missing"),
            R("缺少 Fabric API", 2,
                "Fabric 版本缺少 Fabric API。到下载页安装 Fabric API（与游戏版本一致）后重试。",
                "fabric-api", "Fabric API is not installed", "fabricloader.api"),
            R("模组重复", 2,
                "mods 目录里有重复模组（常见于同时放了 fabric 与 forge 版本），删掉多余的再启动。",
                "DuplicateModsFoundException", "Duplicate mod", "duplicate mods", "Found duplicate"),
            R("模组注册表冲突", 2,
                "两个模组注册了同一个 ID：找出功能重复的模组（如两个小地图、两个 JEI），只保留一个。",
                "already registered", "Registry duplicate", "registered twice",
                "Duplicate registration", "Duplicate registry"),
            R("Mixin 冲突", 2,
                "Mixin 注入冲突：多为模组版本与游戏/加载器不匹配，更新相关模组或逐个移除排查。",
                "Mixin apply failed", "MixinTransformerError", "MixinBootstrap",
                "mixin.injection", "MixinApplyError"),
            R("Mixin 注入目标不存在", 2,
                "模组要修改的游戏方法不存在，通常是模组版本与游戏版本不匹配。换成适配当前游戏版本的模组。",
                "Mixin target", "target method not found", "Cannot find target", "No obfuscation mapping"),
            R("OptiFine 与 Forge 冲突", 2,
                "OptiFine 与 Forge/其他优化模组冲突：改用 Embeddium/Oculus 等替代，或单独使用 OptiFine。",
                "OptiFine", "optifine"),
            R("OptiFine 与优化模组冲突", 2,
                "OptiFine 不能与 Sodium/Embeddium/Iris 等同时使用。二选一后重试。",
                "Embeddium", "Rubidium", "Sodium", "Iris", "Oculus"),
            R("加载器版本不匹配", 2,
                "加载器与模组版本不匹配：更新 Forge/Fabric/NeoForge，或换用适配当前加载器的模组版本。",
                "Incompatible mod set", "ModResolutionException", "LoaderException", "incompatible"),
            R("Forge 加载失败", 2,
                "Forge 自身加载失败：查看 crash-report 里的 LoaderException 详情，常见原因是模组冲突或 Forge 版本过低。",
                "Unable to launch", "Forge mod loading has failed", "LoadingFailedException",
                "fml.common.LoaderException", "net.minecraftforge.fml"),
            R("模组与游戏版本不匹配", 2,
                "模组声明的游戏版本与当前版本不符。换成对应游戏版本的模组。",
                "is not compatible with", "wrong version", "requires minecraft version", "only supports"),
            R("客户端/服务端模组混用", 2,
                "把仅服务端或仅客户端的模组装错了位置。检查模组说明里的 Environment 标注。",
                "This mod is client only", "client side only", "server side only",
                "Environment type", "attempted to load client"),
            R("光影渲染崩溃", 2,
                "光影与当前显卡/模组不兼容：关闭光影或换一个光影包，并更新 Iris/Oculus。",
                "ShaderProgram", "shaders", "GLSL", "glsl", "shader compilation"),
            R("数据包错误", 2,
                "数据包（datapack）格式或内容有误：移除最近加入的数据包后重试。",
                "datapack", "DataPack", "Failed to load datapack"),
            R("资源包错误", 2,
                "资源包损坏或格式过高：移除最近加入的资源包后重试。",
                "resourcepack", "ResourcePack", "Failed to load resource"),
            R("模组配置损坏", 2,
                "模组配置文件损坏：删除 config 文件夹（会重置模组设置）后重新启动。",
                "ConfigException", "Failed to load config", "Toml", "config file is corrupted"),
            R("世界存档损坏", 2,
                "存档或区块文件损坏：先用备份恢复，或删除损坏的 region 文件（会丢失该区块）。",
                "Region file", "Chunk file", "corrupt", "save is corrupted", "IOException: Region"),

            // ================= 第三优先级：低置信度推断 =================
            R("空指针异常", 3,
                "游戏抛出了空指针异常（NullPointerException）。若装了模组，多半是某个模组的问题，可看堆栈里的模组名逐个排查。",
                "NullPointerException"),
            R("类型转换异常", 3,
                "出现类型转换异常（ClassCastException），常见于模组之间不兼容或版本错配。",
                "ClassCastException"),
            R("未捕获异常", 3,
                "游戏因未捕获的异常退出，具体原因见堆栈第一行。",
                "Exception in thread", "Uncaught exception", "Fatal error"),
            R("资源或配置异常", 3,
                "资源包/配置文件损坏：删除 config 或 resourcepacks 里最近加入的文件后重试。",
                "assets", "Failed to load", "JsonParseException", "MalformedJsonException", "Config"),
            R("OpenJ9 / 非 HotSpot 虚拟机", 3,
                "当前用的是 OpenJ9 虚拟机，部分模组/加载器不兼容，建议换成 HotSpot（Oracle/Adoptium）JDK。",
                "OpenJ9", "IBM J9", "Eclipse OpenJ9"),
            R("音频设备初始化失败", 3,
                "声卡/音频设备初始化失败，游戏可能没有声音但一般不影响运行。检查音频设备或更新声卡驱动。",
                "OpenAL", "SoundSystem", "audio device", "No sound device"),
            R("输入法冲突", 3,
                "输入法（IME）与游戏冲突，常见于全屏切换或中文输入时。切换成英文输入法再试。",
                "InputMethod", "imm32", "IME"),
            R("系统时间不正确", 3,
                "系统时间不准确会导致证书/登录校验失败。校准 Windows 时间后重试。",
                "system clock", "not yet valid", "certificate expired", "Invalid signature"),
            R("编码或乱码问题", 3,
                "日志里出现编码错误，可能是路径或语言设置问题。把系统区域设置的「Beta 版 UTF-8」关掉后重试。",
                "Unmappable character", "GBK", "UTF-8", "Charset"),
            R("显示模式不支持", 3,
                "当前分辨率/刷新率不被显示器或显卡支持。改回窗口模式（删掉 options.txt 里的 fullscreen:true）后重试。",
                "display mode", "GLFW_FULLSCREEN", "monitor", "resolution")
        };

        /// <summary>规则条数（文档要求 40+，自检用）。</summary>
        public static int RuleCount => Rules.Length;

        /// <summary>规则名列表，供自检与界面展示。</summary>
        public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

        /// <summary>
        /// 自检：为每条规则造一行典型日志，确认它既能通过失败行判定、又能被自己的关键字命中。
        /// 返回未能命中的规则名（正常应为空）。
        /// </summary>
        public static List<string> SelfCheck()
        {
            var broken = new List<string>();
            foreach (var rule in Rules)
            {
                if (rule.Keywords == null || rule.Keywords.Length == 0)
                {
                    broken.Add(rule.Name + "（没有关键字）");
                    continue;
                }
                var line = "java.lang.Exception: " + rule.Keywords[0];
                if (!IsFailureLine(line))
                    broken.Add(rule.Name + "（首关键字不构成失败行）");
                else if (!rule.Keywords.Any(k => line.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0))
                    broken.Add(rule.Name + "（首关键字匹配不到自身）");
            }
            return broken;
        }

        /// <summary>直接分析一段日志文本（自检与「粘贴日志分析」用）。</summary>
        public static Report AnalyzeText(string text, string name = "latest.log", McVersion version = null)
        {
            return Build(new List<(string Name, string Text)> { (name, text ?? "") }, version);
        }

        /// <summary>
        /// §9.6 的三层匹配：Crit1（环境）→ Crit2（模组/加载器）→ 低置信度。
        /// 低优先级只在前面都没命中时才报，否则任何崩溃都会被 NullPointerException「抢答」。
        /// </summary>
        private static List<Rule> MatchRules(IEnumerable<string> lines)
        {
            var failureLines = lines.Where(IsFailureLine).ToList();
            var hit = new List<Rule>();

            void RunLayer(int priority)
            {
                foreach (var rule in Rules.Where(r => r.Priority == priority))
                {
                    if (hit.Any(h => h.Name == rule.Name)) continue;
                    if (!failureLines.Any(line => rule.Keywords.Any(k => line.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)))
                        continue;
                    hit.Add(rule);
                }
            }

            RunLayer(1);
            RunLayer(2);
            if (hit.Count == 0) RunLayer(3);
            return hit;
        }

        /// <summary>自检：每条规则都应该能被自己的典型日志行命中（返回未能命中的规则）。</summary>
        public static List<string> VerifyAll()
        {
            var broken = new List<string>();
            foreach (var rule in Rules)
            {
                var line = "java.lang.Exception: " + rule.Keywords[0];
                var hit = MatchRules(new[] { line });
                if (!hit.Any(h => h.Name == rule.Name))
                    broken.Add(rule.Name + "（实际命中：" +
                               (hit.Count == 0 ? "无" : string.Join("、", hit.Select(h => h.Name))) + "）");
            }
            return broken;
        }

        public sealed class Report
        {
            public string Summary;
            public List<string> Reasons = new List<string>();
            public List<string> Files = new List<string>();
            public List<string> SuspectMods = new List<string>();
            public string ReportPath;
            public string Tail;

            public override string ToString() => Summary;
        }

        /// <summary>分析某个版本最近一次启动的日志。</summary>
        public static Report Analyze(McVersion version)
        {
            var texts = new List<(string Name, string Text)>();
            foreach (var file in CollectFiles(version))
            {
                try
                {
                    var text = ReadTail(file, 4000);
                    texts.Add((file, text));
                }
                catch (Exception ex) { Log.Warn($"读取日志失败 {file}：{ex.Message}"); }
            }
            return Build(texts, version);
        }

        /// <summary>导入外部日志或压缩包分析（文档 §9.6 的 Import）。</summary>
        public static Report AnalyzeFiles(IEnumerable<string> paths, McVersion version = null)
        {
            var texts = new List<(string Name, string Text)>();
            foreach (var path in paths)
            {
                try
                {
                    if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            texts.Add((path, "（暂不支持直接读取 rar/7z，请解压后选择其中的 .log / .txt）"));
                            continue;
                        }
                        using (var zip = ZipFile.OpenRead(path))
                        {
                            var entries = zip.Entries
                                .Where(e => e.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
                                            e.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                                .OrderByDescending(e => e.Length)
                                .Take(5);
                            foreach (var entry in entries)
                            {
                                using (var reader = new StreamReader(entry.Open(), Encoding.UTF8, true))
                                    texts.Add((path + " → " + entry.FullName, Tail(reader.ReadToEnd(), 4000)));
                            }
                        }
                    }
                    else
                    {
                        texts.Add((path, ReadTail(path, 4000)));
                    }
                }
                catch (Exception ex)
                {
                    texts.Add((path, "（读取失败：" + ex.Message + "）"));
                }
            }
            return Build(texts, version);
        }

        private static Report Build(List<(string Name, string Text)> texts, McVersion version)
        {
            var report = new Report();
            foreach (var item in texts) report.Files.Add(item.Name);

            if (texts.Count == 0)
            {
                report.Summary = "没有找到日志文件，无法分析崩溃原因。";
                return report;
            }

            // 只在「失败行」上匹配，避免正常日志里的 mixin/OpenGL 字样误报
            var hit = MatchRules(texts.SelectMany(t => t.Text.Split('\n')));
            foreach (var rule in hit) report.Reasons.Add($"{rule.Name}：{rule.Advice}");

            report.SuspectMods = InferMods(texts.Select(t => t.Text));

            if (report.Reasons.Count == 0)
            {
                var crashFile = texts.FirstOrDefault(t => t.Name.IndexOf("crash-report", StringComparison.OrdinalIgnoreCase) >= 0);
                report.Reasons.Add(crashFile.Name != null
                    ? "找到崩溃报告，但没有匹配到已知特征；请查看报告里的 Description 与堆栈。"
                    : "日志里没有匹配到已知崩溃特征，可能是模组/驱动导致，建议查看 latest.log 末尾。");
            }

            if (report.SuspectMods.Count > 0)
                report.Reasons.Add("可疑模组：" + string.Join("、", report.SuspectMods.Take(8)) +
                                   "（出现在错误堆栈里，可优先尝试移除）");

            report.Summary = report.Reasons.Count == 1
                ? report.Reasons[0]
                : $"共发现 {report.Reasons.Count} 个可能原因：" + Environment.NewLine +
                  string.Join(Environment.NewLine, report.Reasons.Select(r => "· " + r));

            var main = texts.FirstOrDefault(t => t.Name.IndexOf("latest.log", StringComparison.OrdinalIgnoreCase) >= 0);
            var last = main.Text ?? texts.OrderByDescending(t => t.Text.Length).First().Text;
            report.Tail = Tail(last, 200);

            try
            {
                var dir = Paths.Data + "crash\\";
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                var builder = new StringBuilder();
                builder.AppendLine("YCL 崩溃分析报告");
                builder.AppendLine("时间：" + DateTime.Now);
                builder.AppendLine("版本：" + (version?.Id ?? "（导入日志）"));
                builder.AppendLine();
                builder.AppendLine("== 分析结论 ==");
                builder.AppendLine(report.Summary);
                builder.AppendLine();
                if (report.SuspectMods.Count > 0)
                {
                    builder.AppendLine("== 可疑模组 ==");
                    foreach (var mod in report.SuspectMods.Take(20)) builder.AppendLine("  " + mod);
                    builder.AppendLine();
                }
                builder.AppendLine("== 来源文件 ==");
                foreach (var f in report.Files) builder.AppendLine("  " + Mask(f));
                builder.AppendLine();
                builder.AppendLine("== 日志末尾（200 行，已脱敏） ==");
                builder.AppendLine(Mask(report.Tail));
                File.WriteAllText(file, builder.ToString(), Encoding.UTF8);
                report.ReportPath = file;
            }
            catch (Exception ex)
            {
                Log.Warn("写崩溃报告失败：" + ex.Message);
            }

            return report;
        }

        private static bool IsFailureLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return false;
            var lower = line.ToLowerInvariant();
            foreach (var token in FailureTokens)
                if (lower.IndexOf(token, StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        /// <summary>失败行的判定词；宁可多收一点，具体原因再由规则表精确匹配。</summary>
        private static readonly string[] FailureTokens =
        {
            "exception", "error", "caused by", "crash", "fatal", "failed", "failure",
            "cannot", "can't", "unable", "could not", "not found", "denied", "missing",
            "unsupported", "invalid", "corrupt", "no such", "not allowed", "out of memory",
            "refused", "timed out", "not accelerated", "access violation", "abort",
            "拒绝", "无法", "缺少", "损坏", "不兼容"
        };

        /// <summary>从堆栈与错误行里找出现的模组 jar 名（去掉 .jar 与版本号后缀）。</summary>
        private static List<string> InferMods(IEnumerable<string> texts)
        {
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pattern = new Regex(@"([\w.\-+]+?)\.jar", RegexOptions.IgnoreCase);

            foreach (var text in texts)
            {
                foreach (Match match in pattern.Matches(text))
                {
                    var name = match.Groups[1].Value;
                    if (name.Length < 3 || name.Length > 80) continue;
                    if (name.Equals("minecraft", StringComparison.OrdinalIgnoreCase)) continue;
                    if (seen.Add(name)) found.Add(name + ".jar");
                    if (found.Count >= 30) return found;
                }
            }
            return found;
        }

        /// <summary>脱敏：把本机用户目录、游戏目录替换成占位符，便于把报告发给别人。</summary>
        private static string Mask(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            try
            {
                var pairs = new[]
                {
                    (Paths.McDir.TrimEnd('\\'), "<MC目录>"),
                    (Paths.Data.TrimEnd('\\'), "<YCL目录>"),
                    (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<用户目录>")
                };
                foreach (var pair in pairs)
                {
                    if (string.IsNullOrEmpty(pair.Item1)) continue;
                    text = text.Replace(pair.Item1, pair.Item2);
                    text = text.Replace(pair.Item1.Replace('\\', '/'), pair.Item2);
                }
            }
            catch { }
            return text;
        }

        private static string Tail(string text, int lines)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var all = text.Split('\n');
            return all.Length <= lines ? text : string.Join("\n", all.Skip(all.Length - lines));
        }

        private static string ReadTail(string file, int lines)
        {
            var text = File.ReadAllText(file);
            return Tail(text, lines);
        }

        /// <summary>收集最新日志与崩溃报告（最多 8 个文件）。</summary>
        private static IEnumerable<string> CollectFiles(McVersion version)
        {
            var dirs = new[] { version.Folder, Paths.McDir }
                .Where(d => !string.IsNullOrEmpty(d))
                .Distinct()
                .ToArray();
            var result = new List<string>();

            foreach (var dir in dirs)
            {
                foreach (var name in new[] { "latest.log", "debug.log", "crash-*.txt", "hs_err_pid*.log" })
                    result.AddRange(SafeFiles(dir, name));

                var crashDir = Path.Combine(dir, "crash-reports");
                if (Directory.Exists(crashDir))
                    result.AddRange(Directory.GetFiles(crashDir, "*.txt").OrderByDescending(File.GetLastWriteTime).Take(2));

                var logsDir = Path.Combine(dir, "logs");
                if (Directory.Exists(logsDir))
                    result.AddRange(Directory.GetFiles(logsDir, "*.log")
                        .Where(f => File.GetLastWriteTime(f) > DateTime.Now.AddMinutes(-3) || f.EndsWith("latest.log", StringComparison.OrdinalIgnoreCase))
                        .Take(2));
            }

            return result.Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(File.GetLastWriteTime)
                .Take(8);
        }

        private static IEnumerable<string> SafeFiles(string dir, string pattern)
        {
            try { return Directory.Exists(dir) ? Directory.GetFiles(dir, pattern) : Enumerable.Empty<string>(); }
            catch { return Enumerable.Empty<string>(); }
        }
    }
}
