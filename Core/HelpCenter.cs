using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Markup;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YCL.Core
{
    /// <summary>一条帮助条目（对应文档 §3.5）。</summary>
    public class HelpEntry
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public List<string> Keywords { get; set; } = new List<string>();
        /// <summary>guide / faq / event 等分类，首页按它分卡。</summary>
        public List<string> Types { get; set; } = new List<string>();
        /// <summary>卡片上的图标：emoji 或图片路径。</summary>
        public string Logo { get; set; } = "";
        public bool IsEvent { get; set; }
        public string EventType { get; set; } = "";
        public string EventData { get; set; } = "";
        public string XamlPath { get; set; } = "";
        public string JsonPath { get; set; } = "";

        [JsonIgnore] public bool HasDetail => !string.IsNullOrEmpty(XamlPath) && File.Exists(XamlPath);
        [JsonIgnore] public string TypeLabel => Types == null || Types.Count == 0 ? "其它" : TypeName(Types[0]);

        public static string TypeName(string type)
        {
            switch ((type ?? "").ToLowerInvariant())
            {
                case "guide": return "指南";
                case "faq": return "常见问题";
                case "event": return "事件";
                case "advanced": return "进阶";
                default: return string.IsNullOrEmpty(type) ? "其它" : type;
            }
        }
    }

    /// <summary>
    /// 本地帮助中心（§3.5）。
    ///
    /// 目录：YCL\Help\，每个条目一对文件：
    ///   xxx.json  元数据（Title/Description/Keywords/Logo/Types/IsEvent/EventType/EventData）
    ///   xxx.xaml  正文（剥离 xmlns 后交给 XamlReader 解析）
    /// 首次使用会自动写入内置条目，用户可以直接改这些文件或添加自己的条目。
    /// </summary>
    public static class HelpCenter
    {
        public static string Dir => Paths.Data + "Help\\";

        private static readonly Dictionary<string, List<HelpEntry>> Cache =
            new Dictionary<string, List<HelpEntry>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>确保帮助目录存在；为空时写入内置条目。</summary>
        public static void EnsureBuiltin()
        {
            try
            {
                Directory.CreateDirectory(Dir);

                var wrote = false;
                wrote |= Write("quick-start", "快速开始", "第一次用 YCL？三分钟完成登录、选版本与启动。",
                    new[] { "新手", "开始", "启动", "登录", "教程" }, new[] { "guide" }, "🌱",
                    GuideQuickStart);
                wrote |= Write("java", "安装与选择 Java", "Minecraft 需要 Java；版本不对会直接闪退。",
                    new[] { "java", "jdk", "闪退", "环境", "版本" }, new[] { "guide" }, "☕",
                    GuideJava);
                wrote |= Write("crash", "游戏崩溃了怎么办", "看日志、跑崩溃分析、定位是哪个 Mod 的锅。",
                    new[] { "崩溃", "闪退", "日志", "crash", "报错", "排查" }, new[] { "faq" }, "🧯",
                    FaqCrash);
                wrote |= Write("mods", "安装 Mod 与整合包", "本地 Mod 管理、资源页下载、整合包一键安装。",
                    new[] { "mod", "模组", "整合包", "安装", "资源" }, new[] { "guide" }, "🧩",
                    GuideMods);
                wrote |= Write("link", "联机使用说明", "创建房间、分享邀请码、加入别人的房间。",
                    new[] { "联机", "房间", "邀请码", "easytier", "多人" }, new[] { "guide" }, "🌐",
                    GuideLink);
                wrote |= Write("faq", "常见问题", "路径含特殊字符、内存、版本隔离、下载失败等。",
                    new[] { "常见问题", "faq", "隔离", "内存", "下载失败" }, new[] { "faq" }, "❓",
                    FaqCommon);
                wrote |= Write("custom-home", "自定义主页与事件", "用一份 XAML 替换启动页右栏，按钮挂事件。",
                    new[] { "自定义", "主页", "xaml", "事件", "custom", "CustomEvent", "换肤" },
                    new[] { "guide" }, "🧩", GuideCustomHome);

                if (wrote) Log.Info("已写入内置帮助条目：" + Dir);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "初始化帮助目录失败");
            }
        }

        private static bool Write(string id, string title, string description, string[] keywords,
            string[] types, string logo, string xamlBody)
        {
            var jsonFile = Path.Combine(Dir, id + ".json");
            if (File.Exists(jsonFile)) return false; // 已有的条目（含用户改过的）不覆盖

            var meta = new JObject
            {
                ["Title"] = title,
                ["Description"] = description,
                ["Keywords"] = new JArray(keywords),
                ["Logo"] = logo,
                ["Types"] = new JArray(types),
                ["IsEvent"] = false,
                ["EventType"] = "",
                ["EventData"] = ""
            };
            File.WriteAllText(jsonFile, meta.ToString(Formatting.Indented), new UTF8Encoding(false));
            var xaml = "<StackPanel xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">\r\n" +
                       xamlBody + "\r\n</StackPanel>";
            File.WriteAllText(Path.Combine(Dir, id + ".xaml"), xaml, new UTF8Encoding(false));
            return true;
        }

        /// <summary>扫描帮助目录；带缓存，<paramref name="force"/> 可强制重读。</summary>
        public static List<HelpEntry> LoadAll(bool force = false)
        {
            EnsureBuiltin();
            if (!force && Cache.TryGetValue(Dir, out var cached)) return cached;

            var list = new List<HelpEntry>();
            try
            {
                foreach (var jsonPath in Directory.GetFiles(Dir, "*.json"))
                {
                    try
                    {
                        var obj = JObject.Parse(File.ReadAllText(jsonPath));
                        var entry = new HelpEntry
                        {
                            Id = Path.GetFileNameWithoutExtension(jsonPath),
                            JsonPath = jsonPath,
                            Title = (string)obj["Title"] ?? Path.GetFileNameWithoutExtension(jsonPath),
                            Description = (string)obj["Description"] ?? "",
                            Logo = (string)obj["Logo"] ?? "",
                            IsEvent = (bool?)obj["IsEvent"] ?? false,
                            EventType = (string)obj["EventType"] ?? "",
                            EventData = (string)obj["EventData"] ?? ""
                        };
                        if (obj["Keywords"] is JArray kw)
                            foreach (var k in kw) entry.Keywords.Add((string)k);
                        if (obj["Types"] is JArray ty)
                            foreach (var t in ty) entry.Types.Add((string)t);
                        var xaml = Path.Combine(Dir, entry.Id + ".xaml");
                        if (File.Exists(xaml)) entry.XamlPath = xaml;
                        list.Add(entry);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"帮助条目 {jsonPath} 解析失败：{ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "扫描帮助目录失败");
            }

            list = list.OrderBy(e => e.Types.Contains("guide") ? 0 : 1)
                       .ThenBy(e => e.Title, StringComparer.CurrentCulture)
                       .ToList();
            Cache[Dir] = list;
            return list;
        }

        public static void Invalidate() => Cache.Clear();

        /// <summary>
        /// 搜索：Title 权重 1、Description 0.5、Keywords 1.5；多关键词取平均。
        /// 空查询返回全部，按「指南置顶」排序。
        /// </summary>
        public static List<HelpEntry> Search(string query, string type = null, bool force = false)
        {
            var all = LoadAll(force).Where(e => e.Types.Count > 0 || e.IsEvent).ToList();
            if (!string.IsNullOrEmpty(type) && type != "all")
                all = all.Where(e => e.Types.Any(t => string.Equals(t, type, StringComparison.OrdinalIgnoreCase))).ToList();

            if (string.IsNullOrWhiteSpace(query)) return all;

            var words = query.Split(new[] { ' ', '\t', '，', ',', '、' }, StringSplitOptions.RemoveEmptyEntries);
            var scored = new List<(HelpEntry entry, double score)>();
            foreach (var entry in all)
            {
                double total = 0;
                foreach (var word in words)
                {
                    double best = 0;
                    best = Math.Max(best, entry.Title.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0 ? 1.0 : Similar(entry.Title, word) * 0.9);
                    best = Math.Max(best, entry.Description.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0 ? 0.5 : Similar(entry.Description, word) * 0.4);
                    if (entry.Keywords.Any(k => k.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0))
                        best = Math.Max(best, 1.5);
                    else if (entry.Keywords.Any(k => Similar(k, word) > 0.6))
                        best = Math.Max(best, 1.0);
                    total += best;
                }
                var score = total / words.Length;
                if (score > 0.1) scored.Add((entry, score));
            }
            return scored.OrderByDescending(x => x.score).Select(x => x.entry).ToList();
        }

        /// <summary>粗糙的相似度：按字符交集比例，够用来做模糊匹配。</summary>
        private static double Similar(string text, string word)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(word)) return 0;
            var hit = word.Count(c => text.IndexOf(c) >= 0);
            return (double)hit / word.Length * 0.8;
        }

        /// <summary>把正文 XAML 解析成控件；失败返回一段可读的错误提示。</summary>
        public static FrameworkElement Render(HelpEntry entry)
        {
            if (entry == null || !entry.HasDetail)
                return Fallback("这个条目还没有正文。\n可以把 " + Path.Combine(Dir, entry?.Id + ".xaml") + " 补上。");
            try
            {
                var xaml = File.ReadAllText(entry.XamlPath);
                xaml = ReplaceMarkers(xaml);
                // x:Name 一类的前缀属性在 XamlReader 里需要额外命名空间，直接去掉
                xaml = Regex.Replace(xaml, @"\s+x:\w+\s*=\s*""[^""]*""", "");
                // 文本里残留的花括号会被当成标记扩展，先转成实体
                xaml = xaml.Replace("{", "&#123;").Replace("}", "&#125;");
                // 用户手写的片段可能没有根节点与 xmlns，补一层
                if (!xaml.Contains("xmlns="))
                    xaml = "<StackPanel xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
                            xaml + "</StackPanel>";
                var root = (FrameworkElement)XamlReader.Parse(xaml);
                System.Windows.Documents.TextElement.SetFontSize(root, 13);
                return root;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "解析帮助正文失败：" + entry.XamlPath);
                return Fallback("这个条目的正文解析失败了：\n" + ex.Message);
            }
        }

        private static FrameworkElement Fallback(string text)
        {
            return new System.Windows.Controls.TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Margin = new Thickness(2)
            };
        }

        /// <summary>替换帮助正文里的占位符（§3.4）。</summary>
        public static string ReplaceMarkers(string text) => Placeholders.Replace(text);

        // ---------- 内置条目正文 ----------

        private const string GuideQuickStart = @"
