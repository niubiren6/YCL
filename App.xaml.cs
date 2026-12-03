using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using YCL.Core;
using YCL.Minecraft;
using YCL.UI;

namespace YCL
{
    public partial class App : Application
    {
        /// <summary>--launch <版本号>：启动后自动启动指定版本（调试用）。</summary>
        public static string AutoLaunchId { get; private set; }
        public static string AutoPage { get; private set; }
        public static string AutoSearchType { get; private set; }
        public static string AutoCategory { get; private set; }
        public static string AutoLoginTab { get; private set; }
        public static string AutoExportVersion { get; private set; }
        public static string AutoExportPath { get; private set; }
        public static string AutoSearchQuery { get; private set; }

        /// <summary>--gpu：兼容模式，强制软件渲染（显卡驱动有问题时用）。</summary>
        public static bool SoftwareRender { get; private set; }
        /// <summary>--memory：启动后输出内存占用报告。</summary>
        public static bool MemoryMode { get; private set; }
        /// <summary>--test：启动后做一次环境自检。</summary>
        public static bool SelfTestMode { get; private set; }
        /// <summary>--update：供外部更新器调用，检查版本后退出。</summary>
        public static bool UpdateMode { get; private set; }

        /// <summary>--theme：启动后按预设名热换肤，用于界面自检。</summary>
        public static string AutoTheme { get; private set; }

        /// <summary>--settab：打开设置页后直接切到某个分类（0 启动 / 1 个性化 / 2 其他 / 3 联机）。</summary>
        public static int AutoSettingTab { get; private set; } = -1;

        /// <summary>--uicheck：启动后演示通知与自绘消息框，用于界面自检（不是彩蛋）。</summary>
        public static bool UiCheck { get; private set; }

        /// <summary>--skin：用假账号打开皮肤面板，只做本地渲染，用于界面自检。</summary>
        public static bool AutoSkinPanel { get; private set; }

        /// <summary>--crash：用示例文本打开崩溃提示框，用于界面自检。</summary>
        public static bool AutoCrash { get; private set; }

        /// <summary>--linkprogress：渲染联机模块下载进度面板，用于界面自检。</summary>
        public static bool AutoLinkProgress { get; private set; }

        /// <summary>--linkstart：启动后自动点一次「创建房间」，验证联机模块下载链路。</summary>
        public static bool AutoLinkStart { get; private set; }

        /// <summary>--linkimport &lt;zip&gt;：自检手动导入联机模块。</summary>
        public static string AutoLinkImport { get; private set; }

