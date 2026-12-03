using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace YCL.Core
{
    /// <summary>简单的文件日志，同时把最新一行抛给 UI。</summary>
    public static class Log
    {
        private static readonly object Lock = new object();
        public static string FilePath => Paths.Data + "Log.txt";

        /// <summary>启动时轮换日志（PCL 的 Log1~5 行为），避免单个文件无限变大。</summary>
        public static void Init()
        {
            try
            {
                Paths.EnsureDataDir();
                var file = FilePath;
                if (!File.Exists(file)) return;
                if (new FileInfo(file).Length < 4 * 1024 * 1024) return;

                for (var i = 5; i >= 1; i--)
                {
                    var older = Paths.Data + $"Log.{i}.txt";
                    var newer = i == 1 ? file : Paths.Data + $"Log.{i - 1}.txt";
                    if (!File.Exists(newer)) continue;
                    if (File.Exists(older)) File.Delete(older);
                    File.Move(newer, older);
                }
            }
            catch
            {
                // 轮换失败不影响启动
            }
        }

        /// <summary>每写一行触发一次，供界面显示。</summary>
        public static event Action<string> Written;

        public static void Info(string msg) => Write("I", msg);
        public static void Warn(string msg) => Write("W", msg);

        public static void Error(Exception ex, string msg = null)
        {
            var text = string.IsNullOrEmpty(msg) ? "" : msg + "：";
            Write("E", text + (ex?.Message ?? "未知错误"));
            if (ex != null) WriteRaw(ex.ToString());
        }

        private static void Write(string level, string msg)
        {
            var line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {msg}";
            WriteRaw(line);
        }

        private static void WriteRaw(string line)
        {
            try
            {
                lock (Lock)
                {
                    Paths.EnsureDataDir();
                    File.AppendAllText(FilePath, line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch
            {
                // 日志写不进去也不能让程序崩
            }
            try { Written?.Invoke(line); } catch { }
        }
    }
}
