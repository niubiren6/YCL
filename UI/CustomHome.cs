using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using YCL.Core;

namespace YCL.UI
{
    /// <summary>
    /// 自定义主页（文档 §5.4）。
    ///
    /// 文件是 YCL\Custom.xaml，语法就是普通 WPF XAML，额外可以用
    /// ycl:CustomEvent.Events / EventType / EventData 挂事件。
    /// 模式：0=默认主页，1=本地文件，2=内置示例，3=联网（缓存到 YCL\Cache\CustomRemote.xaml）。
    /// </summary>
    public static class CustomHome
    {
        public const int ModeDefault = 0;
        public const int ModeLocal = 1;
        public const int ModeSample = 2;
        public const int ModeRemote = 3;

        public static string LocalPath => Path.Combine(Paths.Data, "Custom.xaml");
        public static string RemotePath => Path.Combine(Paths.Data, "Cache", "CustomRemote.xaml");

        /// <summary>把内置示例写盘；已存在时返回 false，不覆盖用户内容。</summary>
        public static bool EnsureTutorial(bool overwrite = false)
        {
            try
            {
                Directory.CreateDirectory(Paths.Data);
                if (File.Exists(LocalPath) && !overwrite) return false;
                File.WriteAllText(LocalPath, Tutorial, System.Text.Encoding.UTF8);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "写入自定义主页示例失败");
                return false;
            }
        }

