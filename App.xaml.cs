using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using YCL.Core;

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
            Log.Info("YCL 启动");
            Log.Info("程序路径：" + Paths.Base);
            Log.Info("数据目录：" + Paths.Data);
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
            }

            Log.Info("启动参数：" + string.Join(" ", args));
            var win = new MainWindow();
            MainWindow = win;
            win.Show();
        }

        private void OnDispatcherUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Log.Error(e.Exception, "UI 线程异常");
            MessageBox.Show("YCL 遇到了一个错误：\n\n" + e.Exception.Message + "\n\n详细信息见日志：" + Log.FilePath,
                "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        }
    }
}
