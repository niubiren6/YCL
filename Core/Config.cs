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
        /// <summary>外置登录：authlib-injector / Nide。</summary>
        public bool IsExternal => IsAuthlib || IsNide;
        public bool IsAuthlib => string.Equals(Type, "auth", StringComparison.OrdinalIgnoreCase);
        public bool IsNide => string.Equals(Type, "nide", StringComparison.OrdinalIgnoreCase);

        /// <summary>外置登录服务器地址（Yggdrasil API 根地址）。</summary>
        public string ServerUrl { get; set; } = "";
        /// <summary>外置登录的 clientToken。</summary>
        public string ClientToken { get; set; } = "";
        /// <summary>皮肤站返回的完整 profile JSON。</summary>
        public string ProfileJson { get; set; } = "";
    }

    public class Settings
    {
        /// <summary>.minecraft 路径；空 = %APPDATA%\.minecraft</summary>
        public string McDir { get; set; } = "";
        /// <summary>用户是否手动指定过游戏目录；为 false 时启动按「便携优先」重算默认目录。</summary>
        public bool McDirUserSet { get; set; }
        /// <summary>已加入列表的 .minecraft 目录（§7.7，切换时改 McDir）。</summary>
        public List<string> LaunchFolders { get; set; } = new List<string>();
        /// <summary>手动指定的 java.exe；空 = 自动查找</summary>
        public string JavaPath { get; set; } = "";
        /// <summary>最大内存（MB）</summary>
        public int MemoryMB { get; set; } = 2048;
        /// <summary>auto（启动测速优选）/ bmclapi / official</summary>
        public string DownloadSource { get; set; } = "auto";
        /// <summary>微软登录用的 ClientId；空 = 不允许微软登录</summary>
        /// <summary>内置的微软登录 ClientId（Azure 公共客户端 ID，可在设置页覆盖）。</summary>
        public const string DefaultMsClientId = "78d291fd-bb25-40b7-9c76-9a97325a8489";

        public string MsClientId { get; set; } = DefaultMsClientId;
        public string LastVersion { get; set; } = "";
        /// <summary>收藏的版本 ID（列表里显示 ★ 前缀）。</summary>
        public List<string> FavoriteVersions { get; set; } = new List<string>();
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
        /// <summary>下载总限速（MB/s，0 或负数表示不限速）。</summary>
        public double MaxDownloadSpeed { get; set; }
        /// <summary>限速滑杆档位（0~42，42 = 不限速），便于还原分段位置。</summary>
        public int SpeedLimitIndex { get; set; } = 42;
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
        /// <summary>版本图标 URL（整合包用，按 URL 共享缓存，不复制到每个实例）。</summary>
        public Dictionary<string, string> InstanceIcon { get; set; } = new Dictionary<string, string>();
        /// <summary>版本启动后自动进入的服务器（IP 或 IP:端口）。</summary>
        public Dictionary<string, string> InstanceServer { get; set; } = new Dictionary<string, string>();
        /// <summary>版本隔离：0 自动（有 mods 即隔离），1 关闭，2 强制开启。</summary>
        public int IsolateMode { get; set; } = 0;
        /// <summary>离线账号是否使用 PCL2 Skin.zip 材质包（§8.8）。</summary>
        public bool OfflineSkinPack { get; set; } = true;
        /// <summary>外置登录默认服务器。</summary>
        public string AuthServer { get; set; } = "https://authlib-injector.yushi.moe";
        /// <summary>外置登录类型：authlib / nide。</summary>
        public string AuthType { get; set; } = "authlib";
        /// <summary>
        /// 登录方式（§6.1）：0 正版或离线、1 仅正版、2 仅离线、3 仅统一通行证（Nide）、4 仅 Authlib。
        /// 决定账户区显示哪几个登录页签。
        /// </summary>
        public int ServerLogin { get; set; }
        /// <summary>游戏进程优先级：0 普通，1 高于正常，2 低于正常。</summary>
        public int ProcessPriority { get; set; }
        /// <summary>资源搜索平台偏好：all / modrinth / curseforge。</summary>
        public string ResourcePlatform { get; set; } = "all";
        /// <summary>CurseForge API Key（x-api-key）；也可由环境变量 PCL_CURSEFORGE_API_KEY 提供。</summary>
        public string CurseForgeApiKey { get; set; } = "";
        /// <summary>联机：低延迟优先（加入 --latency-first）。</summary>
        public bool LinkLatencyFirst { get; set; }
        /// <summary>联机：自定义发现节点（英文逗号分隔）。</summary>
        public string LinkNodes { get; set; } = "";
        /// <summary>联机：上次加入的邀请码。</summary>
        public string LinkLastInvite { get; set; } = "";
        /// <summary>联机：EasyTier 版本标签（空 = 使用内置默认）。</summary>
        public string EasyTierVersion { get; set; } = "";
        /// <summary>已保存的账号列表。</summary>
        public List<Account> Accounts { get; set; } = new List<Account>();

        // ---------- 自定义主页与事件（§3.6 / §5.4） ----------

        /// <summary>主页类型：0=默认，1=本地 Custom.xaml，2=内置示例，3=联网。</summary>
        public int CustomHomeType { get; set; }
        /// <summary>联网主页的地址（type=3 时生效）。</summary>
        public string CustomHomeUrl { get; set; } = "";
        /// <summary>自定义事件可读写的变量（{varible:键:默认} 读取）。</summary>
        public Dictionary<string, string> CustomVariables { get; set; } = new Dictionary<string, string>();
        /// <summary>true = 自定义命令不再弹安全确认（用户选过「继续且不再提示」）。</summary>
        public bool HintCustomCommand { get; set; }
        /// <summary>用户勾选「不再提示」的提示条键。</summary>
        public List<string> HiddenHints { get; set; } = new List<string>();

        // ---------- 个性化与主题（§4.9 / §5.4） ----------

        /// <summary>主题预设名（UI.Theme.Presets）。</summary>
        public string ThemeName { get; set; } = "中性灰";
        /// <summary>色相 0~360（0 = 跟随预设）。</summary>
        public double ThemeHue { get; set; }
        /// <summary>饱和度 0~1（0 = 跟随预设）。</summary>
        public double ThemeSat { get; set; }
        /// <summary>明度 0~1（0 = 跟随预设）。</summary>
        public double ThemeLight { get; set; }
        /// <summary>深色模式。</summary>
        public bool DarkMode { get; set; }
        /// <summary>Logo 类型：0 文字，1 图标 + 文字，2 纯图标。</summary>
        public int LogoType { get; set; }
        /// <summary>背景适应方式：0 填充裁切，1 完整显示，2 拉伸，3 平铺。</summary>
        public int BackgroundStretch { get; set; }
        /// <summary>背景模糊半径（0 = 不模糊）。</summary>
        public int BackgroundBlur { get; set; }
        /// <summary>顶栏隐藏的页面（tasks/saves/link/help），F12 临时全部显示。</summary>
        public List<string> HiddenNavs { get; set; } = new List<string>();
        /// <summary>动画速度倍率（0.5~3，设置页可调）。</summary>
        public double AnimSpeed { get; set; } = 1.0;
        /// <summary>发现新版本时提示（当前为本地版本，仅记录偏好）。</summary>
        public bool UpdateNotify { get; set; } = true;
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
                    if (s != null)
                    {
                        SeedSecrets(s);
                        return s;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "读取配置失败，使用默认配置");
            }
            var fresh = new Settings();
            SeedSecrets(fresh);
            return fresh;
        }

        /// <summary>
        /// 补齐本机凭据：优先读 exe 同级 YCL\Secrets.ini，其次使用内置 ClientId，
        /// 保证打包后的单文件 exe 开箱即可微软登录。
        /// </summary>
        private static void SeedSecrets(Settings settings)
        {
            if (!string.IsNullOrWhiteSpace(settings.MsClientId)) return;
            try
            {
                var secrets = Paths.Data + "Secrets.ini";
                if (File.Exists(secrets))
                {
                    foreach (var line in File.ReadAllLines(secrets))
                    {
                        var text = line.Trim();
                        if (text.StartsWith(";") || text.StartsWith("#")) continue;
                        var index = text.IndexOf('=');
                        if (index <= 0) continue;
                        if (!string.Equals(text.Substring(0, index).Trim(), "MsClientId", StringComparison.OrdinalIgnoreCase)) continue;
                        var value = text.Substring(index + 1).Trim();
                        if (value.Length == 0) continue;
                        settings.MsClientId = value;
                        Log.Info("已从 Secrets.ini 读取 MsClientId");
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取 Secrets.ini 失败：" + ex.Message);
            }
            settings.MsClientId = Settings.DefaultMsClientId;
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

        /// <summary>
        /// 导出设置（§5.3）：账号与 CurseForge 密钥属于本机凭据，不会被写进文件。
        /// </summary>
        public static string ExportJson()
        {
            var copy = JsonConvert.DeserializeObject<Settings>(JsonConvert.SerializeObject(Current));
            copy.Accounts = new List<Account>();
            copy.CurseForgeApiKey = "";
            return JsonConvert.SerializeObject(copy, Formatting.Indented);
        }

        /// <summary>
        /// 导入设置：返回 null 表示成功，否则是给用户看的错误描述。
        /// 本机的账号与密钥始终保持不变，避免导入别人的配置后掉登录。
        /// </summary>
        public static string ImportJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return "文件是空的。";
            Settings imported;
            try
            {
                var probe = Newtonsoft.Json.Linq.JObject.Parse(json);
                if (probe["MemoryMB"] == null && probe["ThemeName"] == null && probe["DownloadThreads"] == null)
                    return "这看起来不是 YCL 的设置文件。";
                imported = probe.ToObject<Settings>();
            }
            catch (Exception ex)
            {
                return "读取设置失败：" + ex.Message;
            }
            if (imported == null) return "文件内容不是有效的设置。";

            imported.Accounts = Current.Accounts;
            imported.CurseForgeApiKey = Current.CurseForgeApiKey;
            if (string.IsNullOrWhiteSpace(imported.MsClientId)) imported.MsClientId = Current.MsClientId;
            if (string.IsNullOrWhiteSpace(imported.McDir)) imported.McDir = Current.McDir;

            _current = imported;
            Save();
            return null;
        }
    }
}
