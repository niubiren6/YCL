using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using YCL.Core;

namespace YCL.UI
{
    /// <summary>
    /// 自定义主页需要启动器配合的动作。MainWindow 实现它，事件层只管解析与确认。
    /// </summary>
    public interface ICustomEventHost
    {
        void ShowPage(string name);
        void RefreshHome();
        void RefreshPage();
        void RefreshHelp();
        void LaunchGame();
        void OpenHelp(string keyword);
        void ImportModpack();
        void InstallModpack(string path);
        void JoinRoom(string invite);
        void CheckUpdate();
    }

    /// <summary>
    /// 自定义事件服务（文档 §3.6）。
    ///
    /// 在 XAML 里这样写：
    ///   &lt;Button ycl:CustomEvent.Events="True"
    ///           ycl:CustomEvent.EventType="OpenUrl"
    ///           ycl:CustomEvent.EventData="https://example.com|" Content="打开网页"/&gt;
    /// 参数用 | 分隔成 Arg0/Arg1；事件类型中英文都认。
    /// 有副作用的命令在执行前会弹「继续 / 继续且不再提示 / 取消」。
    /// </summary>
    public static class CustomEvent
    {
        public static ICustomEventHost Host { get; set; }

        // ---------- 附加属性 ----------

        public static readonly DependencyProperty EventsProperty = DependencyProperty.RegisterAttached(
            "Events", typeof(bool), typeof(CustomEvent), new PropertyMetadata(false, OnMetaChanged));

        public static readonly DependencyProperty EventTypeProperty = DependencyProperty.RegisterAttached(
            "EventType", typeof(string), typeof(CustomEvent), new PropertyMetadata("", OnMetaChanged));

        public static readonly DependencyProperty EventDataProperty = DependencyProperty.RegisterAttached(
            "EventData", typeof(string), typeof(CustomEvent), new PropertyMetadata("", OnMetaChanged));

        private static readonly DependencyProperty HookedProperty = DependencyProperty.RegisterAttached(
            "Hooked", typeof(bool), typeof(CustomEvent), new PropertyMetadata(false));

        public static bool GetEvents(DependencyObject d) => (bool)d.GetValue(EventsProperty);
        public static void SetEvents(DependencyObject d, bool value) => d.SetValue(EventsProperty, value);
        public static string GetEventType(DependencyObject d) => (string)d.GetValue(EventTypeProperty);
        public static void SetEventType(DependencyObject d, string value) => d.SetValue(EventTypeProperty, value);
        public static string GetEventData(DependencyObject d) => (string)d.GetValue(EventDataProperty);
        public static void SetEventData(DependencyObject d, string value) => d.SetValue(EventDataProperty, value);
        private static bool GetHooked(DependencyObject d) => (bool)d.GetValue(HookedProperty);
        private static void SetHooked(DependencyObject d, bool value) => d.SetValue(HookedProperty, value);

