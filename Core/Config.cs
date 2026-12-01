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
