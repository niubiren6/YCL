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
    /// 崩溃分析。整体结构对齐 PCL ModCrash.vb：
    ///   步骤 1 收集日志 → 步骤 2 按文件类型分类并截取头尾 → 步骤 3 分层匹配 → 步骤 4 输出报告。
    /// 与旧实现的关键差别：
    ///   · 日志按 hs_err / crash-report / latest.log / debug.log 分类，各自用不同规则匹配，
    ///     不再把所有文本混在一起（混在一起会让崩溃报告里的 System Details 噪声干扰匹配）；
    ///   · 采用 PCL 的短路顺序：Crit1（精准）命中即停 → Crit2 → 堆栈分析 → Crit3，
    ///     不再把三层结果全部叠加（叠加会让「空指针」这类低置信度原因污染结论）；
    ///   · 补上堆栈关键字提取 + Mod 名反查，能定位到具体 jar；
    ///   · 支持把启动器捕获到的游戏 stdout 一并纳入分析（PCL 的 RawOutput.log）。
    /// </summary>
    public static class CrashAnalyzer
    {
        // ====================================================================
        //  通用规则表（YCL 原有，覆盖 PCL 没有的广谱场景；仅在 PCL 四层都没命中时兜底）
        // ====================================================================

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

        // ====================================================================
        //  步骤 1 / 2：收集与分类（PCL ModCrash.vb:21-330）
        // ====================================================================

        private enum LogKind
        {
            HsErr,
            CrashReport,
            McLog,
            ExtraLog,
            ExtraReport
        }

        /// <summary>按 PCL Prepare() 分类后的四类分析文本。</summary>
        private sealed class PreparedLogs
        {
            public string Mc;
            public string McDebug;
            public string Hs;
            public string Crash;
            public readonly List<string> Files = new List<string>();
            public string DirectFile;

            public string All => (Mc ?? McDebug ?? "") + (Hs ?? "") + (Crash ?? "");
            public bool Any => Mc != null || Hs != null || Crash != null;
        }

        /// <summary>直接分析一段日志文本（自检与「粘贴日志分析」用）。</summary>
        public static Report AnalyzeText(string text, string name = "latest.log", McVersion version = null)
        {
            var raw = new List<KeyValuePair<string, string[]>>
            {
                new KeyValuePair<string, string[]>(name ?? "latest.log", SplitLines(text))
            };
            return Build(Prepare(raw), version);
        }

        /// <summary>分析某个版本最近一次启动的日志。</summary>
        /// <param name="stdout">启动器捕获到的游戏输出（PCL 的 RawOutput.log）。</param>
        public static Report Analyze(McVersion version, IList<string> stdout = null)
        {
            var raw = new List<KeyValuePair<string, string[]>>();
            foreach (var file in CollectFiles(version))
            {
                try { raw.Add(new KeyValuePair<string, string[]>(file, File.ReadAllLines(file))); }
                catch (Exception ex) { Log.Warn($"读取日志失败 {file}：{ex.Message}"); }
            }
            if (stdout != null && stdout.Count > 0)
                raw.Add(new KeyValuePair<string, string[]>("游戏崩溃前的输出.log", stdout.ToArray()));

            return Build(Prepare(raw), version);
        }

        /// <summary>导入外部日志或压缩包分析（文档 §9.6 的 Import）。</summary>
        public static Report AnalyzeFiles(IEnumerable<string> paths, McVersion version = null)
        {
            var raw = new List<KeyValuePair<string, string[]>>();
            foreach (var path in paths)
            {
                try
                {
                    if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        using (var zip = ZipFile.OpenRead(path))
                        {
                            var entries = zip.Entries
                                .Where(e => e.Length > 0 &&
                                            (e.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
                                             e.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
                                .OrderByDescending(e => e.Length)
                                .Take(8);
                            foreach (var entry in entries)
                            {
                                using (var reader = new StreamReader(entry.Open(), Encoding.UTF8, true))
                                    raw.Add(new KeyValuePair<string, string[]>(
                                        entry.Name, SplitLines(reader.ReadToEnd())));
                            }
                        }
                    }
                    else if (path.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) ||
                             path.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Warn("暂不支持直接读取 rar/7z，请解压后选择其中的 .log / .txt：" + path);
                    }
                    else
                    {
                        raw.Add(new KeyValuePair<string, string[]>(Path.GetFileName(path), File.ReadAllLines(path)));
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"读取导入日志失败 {path}：{ex.Message}");
                }
            }
            return Build(Prepare(raw), version);
        }

        private static string[] SplitLines(string text)
            => (text ?? "").Replace("\r\n", "\n").Split('\n');

        /// <summary>
        /// PCL ModCrash.vb:139-302：按文件名分类，只保留最新的 hs_err / crash-report，
        /// Minecraft 日志取头尾并去重去空行。
        /// </summary>
        private static PreparedLogs Prepare(List<KeyValuePair<string, string[]>> raw)
        {
            var logs = new PreparedLogs();
            var all = new List<KeyValuePair<LogKind, KeyValuePair<string, string[]>>>();

            foreach (var file in raw)
            {
                if (file.Value == null || file.Value.Length == 0) continue;
                var name = Path.GetFileName(file.Key ?? "").ToLowerInvariant();
                LogKind kind;
                if (name.StartsWith("hs_err", StringComparison.Ordinal)) kind = LogKind.HsErr;
                else if (name.StartsWith("crash-", StringComparison.Ordinal)) kind = LogKind.CrashReport;
                else if (name == "latest.log" || name == "latest log.txt" || name == "debug.log" ||
                         name == "debug log.txt" || name == "游戏崩溃前的输出.txt" || name == "rawoutput.log" ||
                         name == "游戏崩溃前的输出.log")
                    kind = LogKind.McLog;
                else if (name.EndsWith(".log", StringComparison.Ordinal)) kind = LogKind.ExtraLog;
                else if (name.EndsWith(".txt", StringComparison.Ordinal)) kind = LogKind.ExtraReport;
                else continue;

                all.Add(new KeyValuePair<LogKind, KeyValuePair<string, string[]>>(kind, file));
                if (kind == LogKind.HsErr || kind == LogKind.CrashReport)
                {
                    if (logs.DirectFile == null) logs.DirectFile = file.Key;
                }
                else if (kind == LogKind.McLog) logs.DirectFile = file.Key;
            }

            // PCL:183-186 只有额外日志时，把它们当作 Minecraft 日志分析
            if (all.Count > 0 && all.All(p => p.Key == LogKind.ExtraLog))
                all = all.Select(p => new KeyValuePair<LogKind, KeyValuePair<string, string[]>>(LogKind.McLog, p.Value)).ToList();

            // hs_err / crash-report 只取最新的一个（PCL:199-221）
            var hs = all.Where(p => p.Key == LogKind.HsErr).Select(p => p.Value).LastOrDefault();
            if (hs.Value != null)
            {
                logs.Files.Add(hs.Key);
                logs.Hs = GetHeadTailLines(hs.Value, 200, 100);
            }
            var crash = all.Where(p => p.Key == LogKind.CrashReport).Select(p => p.Value).LastOrDefault();
            if (crash.Value != null)
            {
                logs.Files.Add(crash.Key);
                logs.Crash = GetHeadTailLines(crash.Value, 300, 700);
            }

            // Minecraft 日志：优先启动器捕获的输出，其次 latest.log，再次 debug.log（PCL:222-280）
            var mcFiles = all.Where(p => p.Key == LogKind.McLog).Select(p => p.Value).ToList();
            foreach (var f in mcFiles) logs.Files.Add(f.Key);

            var byName = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in mcFiles) byName[Path.GetFileName(f.Key ?? "").ToLowerInvariant()] = f.Value;

            var mc = new StringBuilder();
            foreach (var preferred in new[] { "游戏崩溃前的输出.log", "rawoutput.log", "游戏崩溃前的输出.txt" })
            {
                if (!byName.ContainsKey(preferred)) continue;
                mc.Append(GetHeadTailLines(byName[preferred], 0, 500));
                break;
            }
            foreach (var preferred in new[] { "latest.log", "latest log.txt" })
            {
                if (!byName.ContainsKey(preferred)) continue;
                mc.Append(GetHeadTailLines(byName[preferred], 1500, 500));
                break;
            }
            foreach (var preferred in new[] { "debug.log", "debug log.txt" })
            {
                if (!byName.ContainsKey(preferred)) continue;
                logs.McDebug = GetHeadTailLines(byName[preferred], 1000, 0);
                break;
            }

            if (mc.Length == 0)
            {
                if (!string.IsNullOrEmpty(logs.McDebug)) mc.Append(logs.McDebug);
                else if (mcFiles.Count > 0) mc.Append(GetHeadTailLines(mcFiles[0].Value, 1500, 500));
            }
            if (mc.Length > 0) logs.Mc = mc.ToString();

            // 额外日志只输出报告，不参与分析（PCL:282-287）
            foreach (var f in all.Where(p => p.Key == LogKind.ExtraLog || p.Key == LogKind.ExtraReport))
                logs.Files.Add(f.Value.Key);

            return logs;
        }

        /// <summary>
        /// PCL ModCrash.vb:306-330：输出头尾若干行，统一行尾、删除空行和重复行。
        /// 崩溃的关键信息往往既在开头（环境）也在结尾（堆栈），只取尾部会丢掉一半。
        /// </summary>
        private static string GetHeadTailLines(string[] raw, int headLines, int tailLines)
        {
            if (raw == null || raw.Length == 0) return "";
            if (raw.Length <= headLines + tailLines)
                return string.Join("\n", raw.Where(l => !string.IsNullOrEmpty(l)).Distinct()) + "\n";

            var lines = new List<string>();
            var viewed = 0;
            var realHead = 0;
            for (; viewed < raw.Length; viewed++)
            {
                if (lines.Contains(raw[viewed])) continue;
                realHead++;
                lines.Add(raw[viewed]);
                if (realHead >= headLines) break;
            }
            var realTail = 0;
            for (var i = raw.Length - 1; i > viewed && realTail < tailLines; i--)
            {
                if (lines.Contains(raw[i])) continue;
                realTail++;
                lines.Insert(Math.Min(realHead, lines.Count), raw[i]);
            }

            var builder = new StringBuilder();
            foreach (var line in lines)
            {
                if (line.Length == 0) continue;
                builder.Append(line).Append('\n');
            }
            return builder.ToString();
        }

        // ====================================================================
        //  步骤 3：分层匹配（PCL ModCrash.vb:391-733）
        // ====================================================================

        private sealed class Reason
        {
            public string Name;
            public readonly List<string> Extra = new List<string>();
        }

        private sealed class Analysis
        {
            public readonly List<Reason> Reasons = new List<Reason>();
            public PreparedLogs Logs;

            public bool Any => Reasons.Count > 0;

            public void Append(string name, params string[] extra)
            {
                var reason = Reasons.FirstOrDefault(r => r.Name == name);
                if (reason == null)
                {
                    reason = new Reason { Name = name };
                    Reasons.Add(reason);
                }
                foreach (var e in extra)
                    if (!string.IsNullOrWhiteSpace(e) && !reason.Extra.Contains(e))
                        reason.Extra.Add(e.Trim());
            }
        }

        private static Analysis AnalyzeCore(PreparedLogs logs)
        {
            var a = new Analysis { Logs = logs };

            // PCL:474-584 精准匹配，中/高优先级；命中即短路
            AnalyzeCrit1(a);
            if (a.Any) return a;

            // PCL:589-645 精准匹配，次优先级；命中即短路
            AnalyzeCrit2(a);
            if (a.Any) return a;

            // PCL:401-436 堆栈分析（只在装了 Mod 加载器时进行）
            if (logs.All.IndexOf("orge", StringComparison.Ordinal) >= 0 ||
                logs.All.IndexOf("abric", StringComparison.Ordinal) >= 0 ||
                logs.All.IndexOf("uilt", StringComparison.Ordinal) >= 0 ||
                logs.All.IndexOf("iteloader", StringComparison.Ordinal) >= 0)
            {
                var keywords = new List<string>();
                if (logs.Crash != null)
                    keywords.AddRange(AnalyzeStackKeyword(BeforeFirst(logs.Crash, "System Details")));
                if (logs.Mc != null)
                {
                    foreach (Match m in Regex.Matches(logs.Mc, @"/FATAL\] .+?(?=[\n]+\[)", RegexOptions.Singleline))
                        keywords.AddRange(AnalyzeStackKeyword(m.Value));
                    if (logs.Mc.Contains("Unreported exception thrown!"))
                        keywords.AddRange(AnalyzeStackKeyword(Between(logs.Mc, "Unreported exception thrown!", "at oolloo.jlw.Wrapper")));
                }
                if (logs.Hs != null)
                    keywords.AddRange(AnalyzeStackKeyword(Between(logs.Hs, "T H R E A D", "Registers:")));

                keywords = keywords.Distinct().ToList();
                if (keywords.Count > 0)
                {
                    var names = AnalyzeModName(a, keywords);
                    if (names == null) a.Append("堆栈分析发现关键字", keywords.ToArray());
                    else a.Append("堆栈分析发现Mod名称", names.ToArray());
                    return a;
                }
            }

            // PCL:649-670 精准匹配，低优先级
            AnalyzeCrit3(a);
            return a;
        }

        /// <summary>PCL ModCrash.vb:474-584。</summary>
        private static void AnalyzeCrit1(Analysis a)
        {
            var logs = a.Logs;

            if (!logs.Any)
            {
                a.Append("没有可用的分析文件");
                return;
            }

            // ---------- 崩溃报告 ----------
            if (logs.Crash != null)
            {
                var c = logs.Crash;
                if (c.Contains("Unable to make protected final java.lang.Class java.lang.ClassLoader.defineClass"))
                    a.Append("Java版本过高");
                if (c.Contains("maximum id range exceeded")) a.Append("Mod过多导致超出ID限制");
                if (c.Contains("java.lang.OutOfMemoryError")) a.Append("内存不足");
                if (c.Contains("Pixel format not accelerated")) a.Append("显卡驱动不支持导致无法设置像素格式");
                if (c.Contains("Manually triggered debug crash")) a.Append("玩家手动触发调试崩溃");
                if (c.Contains("has mods that were not found") &&
                    Regex.IsMatch(c, @"The Mod File [^\n]+optifine\\OptiFine[^\n]+ has mods that were not found"))
                    a.Append("OptiFine与Forge不兼容");

                if (c.Contains("-- MOD "))
                {
                    var modPart = Between(c, "-- MOD ", "Failure message:");
                    if (modPart.IndexOf(".jar", StringComparison.OrdinalIgnoreCase) >= 0)
                        a.Append("确定Mod导致游戏崩溃", Seek(c, @"(?<=Mod File: ).+"));
                    else
                        a.Append("Mod加载器报错", Seek(c, @"(?<=Failure message: )[\w\W]+?(?=\tMod)"));
                }
                if (c.Contains("Multiple entries with same key: "))
                    a.Append("确定Mod导致游戏崩溃", TryAnalyzeModName(a, Seek(c, @"(?<=Multiple entries with same key: )[^=]+")));
                if (c.Contains("LoaderExceptionModCrash: Caught exception from "))
                    a.Append("确定Mod导致游戏崩溃", TryAnalyzeModName(a, Seek(c, @"(?<=LoaderExceptionModCrash: Caught exception from )[^\n]+")));
                if (c.Contains("Failed loading config file "))
                {
                    var extra = new List<string>(
                        TryAnalyzeModName(a, Seek(c, @"(?<=Failed loading config file .+ for modid )[^\n]+")));
                    var configFile = Seek(c, @"(?<=Failed loading config file ).+(?= of type)");
                    if (!string.IsNullOrEmpty(configFile)) extra.Add(configFile);
                    a.Append("Mod配置文件导致游戏崩溃", extra.ToArray());
                }
            }

            // ---------- 游戏日志 ----------
            if (logs.Mc != null)
            {
                var m = logs.Mc;
                if (m.Contains("Unrecognized option:")) a.Append("Java虚拟机参数有误");
                if (m.Contains("Found multiple arguments for option fml.forgeVersion, but you asked for only one"))
                    a.Append("版本Json中存在多个Forge");
                if (m.Contains("The driver does not appear to support OpenGL")) a.Append("显卡不支持OpenGL");
                if (m.Contains("java.lang.ClassCastException: java.base/jdk") ||
                    m.Contains("java.lang.ClassCastException: class jdk.")) a.Append("使用JDK");

                // PCL:495-500：这几条 NoSuchMethodError 都是 OptiFine 与 Forge 不兼容的固定特征
                foreach (var signature in new[]
                {
                    "java.lang.NoSuchMethodError: 'void net.minecraft.client.renderer.texture.SpriteContents.<init>",
                    "java.lang.NoSuchMethodError: 'java.lang.String com.mojang.blaze3d.systems.RenderSystem.getBackendDescription",
                    "java.lang.NoSuchMethodError: 'void net.minecraft.client.renderer.block.model.BakedQuad.<init>",
                    "java.lang.NoSuchMethodError: 'void net.minecraftforge.client.gui.overlay.ForgeGui.renderSelectedItemName",
                    "java.lang.NoSuchMethodError: 'void net.minecraft.server.level.DistanceManager",
                    "java.lang.NoSuchMethodError: 'net.minecraft.network.chat.FormattedText net.minecraft.client.gui.Font.ellipsize"
                })
                    if (m.Contains(signature)) a.Append("OptiFine与Forge不兼容");

                if (m.Contains("Open J9 is not supported") || m.Contains("OpenJ9 is incompatible") ||
                    m.Contains(".J9VMInternals.")) a.Append("使用OpenJ9");
                if (m.Contains("java.lang.NoSuchFieldException: ucp") ||
                    m.Contains("because module java.base does not export") ||
                    m.Contains("java.lang.ClassNotFoundException: jdk.nashorn.api.scripting.NashornScriptEngineFactory") ||
                    m.Contains("java.lang.ClassNotFoundException: java.lang.invoke.LambdaMetafactory"))
                    a.Append("Java版本过高");
                if (m.Contains("The directories below appear to be extracted jar files. Fix this before you continue.") ||
                    m.Contains("Extracted mod jars found, loading will NOT continue"))
                    a.Append("Mod文件被解压");
                if (m.Contains("java.lang.ClassNotFoundException: org.spongepowered.asm.launch.MixinTweaker"))
                    a.Append("MixinBootstrap缺失");
                if (m.Contains("Couldn't set pixel format")) a.Append("显卡驱动不支持导致无法设置像素格式");
                if (m.Contains("java.lang.OutOfMemoryError") || m.Contains("an out of memory error"))
                    a.Append("内存不足");
                if (m.Contains("java.lang.RuntimeException: Shaders Mod detected. Please remove it, OptiFine has built-in support for shaders."))
                    a.Append("ShadersMod与OptiFine同时安装");
                if (m.Contains("java.lang.NoSuchMethodError: sun.security.util.ManifestEntryVerifier") ||
                    m.Contains("java.lang.NoSuchMethodError: 'void sun.security.util.ManifestEntryVerifier"))
                    a.Append("低版本Forge与高版本Java不兼容");
                if (m.Contains("1282: Invalid operation")) a.Append("光影或资源包导致OpenGL1282错误");
                if (m.Contains("signer information does not match signer information of other classes in the same package"))
                    a.Append("文件或内容校验失败", Seek(m, @"(?<=class "")[^']+(?=""'s signer information)"));
                if (m.Contains("Maybe try a lower resolution resourcepack?")) a.Append("材质过大或显卡配置不足");
                if (m.Contains("java.lang.NoSuchMethodError: net.minecraft.world.server.ChunkManager$ProxyTicketManager.shouldForceTicks(J)Z") &&
                    m.Contains("OptiFine")) a.Append("OptiFine导致无法加载世界");
                if (m.Contains("com.electronwill.nightconfig.core.io.ParsingException: Not enough data available") &&
                    !a.Reasons.Any(r => r.Name == "Mod配置文件导致游戏崩溃"))
                    a.Append("NightConfig的Bug");
                if (m.Contains("Cannot find launch target fmlclient, unable to launch") ||
                    (m.Contains("Invalid paths argument, contained no existing paths") &&
                     m.Contains("libraries\net\\minecraftforge\\fmlcore")))
                    a.Append("Forge安装不完整");
                if (m.Contains("Invalid module name: '' is not a Java identifier")) a.Append("Mod名称包含特殊字符");
                if (m.Contains("has been compiled by a more recent version of the Java Runtime (class file version 55.0), this version of the Java Runtime only recognizes class file versions up to") ||
                    m.Contains("java.lang.RuntimeException: java.lang.NoSuchMethodException: no such method: sun.misc.Unsafe.defineAnonymousClass(Class,byte[],Object[])Class/invokeVirtual") ||
                    m.Contains("java.lang.IllegalArgumentException: The requested compatibility level JAVA_11 could not be set. Level is not supported by the active JRE or ASM version"))
                    a.Append("Mod需要Java11");
                if (m.Contains("Unsupported class file major version") ||
                    m.Contains("Unsupported major.minor version") ||
                    m.Contains("Level is not supported by the active JRE or ASM version"))
                    a.Append("Java版本不兼容");
                if (m.Contains("Invalid maximum heap size")) a.Append("使用32位Java导致JVM无法分配足够多的内存");
                if (m.Contains("Could not reserve enough space"))
                {
                    // PCL:528-534：1048576KB 是 32 位 Java 的固定特征，其余按内存不足处理
                    if (m.Contains("for 1048576KB object heap")) a.Append("使用32位Java导致JVM无法分配足够多的内存");
                    else a.Append("内存不足");
                }

                if (m.Contains("Caught exception from "))
                    a.Append("确定Mod导致游戏崩溃", TryAnalyzeModName(a, Seek(m, @"(?<=Caught exception from )[^\n]+?")));

                if (m.Contains("DuplicateModsFoundException"))
                    a.Append("Mod重复安装", SearchAll(m, @"(?<=\n\t[\w]+ : [A-Z]:[^\n]+(/|\\))[^/\\\n]+?.jar").ToArray());
                if (m.Contains("Found a duplicate mod"))
                    a.Append("Mod重复安装", SearchAll(Seek(m, @"Found a duplicate mod[^\n]+") ?? "", @"[^\\/]+.jar").ToArray());
                if (m.Contains("Found duplicate mods"))
                    a.Append("Mod重复安装", SearchAll(m, @"(?<=Mod ID: ')\w+?(?=' from mod files:)").Distinct().ToArray());
                if (m.Contains("ModResolutionException: Duplicate"))
                    a.Append("Mod重复安装", SearchAll(Seek(m, @"ModResolutionException: Duplicate[^\n]+") ?? "", @"[^\\/]+.jar").ToArray());

                if (m.Contains("Incompatible mods found!"))
                {
                    var raw = Seek(m, @"(?<=Incompatible mods found![\s\S]+: )[\s\S]+?(?=\tat )") ?? "";
                    raw = BeforeFirst(raw, "更多信息：")
                        .Replace("Some of your mods are incompatible with the game or each other!", "")
                        .Trim('\r', '\n', ' ', '\t');
                    a.Append("Mod互不兼容", raw);
                }

                if (m.Contains("Missing or unsupported mandatory dependencies:"))
                {
                    var deps = SearchAll(m, @"(?<=Missing or unsupported mandatory dependencies:)([\n\r]+\t(.*))+",
                            RegexOptions.IgnoreCase)
                        .Select(s => s.Trim('\r', '\n', '\t', ' '))
                        .Distinct()
                        .ToArray();
                    a.Append("Mod缺少前置或MC版本错误", deps);
                }
            }

            // ---------- 虚拟机日志 ----------
            if (logs.Hs != null)
            {
                var h = logs.Hs;
                if (h.Contains("The system is out of physical RAM or swap space") || h.Contains("Out of Memory Error"))
                    a.Append("内存不足");
                if (h.Contains("EXCEPTION_ACCESS_VIOLATION"))
                {
                    if (h.Contains("# C  [ig")) a.Append("Intel驱动不兼容导致EXCEPTION_ACCESS_VIOLATION");
                    if (h.Contains("# C  [atio")) a.Append("AMD驱动不兼容导致EXCEPTION_ACCESS_VIOLATION");
                    if (h.Contains("# C  [nvoglv")) a.Append("Nvidia驱动不兼容导致EXCEPTION_ACCESS_VIOLATION");
                }
            }
        }

        /// <summary>PCL ModCrash.vb:589-645。</summary>
        private static void AnalyzeCrit2(Analysis a)
        {
            var logs = a.Logs;

            bool MixinAnalyze(string text)
            {
                var isMixin = text.Contains("Mixin prepare failed ") || text.Contains("Mixin apply failed ") ||
                              text.Contains("MixinApplyError") || text.Contains("MixinTransformerError") ||
                              text.Contains("mixin.injection.throwables.") || text.Contains(".json] FAILED during )");
                if (!isMixin) return false;

                var modName = Seek(text, @"(?<=from mod )[^.\/ ]+(?=\] from)")
                              ?? Seek(text, @"(?<=for mod )[^.\/ ]+(?= failed)");
                if (modName != null)
                {
                    a.Append("ModMixin失败", TryAnalyzeModName(a, modName));
                    return true;
                }
                foreach (var jsonName in SearchAll(text, @"(?<=^[^\t]+[ \[{(])[^ \[{(]+\.[^ ]+(?=\.json)",
                             RegexOptions.Multiline))
                {
                    a.Append("ModMixin失败", TryAnalyzeModName(a,
                        jsonName.Replace("mixins", "mixin").Replace(".mixin", "").Replace("mixin.", "")));
                    return true;
                }
                a.Append("ModMixin失败");
                return true;
            }

            if (logs.Mc != null)
            {
                var m = logs.Mc;
                var isMixin = MixinAnalyze(m);
                if (m.Contains("An exception was thrown, the game will display an error screen and halt."))
                    a.Append("Forge报错", Seek(m, @"(?<=the game will display an error screen and halt.[\n\r]+[^\n]+?Exception: )[\s\S]+?(?=\n\tat)"));

                foreach (var marker in new[]
                {
                    "A potential solution has been determined:",
                    "A potential solution has been determined, this may resolve your problem:",
                    "确定了一种可能的解决方法，这样做可能会解决你的问题："
                })
                {
                    if (!m.Contains(marker)) continue;
                    var block = Seek(m, "(?<=" + Regex.Escape(marker) + "\n)(\\s+ - [^\n]+\n)+") ?? "";
                    a.Append("Fabric报错并给出解决方案", string.Join("\n", SearchAll(block, @"(?<=\s+)[^\n]+")));
                }

                // PCL:626：在 #3104 的情况下这一句会把 OptiFabric 的 Mixin 失败错判为 Fabric 加载失败
                if (!isMixin && m.Contains("due to errors, provided by "))
                    a.Append("确定Mod导致游戏崩溃", TryAnalyzeModName(a, Seek(m, @"(?<=due to errors, provided by ')[^']+")));
            }

            if (logs.Crash != null)
            {
                var c = logs.Crash;
                MixinAnalyze(c);
                if (c.Contains("Suspected Mod"))
                {
                    var suspectsRaw = Between(c, "Suspected Mod", "Stacktrace");
                    if (!suspectsRaw.TrimStart().StartsWith("s: None", StringComparison.OrdinalIgnoreCase))
                    {
                        var suspects = SearchAll(suspectsRaw, @"(?<=\n\t[^(\t]+\()[^)\n]+");
                        if (suspects.Count > 0)
                            a.Append("怀疑Mod导致游戏崩溃", TryAnalyzeModName(a, suspects.ToArray()));
                    }
                }
            }
        }

        /// <summary>PCL ModCrash.vb:649-670。</summary>
        private static void AnalyzeCrit3(Analysis a)
        {
            var logs = a.Logs;

            if (logs.Mc != null)
            {
                var m = logs.Mc;
                // 极短的程序输出：既没有堆栈也没有 INFO 行，且没有其他日志可参考
                if (!(m.Contains("at net.") || m.Contains("INFO]")) &&
                    logs.Hs == null && logs.Crash == null && m.Length < 100)
                    a.Append("极短的程序输出", m.Trim());
                if (m.Contains("Mod resolution failed")) a.Append("Mod加载器报错");
                // Mixin 失败会导致大量 Mod 实例创建失败，所以放在低优先级（PCL:659）
                if (m.Contains("Failed to create mod instance."))
                    a.Append("Mod初始化失败", TryAnalyzeModName(a,
                        Seek(m, @"(?<=Failed to create mod instance. ModID: )[^,]+")
                        ?? Seek(m, @"(?<=Failed to create mod instance. ModId )[^\n]+(?= for )")));
            }

            if (logs.Crash != null)
            {
                var c = logs.Crash;
                if (c.Contains("\tBlock location: World: "))
                    a.Append("特定方块导致崩溃",
                        (Seek(c, @"(?<=\tBlock: Block\{)[^\}]+") ?? "") + " " +
                        (Seek(c, @"(?<=\tBlock location: World: )\([^\)]+\)") ?? ""));
                if (c.Contains("\tEntity's Exact location: "))
                    a.Append("特定实体导致崩溃",
                        (Seek(c, @"(?<=\tEntity Type: )[^\n]+(?= \()") ?? "") + "（" +
                        (Seek(c, @"(?<=\tEntity's Exact location: )[^\n]+") ?? "").TrimEnd('\r', '\n') + "）");
            }
        }

        // ---------- 堆栈分析（PCL ModCrash.vb:674-854） ----------

        private static readonly string[] IgnoreStackPrefixes =
        {
            "java", "sun", "javax", "jdk", "oolloo",
            "org.lwjgl", "com.sun", "net.minecraftforge", "paulscode.sound", "com.mojang",
            "net.minecraft", "cpw.mods", "com.google", "org.apache", "org.spongepowered",
            "net.fabricmc", "com.mumfrey", "com.electronwill.nightconfig", "it.unimi.dsi",
            "MojangTricksIntelDriversForPerformance_javaw"
        };

        private static readonly HashSet<string> IgnoreWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "com", "org", "net", "asm", "fml", "mod", "jar", "sun", "lib", "map", "gui", "dev", "nio",
            "api", "dsi", "top", "mcp", "core", "init", "mods", "main", "file", "game", "load", "read",
            "done", "util", "tile", "item", "base", "fake", "oshi", "impl", "data", "pool", "task",
            "forge", "setup", "block", "model", "mixin", "event", "unimi", "netty", "world", "lwjgl",
            "fakes", "fabric", "gitlab", "common", "server", "config", "mixins", "compat", "loader",
            "launch", "script", "entity", "assist", "client", "plugin", "modapi", "mojang", "shader",
            "events", "github", "recipe", "render", "packet", "preinit", "preload", "machine",
            "reflect", "channel", "general", "handler", "content", "systems", "modules", "service",
            "scripts", "network", "fastutil", "optifine", "internal", "platform", "override",
            "fabricmc", "neoforge", "external", "injection", "listeners", "scheduler", "minecraft",
            "universal", "multipart", "neoforged", "microsoft", "transformer", "transformers",
            "minecraftforge", "blockentity", "spongepowered", "electronwill", "concurrent"
        };

        /// <summary>PCL ModCrash.vb:674-733：从堆栈中提取 Mod ID 关键字。</summary>
        private static List<string> AnalyzeStackKeyword(string errorStack)
        {
            errorStack = "\n" + (errorStack ?? "") + "\n";

            var results = new List<string>();
            results.AddRange(SearchAll(errorStack, @"(?<=\n[^{]+)[a-zA-Z_]+\w+\.[a-zA-Z_]+[\w\.]+(?=\.[\w\.$]+\.)"));
            // Mixin 堆栈形如 xxx.xxx.xxxx$xxxx$xxx
            results.AddRange(SearchAll(errorStack, @"(?<=at [^(]+?\.\w+\$\w+\$)[\w\$]+?(?=\$\w+\()")
                .Select(s => s.Replace("$", ".")));
            results = results.Distinct().ToList();

            var possibleStacks = new List<string>();
            foreach (var stack in results)
            {
                if (IgnoreStackPrefixes.Any(p => stack.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                possibleStacks.Add(stack.Trim());
            }
            possibleStacks = possibleStacks.Distinct().ToList();
            if (possibleStacks.Count == 0) return new List<string>();

            var words = new List<string>();
            foreach (var stack in possibleStacks)
            {
                var parts = stack.Split('.');
                for (var i = 0; i <= Math.Min(3, parts.Length - 1); i++)
                {
                    var word = parts[i];
                    if (word.Length <= 2 || word.StartsWith("func_", StringComparison.OrdinalIgnoreCase)) continue;
                    if (IgnoreWords.Contains(word)) continue;
                    words.Add(word.Trim());
                }
            }
            words = words.Distinct().ToList();
            // PCL:726-730 关键词过多说明匹配出错，不纳入考虑
            return words.Count > 10 ? new List<string>() : words;
        }

        /// <summary>PCL ModCrash.vb:738-839：根据关键字反查实际 Mod 文件名。失败返回 null。</summary>
        private static List<string> AnalyzeModName(Analysis a, IEnumerable<string> keywords)
        {
            var logs = a.Logs;
            var modFileNames = new List<string>();

            var realKeywords = new List<string>();
            foreach (var keyword in keywords)
            {
                if (string.IsNullOrEmpty(keyword)) continue;
                foreach (var sub in keyword.Split('('))
                    realKeywords.Add(sub.Trim(' ', ')'));
            }

            // 从崩溃报告的 Mod 列表里找
            if (logs.Crash != null && logs.Crash.Contains("A detailed walkthrough of the error"))
            {
                var details = logs.Crash.Replace("A detailed walkthrough of the error", "¨");
                var isFabricDetail = details.Contains("Fabric Mods");
                if (isFabricDetail) details = details.Replace("Fabric Mods", "¨");
                details = AfterLast(details, "¨");

                var modNameLines = new List<string>();
                foreach (var line in details.Split('\n'))
                {
                    var jarCount = line.Length - line.Replace(".jar", "").Length;
                    var onlyOneJar = line.IndexOf(".jar", StringComparison.OrdinalIgnoreCase) >= 0 && jarCount == 4;
                    var fabricLine = isFabricDetail && line.StartsWith("\t\t") &&
                                     !Regex.IsMatch(line, @"\t\tfabric[\w-]*: Fabric");
                    if (onlyOneJar || fabricLine) modNameLines.Add(line);
                }

                var hintLines = new List<string>();
                foreach (var keyword in realKeywords)
                {
                    foreach (var modString in modNameLines)
                    {
                        var real = modString.ToLowerInvariant().Replace("_", "");
                        if (!real.Contains(keyword.ToLowerInvariant().Replace("_", ""))) continue;
                        if (real.Contains("minecraft.jar") || real.Contains(" forge-") || real.Contains(" mixin-")) continue;
                        hintLines.Add(modString.Trim('\r', '\n'));
                        break;
                    }
                }
                hintLines = hintLines.Distinct().ToList();

                foreach (var line in hintLines)
                {
                    var name = isFabricDetail
                        ? Seek(line, @"(?<=: )[^\n]+(?= [^\n]+)")
                        : (Seek(line, @"(?<=\()[^\t]+.jar(?=\))|(?<=(\t\t)|(\| ))[^\t\|]+.jar",
                              RegexOptions.IgnoreCase));
                    if (!string.IsNullOrEmpty(name)) modFileNames.Add(name);
                }
            }

            // 从 debug.log 的 "Found valid mod file X.jar with {modid} mods" 里找
            if (logs.McDebug != null)
            {
                var modNameLines = SearchAll(logs.McDebug, @"(?<=valid mod file ).*", RegexOptions.Multiline);
                var hintLines = new List<string>();
                foreach (var keyword in realKeywords)
                    foreach (var modString in modNameLines)
                        if (modString.Contains("{" + keyword + "}")) hintLines.Add(modString);
                hintLines = hintLines.Distinct().ToList();

                foreach (var line in hintLines)
                {
                    var name = Seek(line, @".*(?= with)");
                    if (!string.IsNullOrEmpty(name)) modFileNames.Add(name);
                }
            }

            modFileNames = modFileNames.Distinct().ToList();
            return modFileNames.Count == 0 ? null : modFileNames;
        }

        private static string[] TryAnalyzeModName(Analysis a, string keyword)
        {
            if (string.IsNullOrEmpty(keyword)) return new string[0];
            var names = AnalyzeModName(a, new[] { keyword });
            return names == null ? new[] { keyword.Trim() } : names.ToArray();
        }

        private static string[] TryAnalyzeModName(Analysis a, IEnumerable<string> keywords)
        {
            var list = keywords.Where(k => !string.IsNullOrEmpty(k)).ToList();
            if (list.Count == 0) return new string[0];
            var names = AnalyzeModName(a, list);
            return names == null ? list.ToArray() : names.ToArray();
        }

        // ---------- 文本工具 ----------

        private static string Seek(string text, string pattern, RegexOptions options = RegexOptions.None)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var m = Regex.Match(text, pattern, options);
            return m.Success ? m.Value : null;
        }

        private static List<string> SearchAll(string text, string pattern, RegexOptions options = RegexOptions.None)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(text)) return list;
            foreach (Match m in Regex.Matches(text, pattern, options)) list.Add(m.Value);
            return list;
        }

        private static string Between(string text, string start, string end)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var i = text.IndexOf(start, StringComparison.Ordinal);
            if (i < 0) return "";
            i += start.Length;
            var j = string.IsNullOrEmpty(end) ? -1 : text.IndexOf(end, i, StringComparison.Ordinal);
            return j < 0 ? text.Substring(i) : text.Substring(i, j - i);
        }

        private static string BeforeFirst(string text, string marker)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(marker)) return text ?? "";
            var i = text.IndexOf(marker, StringComparison.Ordinal);
            return i < 0 ? text : text.Substring(0, i);
        }

        private static string AfterLast(string text, string marker)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(marker)) return text ?? "";
            var i = text.LastIndexOf(marker, StringComparison.Ordinal);
            return i < 0 ? text : text.Substring(i + marker.Length);
        }

        // ====================================================================
        //  步骤 4：输出报告
        // ====================================================================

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

        private static Report Build(PreparedLogs logs, McVersion version)
        {
            var report = new Report();
            foreach (var f in logs.Files) report.Files.Add(f);

            if (!logs.Any)
            {
                report.Summary = "没有找到日志文件，无法分析崩溃原因。";
                return report;
            }

            var analysis = AnalyzeCore(logs);

            // PCL 四层都没命中时，用 YCL 的广谱规则表兜底
            if (!analysis.Any)
            {
                var lines = logs.All.Split('\n');
                foreach (var rule in MatchRules(lines))
                    analysis.Append(rule.Name, rule.Advice);
            }

            foreach (var reason in analysis.Reasons)
            {
                var text = DescribeReason(reason, logs, out var suspectMods);
                report.Reasons.Add(text);
                foreach (var mod in suspectMods)
                    if (!report.SuspectMods.Contains(mod)) report.SuspectMods.Add(mod);
            }

            if (report.Reasons.Count == 0)
            {
                report.Reasons.Add(logs.Crash != null
                    ? "找到崩溃报告，但没有匹配到已知特征；请查看报告里的 Description 与堆栈。"
                    : "日志里没有匹配到已知崩溃特征，可能是模组/驱动导致，建议查看 latest.log 末尾。");
            }

            report.Summary = report.Reasons.Count == 1
                ? report.Reasons[0]
                : $"共发现 {report.Reasons.Count} 个可能原因：" + Environment.NewLine +
                  string.Join(Environment.NewLine, report.Reasons.Select(r => "· " + r));

            var main = logs.Mc ?? logs.McDebug ?? logs.Crash ?? logs.Hs ?? "";
            report.Tail = Tail(main, 200);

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

        /// <summary>把 PCL 的 CrashReason 翻译成可操作的中文说明（对照 ModCrash.vb:929-1120）。</summary>
        private static string DescribeReason(Reason reason, PreparedLogs logs, out List<string> suspectMods)
        {
            suspectMods = new List<string>();
            var extra = reason.Extra;
            string Detail(string fallback)
                => extra.Count > 0 ? string.Join("、", extra) : fallback;

            switch (reason.Name)
            {
                case "没有可用的分析文件":
                    return "游戏出现了一些问题，但没能找到相关记录文件，因此无法进行分析。";
                case "Java虚拟机参数有误":
                    return "由于 Java 参数有误，导致游戏无法继续运行。\n请检查版本设置里的「自定义 JVM 参数」和「游戏参数」是否有误。";
                case "Mod文件被解压":
                    return "由于 Mod 文件被解压了，导致游戏无法继续运行。\n直接把整个 Mod 文件放进 mods 文件夹即可，解压后反而会出错。\n请删除 mods 文件夹中已被解压的 Mod，然后再启动游戏。";
                case "内存不足":
                    return "Minecraft 内存不足，导致其无法继续运行。\n可能是电脑内存不足、分配给游戏的内存太少，或配置要求过高。\n请在启动设置中增加为游戏分配的内存，并删除配置要求较高的材质、Mod、光影。";
                case "使用OpenJ9":
                    return "游戏因为使用 OpenJ9 而崩溃了。\n请在版本设置的 Java 选项中改用非 OpenJ9 的 Java（推荐 Adoptium / Oracle），然后再启动游戏。";
                case "使用JDK":
                    return "游戏似乎因为使用 JDK，或 Java 版本过高而崩溃了。\n请在版本设置的 Java 选项中改用 Java 8，然后再启动游戏。";
                case "Java版本过高":
                    return "游戏似乎因为所使用的 Java 版本过高而崩溃了。\n请在版本设置的 Java 选项中改用较低版本的 Java，然后再启动游戏。";
                case "Java版本不兼容":
                    return "游戏不兼容当前使用的 Java。\n请在版本设置的 Java 选项中改用合适版本的 Java（1.16- 用 Java 8，1.17+ 用 Java 17，1.20.5+ 用 Java 21）。";
                case "Mod名称包含特殊字符":
                    return "由于有 Mod 的名称包含特殊字符，导致游戏崩溃。\n请修改 Mod 文件名，让它只包含英文字母、数字、减号（-）、下划线（_）和小数点，然后再启动游戏。";
                case "MixinBootstrap缺失":
                    return "由于缺失 MixinBootstrap，导致游戏崩溃。\n请尝试安装 MixinBootstrap。若安装后依然崩溃，可以尝试在文件名前添加英文感叹号。";
                case "使用32位Java导致JVM无法分配足够多的内存":
                    suspectMods.AddRange(extra);
                    return Environment.Is64BitOperatingSystem
                        ? "似乎正在使用 32 位 Java，这会导致 Minecraft 无法使用所需的内存，进而造成崩溃。\n请在版本设置里改用 64 位的 Java 再启动游戏。"
                        : "正在使用 32 位的操作系统，这会导致 Minecraft 无法使用所需的内存，进而造成崩溃。\n可能只能重装 64 位的操作系统来解决此问题。";
                case "Mod缺少前置或MC版本错误":
                    return "由于未安装正确的前置 Mod，导致游戏退出。" +
                           (extra.Count > 0 ? "\n缺失的依赖项：\n - " + string.Join("\n - ", extra) : "") +
                           "\n请根据上述信息安装对应前置，看不懂英文可以使用翻译软件。";
                case "堆栈分析发现关键字":
                    return "游戏遇到了一些问题，为此找到了可疑的关键词：" + Detail("（无）") +
                           "。\n如果你知道某个关键词对应的 Mod，那么有可能就是它引起的错误。";
                case "堆栈分析发现Mod名称":
                case "怀疑Mod导致游戏崩溃":
                    suspectMods.AddRange(extra);
                    return "怀疑以下 Mod 导致了游戏出错，但不能完全确定：\n - " + string.Join("\n - ", extra) +
                           "\n可以尝试依次禁用上述 Mod，然后观察游戏是否还会崩溃。";
                case "确定Mod导致游戏崩溃":
                    suspectMods.AddRange(extra);
                    return "以下 Mod 导致了游戏出错：\n - " + string.Join("\n - ", extra) +
                           "\n可以尝试禁用上述 Mod，然后观察游戏是否还会崩溃。";
                case "ModMixin失败":
                    suspectMods.AddRange(extra);
                    return (extra.Count == 0
                               ? "部分 Mod 注入失败，导致游戏出错。"
                               : "以下 Mod 注入失败，导致游戏出错：\n - " + string.Join("\n - ", extra)) +
                           "\n这一般代表着它们与其他 Mod 或当前环境不兼容，或是存在 Bug。可以逐步禁用 Mod 定位。";
                case "Mod配置文件导致游戏崩溃":
                    suspectMods.AddRange(extra.Take(1));
                    return extra.Count >= 2
                        ? $"名为 {extra[0]} 的 Mod 导致了游戏出错：\n其配置文件 {extra[1]} 存在异常，无法读取。\n删除该配置文件（会重置该 Mod 的设置）后重试。"
                        : $"名为 {Detail("某个")} 的 Mod 配置文件损坏，导致游戏出错。\n删除对应配置文件后重试。";
                case "Mod初始化失败":
                    suspectMods.AddRange(extra);
                    return "以下 Mod 初始化失败，导致游戏无法继续加载：\n - " + string.Join("\n - ", extra) +
                           "\n可以尝试禁用上述 Mod，然后观察游戏是否还会崩溃。";
                case "特定方块导致崩溃":
                    return "游戏似乎因为方块 " + Detail("（未知）") + " 出现了问题。\n可以创建一个新世界观察：若新世界正常，则是该方块导致出错，需要用命令或工具删除它。";
                case "特定实体导致崩溃":
                    return "游戏因为实体 " + Detail("（未知）") + " 导致了崩溃。";
                case "Mod重复安装":
                    suspectMods.AddRange(extra);
                    return (extra.Count >= 2
                               ? "重复安装了多个相同的 Mod：\n - " + string.Join("\n - ", extra)
                               : "可能重复安装了多个相同的 Mod，导致游戏出错。") +
                           "\n每个 Mod 只能出现一次，请删除重复的 Mod，然后再启动游戏。";
                case "OptiFine与Forge不兼容":
                    return "由于 OptiFine 与当前版本的 Forge 不兼容，导致了游戏崩溃。\n请前往 OptiFine 官网（https://optifine.net/downloads）查看它所兼容的 Forge 版本，并严格按对应版本重新安装。";
                case "ShadersMod与OptiFine同时安装":
                    return "无需同时安装 OptiFine 和 Shaders Mod，OptiFine 已经集成了 Shaders Mod 的功能。\n删除 Shaders Mod 后，游戏即可正常运行。";
                case "低版本Forge与高版本Java不兼容":
                    return "由于低版本 Forge 与当前 Java 不兼容，导致了游戏崩溃。\n请尝试：更新 Forge 到 36.2.26 或更高版本，或换用版本低于 1.8.0.320 的 Java。";
                case "版本Json中存在多个Forge":
                    return "可能由于其他启动器修改了 Forge 版本，当前版本的文件存在异常，导致了游戏崩溃。\n请重新全新安装 Forge，而非使用其他启动器修改 Forge 版本。";
                case "玩家手动触发调试崩溃":
                    return "事实上游戏没有任何问题，这是你自己触发的崩溃。";
                case "Mod需要Java11":
                    return "所安装的部分 Mod 似乎需要使用 Java 11 启动。\n请在版本设置的 Java 选项中改用 Java 11，然后再启动游戏。";
                case "极短的程序输出":
                    return "程序只返回了极短的输出：\n" + Detail("（空）") + "\n这通常意味着 Java 还没真正跑起来就退出了，请检查 Java 路径与启动参数。";
                case "OptiFine导致无法加载世界":
                    return "所使用的 OptiFine 可能导致了游戏出现问题。\n该问题只在特定 OptiFine 版本中出现，可以尝试更换 OptiFine 的版本。";
                case "显卡驱动不支持导致无法设置像素格式":
                case "Intel驱动不兼容导致EXCEPTION_ACCESS_VIOLATION":
                case "AMD驱动不兼容导致EXCEPTION_ACCESS_VIOLATION":
                case "Nvidia驱动不兼容导致EXCEPTION_ACCESS_VIOLATION":
                case "显卡不支持OpenGL":
                    return (logs.All.IndexOf("hd graphics ", StringComparison.OrdinalIgnoreCase) >= 0
                               ? "显卡驱动存在问题，或未使用独立显卡，导致游戏无法正常运行。\n如果电脑存在独立显卡，请用独立显卡而非 Intel 核显启动 YCL 与 Minecraft。"
                               : "显卡驱动存在问题，导致游戏无法正常运行。") +
                           "\n请尝试升级显卡驱动到最新版本，或回退到出厂版本，然后再启动游戏。";
                case "材质过大或显卡配置不足":
                    return "所使用的材质分辨率过高，或显卡配置不足，导致游戏无法继续运行。\n如果正在使用高清材质，请将它移除；否则可能需要更新显卡驱动或更换显卡。";
                case "NightConfig的Bug":
                    return "由于 Night Config 存在问题，导致了游戏崩溃。\n可以尝试安装 Night Config Fixes 模组，这或许能解决此问题。";
                case "光影或资源包导致OpenGL1282错误":
                    return "所使用的光影或材质导致游戏出现了一些问题。\n请尝试删除所添加的这些额外资源。";
                case "Mod过多导致超出ID限制":
                    return "所安装的 Mod 过多，超出了游戏的 ID 限制，导致了游戏崩溃。\n请尝试安装 JEID 等修复 Mod，或删除部分大型 Mod。";
                case "文件或内容校验失败":
                    return "部分文件或内容校验失败，导致游戏出现了问题" + (extra.Count > 0 ? "（" + Detail("") + "）" : "") +
                           "。\n请尝试删除游戏（包括 Mod）并重新下载，或在重新下载时使用 VPN。";
                case "Forge安装不完整":
                    return "由于安装的 Forge 文件丢失，导致游戏无法正常运行。\n请重新安装一次相同版本的 Forge，然后再启动游戏。\n打包游戏时删除 libraries 文件夹可能导致此错误。";
                case "Fabric报错":
                case "Mod加载器报错":
                    return "Mod 加载器提供了以下错误信息：\n" + Detail("（请查看错误报告中的日志信息）") +
                           "\n请根据上述信息处理，看不懂英文可以使用翻译软件。";
                case "Mod互不兼容":
                    suspectMods.AddRange(extra);
                    return "所安装的 Mod 互不兼容：\n" + Detail("（请查看错误报告中的日志信息）") +
                           "\n请根据上述信息处理，看不懂英文可以使用翻译软件。";
                case "Fabric报错并给出解决方案":
                    return "Fabric 提供了以下解决方案：\n" + Detail("（请查看错误报告中的日志信息）") +
                           "\n请根据上述信息处理，看不懂英文可以使用翻译软件。";
                case "Forge报错":
                    return "Forge 提供了以下错误信息：\n" + Detail("（请查看错误报告中的日志信息）") +
                           "\n请根据上述信息处理，看不懂英文可以使用翻译软件。";
                default:
                    // YCL 广谱规则：Name 本身就是结论，Extra 里存的是建议文案
                    return extra.Count > 0 ? reason.Name + "：" + string.Join("；", extra) : reason.Name;
            }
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

        /// <summary>
        /// 收集最新日志与崩溃报告（PCL ModCrash.vb:21-85）。
        /// PCL 只收 3 分钟内修改过且非空的文件，避免把上个月的旧崩溃报告当成本次的。
        /// </summary>
        private static IEnumerable<string> CollectFiles(McVersion version)
        {
            var dirs = new List<string>();
            if (version != null && !string.IsNullOrEmpty(version.Folder))
                dirs.Add(Launcher.GameDirectory(version).TrimEnd('\\') + "\\");
            dirs.Add(Paths.McDir);

            var result = new List<string>();
            foreach (var dir in dirs.Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var file in SafeFiles(dir, "*.log").Concat(SafeFiles(dir, "*.txt")))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if (info.Length <= 0) continue;
                        // hs_err / crash- 永远收（它们的修改时间可能因为时区或写入延迟而偏旧），
                        // 其余日志按 PCL 的 3 分钟规则过滤
                        var name = info.Name;
                        if (name.StartsWith("hs_err", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("crash-", StringComparison.OrdinalIgnoreCase) ||
                            Math.Abs((info.LastWriteTime - DateTime.Now).TotalMinutes) < 3)
                            result.Add(file);
                    }
                    catch { }
                }

                var crashDir = Path.Combine(dir, "crash-reports");
                if (Directory.Exists(crashDir))
                {
                    try
                    {
                        result.AddRange(Directory.GetFiles(crashDir, "*.txt")
                            .OrderByDescending(File.GetLastWriteTime).Take(2));
                    }
                    catch { }
                }

                var logsDir = Path.Combine(dir, "logs");
                if (Directory.Exists(logsDir))
                {
                    foreach (var name in new[] { "latest.log", "debug.log" })
                    {
                        var path = Path.Combine(logsDir, name);
                        try
                        {
                            if (File.Exists(path) && new FileInfo(path).Length > 0) result.Add(path);
                        }
                        catch { }
                    }
                }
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