<TextBlock Text=""欢迎使用 YCL"" FontSize=""20"" FontWeight=""SemiBold""/>
<TextBlock Text=""这是一个按 PCL2 交互习惯重写的启动器。下面是最短的上手路径。"" Margin=""0,8,0,0"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShMutedForeground}""/>
<TextBlock Text=""1. 登录"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,18,0,4""/>
<TextBlock Text=""启动页左侧可以选正版、离线或外置登录。没有正版账号就用离线：填一个名字，点「离线登录」。"" TextWrapping=""Wrap""/>
<TextBlock Text=""2. 选版本"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,16,0,4""/>
<TextBlock Text=""右侧列表是已经安装的版本；点「版本选择」可以看全部，右键进入版本设置。没有版本就点「下载」装一个。"" TextWrapping=""Wrap""/>
<TextBlock Text=""3. 启动"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,16,0,4""/>
<TextBlock Text=""点大按钮或按 Enter。启动过程会显示在「任务」页，出问题会自动进崩溃分析。"" TextWrapping=""Wrap""/>
<TextBlock Text=""小技巧：F5 刷新当前页，Esc 返回上一级，鼠标侧键也能返回；文件可以直接拖进窗口。"" Margin=""0,18,0,0"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShMutedForeground}""/>
";

        private const string GuideJava = @"
