using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace YCL.Core
{
    public class Account
    {
        /// <summary>offline / ms</summary>
        public string Type { get; set; } = "offline";
        public string Name { get; set; } = "";
        public string Uuid { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        /// <summary>Minecraft access token 的过期时间（Unix 秒），0 表示不过期。</summary>
        public long ExpiresAt { get; set; }

        public bool IsMs => string.Equals(Type, "ms", StringComparison.OrdinalIgnoreCase);
    }

    public class Settings
    {
        /// <summary>.minecraft 路径；空 = %APPDATA%\.minecraft</summary>
        public string McDir { get; set; } = "";
        /// <summary>手动指定的 java.exe；空 = 自动查找</summary>
        public string JavaPath { get; set; } = "";
        /// <summary>最大内存（MB）</summary>
        public int MemoryMB { get; set; } = 2048;
        /// <summary>official / bmclapi</summary>
        public string DownloadSource { get; set; } = "bmclapi";
        /// <summary>微软登录用的 ClientId；空 = 不允许微软登录</summary>
        public string MsClientId { get; set; } = "";
        public string LastVersion { get; set; } = "";
        /// <summary>版本独立内存设置（版本 ID → MB），未设置时用全局值。</summary>
        public Dictionary<string, int> InstanceMemory { get; set; } = new Dictionary<string, int>();
        /// <summary>版本独立 Java 路径。</summary>
        public Dictionary<string, string> InstanceJava { get; set; } = new Dictionary<string, string>();
        /// <summary>版本独立 JVM 参数（追加在全局参数之后）。</summary>
        public Dictionary<string, string> InstanceJvmArgs { get; set; } = new Dictionary<string, string>();
        /// <summary>全局 JVM 参数。</summary>
        public string JvmArgs { get; set; } = "";
        /// <summary>GC 策略：0 默认，1 G1GC（推荐），2 ZGC。</summary>
        public int GcMode { get; set; } = 1;
        /// <summary>下载并发线程数。</summary>
        public int DownloadThreads { get; set; } = 8;
        /// <summary>游戏窗口宽度。</summary>
        public int WindowWidth { get; set; } = 854;
        /// <summary>游戏窗口高度。</summary>
        public int WindowHeight { get; set; } = 480;
        /// <summary>启动时全屏。</summary>
        public bool Fullscreen { get; set; }
        /// <summary>背景图片路径（留空为纯色背景）。</summary>
        public string BackgroundPath { get; set; } = "";
        /// <summary>背景图片不透明度（0~1）。</summary>
        public double BackgroundOpacity { get; set; } = 0.18;
        /// <summary>版本启动后自动进入的服务器（IP 或 IP:端口）。</summary>
        public Dictionary<string, string> InstanceServer { get; set; } = new Dictionary<string, string>();
        /// <summary>版本隔离：0 自动（有 mods 即隔离），1 关闭，2 强制开启。</summary>
        public int IsolateMode { get; set; } = 0;
        public List<Account> Accounts { get; set; } = new List<Account>();
    }

    /// <summary>配置读写（Data\config.json）。</summary>
    public static class Config
    {
        private static Settings _current;

        public static Settings Current => _current ?? (_current = Load());

        private static string FilePath => Paths.Data + "config.json";

        private static Settings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var json = File.ReadAllText(FilePath);
                    var s = JsonConvert.DeserializeObject<Settings>(json);
                    if (s != null) return s;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "读取配置失败，使用默认配置");
            }
            return new Settings();
        }

        public static void Save()
        {
            try
            {
                Paths.EnsureDataDir();
                File.WriteAllText(FilePath, JsonConvert.SerializeObject(Current, Formatting.Indented));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "保存配置失败");
            }
        }

        public static void Reload()
        {
            _current = null;
        }
    }
}