        /// <summary>联网模式下把远程主页抓到本地缓存；失败保留旧缓存。</summary>
        public static async System.Threading.Tasks.Task<bool> RefreshRemoteAsync()
        {
            var url = (Config.Current.CustomHomeUrl ?? "").Trim();
            if (string.IsNullOrWhiteSpace(url)) return false;
            try
            {
                var text = await Downloader.GetStringAsync(url).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(text) || !text.Contains("<"))
                    throw new Exception("返回内容不像 XAML。");
                Directory.CreateDirectory(Path.GetDirectoryName(RemotePath));
                File.WriteAllText(RemotePath, text, System.Text.Encoding.UTF8);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "下载自定义主页失败");
                return false;
            }
        }

        /// <summary>
        /// 解析出主页控件。失败时返回一段可读的错误面板，而不是让主页整块消失。
        /// </summary>
        public static FrameworkElement Load(out string error)
        {
            error = null;
            var mode = Config.Current.CustomHomeType;
            if (mode == ModeDefault) return null;

            string path;
            if (mode == ModeLocal)
            {
                if (!File.Exists(LocalPath)) EnsureTutorial();
                path = LocalPath;
            }
            else if (mode == ModeRemote)
            {
                path = RemotePath;
                if (!File.Exists(path))
                {
                    error = "还没有下载到远程主页，先检查地址或网络。";
                    return ErrorPanel(error);
                }
            }
            else
            {
                return Parse(Tutorial, out error) ?? ErrorPanel(error);
            }

            try
            {
                return Parse(File.ReadAllText(path), out error) ?? ErrorPanel(error);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "读取自定义主页失败：" + path);
                error = ex.Message;
                return ErrorPanel(ex.Message);
            }
        }

        private static FrameworkElement Parse(string xaml, out string error)
        {
            error = null;
            try
            {
                xaml = Placeholders.Replace(xaml);

                // 没有命名空间的手写片段：补一层 StackPanel，避免只能写单根控件
                if (!Regex.IsMatch(xaml, @"xmlns\s*="))
                    xaml = "<StackPanel xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
                           xaml + "</StackPanel>";

                xaml = InjectNamespace(xaml, "ycl", "clr-namespace:YCL.UI;assembly=YCL", "ycl:");
                xaml = InjectNamespace(xaml, "pcl", "clr-namespace:YCL.UI;assembly=YCL", "pcl:");

                // 没有代码后置，x:Name 只会带来重名风险
                xaml = Regex.Replace(xaml, @"\s+x:Name\s*=\s*""[^""]*""", "");

                var root = XamlReader.Parse(xaml) as FrameworkElement;
                if (root == null)
                {
                    error = "根节点不是可视控件。";
                    return null;
                }

                // 让主页继承窗口字体，避免用户不写 FontFamily 时变成宋体
                if (root is Control control && control.FontFamily == null)
                    control.FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
                System.Windows.Documents.TextElement.SetFontFamily(root,
                    new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI"));

                ApplyDefaultButtonStyle(root);
                return root;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.Error(ex, "解析自定义主页失败");
                return null;
            }
        }

        /// <summary>用户没指定样式的按钮套上启动器的 GhostButton，避免默认 Aero 灰渐变太出戏。</summary>
        private static void ApplyDefaultButtonStyle(DependencyObject root)
        {
            try
            {
                var style = Application.Current?.TryFindResource("GhostButton") as Style;
                if (style == null) return;
                if (root is Button button && button.Style == null) button.Style = style;

                var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
                for (var i = 0; i < count; i++)
                    ApplyDefaultButtonStyle(System.Windows.Media.VisualTreeHelper.GetChild(root, i));
                if (root is Panel panel)
                    foreach (var child in panel.Children.OfType<DependencyObject>())
                        ApplyDefaultButtonStyle(child);
            }
            catch { }
        }

        /// <summary>如果正文用了某个前缀但根节点没声明，就把命名空间补进去。</summary>
        private static string InjectNamespace(string xaml, string prefix, string ns, string usage)
        {
            if (!xaml.Contains(usage)) return xaml;
            if (Regex.IsMatch(xaml, @"xmlns:" + prefix + @"\s*=")) return xaml;

            var match = Regex.Match(xaml, @"<([A-Za-z_][\w:.\-]*)(\s[^>]*)?>");
            if (!match.Success) return xaml;
            var insertAt = match.Index + 1 + match.Groups[1].Length;
            return xaml.Insert(insertAt, $" xmlns:{prefix}=\"{ns}\"");
        }

        private static FrameworkElement ErrorPanel(string message)
        {
            var grey = global::YCL.UI.Theme.Brush("ShMutedForeground");
            var faint = global::YCL.UI.Theme.Brush("ShMutedForeground");

            var panel = new StackPanel { Margin = new Thickness(4) };
            panel.Children.Add(new TextBlock
            {
                Text = "自定义主页没能加载",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold
            });
            panel.Children.Add(new TextBlock
            {
                Text = "先检查 Custom.xaml 的标签是否闭合、属性有没有写错；" +
                       "也可以在设置里点「生成教学文件」重置成示例。",
                Margin = new Thickness(0, 8, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
                Foreground = grey
            });
            if (!string.IsNullOrEmpty(message))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = message,
                    Margin = new Thickness(0, 12, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = new System.Windows.Media.FontFamily("Consolas, Microsoft YaHei UI"),
                    FontSize = 11.5,
                    Foreground = faint
                });
            }
            panel.Children.Add(new TextBlock
            {
                Text = "文件位置：" + LocalPath,
                Margin = new Thickness(0, 12, 0, 0),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = faint
            });
            return panel;
        }

        public static void OpenInEditor()
        {
            try
            {
                if (!File.Exists(LocalPath)) EnsureTutorial();
                Process.Start(new ProcessStartInfo(LocalPath) { UseShellExecute = true });
            }
            catch (Exception ex) { Log.Error(ex, "打开自定义主页失败"); }
        }

        /// <summary>内置示例：同时充当教学文件，展示事件与占位符。</summary>
        public const string Tutorial = @"<StackPanel xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
            xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml""
            xmlns:ycl=""clr-namespace:YCL.UI;assembly=YCL"">
    <TextBlock Text=""欢迎回来，{login}"" FontSize=""24"" FontWeight=""SemiBold""/>
    <TextBlock Text=""今天是 {date} {time}，当前版本 {version}，游戏目录在 {minecraft}。""
               Margin=""0,8,0,0"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShMutedForeground}""/>

    <Border Background=""{DynamicResource ShMuted}"" CornerRadius=""10"" Padding=""16"" Margin=""0,18,0,0"">
        <StackPanel>
            <TextBlock Text=""这是一个自定义主页"" FontSize=""15"" FontWeight=""SemiBold""/>
            <TextBlock Margin=""0,6,0,0"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShMutedForeground}""
                       Text=""下面每个按钮都挂了一条自定义事件（EventType + EventData）。想改成自己的样子，直接编辑 YCL\Custom.xaml 即可，保存后点「刷新主页」。""/>
            <WrapPanel Margin=""0,12,0,0"">
                <Button Content=""启动游戏"" Padding=""14,8"" Margin=""0,0,8,8"" Style=""{DynamicResource GhostButton}""
                        ycl:CustomEvent.Events=""True"" ycl:CustomEvent.EventType=""LaunchGame""/>
                <Button Content=""打开帮助"" Padding=""14,8"" Style=""{DynamicResource GhostButton}"" Margin=""0,0,8,8""
                        ycl:CustomEvent.Events=""True"" ycl:CustomEvent.EventType=""OpenHelp"" ycl:CustomEvent.EventData=""快速开始""/>
                <Button Content=""打开游戏目录"" Padding=""14,8"" Style=""{DynamicResource GhostButton}"" Margin=""0,0,8,8""
                        ycl:CustomEvent.Events=""True"" ycl:CustomEvent.EventType=""OpenFolder"" ycl:CustomEvent.EventData=""{minecraft}""/>
                <Button Content=""今日人品"" Padding=""14,8"" Style=""{DynamicResource GhostButton}"" Margin=""0,0,8,8""
                        ycl:CustomEvent.Events=""True"" ycl:CustomEvent.EventType=""TodayLuck""/>
                <Button Content=""内存优化"" Padding=""14,8"" Style=""{DynamicResource GhostButton}"" Margin=""0,0,8,8""
                        ycl:CustomEvent.Events=""True"" ycl:CustomEvent.EventType=""OptimizeMemory""/>
                <Button Content=""说句好话"" Padding=""14,8"" Style=""{DynamicResource GhostButton}"" Margin=""0,0,8,8""
                        ycl:CustomEvent.Events=""True"" ycl:CustomEvent.EventType=""Hint""
                        ycl:CustomEvent.EventData=""今天也会顺利的|success""/>
                <Button Content=""去下载页"" Padding=""14,8"" Style=""{DynamicResource GhostButton}"" Margin=""0,0,8,8""
                        ycl:CustomEvent.Events=""True"" ycl:CustomEvent.EventType=""PageChange"" ycl:CustomEvent.EventData=""download""/>
                <Button Content=""打开项目主页"" Padding=""14,8"" Style=""{DynamicResource GhostButton}"" Margin=""0,0,8,8""
                        ycl:CustomEvent.Events=""True"" ycl:CustomEvent.EventType=""OpenUrl""
                        ycl:CustomEvent.EventData=""https://www.minecraft.net/""/>
            </WrapPanel>
        </StackPanel>
    </Border>

    <Border Background=""{DynamicResource ShCard}"" BorderBrush=""{DynamicResource ShBorder}"" BorderThickness=""1"" CornerRadius=""10"" Padding=""16"" Margin=""0,14,0,0"">
        <StackPanel>
            <TextBlock Text=""变量与设置"" FontSize=""15"" FontWeight=""SemiBold""/>
            <TextBlock Margin=""0,6,0,0"" TextWrapping=""Wrap"" Foreground=""{DynamicResource ShMutedForeground}""
                       Text=""{varible:motto:今天也要好好玩}｜内存上限 {setup:MemoryMB} MB｜下载线程 {setup:DownloadThreads}""/>
            <StackPanel Orientation=""Horizontal"" Margin=""0,12,0,0"">
                <Button Content=""换个口号"" Padding=""14,8"" Style=""{DynamicResource GhostButton}"" Margin=""0,0,8,0""
                        ycl:CustomEvent.Events=""True"" ycl:CustomEvent.EventType=""WriteVariable""
                        ycl:CustomEvent.EventData=""motto|明天也要好好玩""/>
                <Button Content=""刷新主页"" Padding=""14,8"" Style=""{DynamicResource GhostButton}""
                        ycl:CustomEvent.Events=""True"" ycl:CustomEvent.EventType=""RefreshHome""/>
            </StackPanel>
        </StackPanel>
    </Border>

    <TextBlock Margin=""0,16,0,0"" FontSize=""12"" Foreground=""{DynamicResource ShMutedForeground}"" TextWrapping=""Wrap""
               Text=""支持的事件：OpenUrl / OpenFile / OpenFolder / OpenHelp / RunCommand / LaunchGame / CopyText / RefreshHome / RefreshPage / RefreshHelp / TodayLuck / OptimizeMemory / CleanTemp / ShowMsgBox / Hint / PageChange / ImportModpack / InstallModpack / DownloadFile / SetSetting / WriteSetting / SetVariable / WriteVariable / JoinRoom / CheckUpdate（也认中文名，参数用 | 分隔）。""/>
</StackPanel>";
    }
}