<TextBlock Text=""Minecraft 与 Java 的对应关系"" FontSize=""18"" FontWeight=""SemiBold""/>
<TextBlock Text=""启动器会自动找 Java，也会按版本要求挑一个合适的。找不到时会提示你安装。"" Margin=""0,8,0,0"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShMutedForeground}""/>
<TextBlock Text=""1.16.5 及更早 → Java 8&#10;1.17 → Java 16&#10;1.18 - 1.20.4 → Java 17&#10;1.20.5 及更新 → Java 21"" Margin=""0,14,0,0"" FontFamily=""Consolas"" TextWrapping=""Wrap""/>
<TextBlock Text=""手动指定"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,18,0,4""/>
<TextBlock Text=""设置 → Java 列表 → 「手动指定…」选择 java.exe。选中某一项再点「使用所选」可以让全局默认用它。"" TextWrapping=""Wrap""/>
<TextBlock Text=""版本独立 Java"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,16,0,4""/>
<TextBlock Text=""版本设置里可以单独填 Java 路径，适合一个启动器里同时放 1.8 与 1.21 的情况。"" TextWrapping=""Wrap""/>
";

        private const string FaqCrash = @"
<TextBlock Text=""先别急着重装"" FontSize=""18"" FontWeight=""SemiBold""/>
<TextBlock Text=""游戏异常退出时，启动器会自动分析 latest.log 与 crash-report，并给出最可能的原因。"" Margin=""0,8,0,0"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShMutedForeground}""/>
<TextBlock Text=""常见原因"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,18,0,4""/>
<TextBlock Text=""· Java 版本不匹配：1.17 用 Java 8 必崩。&#10;· 内存不足：把最大内存调到 2048 MB 以上。&#10;· Mod 冲突或缺少前置：先只留一个 Mod 逐个排查。&#10;· 显卡驱动 / OpenGL：更新驱动，或换个游戏版本试试。&#10;· 整合包文件缺失：版本设置 →「修改版本」→ 修复文件。"" TextWrapping=""Wrap"" LineHeight=""22""/>
<TextBlock Text=""手动分析"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,16,0,4""/>
<TextBlock Text=""设置页最下方有「分析日志 / 压缩包…」，可以选 latest.log、crash-report 或整个日志压缩包。也可以直接把文件拖进窗口。"" TextWrapping=""Wrap""/>
";

        private const string GuideMods = @"