        /// <summary>--mslogin：用示例代码显示正版登录窗口，用于界面自检。</summary>
        public static bool AutoMsLogin { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            DispatcherUnhandledException += OnDispatcherUnhandled;
            TaskScheduler.UnobservedTaskException += (s, ev) =>
            {
                Log.Error(ev.Exception, "未观察到的任务异常");
                ev.SetObserved();
            };
            AppDomain.CurrentDomain.UnhandledException += (s, ev) =>
                Log.Error(ev.ExceptionObject as Exception, "未处理的异常");
            Log.Init();
            Log.Info("YCL 启动");
            if (!EnsureSingleInstance())
            {
                Log.Info("已有实例在运行，激活它并退出");
                Shutdown();
                return;
            }
            Log.Info("程序路径：" + Paths.Base);
            // 后台测速，谁快用谁；不阻塞窗口启动
            Task.Run(() => Downloader.ProbeSourceAsync());
            Log.Info("数据目录：" + Paths.Data);
            try
            {
                // §7.7：首次启动自动发现本机已有的 .minecraft，并保证当前目录在列表里
                McFolders.EnsureInitialized();
                Log.Info("当前游戏目录：" + Paths.McDir);
                Log.Info("已知游戏目录 " + McFolders.List.Count + " 个");
                // 便携模式下默认目录是启动器旁边新建的，先把 versions/libraries/assets 建好，
                // 否则首次打开版本列表会因为目录不存在而空着
                try { Paths.EnsureMcDirs(); }
                catch (Exception ex) { Log.Warn("创建游戏目录失败：" + ex.Message); }
            }
            catch (Exception ex) { Log.Error(ex, "初始化游戏目录列表失败"); }
            if (McFolders.MigratedToPortable)
                Log.Info("游戏目录已从系统默认位置切换到启动器所在文件夹，原目录保留在设置列表里");
            var args = e.Args ?? new string[0];
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] == "--launch" && i + 1 < args.Length) AutoLaunchId = args[i + 1];
                if (args[i] == "--page" && i + 1 < args.Length) AutoPage = args[i + 1];
                if (args[i] == "--category" && i + 1 < args.Length) AutoCategory = args[i + 1];
                if (args[i] == "--login" && i + 1 < args.Length) AutoLoginTab = args[i + 1];
                if (args[i] == "--export" && i + 2 < args.Length)
                {
                    AutoExportVersion = args[i + 1];
                    AutoExportPath = args[i + 2];
                }
                if (args[i] == "--search" && i + 2 < args.Length)
                {
                    AutoSearchType = args[i + 1];
                    AutoSearchQuery = args[i + 2];
                }
                if (args[i] == "--settab" && i + 1 < args.Length)
                {
                    if (int.TryParse(args[i + 1], out var tab)) AutoSettingTab = tab;
                }
                if (args[i] == "--theme" && i + 1 < args.Length) AutoTheme = args[i + 1];
                if (args[i] == "--gpu") SoftwareRender = true;
                if (args[i] == "--memory") MemoryMode = true;
                if (args[i] == "--test") SelfTestMode = true;
                if (args[i] == "--update") UpdateMode = true;
                if (args[i] == "--uicheck") UiCheck = true;
                if (args[i] == "--skin") AutoSkinPanel = true;
                if (args[i] == "--crash") AutoCrash = true;
                if (args[i] == "--linkprogress") AutoLinkProgress = true;
                if (args[i] == "--linkstart") AutoLinkStart = true;
                if (args[i] == "--linkimport" && i + 1 < args.Length) AutoLinkImport = args[i + 1];
                if (args[i] == "--mslogin") AutoMsLogin = true;
            }

            Log.Info("启动参数：" + string.Join(" ", args));
            if (SoftwareRender)
            {
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
                Log.Warn("已启用兼容模式：软件渲染");
            }

            var win = new MainWindow();
            MainWindow = win;
            if (UiCheck) win.Loaded += async (s, ev) => await RunUiCheckAsync();
            if (AutoMsLogin) win.Loaded += (s, ev) => win.ShowMsLoginPreview();
            win.Show();
        }

        private static async Task RunUiCheckAsync()
        {
            await Task.Delay(900);
            Notify.Info("已读取配置 config.json");
            Notify.Success("版本 1.20.1-forge 文件校验通过");
            Notify.Warn("CurseForge 关键词搜索被拒，可改用项目 ID 直接搜索");
            Notify.Error("下载失败：文件已被作者删除（404）");
            var ok = MsgBox.Confirm(
                "这是自绘确认框：Enter 触发主按钮，Esc 触发取消，退场后会回到界面。\n\n继续吗？",
                "界面自检");
            Notify.Info(ok ? "你点了「确定」" : "你点了「取消」");
            var text = MsgBox.Input("输入框自检", "随便输点什么，然后回车：", "YCL");
            if (text != null) Notify.Success("输入内容：" + text);
        }

        private static Mutex _singleMutex;

        /// <summary>单实例（文档 §1.2）：重复启动时激活已有窗口。</summary>
        private static bool EnsureSingleInstance()
        {
            try
            {
                bool created;
                _singleMutex = new Mutex(true, @"Local\YCL.Launcher.SingleInstance", out created);
                if (created) return true;
                ActivateRunningInstance();
                return false;
            }
            catch (Exception ex)
            {
                Log.Warn("单实例检查失败，按多开处理：" + ex.Message);
                return true;
            }
        }

        private static void ActivateRunningInstance()
        {
            try
            {
                var self = Process.GetCurrentProcess().Id;
                foreach (var process in Process.GetProcessesByName("YCL"))
                {
                    if (process.Id == self) continue;
                    var handle = process.MainWindowHandle;
                    if (handle == IntPtr.Zero) continue;
                    ShowWindow(handle, 9);
                    SetForegroundWindow(handle);
                    return;
                }
            }
            catch (Exception ex) { Log.Warn("激活已有窗口失败：" + ex.Message); }
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        /// <summary>窗口显示后处理启动参数与环境检查（文档 §1.3）。</summary>
        public static void AfterStartup()
        {
            try
            {
                var warnings = new List<string>();
                if (IntPtr.Size == 4) warnings.Add("当前是 32 位进程，最多只能使用约 2GB 内存，建议换 64 位版本。");
                var temp = Path.GetTempPath();
                if (string.IsNullOrEmpty(temp) || !Directory.Exists(temp)) warnings.Add("临时目录不可用：下载与解压可能失败。");

                if (UpdateMode)
                {
                    MsgBox.Info("YCL 已是最新版本（" + Placeholders.Version + "）。\n\n此模式供外部更新器调用。", "检查更新");
                    Current.Shutdown();
                    return;
                }

                if (MemoryMode)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    using (var process = Process.GetCurrentProcess())
                    {
                        MsgBox.Info(string.Format(
                            "工作集：{0} MB\n私有内存：{1} MB\nGC 堆：{2} MB",
                            process.WorkingSet64 / 1024 / 1024,
                            process.PrivateMemorySize64 / 1024 / 1024,
                            GC.GetTotalMemory(true) / 1024 / 1024), "内存状态");
                    }
                }

                if (SelfTestMode)
                {
                    var test = new List<string>();
                    try
                    {
                        Paths.EnsureDataDir();
                        var probe = Path.Combine(Paths.Data, "writetest.tmp");
                        File.WriteAllText(probe, "ok");
                        File.Delete(probe);
                        test.Add("数据目录可写：是");
                    }
                    catch (Exception ex) { test.Add("数据目录可写：否（" + ex.Message + "）"); }
                    test.Add("游戏目录：" + Paths.McDir + (Directory.Exists(Paths.McDir) ? "（存在）" : "（不存在）"));
                    test.Add("已安装版本：" + Directory.GetDirectories(Paths.Versions).Length + " 个");
                    test.Add("Java：找到 " + JavaFinder.Scan(false).Count + " 个");
                    test.Add("配置项：" + Config.Current.GetType().GetProperties().Length + " 个");
                    test.Add("进程位数：" + (IntPtr.Size * 8) + " 位");
                    MsgBox.Info(string.Join("\n", test), "环境自检");
                }

                if (warnings.Count > 0) Notify.Warn(string.Join("\n", warnings));
            }
            catch (Exception ex) { Log.Error(ex, "启动后检查失败"); }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            EasyTierService.Stop();
            base.OnExit(e);
        }

        private void OnDispatcherUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Log.Error(e.Exception, "UI 线程异常");
            MsgBox.Error("YCL 遇到了一个错误：\n\n" + e.Exception.Message + "\n\n详细信息见日志：" + Log.FilePath, "错误");
            e.Handled = true;
        }
    }
}