        private static void OnMetaChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is FrameworkElement element) TryHook(element);
        }

        private static void TryHook(FrameworkElement element)
        {
            if (element == null || !GetEvents(element) || GetHooked(element)) return;
            var type = GetEventType(element);
            if (string.IsNullOrWhiteSpace(type)) return;

            if (element is ButtonBase button)
                button.Click += (s, e) => RunFrom(element);
            else
                element.AddHandler(UIElement.MouseLeftButtonUpEvent,
                    new MouseButtonEventHandler((s, e) =>
                    {
                        // 元素只是容器、用户点的是里面的按钮时，让按钮自己的事件跑，避免重复执行
                        if (e.OriginalSource is DependencyObject source && HasEventAncestor(source, element)) return;
                        RunFrom(element);
                    }), true);

            SetHooked(element, true);
        }

        private static bool HasEventAncestor(DependencyObject source, FrameworkElement self)
        {
            var current = source;
            while (current != null && !ReferenceEquals(current, self))
            {
                if (current is ButtonBase b && GetEvents(b) && !string.IsNullOrWhiteSpace(GetEventType(b))) return true;
                current = current is System.Windows.Media.Visual || current is System.Windows.Media.Media3D.Visual3D
                    ? System.Windows.Media.VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        private static void RunFrom(FrameworkElement element)
        {
            var type = GetEventType(element);
            var data = GetEventData(element);
            Execute(type, data);
        }

        // ---------- 25 种事件（中英文都认） ----------

        private static readonly (string Alias, string Name)[] Aliases =
        {
            ("openurl", "OpenUrl"), ("打开网页", "OpenUrl"), ("网页", "OpenUrl"),
            ("openfile", "OpenFile"), ("打开文件", "OpenFile"),
            ("openfolder", "OpenFolder"), ("打开文件夹", "OpenFolder"), ("打开目录", "OpenFolder"),
            ("openhelp", "OpenHelp"), ("打开帮助", "OpenHelp"),
            ("runcommand", "RunCommand"), ("执行命令", "RunCommand"), ("运行命令", "RunCommand"),
            ("launchgame", "LaunchGame"), ("启动游戏", "LaunchGame"),
            ("copytext", "CopyText"), ("复制文本", "CopyText"), ("复制", "CopyText"),
            ("refreshhome", "RefreshHome"), ("刷新主页", "RefreshHome"),
            ("refreshpage", "RefreshPage"), ("刷新页面", "RefreshPage"),
            ("refreshhelp", "RefreshHelp"), ("刷新帮助", "RefreshHelp"),
            ("todayluck", "TodayLuck"), ("今日人品", "TodayLuck"),
            ("optimizememory", "OptimizeMemory"), ("内存优化", "OptimizeMemory"),
            ("cleantemp", "CleanTemp"), ("清理垃圾", "CleanTemp"), ("清理缓存", "CleanTemp"),
            ("showmsgbox", "ShowMsgBox"), ("弹窗", "ShowMsgBox"),
            ("hint", "Hint"), ("提示", "Hint"), ("通知", "Hint"),
            ("pagechange", "PageChange"), ("切页", "PageChange"), ("切换页面", "PageChange"),
            ("importmodpack", "ImportModpack"), ("导入整合包", "ImportModpack"),
            ("installmodpack", "InstallModpack"), ("安装整合包", "InstallModpack"),
            ("downloadfile", "DownloadFile"), ("下载文件", "DownloadFile"),
            ("setsetting", "SetSetting"), ("修改设置", "SetSetting"),
            ("writesetting", "WriteSetting"), ("写入设置", "WriteSetting"),
            ("setvariable", "SetVariable"), ("修改变量", "SetVariable"),
            ("writevariable", "WriteVariable"), ("写入变量", "WriteVariable"),
            ("joinroom", "JoinRoom"), ("加入房间", "JoinRoom"),
            ("checkupdate", "CheckUpdate"), ("检查更新", "CheckUpdate")
        };

        /// <summary>把用户写的类型名规范成内部名；未知返回 null。</summary>
        public static string Normalize(string type)
        {
            if (string.IsNullOrWhiteSpace(type)) return null;
            var key = type.Trim().Replace(" ", "").Replace("_", "").ToLowerInvariant();
            foreach (var alias in Aliases)
                if (alias.Alias == key) return alias.Name;
            return null;
        }

        /// <summary>类型的中文说明，用于确认框和日志。</summary>
        public static string Describe(string type)
        {
            switch (Normalize(type))
            {
                case "OpenUrl": return "打开网页";
                case "OpenFile": return "打开文件";
                case "OpenFolder": return "打开文件夹";
                case "OpenHelp": return "打开帮助";
                case "RunCommand": return "执行命令";
                case "LaunchGame": return "启动游戏";
                case "CopyText": return "复制文本";
                case "RefreshHome": return "刷新主页";
                case "RefreshPage": return "刷新页面";
                case "RefreshHelp": return "刷新帮助";
                case "TodayLuck": return "今日人品";
                case "OptimizeMemory": return "内存优化";
                case "CleanTemp": return "清理垃圾";
                case "ShowMsgBox": return "弹窗";
                case "Hint": return "提示";
                case "PageChange": return "切换页面";
                case "ImportModpack": return "导入整合包";
                case "InstallModpack": return "安装整合包";
                case "DownloadFile": return "下载文件";
                case "SetSetting": return "修改设置";
                case "WriteSetting": return "写入设置";
                case "SetVariable": return "修改变量";
                case "WriteVariable": return "写入变量";
                case "JoinRoom": return "加入房间";
                case "CheckUpdate": return "检查更新";
                default: return type;
            }
        }

        /// <summary>全部类型名，给帮助页与自检用。</summary>
        public static string[] AllTypes => Aliases
            .Where(a => a.Alias.Length > 0 && a.Alias[0] < 128)
            .Select(a => a.Name).Distinct().ToArray();

        // 有副作用、需要二次确认的类型
        private static bool NeedsConfirm(string name) =>
            name == "RunCommand" || name == "OpenFile" || name == "OpenFolder" ||
            name == "LaunchGame" || name == "CleanTemp" || name == "OptimizeMemory" ||
            name == "ImportModpack" || name == "InstallModpack" || name == "DownloadFile" ||
            name == "SetSetting" || name == "WriteSetting" ||
            name == "SetVariable" || name == "WriteVariable" || name == "JoinRoom";

        /// <summary>执行一条事件；可从任意线程调用。</summary>
        public static void Execute(string type, string data)
        {
            var name = Normalize(type);
            if (name == null)
            {
                Notify.Warn("未知的事件类型：" + (type ?? ""));
                return;
            }

            var app = Application.Current;
            if (app != null && !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.BeginInvoke(new Action(() => Execute(name, data)));
                return;
            }

            var raw = data ?? "";
            var args = raw.Split('|').Select(x => x.Trim()).ToArray();
            var arg0 = args.Length > 0 ? args[0] : "";
            var arg1 = args.Length > 1 ? args[1] : "";

            // 参数里也可能写标记，统一先替换
            arg0 = Placeholders.Replace(arg0);
            arg1 = Placeholders.Replace(arg1);

            try
            {
                if (NeedsConfirm(name) && !Confirm(name, raw)) return;

                switch (name)
                {
                    case "OpenUrl": OpenUrl(arg0); break;
                    case "OpenFile": OpenPath(arg0, false); break;
                    case "OpenFolder": OpenPath(arg0, true); break;
                    case "OpenHelp": Host?.OpenHelp(arg0); break;
                    case "RunCommand": RunCommand(arg0); break;
                    case "LaunchGame": Host?.LaunchGame(); break;
                    case "CopyText": CopyText(Placeholders.Replace(raw)); break;
                    case "RefreshHome": Host?.RefreshHome(); break;
                    case "RefreshPage": Host?.RefreshPage(); break;
                    case "RefreshHelp": Host?.RefreshHelp(); break;
                    case "TodayLuck": TodayLuck(); break;
                    case "OptimizeMemory": OptimizeMemory(); break;
                    case "CleanTemp": CleanTemp(); break;
                    case "ShowMsgBox": ShowBox(arg0, arg1); break;
                    case "Hint": ShowHint(arg0, arg1); break;
                    case "PageChange": Host?.ShowPage(arg0); break;
                    case "ImportModpack": Host?.ImportModpack(); break;
                    case "InstallModpack": Host?.InstallModpack(arg0); break;
                    case "DownloadFile": DownloadFileAsync(arg0, arg1); break;
                    case "SetSetting": ApplySetting(arg0, arg1, false); break;
                    case "WriteSetting": ApplySetting(arg0, arg1, true); break;
                    case "SetVariable": ApplyVariable(arg0, arg1, false); break;
                    case "WriteVariable": ApplyVariable(arg0, arg1, true); break;
                    case "JoinRoom": Host?.JoinRoom(arg0); break;
                    case "CheckUpdate": Host?.CheckUpdate(); break;
                }
                Log.Info($"自定义事件：{name}（{raw}）");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "自定义事件执行失败：" + name);
                Notify.Error("自定义事件执行失败：" + ex.Message);
            }
        }

        private static bool Confirm(string name, string data)
        {
            if (Config.Current.HintCustomCommand) return true;

            var action = Describe(name) + (string.IsNullOrWhiteSpace(data) ? "" : "　" + data);
            var result = MsgBox.Show("自定义命令",
                "主页想执行一个操作：\n\n" + action + "\n\n只在你信任这个主页时继续。",
                "继续", "继续且不再提示", "取消", MsgBoxIcon.Warn);

            if (result == MsgBoxResult.Cancel) return false;
            if (result == MsgBoxResult.Secondary)
            {
                Config.Current.HintCustomCommand = true;
                try { Config.Save(); } catch { }
                Notify.Info("之后的自定义命令不再询问");
            }
            return true;
        }

        // ---------- 具体实现 ----------

        private static void OpenUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) throw new Exception("没有填网址。");
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                throw new Exception("只支持 http/https 链接。");
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }

        private static void OpenPath(string path, bool folder)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new Exception("没有填路径。");
            if (Directory.Exists(path))
                Process.Start("explorer.exe", "\"" + path.TrimEnd('\\') + "\"");
            else if (File.Exists(path))
                Process.Start("explorer.exe", folder ? "/select,\"" + path + "\"" : "\"" + path + "\"");
            else
                throw new Exception("路径不存在：" + path);
        }

        private static void RunCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) throw new Exception("没有填命令。");
            var info = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + command,
                WorkingDirectory = Paths.Base,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(info);
            Notify.Info("已执行命令");
        }

        private static void CopyText(string text)
        {
            if (text == null) return;
            for (var i = 0; i < 3; i++)
            {
                try { Clipboard.SetText(text); Notify.Success("已复制到剪贴板"); return; }
                catch { System.Threading.Thread.Sleep(60); }
            }
            Notify.Error("复制失败，剪贴板被其他程序占用");
        }

        private static void TodayLuck()
        {
            var seed = DateTime.Today.ToString("yyyyMMdd") + "|" + (Config.Current.Accounts?.FirstOrDefault()?.Name ?? Environment.UserName);
            int value;
            using (var sha = SHA1.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(seed));
                value = hash[0] * 256 + hash[1];
            }
            value = value % 101;
            string tier;
            if (value >= 90) tier = "大吉";
            else if (value >= 75) tier = "中吉";
            else if (value >= 55) tier = "小吉";
            else if (value >= 35) tier = "平";
            else if (value >= 15) tier = "小凶";
            else tier = "大凶";

            MsgBox.Info($"今日人品：{value}（{tier}）\n\n每天零点刷新，同一天内结果不变。", "今日人品");
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

        private static void OptimizeMemory()
        {
            var process = Process.GetCurrentProcess();
            var before = process.WorkingSet64;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            try { SetProcessWorkingSetSize(process.Handle, new IntPtr(-1), new IntPtr(-1)); } catch { }
            var after = process.WorkingSet64;
            var freed = Math.Max(0, (before - after) / 1024 / 1024);
            Notify.Success(freed > 0 ? $"已释放约 {freed} MB 内存" : "内存已经很干净了");
        }

        private static void CleanTemp()
        {
            var targets = new[]
            {
                Path.Combine(Paths.Data, "Cache"),
                Path.Combine(Path.GetTempPath(), "YCL")
            };

            long bytes = 0;
            var files = 0;
            foreach (var dir in targets)
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { bytes += new FileInfo(file).Length; files++; } catch { }
                }
            }

            if (files == 0) { Notify.Info("没有可清理的缓存"); return; }
            if (!MsgBox.Confirm($"将删除 {files} 个缓存文件，共 {FormatSize(bytes)}。\n\n只清理 YCL 自己的缓存目录，不动游戏文件。", "清理垃圾"))
                return;

            var deleted = 0;
            foreach (var dir in targets)
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.Delete(file); deleted++; } catch { }
                }
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    try { Directory.Delete(sub, true); } catch { }
                }
            }
            Notify.Success($"已清理 {deleted} 个文件，约 {FormatSize(bytes)}");
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " GB";
            if (bytes >= 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.#") + " MB";
            return Math.Max(1, bytes / 1024) + " KB";
        }

        private static void ShowBox(string title, string text)
        {
            MsgBox.Info(string.IsNullOrEmpty(text) ? title : text,
                string.IsNullOrEmpty(text) ? "提示" : title);
        }

        private static void ShowHint(string text, string kind)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            switch ((kind ?? "").ToLowerInvariant())
            {
                case "success": case "ok": case "成功": Notify.Success(text); break;
                case "warn": case "警告": Notify.Warn(text); break;
                case "error": case "错误": Notify.Error(text); break;
                default: Notify.Info(text); break;
            }
        }

        private static async void DownloadFileAsync(string url, string saveTo)
        {
            if (string.IsNullOrWhiteSpace(url)) throw new Exception("没有填下载地址。");
            if (string.IsNullOrWhiteSpace(saveTo))
            {
                var name = url.Split('?')[0].Split('/').LastOrDefault();
                if (string.IsNullOrWhiteSpace(name)) name = "download.bin";
                saveTo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", name);
            }
            else if (!Path.IsPathRooted(saveTo))
            {
                saveTo = Path.Combine(Paths.Base, saveTo);
            }

            var task = TaskCenter.Begin("下载：" + Path.GetFileName(saveTo));
            try
            {
                var progress = new Progress<double>(p => TaskCenter.Report(task, p));
                await Downloader.DownloadAsync(url, saveTo, null, -1, progress, task.Token);
                TaskCenter.Complete(task, saveTo);
                Notify.Success("下载完成：" + Path.GetFileName(saveTo));
            }
            catch (Exception ex)
            {
                TaskCenter.Fail(task, ex.Message);
                Log.Error(ex, "自定义下载失败");
            }
        }

        private static void ApplySetting(string key, string value, bool save)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new Exception("没有指定设置项。");
            var prop = typeof(Settings).GetProperty(key,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop == null || !prop.CanWrite) throw new Exception("找不到设置项：" + key);

            object converted;
            var target = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            if (target == typeof(string)) converted = value;
            else if (target == typeof(bool))
                converted = value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                            value == "是" || value == "开";
            else if (target == typeof(int))
            {
                if (!int.TryParse(value, out var i)) throw new Exception("需要一个整数：" + value);
                converted = i;
            }
            else if (target == typeof(double))
            {
                if (!double.TryParse(value, out var d)) throw new Exception("需要一个小数：" + value);
                converted = d;
            }
            else throw new Exception("暂不支持修改这种类型的设置：" + prop.PropertyType.Name);

            prop.SetValue(Config.Current, converted, null);
            if (save) Config.Save();
            Notify.Info((save ? "已写入设置：" : "已修改设置：") + key);
        }

        private static void ApplyVariable(string key, string value, bool save)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new Exception("没有指定变量名。");
            if (Config.Current.CustomVariables == null)
                Config.Current.CustomVariables = new System.Collections.Generic.Dictionary<string, string>();
            Config.Current.CustomVariables[key] = value ?? "";
            if (save) Config.Save();
            Notify.Info((save ? "已写入变量：" : "已修改变量：") + key);
        }
    }
}