<TextBlock Text=""三种装 Mod 的方式"" FontSize=""18"" FontWeight=""SemiBold""/>
<TextBlock Text=""1. 资源页下载"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,16,0,4""/>
<TextBlock Text=""在「下载」页切到 Mod，筛选游戏版本与加载器，进详情页选文件下载。依赖会显示成可点的标签。"" TextWrapping=""Wrap""/>
<TextBlock Text=""2. 本地安装"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,14,0,4""/>
<TextBlock Text=""版本设置 →「安装 Mod…」选 jar；或者把一堆 jar 直接拖进窗口。"" TextWrapping=""Wrap""/>
<TextBlock Text=""3. 整合包"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,14,0,4""/>
<TextBlock Text=""下载页切到整合包，或用「导入整合包」选择本地文件。支持 mrpack、CurseForge zip、HMCL、MMC 与 MCBBS 格式。"" TextWrapping=""Wrap""/>
<TextBlock Text=""注意"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,18,0,4""/>
<TextBlock Text=""装 Mod 前先确认加载器一致（Fabric 的 Mod 不能放进 Forge）。启用/禁用会改扩展名，不会删除文件。"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShWarning}""/>
";

        private const string GuideLink = @"
<TextBlock Text=""联机基于 EasyTier"" FontSize=""18"" FontWeight=""SemiBold""/>
<TextBlock Text=""房主点「创建房间」，等状态变成「已就绪」后复制邀请码发给朋友；朋友在「加入房间」里粘贴邀请码即可。"" Margin=""0,8,0,0"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShMutedForeground}""/>
<TextBlock Text=""进游戏后"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,18,0,4""/>
<TextBlock Text=""房主在「对局域网开放」后把端口告诉启动器（创建房间时填的端口）；加入者在多人游戏页最下方应该能看到房间。"" TextWrapping=""Wrap""/>
<TextBlock Text=""连不上"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,16,0,4""/>
<TextBlock Text=""· 双方都要有可用的中继节点；&#10;· 防火墙放行启动器与 Java；&#10;· 邀请码区分版本，旧版启动器生成的码可能不兼容。"" TextWrapping=""Wrap"" LineHeight=""22""/>
";

        private const string FaqCommon = @"
