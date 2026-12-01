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
