using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>
    /// 简化版崩溃分析：读取 latest.log / crash-reports / hs_err_pid，按关键字给出可能原因。
    /// 对应提示词文档 §9.6 的核心规则。
    /// </summary>
    public static class CrashAnalyzer
    {
        private class Rule
        {
            public string Name;
            public string[] Keywords;
            public string Advice;
        }

        private static readonly Rule[] Rules =
        {
            new Rule { Name = "Java 版本不兼容", Keywords = new[] { "UnsupportedClassVersionError", "Unsupported class file major version", "has been compiled by a more recent version" },
                Advice = "使用的 Java 版本低于游戏/模组要求，请在版本设置里换用更高版本的 Java。" },
            new Rule { Name = "内存不足", Keywords = new[] { "java.lang.OutOfMemoryError", "GC overhead limit exceeded", "Java heap space" },
                Advice = "分配的内存不够，调大内存或减少模组/光影。" },
            new Rule { Name = "显卡/OpenGL 问题", Keywords = new[] { "Pixel format not accelerated", "Failed to create window", "GLFW error", "OpenGL", "WGL" },
                Advice = "显卡驱动或 OpenGL 初始化失败，尝试更新显卡驱动、关闭光影或改用软件渲染。" },
            new Rule { Name = "缺少前置模组", Keywords = new[] { "Missing or unsupported mandatory dependencies", "requires", "Mod file", "Dependency" },
                Advice = "缺少前置模组或版本不匹配，查看模组页面列出 required 依赖并安装。" },
            new Rule { Name = "Mixin 冲突", Keywords = new[] { "Mixin apply failed", "MixinTransformerError", "mixin", "Mixin" },
                Advice = "Mixin 冲突，常见于模组版本与游戏/加载器不匹配；尝试更新或移除相关模组。" },
            new Rule { Name = "模组重复", Keywords = new[] { "Duplicate mod", "duplicate mods", "Found duplicate" },
                Advice = "mods 目录里存在重复模组（常见于同时装了 fabric/neoforge 版本），删掉多余的。" },
            new Rule { Name = "OptiFine 与 Forge 冲突", Keywords = new[] { "OptiFine", "optifine" },
                Advice = "OptiFine 与 Forge/其他优化模组可能冲突，尝试改用法布里奇或移除 OptiFine。" },
            new Rule { Name = "类/方法不存在", Keywords = new[] { "NoSuchMethodError", "NoClassDefFoundError", "ClassNotFoundException" },
                Advice = "模组与游戏版本不匹配或缺少依赖库，检查模组支持的游戏版本。" },
            new Rule { Name = "加载器版本不匹配", Keywords = new[] { "Incompatible mod set", "incompatible", "ModResolutionException", "LoaderException" },
                Advice = "加载器与模组版本不匹配，更新 Forge/Fabric/NeoForge 或换用对应版本模组。" },
            new Rule { Name = "启动参数错误", Keywords = new[] { "Unrecognized option", "Could not find or load main class", "Error: Could not find or load" },
                Advice = "启动参数或 mainClass 有问题，清空自定义 JVM 参数后重试。" },
            new Rule { Name = "资源文件缺失", Keywords = new[] { "FileNotFoundException", "NoSuchFileException", "assets" },
                Advice = "游戏资源不完整，重新安装/补全版本文件。" }
        };

        public sealed class Report
        {
            public string Summary;
            public List<string> Reasons = new List<string>();
            public List<string> Files = new List<string>();
            public string ReportPath;

            public override string ToString() => Summary;
        }

        public static Report Analyze(McVersion version)
        {
            var report = new Report();
            var texts = new List<(string Path, string Text)>();

            foreach (var file in CollectFiles(version))
            {
                try
                {
                    var text = File.ReadAllText(file);
                    // 只保留最后 4000 行，避免超大日志卡顿
                    var lines = text.Split('\n');
                    if (lines.Length > 4000) text = string.Join("\n", lines.Skip(lines.Length - 4000));
                    texts.Add((file, text));
                    report.Files.Add(file);
                }
                catch { }
            }

            if (texts.Count == 0)
            {
                report.Summary = "没有找到日志文件，无法分析崩溃原因。";
                return report;
            }

            // 只在"失败行"里匹配，避免正常日志里出现 mixin/OpenGL 等字样造成误报
            var failureLines = texts
                .SelectMany(t => t.Text.Split('\n'))
                .Where(line => line.IndexOf("exception", StringComparison.OrdinalIgnoreCase) >= 0
                            || line.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0
                            || line.IndexOf("caused by", StringComparison.OrdinalIgnoreCase) >= 0
                            || line.IndexOf("crash", StringComparison.OrdinalIgnoreCase) >= 0
                            || line.IndexOf("fatal", StringComparison.OrdinalIgnoreCase) >= 0
                            || line.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0
                            || line.IndexOf("not accelerated", StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();

            var matched = new HashSet<string>();
            foreach (var rule in Rules)
            {
                if (matched.Contains(rule.Name)) continue;
                if (failureLines.Any(line => rule.Keywords.Any(k => line.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    matched.Add(rule.Name);
                    report.Reasons.Add($"{rule.Name}：{rule.Advice}");
                }
            }

            if (report.Reasons.Count == 0)
            {
                var crashFile = texts.FirstOrDefault(t => t.Path.IndexOf("crash-report", StringComparison.OrdinalIgnoreCase) >= 0);
                report.Reasons.Add(crashFile.Path != null
                    ? "找到崩溃报告，但没有匹配到已知特征；请查看报告里的 Description 与堆栈。"
                    : "日志里没有匹配到已知崩溃特征，可能是模组/驱动导致，建议查看 latest.log 末尾。");
            }

            report.Summary = report.Reasons.Count == 1
                ? report.Reasons[0]
                : $"共发现 {report.Reasons.Count} 个可能原因：" + Environment.NewLine + string.Join(Environment.NewLine, report.Reasons.Select(r => "· " + r));

            try
            {
                var dir = Paths.Data + "crash\\";
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                var builder = new StringBuilder();
                builder.AppendLine("YCL 崩溃分析报告");
                builder.AppendLine("时间：" + DateTime.Now);
                builder.AppendLine("版本：" + version.Id);
                builder.AppendLine();
                builder.AppendLine(report.Summary);
                builder.AppendLine();
                builder.AppendLine("来源文件：");
                foreach (var f in report.Files) builder.AppendLine("  " + f);
                File.WriteAllText(file, builder.ToString(), Encoding.UTF8);
                report.ReportPath = file;
            }
            catch (Exception ex)
            {
                Log.Warn("写崩溃报告失败：" + ex.Message);
            }

            return report;
        }

        /// <summary>收集最新日志与崩溃报告（最多 6 个文件）。</summary>
        private static IEnumerable<string> CollectFiles(McVersion version)
        {
            var dirs = new[] { version.Folder, Paths.McDir }.Distinct().ToArray();
            var result = new List<string>();

            foreach (var dir in dirs)
            {
                foreach (var name in new[] { "latest.log", "crash-*.txt", "hs_err_pid*.log" })
                    result.AddRange(SafeFiles(dir, name));

                var crashDir = Path.Combine(dir, "crash-reports");
                if (Directory.Exists(crashDir))
                    result.AddRange(Directory.GetFiles(crashDir, "*.txt").OrderByDescending(File.GetLastWriteTime).Take(2));

                var logsDir = Path.Combine(dir, "logs");
                if (Directory.Exists(logsDir))
                    result.AddRange(Directory.GetFiles(logsDir, "latest.log").Take(1));
            }

            return result.Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(File.GetLastWriteTime)
                .Take(6);
        }

        private static IEnumerable<string> SafeFiles(string dir, string pattern)
        {
            try { return Directory.Exists(dir) ? Directory.GetFiles(dir, pattern) : Enumerable.Empty<string>(); }
            catch { return Enumerable.Empty<string>(); }
        }
    }
}