<TextBlock Text=""路径里不要有 ! 或 ;"" FontSize=""15"" FontWeight=""SemiBold""/>
<TextBlock Text=""这两类字符会让启动命令解析失败，添加游戏目录时会被直接拒绝。"" Margin=""0,6,0,0"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShMutedForeground}""/>
<TextBlock Text=""下载总是失败"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,18,0,4""/>
<TextBlock Text=""设置里换下载源（BMCLAPI / 官方），检查代理；任务页可以点失败条目复制错误详情。"" TextWrapping=""Wrap""/>
<TextBlock Text=""什么是版本隔离"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,18,0,4""/>
<TextBlock Text=""开启后每个版本的 mods、saves、config 都在自己的文件夹里，互不干扰。根目录散装 Mod 较多时启动器会提示开启。"" TextWrapping=""Wrap""/>
<TextBlock Text=""设置保存在哪"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,18,0,4""/>
<TextBlock Text=""程序目录下的 YCL\config.json；日志在 YCL\Log.txt；帮助条目在 YCL\Help\。"" TextWrapping=""Wrap""/>
";
        private const string GuideCustomHome = @"
<TextBlock Text=""自定义主页"" FontSize=""20"" FontWeight=""SemiBold""/>
<TextBlock Text=""设置 → 自定义主页，可以把启动页右栏换成自己写的 XAML；下拉框里选「本地 Custom.xaml」「内置示例」或「联网主页」。文件放在 YCL\Custom.xaml。"" Margin=""0,8,0,0"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShMutedForeground}""/>

<TextBlock Text=""最小例子"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,18,0,4""/>
<TextBlock Text=""&lt;StackPanel xmlns=&quot;http://schemas.microsoft.com/winfx/2006/xaml/presentation&quot;&#10;  xmlns:ycl=&quot;clr-namespace:YCL.UI;assembly=YCL&quot;&gt;&#10;  &lt;TextBlock Text=&quot;你好，Steve&quot;/&gt;&#10;  &lt;Button Content=&quot;启动游戏&quot;&#10;          ycl:CustomEvent.Events=&quot;True&quot;&#10;          ycl:CustomEvent.EventType=&quot;LaunchGame&quot;/&gt;&#10;&lt;/StackPanel&gt;"" FontFamily=""Consolas"" FontSize=""11.5"" TextWrapping=""Wrap"" Margin=""0,0,0,6""/>

<TextBlock Text=""25 种事件"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,16,0,4""/>
<TextBlock Text=""OpenUrl、OpenFile、OpenFolder、OpenHelp、RunCommand、LaunchGame、CopyText、RefreshHome、RefreshPage、RefreshHelp、TodayLuck、OptimizeMemory、CleanTemp、ShowMsgBox、Hint、PageChange、ImportModpack、InstallModpack、DownloadFile、SetSetting、WriteSetting、SetVariable、WriteVariable、JoinRoom、CheckUpdate。中文名也认，例如「打开网页」「切页」。"" TextWrapping=""Wrap""/>

<TextBlock Text=""参数与占位符"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,16,0,4""/>
<TextBlock Text=""EventData 用 | 分成 Arg0/Arg1，例如 OpenUrl 填网址、ShowMsgBox 填「标题|正文」、DownloadFile 填「网址|保存路径」。文本里可以用大括号占位符写 login、version、minecraft、date、setup:MemoryMB、varible:键:默认，启动时会替换成实际值。"" TextWrapping=""Wrap""/>

<TextBlock Text=""安全确认"" FontSize=""15"" FontWeight=""SemiBold"" Margin=""0,16,0,4""/>
<TextBlock Text=""启动游戏、执行命令、写设置这类有副作用的操作，第一次执行会弹「继续 / 继续且不再提示 / 取消」。点过「不再提示」后可在 config.json 把 HintCustomCommand 改回 false。"" TextWrapping=""Wrap""/>
<TextBlock Text=""提示：主页文件也可以用鼠标直接拖进启动器，会自动复制并启用。"" Margin=""0,14,0,0"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShMutedForeground}""/>
";
    }
}