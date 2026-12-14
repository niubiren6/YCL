using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    // ---------------- 数据模型 ----------------

    /// <summary>联机状态机：Waiting → Loading → Finished / Failed。</summary>
    public enum LinkState { Waiting, Loading, Finished, Failed }

    /// <summary>
    /// 解析出的邀请码。格式遵循「简洁联机标记约定」（PCL 约定）v2：
    /// <c>P◇◇◇◇-△△△△△-△△△△△-◎◎☆☆☆</c>，即端口(4 位十六进制) - 网络名随机段 - 网络密码 - 版本(2 位) + 发现节点 ID(3 位十六进制)。
    /// </summary>
    public class InviteCode
    {
        public int Port { get; set; }
        public string NetworkName { get; set; }
        public string Secret { get; set; }
        /// <summary>
        /// 发现节点 ID（PCL <c>DiscoverNodeID</c>）：
        /// -1 = 作为房主，按负载均衡自动选一个发现节点；
        /// -2 = 必须使用自定义节点（邀请码里节点段为 000）；
        /// 0 = 作为加入者但邀请码未提供节点 ID，使用回退发现节点；
        /// &gt;0 = 作为加入者，按 ID 选择对应发现节点，找不到则视为房间已过期。
        /// </summary>
        public int NodeId { get; set; } = -1;
        /// <summary>邀请码版本（PCL 约定当前为 2）。</summary>
        public int Version { get; set; } = 2;
        public string Raw { get; set; }
        public string Error { get; set; }
        public bool Valid => string.IsNullOrEmpty(Error);
    }

    /// <summary>发现节点（来自 uptime.easytier.cn 节点列表或自定义）。</summary>
    public class EasyTierNode
    {
        /// <summary>节点列表里的数字 id（邀请码里编码的就是它）。</summary>
        public int NodeId { get; set; } = -1;
        public string Url { get; set; }
        public string Name { get; set; }
        /// <summary>24 小时可用率（health_percentage_24h）。</summary>
        public double Health { get; set; } = 100;
        /// <summary>负载百分比（usage_percentage）。</summary>
        public double Usage { get; set; }
        /// <summary>PCL 的综合负载：usage_percentage * (110 - health_percentage_24h)，越低越好。</summary>
        public double Load { get; set; }
        /// <summary>是否允许作为中继节点（allow_relay）。</summary>
        public bool AllowRelay { get; set; }
        public bool Active { get; set; } = true;
        public string Display => $"{Name}  (负载 {Usage:F0}% / 健康 {Health:F0}%)";
    }

    /// <summary>一个 peer 连接信息（由 easytier-cli -o json peer 解析而来）。</summary>
    public class EasyTierPeer
    {
        public string Hostname { get; set; }
        public string Ip { get; set; }
        /// <summary>与该节点的延迟（ms），取自 lat_ms；不可用为 -1。</summary>
        public double LatencyMs { get; set; } = -1;
        public string NatType { get; set; }
        /// <summary>是否通过中继连接（cost 含 relay）。</summary>
        public bool Relay { get; set; }
        /// <summary>
        /// 节点类型，判定规则与 PCL 一致：
        /// Self = cost 为 Local（自己）；Client = hostname 以 Client 开头；
        /// Server = ipv4 为 10.114.114.114（只允许这个 IP 作为房主）；其余为 Misc。
        /// </summary>
        public string Kind { get; set; } = "Misc";
    }

    /// <summary>联机会话（正在运行的一场房间）。</summary>
    public class LinkSession
    {
        public bool IsHost { get; set; }
        public string NetworkName { get; set; }
        public string Secret { get; set; }
        /// <summary>房主映射前的游戏端口（邀请码里的端口）。</summary>
        public int GamePort { get; set; }
        /// <summary>加入者映射后的本地端口（PCL 的 ClientPort）。房主为 0。</summary>
        public int ClientPort { get; set; }
        public string InviteCode { get; set; }
        /// <summary>实际使用的发现节点 ID。</summary>
        public int DiscoverNodeId { get; set; } = -1;
        public string Hostname { get; set; }
        /// <summary>已连接节点列表。尚未成功获取过 CLI 输出时为 null。</summary>
        public List<EasyTierPeer> Peers { get; set; }
        /// <summary>目标节点延迟（ms），0 或负数代表尚不可用。</summary>
        public int PingMs { get; set; } = -1;
        /// <summary>自己的 NAT 类型。</summary>
        public string SelfNatType { get; set; }
        public DateTime Started { get; set; } = DateTime.Now;
        /// <summary>是否已与目标节点建立连接。加载阶段不做断线判定，避免误报。</summary>
        public bool Connected { get; set; }
        public Process CoreProcess { get; set; }
        public int RpcPort { get; set; }
        public int ListenersPort { get; set; }
        public CancellationTokenSource BroadcastCts { get; set; }

        /// <summary>
        /// 在 Minecraft 多人游戏页应填的地址（host:port）。
        /// 加入者走本机端口转发，所以是 localhost:ClientPort；房主本机直接进局域网房间，为空。
        /// </summary>
        public string JoinAddress => IsHost || ClientPort <= 0 ? null : "localhost:" + ClientPort;

        /// <summary>房间人数（含自己）。0 代表不可用。</summary>
        public int PeopleCount => Peers == null ? 0 : Peers.Count(p => p.Kind != "Misc") + 1;
    }

    /// <summary>
    /// 联机核心（§14）：邀请码编解码（PCL 约定 v2）、EasyTier 二进制准备、
    /// 发现节点选取（PCL GetTargetPeers）、服务端/客户端进程管理、CLI peer 刷新与 Ping、UDP 广播 LAN 发现。
    /// </summary>
    public static class EasyTierService
    {
        /// <summary>房主固定虚拟 IP（PCL 约定：只允许这个 IP 作为房主）。</summary>
        public const string HostIp = "10.114.114.114";
        /// <summary>PCL 约定当前版本。</summary>
        public const int InviteCodeVersion = 2;

        private const string DefaultVersion = "v2.6.4";
        private const string CoreName = "easytier-core.exe";
        private const string CliName = "easytier-cli.exe";

        // 便携：联机模块放启动器数据目录，不再往 %APPDATA%（C 盘）写。
        private static readonly string PortableToolDir = Paths.Data + "EasyTier\\";
        // 兼容旧版：用户可能已按旧提示把 exe 放进这里，有完整模块就直接复用，不重复下载。
        private static readonly string LegacyToolDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "YCL", "EasyTier") + "\\";
        private static string ToolDir =>
            File.Exists(PortableToolDir + CoreName) && File.Exists(PortableToolDir + CliName) ? PortableToolDir
            : File.Exists(LegacyToolDir + CoreName) && File.Exists(LegacyToolDir + CliName) ? LegacyToolDir
            : PortableToolDir;

        /// <summary>下载进度（0~1）与可读描述，仅联机模块下载期间触发。</summary>
        public static event Action<double, string> DownloadProgress;
        /// <summary>是否处于下载中，用来显示/隐藏进度面板。</summary>
        public static event Action<bool> DownloadBusyChanged;

        private static CancellationTokenSource _downloadCts;
        public static bool IsDownloading => _downloadCts != null;

        /// <summary>用户点「取消下载」时中断当前尝试。</summary>
        public static void CancelDownload()
        {
            try { _downloadCts?.Cancel(); } catch { }
        }

        /// <summary>手动导入下载好的 Windows 压缩包（不删用户原文件）。</summary>
        public static bool InstallFromLocalZip(string zipPath, out string error)
        {
            error = null;
            try
            {
                if (!File.Exists(zipPath)) { error = "文件不存在：" + zipPath; return false; }
                Directory.CreateDirectory(PortableToolDir);
                if (ExtractAndInstall(zipPath, "manual", false)) return true;
                error = "压缩包里没有找到 easytier-core.exe / easytier-cli.exe，请确认下载的是 Windows 完整包。";
                return false;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        private static LinkSession _session;
        public static LinkSession Session => _session;
        public static bool IsRunning => _session != null && IsAlive(_session.CoreProcess);

        public static event Action<LinkState, string> StateChanged;

        private static void Report(LinkState state, string message) => StateChanged?.Invoke(state, message);

        /// <summary>联机模块近期输出（PCL 保留最近 10 条，用于崩溃时给出线索）。</summary>
        private static readonly Queue<string> _logHistory = new Queue<string>(10);

        private static readonly Random _rng = new Random();
        private static int NextRandom(int min, int max)
        {
            lock (_rng) return _rng.Next(min, max);
        }

        // ---------------- 邀请码（PCL 约定 v2） ----------------

        /// <summary>
        /// 创建房间的基础信息：网络名 = P + 端口 4 位十六进制 + '-' + 5 位随机码，密码 5 位随机码。
        /// 节点 ID 此时为 -1（房主待选），最终邀请码在选定发现节点后由 <see cref="FormatInviteCode"/> 生成。
        /// </summary>
        public static InviteCode Create(int port)
        {
            if (port < 1024 || port > 65535)
                throw new Exception("端口须在 1024–65535 之间。请在 Minecraft 多人游戏页开启「对局域网开放」后填写显示的端口。");

            var networkName = "P" + port.ToString("X4") + "-" + RandomCode(5);
            var secret = RandomCode(5);
            return new InviteCode
            {
                Port = port,
                NetworkName = networkName,
                Secret = secret,
                NodeId = -1,
                Version = InviteCodeVersion,
                Raw = null
            };
        }

        /// <summary>
        /// 按 PCL 约定拼出最终邀请码：<c>P◇◇◇◇-△△△△△-△△△△△-◎◎☆☆☆</c>。
        /// 节点段为 000 表示「必须使用自定义节点」。
        /// </summary>
        public static string FormatInviteCode(InviteCode invite, bool hasCustomNodes)
        {
            var nodeHex = hasCustomNodes || invite.NodeId <= 0
                ? "000"
                : invite.NodeId.ToString("X3");
            var code = invite.NetworkName + "-" + invite.Secret + "-" +
                       InviteCodeVersion.ToString().PadLeft(2, '0') + nodeHex;
            return code.ToUpperInvariant().Replace('O', '0').Replace('I', '1');
        }

        /// <summary>
        /// 解析邀请码（PCL <c>FixCodeFormat</c> + <c>ValidateCodeFormat</c> + <c>JoinInternal</c>）。
        /// 兼容【】/[] 包裹、完整消息文本、小写、O/I 混淆、v1 旧格式。
        /// </summary>
        public static InviteCode Parse(string raw)
        {
            var result = new InviteCode { Raw = raw, NodeId = -1 };

            var code = FixCodeFormat(raw);
            var invalid = ValidateCodeFormat(code);
            if (invalid != null) { result.Error = invalid; return result; }

            try
            {
                result.Port = Convert.ToInt32(code.Substring(1, 4), 16);
                result.NetworkName = code.Substring(0, 11);
                result.Secret = code.Substring(12, 5);
                if (int.TryParse(code.Substring(18, 2), out var version)) result.Version = version;
                var nodeHex = code.Substring(20, 3);
                // 000：房主使用了自定义节点列表，加入者必须手动指定相同节点
                result.NodeId = nodeHex == "000" ? -2 : Convert.ToInt32(nodeHex, 16);
            }
            catch (Exception ex)
            {
                result.Error = "邀请码解析失败：" + ex.Message;
                return result;
            }

            if (result.Port < 1024 || result.Port > 65535)
                result.Error = "邀请码里的端口无效。";
            return result;
        }

        /// <summary>规范化邀请码：从完整消息中提取、转大写、纠正 O/I，v1 格式补齐为 -0105E。</summary>
        private static string FixCodeFormat(string code)
        {
            code = Between(code ?? "", "【", "】");
            code = Between(code, "[", "]");
            code = code.Trim().ToUpperInvariant().Replace('O', '0').Replace('I', '1');
            // 版本 1 兼容：长度不足 23 或第 18 位不是 '-' 时，补上旧版的 -0105E
            if (code.Length >= 17 && (code.Length < 23 || (code.Length >= 18 && code[17] != '-')))
                code = code.Substring(0, 17) + "-0105E";
            return code;
        }

        /// <summary>校验邀请码格式，返回错误文案；通过则返回 null。</summary>
        public static string ValidateCodeFormat(string code)
        {
            if (string.IsNullOrEmpty(code)) return "邀请码为空！";
            code = FixCodeFormat(code);
            // 判定是否属于 PCL 约定：第 1 位 P，第 6、11 位为 '-'
            if (!(code.Length >= 14 && code[0] == 'P' && code[5] == '-' && code[11] == '-'))
            {
                if (code.StartsWith("U/", StringComparison.Ordinal))
                    return "这是 HMCL 的邀请码，请让房主改用 PCL / YCL 创建房间后重新分享。";
                if (code.Length == 10)
                    return "这是 PCL 社区版的邀请码，请让房主使用正式版 PCL / YCL 创建房间。";
                return "邀请码有误，请让房主使用 PCL / YCL 创建房间！";
            }
            if (code.Length < 23)
                return "邀请码不完整，应类似 P1F40-A7K2M-Q9W3R-0205E。";
            if (code[17] == '-' && int.TryParse(code.Substring(18, 2), out var version) && version > InviteCodeVersion)
                return "邀请码来自更新的联机约定版本，请更新 YCL 后再联机。";
            return null;
        }

        /// <summary>取 left 与 right 之间的内容；找不到任一标记时返回原文。</summary>
        private static string Between(string text, string left, string right)
        {
            var i = text.IndexOf(left, StringComparison.Ordinal);
            if (i < 0) return text;
            var j = text.IndexOf(right, i + left.Length, StringComparison.Ordinal);
            if (j < 0) return text;
            return text.Substring(i + left.Length, j - i - left.Length);
        }

        private static string RandomCode(int length)
        {
            const string chars = "0123456789ABCDEFGHJKLMNPQRSTUVWXYZ"; // 去掉 I/O 避免混淆
            var bytes = new byte[length];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);
            var sb = new StringBuilder(length);
            foreach (var b in bytes) sb.Append(chars[b % chars.Length]);
            return sb.ToString();
        }

        /// <summary>
        /// 稳定的机器标识哈希（PCL <c>StringExtensions.GetStableHashCode</c> 的 djb2 变体），
        /// 转 36 进制取 6 位，用于生成 <c>--hostname</c>。
        /// </summary>
        private static string StableId()
        {
            var raw = Environment.MachineName + "|" + Environment.UserName;
            ulong h = 5381;
            foreach (var c in raw) h = (h << 5) ^ h ^ c;
            h ^= 0xA98F501BC684032FUL;
            const string digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            if (h == 0) return "000000";
            var sb = new StringBuilder();
            while (h > 0) { sb.Insert(0, digits[(int)(h % 36)]); h /= 36; }
            var s = sb.ToString();
            return s.Length >= 6 ? s.Substring(s.Length - 6) : s.PadLeft(6, '0');
        }

        // ---------------- 二进制准备 ----------------

        /// <summary>EasyTier 核心程序路径（不存在返回 null）。</summary>
        public static string CorePath => File.Exists(ToolDir + CoreName) ? ToolDir + CoreName : null;
        public static string CliPath => File.Exists(ToolDir + CliName) ? ToolDir + CliName : null;
        public static string ToolDirectory => ToolDir;

        /// <summary>确保 EasyTier 二进制存在，缺失时下载官方 release 并解压。</summary>
        public static async Task EnsureBinaryAsync(CancellationToken ct = default)
        {
            if (CorePath != null && CliPath != null) return;

            Directory.CreateDirectory(PortableToolDir);
            CleanStaleDownloads();
            var version = NormalizeVersion(Config.Current.EasyTierVersion);
            var arch = ArchName();
            var zip = PortableToolDir + "easytier.zip";

            // 官方资产名带版本号（v2.6.4 起）：easytier-windows-x86_64-v2.6.4.zip。
            // 老版本没有后缀，保留一次尝试，避免用户手填旧版本时直接失败。
            var names = new[]
            {
                $"easytier-windows-{arch}-{version}.zip",
                $"easytier-windows-{arch}.zip"
            };
            var baseUrl = $"https://github.com/EasyTier/EasyTier/releases/download/{version}/";
            // 国内优先走加速前缀，直连放最后（直连经常整体超时）
            var prefixes = new[]
            {
                "https://gh-proxy.com/",
                "",
                "https://ghfast.top/",
                "https://github.moeyy.xyz/"
            };
            var urls = new List<string>();
            foreach (var name in names)
            foreach (var prefix in prefixes)
                urls.Add(prefix + baseUrl + name);

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                _downloadCts = cts;
                DownloadBusyChanged?.Invoke(true);
                Report(LinkState.Loading, "正在准备联机模块…");
                var reason = "没有可用的下载地址";
                try
                {
                    foreach (var url in urls)
                    {
                        if (cts.IsCancellationRequested) break;
                        var result = await TryDownloadAsync(url, zip, version, cts).ConfigureAwait(false);
                        Log.Info("联机模块尝试结果：" + (result.Ok ? "成功" : "失败 " + result.Error));
                        if (result.Ok) return;
                        if (!string.IsNullOrEmpty(result.Error)) reason = result.Error;
                    }

                    // 兜底：问一次 GitHub API，拿到当前最新 release 里真正的 Windows 资产地址
                    try
                    {
                        var json = await Downloader.GetJsonAsync(
                            "https://api.github.com/repos/EasyTier/EasyTier/releases/latest", cts.Token).ConfigureAwait(false);
                        var assets = json["assets"] as JArray ?? new JArray();
                        var asset = assets.OfType<JObject>()
                            .Select(a => (string)a["browser_download_url"])
                            .FirstOrDefault(u => u != null && u.Contains("easytier-windows-" + arch) && u.EndsWith(".zip"));
                        if (asset != null)
                        {
                            var latestTag = (string)json["tag_name"] ?? version;
                            Log.Info("改用最新联机模块：" + asset);
                            var result = await TryDownloadAsync(asset, zip, latestTag, cts).ConfigureAwait(false);
                            if (result.Ok) return;
                            if (!string.IsNullOrEmpty(result.Error)) reason = result.Error;
                        }
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested) { throw; }
                    catch (Exception ex) { Log.Warn("查询 EasyTier 最新版本失败：" + ex.Message); }
                }
                finally
                {
                    _downloadCts = null;
                    DownloadBusyChanged?.Invoke(false);
                }

                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                if (cts.IsCancellationRequested) throw new OperationCanceledException("下载已取消");

                Log.Warn("联机模块下载失败：" + reason);
                throw new Exception(
                    "联机模块还没准备好：" + HumanReason(reason) + "。\n\n" +
                    "可以点「手动导入模块…」选择下载好的 Windows 压缩包，" +
                    "或把 easytier-core.exe 与 easytier-cli.exe 放到：\n" + PortableToolDir);
            }
        }

        /// <summary>清掉上次失败留下的 .part 分段与临时包，避免越攒越多。</summary>
        private static void CleanStaleDownloads()
        {
            try
            {
                foreach (var f in Directory.GetFiles(PortableToolDir, "easytier.zip.*"))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        /// <summary>把底层异常翻成人能看懂的一句话。</summary>
        private static string HumanReason(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "网络不可用";
            if (raw.IndexOf("取消", StringComparison.Ordinal) >= 0 ||
                raw.IndexOf("cancel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                raw.IndexOf("超时", StringComparison.Ordinal) >= 0 ||
                raw.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0 ||
                raw.IndexOf("没有数据", StringComparison.Ordinal) >= 0)
                return "网络太慢或连接被中断（已尝试全部下载地址）";
            return raw;
        }

        /// <summary>
        /// 联机模块专用下载：直接流式 GET，不经过通用下载器的 HEAD / 分段 / 镜像替换。
        /// HttpWebRequest 的 ReadWriteTimeout 天然实现「20 秒没数据就换源」，
        /// 且每个字节都能上报进度，不会再出现「卡在正在下载联机模块、看不到进度」。
        /// </summary>
        private static async Task DownloadModuleAsync(string url, string path, CancellationToken ct,
            Action<long, long> onProgress)
        {
            Log.Info("联机模块：发起 GET " + url);
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 20000;          // 建立连接 / 等响应头
            req.ReadWriteTimeout = 20000; // 每次读流：20 秒没数据就抛异常，交给上层换源
            req.AllowAutoRedirect = true;
            req.UserAgent = "YCL-Launcher/1.0";
            req.Proxy = WebRequest.DefaultWebProxy;

            using (ct.Register(() => { try { req.Abort(); } catch { } }))
            {
                var responseTask = req.GetResponseAsync();
                var timeoutTask = Task.Delay(TimeSpan.FromSeconds(25), ct);
                if (await Task.WhenAny(responseTask, timeoutTask).ConfigureAwait(false) != responseTask)
                {
                    try { req.Abort(); } catch { }
                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                    throw new TimeoutException("连接超时（25 秒没有响应）");
                }

                using (var resp = (HttpWebResponse)await responseTask.ConfigureAwait(false))
                {
                    if ((int)resp.StatusCode >= 400) throw new Exception("HTTP " + (int)resp.StatusCode + " " + resp.StatusDescription);
                    Log.Info("联机模块：响应 " + (int)resp.StatusCode + "，长度 " + resp.ContentLength);
                    var total = resp.ContentLength;
                    if (total <= 0) total = 20L * 1024 * 1024; // chunked 时给个估算值，进度仍会动
                    using (var src = resp.GetResponseStream())
                    using (var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        var buf = new byte[65536];
                        long done = 0;
                        onProgress(0, total);
                        while (true)
                        {
                            var n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                            if (n <= 0) break;
                            await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                            done += n;
                            onProgress(done, total);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// 单个地址下载：进度实时上报；45 秒没有任何字节才判定卡死换源。
        /// 不再设整体硬超时——慢但一直在下（例如 50KB/s）的连接不该被一刀切掉。
        /// </summary>
        private static async Task<(bool Ok, string Error)> TryDownloadAsync(
            string url, string zipBase, string version, CancellationTokenSource owner)
        {
            // 被放弃的尝试可能还在后台跑，用独立临时文件避免多个任务抢写同一个 .part
            var zip = zipBase + "." + Guid.NewGuid().ToString("N").Substring(0, 8);
            var sw = Stopwatch.StartNew();
            var lastProgress = DateTime.UtcNow;
            var lastBucket = -1;
            var started = false;
            void OnBytes(long done, long total)
            {
                lastProgress = DateTime.UtcNow;
                if (done > 0) started = true;
                var p = total > 0 ? Math.Max(0, Math.Min(1, (double)done / total)) : 0;
                var pct = (int)Math.Round(p * 100);
                var mb = done / 1024.0 / 1024.0;
                var totalMb = total / 1024.0 / 1024.0;
                var speed = sw.Elapsed.TotalSeconds > 0.5 ? done / 1024.0 / sw.Elapsed.TotalSeconds : 0;
                DownloadProgress?.Invoke(p,
                    $"{pct}%  ·  {mb:F1} / {totalMb:F1} MB  ·  {speed:F0} KB/s  ·  已用 {sw.Elapsed:mm\\:ss}");
                var bucket = pct / 10;
                if (bucket > lastBucket)
                {
                    lastBucket = bucket;
                    Report(LinkState.Loading, $"正在下载联机模块… {pct}%（{mb:F1} / {totalMb:F1} MB）");
                }
            }

            using (var stall = new CancellationTokenSource())
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, stall.Token))
            {
                // 连接阶段 .NET Framework 的 socket 可能完全不响应取消令牌，所以要靠监视器
                // 主动放弃这次尝试（不等 downloadTask），否则用户会一直卡在「正在下载联机模块」。
                var monitor = Task.Run(async () =>
                {
                    try
                    {
                        while (!stall.IsCancellationRequested)
                        {
                            await Task.Delay(3000).ConfigureAwait(false);
                            if (!started && sw.Elapsed.TotalSeconds > 45)
                            {
                                Log.Warn("联机模块 45 秒连不上，换源：" + url);
                                stall.Cancel(); return;
                            }
                            if ((DateTime.UtcNow - lastProgress).TotalSeconds > 20)
                            {
                                Log.Warn("联机模块 20 秒无数据，换源：" + url);
                                stall.Cancel(); return;
                            }
                        }
                    }
                    catch { }
                });

                try
                {
                    Log.Info("下载联机模块：" + url);
                    DownloadProgress?.Invoke(0, "0%  ·  正在连接…");
                    var downloadTask = DownloadModuleAsync(url, zip, linked.Token, OnBytes);
                    var finished = await Task.WhenAny(downloadTask, monitor).ConfigureAwait(false);
                    if (finished != downloadTask)
                    {
                        stall.Cancel();
                        // 后台任务可能还挂着 socket，吞掉它之后的异常，避免未观察异常
                        _ = downloadTask.ContinueWith(t => { var ignored = t.Exception; },
                            TaskContinuationOptions.OnlyOnFaulted);
                        return (false, "该地址无响应或长时间没有数据，已跳过");
                    }
                    await downloadTask.ConfigureAwait(false);
                    var info = new FileInfo(zip);
                    if (!info.Exists || info.Length < 2 * 1024 * 1024)
                        return (false, "下载不完整（小于 2MB）");
                    if (ExtractAndInstall(zip, version, true)) return (true, null);
                    return (false, "压缩包里没有找到 easytier-core.exe / easytier-cli.exe");
                }
                catch (OperationCanceledException) when (owner.IsCancellationRequested) { throw; }
                catch (OperationCanceledException)
                {
                    return (false, "该地址下载中断，已跳过");
                }
                catch (Exception ex)
                {
                    Log.Warn("联机模块下载失败（" + url + "）：" + ex.Message);
                    return (false, ex.Message);
                }
                finally
                {
                    stall.Cancel();
                    try { await monitor.ConfigureAwait(false); } catch { }
                    try { File.Delete(zip); } catch { }
                }
            }
        }

        /// <summary>版本号统一成 v 开头；空值用内置默认。</summary>
        private static string NormalizeVersion(string raw)
        {
            var version = string.IsNullOrWhiteSpace(raw) ? DefaultVersion : raw.Trim();
            if (!version.StartsWith("v", StringComparison.OrdinalIgnoreCase)) version = "v" + version;
            return version;
        }

        /// <summary>解压并把整包（含 wintun.dll 等依赖）铺到工具目录，返回是否成功。</summary>
        private static bool ExtractAndInstall(string zip, string version, bool deleteZip = true)
        {
            var extractDir = PortableToolDir + "extract\\";
            try
            {
                if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
                ZipFile.ExtractToDirectory(zip, extractDir);
                var core = FindFile(extractDir, CoreName);
                if (core == null) throw new Exception("压缩包内未找到 " + CoreName);
                // 以 core 所在目录为根整体复制：EasyTier 依赖 wintun.dll 才能建虚拟网卡，
                // 只复制两个 exe 会让创建房间直接失败。
                var root = Path.GetDirectoryName(core);
                CopyTree(root, PortableToolDir);
                if (!File.Exists(PortableToolDir + CliName)) throw new Exception("压缩包内未找到 " + CliName);
                File.WriteAllText(PortableToolDir + "version.txt", version);
                try { Directory.Delete(extractDir, true); if (deleteZip) File.Delete(zip); } catch { }
                Report(LinkState.Loading, "联机模块已就绪");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn("解压联机模块失败：" + ex.Message);
                return false;
            }
        }

        private static void CopyTree(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(from))
            {
                var target = Path.Combine(to, Path.GetFileName(file));
                try { File.Copy(file, target, true); } catch { }
            }
            foreach (var dir in Directory.GetDirectories(from))
                CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)));
        }

        private static string ArchName()
        {
            if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64) return "arm64";
            if (RuntimeInformation.ProcessArchitecture == Architecture.Arm) return "arm";
            return Environment.Is64BitProcess ? "x86_64" : "i686";
        }

        private static string FindFile(string root, string name)
        {
            try
            {
                return Directory.GetFiles(root, name, SearchOption.AllDirectories).FirstOrDefault();
            }
            catch { return null; }
        }

        // ---------------- 发现节点（PCL GetTargetPeers） ----------------

        private const string NodesApiUrl = "https://uptime.easytier.cn/api/nodes?page=1&per_page=1000";
        private const string NodesCdnUrl = "https://easytier.meloong.com/?page=1&per_page=1000";

        /// <summary>
        /// 基础启动参数。取自 PCL 官方 ServerConfig 的 <c>Link.Argument</c>：
        /// <c>--enable-kcp-proxy --use-smoltcp --encryption-algorithm=chacha20 --no-tun --compression=zstd --multi-thread</c>。
        /// 其中 <c>--no-tun</c> 让我们不创建虚拟网卡（免管理员权限），加入者靠 <c>--port-forward</c> 访问房主。
        /// </summary>
        private const string BaseArgument =
            "--enable-kcp-proxy --use-smoltcp --encryption-algorithm=chacha20 --no-tun --compression=zstd --multi-thread";

        /// <summary>官方 ServerConfig 的 Link.PeersBlackList。</summary>
        private static readonly string[] PeersBlackList = { "udp://43.139.42.188:11010" };
        /// <summary>官方 ServerConfig 的 Link.MandatoryPeers（当前为空）。</summary>
        private static readonly string[] MandatoryPeers = new string[0];
        /// <summary>官方 ServerConfig 的 Link.Peers（节点列表不可用时的兜底）。</summary>
        private static readonly string[] FallbackPeers = { "tcp://c.oee.icu:60006" };
        /// <summary>官方 ServerConfig 的 Link.DiscoverPeer（回退发现节点）。</summary>
        private const string FallbackDiscoverPeer = "tcp://183.250.239.213:11010";
        /// <summary>官方 ServerConfig 的 Link.DiscoverPeerId。</summary>
        private const int FallbackDiscoverPeerId = 226;
        /// <summary>官方 ServerConfig 的 Link.RandomPeer：加入者额外连接的中继节点数量。</summary>
        private const int RelayCount = 3;

        /// <summary>用户填写的自定义节点（对应 PCL 的「自定义节点」设置）。</summary>
        public static List<string> CustomPeers()
        {
            return (Config.Current.LinkNodes ?? "")
                .Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => !string.IsNullOrEmpty(x)).ToList();
        }

        /// <summary>
        /// 从在线节点列表解析出可用节点（PCL <c>GetTargetPeers</c> 的过滤与负载计算）。
        /// 返回按负载从低到高排序的列表；源站不可用时回退 CDN 缓存并随机排序（负载数据可能过期）。
        /// </summary>
        private static async Task<(List<EasyTierNode> Nodes, bool FromCdn)> FetchNodesAsync(int forcedNodeId, CancellationToken ct)
        {
            JObject raw;
            var fromCdn = false;
            try
            {
                raw = await Downloader.GetJsonAsync(NodesApiUrl, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn("从源站获取节点列表失败，将使用 CDN 缓存：" + ex.Message);
                raw = await Downloader.GetJsonAsync(NodesCdnUrl, ct).ConfigureAwait(false);
                fromCdn = true;
            }
            return (ParseNodeList(raw, forcedNodeId, fromCdn), fromCdn);
        }

        /// <summary>
        /// 解析节点列表 JSON（纯函数，便于单测与诊断）。
        /// 真正的数据在 <c>data.items</c> 下；<paramref name="forcedNodeId"/> 命中的节点跳过全部筛选（PCL 的 ForcedPass）。
        /// </summary>
        public static List<EasyTierNode> ParseNodeList(JObject raw, int forcedNodeId, bool fromCdn)
        {
            // 节点列表真正的数据在 data.items 下（data 必须是对象，结构不符时按空列表处理）
            var items = (raw?["data"] as JObject)?["items"] as JArray ?? new JArray();
            var nodes = new List<EasyTierNode>();
            foreach (var item in items.OfType<JObject>())
            {
                var id = (int?)item["id"] ?? -1;
                // 状态检查
                if (!((bool?)item["is_active"] ?? false) || !((bool?)item["is_approved"] ?? false)) continue;

                var address = (string)item["address"];
                if (string.IsNullOrEmpty(address)) continue;

                // 若为指定的发现节点，忽略后续检查（PCL 的 ForcedPass）
                if (id != forcedNodeId)
                {
                    if (id == FallbackDiscoverPeerId) continue;          // 不主动选取回退发现节点
                    if (PeersBlackList.Contains(address)) continue;       // 黑名单
                    var usageCheck = (double?)item["usage_percentage"] ?? 0;
                    // 0 负载的节点可能有问题，让它只有 1% 概率被选中
                    if (usageCheck == 0 && NextRandom(1, 101) != 1) continue;
                    // 标签检查：必须同时含「国内」和「MC中继」
                    var tags = (item["tags"] as JArray)?.Select(t => (string)t).ToList() ?? new List<string>();
                    if (!tags.Contains("国内") || !tags.Contains("MC中继")) continue;
                }

                var usage = (double?)item["usage_percentage"] ?? 0;
                var health = (double?)item["health_percentage_24h"] ?? 0;
                nodes.Add(new EasyTierNode
                {
                    NodeId = id,
                    Url = address,
                    Name = (string)item["name"] ?? address,
                    Usage = usage,
                    Health = health,
                    // PCL 的负载公式：负载 × (110 - 可用率)，越低越好
                    Load = usage * (110 - health),
                    AllowRelay = (bool?)item["allow_relay"] ?? false,
                    Active = true
                });
            }

            if (fromCdn)
            {
                // 回退到 CDN 缓存时负载数据可能过期，直接随机选择
                nodes = nodes.OrderBy(_ => NextRandom(0, int.MaxValue)).ToList();
            }
            else
            {
                nodes = nodes.OrderBy(n => n.Load).ToList();
            }
            return nodes;
        }

        /// <summary>供界面展示的节点列表（按 PCL 规则过滤并按负载排序）。</summary>
        public static async Task<List<EasyTierNode>> GetNodesAsync(CancellationToken ct = default)
        {
            var custom = CustomPeers();
            if (custom.Count > 0)
                return custom.Select((url, i) => new EasyTierNode
                {
                    NodeId = -1, Url = url, Name = "自定义节点 " + (i + 1), Active = true
                }).ToList();

            try
            {
                var (nodes, _) = await FetchNodesAsync(-1, ct).ConfigureAwait(false);
                if (nodes.Count > 0) return nodes;
                Log.Warn("节点列表为空，使用内置回退节点");
            }
            catch (Exception ex)
            {
                Log.Warn("获取 EasyTier 节点失败，使用内置回退节点：" + ex.Message);
            }

            return new List<EasyTierNode>
            {
                new EasyTierNode { NodeId = FallbackDiscoverPeerId, Url = FallbackDiscoverPeer, Name = "回退发现节点", Active = true }
            }.Concat(FallbackPeers.Select((url, i) => new EasyTierNode
            {
                NodeId = -1, Url = url, Name = "公共节点 " + (i + 1), Active = true
            })).ToList();
        }

        /// <summary>房间已过期（邀请码里的发现节点已不在节点列表中）。这类错误不能回退，必须直接中止。</summary>
        private sealed class RoomExpiredException : Exception
        {
            public RoomExpiredException(string message) : base(message) { }
        }

        /// <summary>
        /// 计算需要连接的节点列表，并返回最终使用的发现节点 ID（PCL <c>GetTargetPeers</c>）。
        /// 房主只连发现节点；加入者额外连 <see cref="RelayCount"/> 个中继节点以改善打洞成功率。
        /// </summary>
        public static async Task<(List<string> Peers, int DiscoverNodeId)> GetTargetPeersAsync(
            bool isHost, int discoverNodeId, CancellationToken ct)
        {
            var finalPeers = new List<string>();
            var finalDiscoverId = -1;

            var custom = CustomPeers();
            if (custom.Count > 0)
            {
                // PCL：填写了自定义节点就只连这些，覆盖一切自动选择
                if (discoverNodeId != -2 && !isHost)
                    Log.Warn("房主可能没有使用自定义节点设置，请确认你们的自定义节点设置是否一致！");
                Log.Info("使用自定义节点：" + string.Join(", ", custom));
                return (custom, discoverNodeId);
            }

            // 邀请码节点段为 000 且自己没填自定义节点：无法确定房主用的节点
            if (discoverNodeId == -2 && !isHost)
                throw new Exception(
                    "这个邀请码使用了自定义节点：请在「设置 → 联机 → 自定义节点」中填写与房主相同的内容，才能进入该房间！");

            try
            {
                var (nodes, _) = await FetchNodesAsync(discoverNodeId, ct).ConfigureAwait(false);

                EasyTierNode selected = null;
                if (discoverNodeId == -1)
                {
                    // 房主：按负载均衡选一个不做中继的发现节点
                    selected = nodes.FirstOrDefault(n => !n.AllowRelay);
                }
                else if (discoverNodeId > 0)
                {
                    // 加入者：按邀请码里的 ID 选；找不到说明房间已过期
                    selected = nodes.FirstOrDefault(n => n.NodeId == discoverNodeId);
                    if (selected == null)
                    {
                        Log.Warn($"未找到 ID {discoverNodeId} 的发现节点");
                        throw new RoomExpiredException("房间已过期，请让房主重新创建房间！");
                    }
                }

                if (selected == null)
                {
                    Log.Warn("将使用回退发现节点");
                    selected = new EasyTierNode { NodeId = FallbackDiscoverPeerId, Url = FallbackDiscoverPeer, Name = "回退发现节点" };
                }

                finalPeers.Add(selected.Url);
                finalDiscoverId = selected.NodeId;
                Log.Info($"发现节点：{selected.Url} (ID: {finalDiscoverId})");

                // 中继节点：房主只连发现节点，不连中继
                if (!isHost)
                {
                    var relays = nodes.Where(n => n.AllowRelay).ToList();
                    if (relays.Count < RelayCount)
                        throw new Exception($"可用的中继节点数量不足，需要 {RelayCount} 个，实际 {relays.Count} 个");
                    finalPeers.AddRange(relays.Take(RelayCount).Select(n => n.Url));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (RoomExpiredException) { throw; } // 房间过期不能回退，直接中止
            catch (Exception ex)
            {
                Log.Warn("获取节点列表失败，联机质量可能受到影响：" + ex.Message);
                // 节点列表拿不到是「公共节点服务不可用」的强信号，必须让用户看到
                Report(LinkState.Loading, "无法获取节点列表，已改用内置节点（公共节点服务可能暂时不可用）…");
                finalPeers.AddRange(FallbackPeers);
                if (finalDiscoverId <= 0)
                {
                    finalPeers.Add(FallbackDiscoverPeer);
                    finalDiscoverId = FallbackDiscoverPeerId;
                }
            }

            finalPeers.AddRange(MandatoryPeers);
            return (finalPeers.Distinct().ToList(), finalDiscoverId);
        }

        // ---------------- 端口与进程 ----------------

        /// <summary>当前已被占用的端口（PCL <c>GetUsedPorts</c>）。</summary>
        private static HashSet<int> GetUsedPorts()
        {
            var set = new HashSet<int>();
            try
            {
                var props = IPGlobalProperties.GetIPGlobalProperties();
                foreach (var ep in props.GetActiveTcpListeners()) set.Add(ep.Port);
                foreach (var ep in props.GetActiveUdpListeners()) set.Add(ep.Port);
                foreach (var conn in props.GetActiveTcpConnections()) set.Add(conn.LocalEndPoint.Port);
            }
            catch (Exception ex) { Log.Warn("读取已占用端口失败：" + ex.Message); }
            return set;
        }

        /// <summary>
        /// 寻找若干个连续编号的可用端口（PCL <c>FindFreePorts</c>）。
        /// <c>--listeners</c> 会占用【当前、当前+1、当前+2】共三个端口，所以必须连续。
        /// </summary>
        public static int[] FindFreePorts(int consecutiveCount, params int[] extraBlackList)
        {
            var used = GetUsedPorts();
            foreach (var p in extraBlackList) used.Add(p);

            for (var port = 12000 + NextRandom(0, 1001); port <= 65000 - consecutiveCount; port++)
            {
                var ok = true;
                for (var i = 0; i < consecutiveCount; i++)
                {
                    if (used.Contains(port + i)) { ok = false; break; }
                }
                if (!ok) continue;
                var result = new int[consecutiveCount];
                for (var i = 0; i < consecutiveCount; i++) result[i] = port + i;
                return result;
            }
            throw new Exception("未能找到可用的端口！");
        }

        /// <summary>作为房主启动房间（PCL <c>InitLaunch</c> 的房主分支）。</summary>
        public static Task<LinkSession> StartHostAsync(InviteCode invite, EasyTierNode preferredNode = null,
            CancellationToken ct = default)
        {
            // 房主默认 -1（按负载自动选）；用户在界面上手动指定了节点则以其为准
            if (preferredNode != null && preferredNode.NodeId > 0) invite.NodeId = preferredNode.NodeId;
            else invite.NodeId = -1;
            return StartAsync(invite, true, ct);
        }

        /// <summary>作为加入者连接房间。节点一律按邀请码里的 ID 选择，忽略界面上的节点选择。</summary>
        public static Task<LinkSession> StartJoinAsync(InviteCode invite, CancellationToken ct = default)
            => StartAsync(invite, false, ct);

        private static async Task<LinkSession> StartAsync(InviteCode invite, bool isHost, CancellationToken ct)
        {
            await EnsureBinaryAsync(ct).ConfigureAwait(false);

            Report(LinkState.Loading, "正在获取节点列表…");
            var (peers, discoverNodeId) = await GetTargetPeersAsync(isHost, invite.NodeId, ct).ConfigureAwait(false);

            Report(LinkState.Loading, "正在启动联机模块…");
            var freePorts = FindFreePorts(5, invite.Port);
            var session = new LinkSession
            {
                IsHost = isHost,
                NetworkName = invite.NetworkName,
                Secret = invite.Secret,
                GamePort = invite.Port,
                ClientPort = isHost ? 0 : freePorts[0],
                RpcPort = freePorts[1],
                ListenersPort = freePorts[2], // 它会占用【当前、当前 +1、当前 +2】共三个端口
                DiscoverNodeId = discoverNodeId,
                Hostname = (isHost ? "Server-" : "Client-") + StableId()
            };
            invite.NodeId = discoverNodeId;
            session.InviteCode = FormatInviteCode(invite, CustomPeers().Count > 0);

            var args = new List<string>(BaseArgument.Split(' '));
            args.Add("--network-name=" + session.NetworkName);
            args.Add("--network-secret=" + session.Secret);
            args.Add("--listeners");
            args.Add(session.ListenersPort.ToString());
            args.Add("--rpc-portal");
            args.Add(session.RpcPort.ToString());
            args.Add("--private-mode");
            args.Add("true");
            args.Add("--hostname=" + session.Hostname);

            if (isHost)
            {
                // 固定房主 IP（也确保房间中只有一个房主），只放行游戏端口
                args.Add("-i");
                args.Add(HostIp);
                args.Add("--tcp-whitelist=" + session.GamePort);
                args.Add("--udp-whitelist=" + session.GamePort);
            }
            else
            {
                // DHCP 自动分配虚拟 IP；加入者不放行任何端口，靠端口转发访问房主
                args.Add("-d");
                args.Add("--tcp-whitelist=0");
                args.Add("--udp-whitelist=0");
                var target = HostIp + ":" + session.GamePort;
                // IPv6 回环 + IPv4 回环各转发一份，兼容不同解析顺序
                args.Add("--port-forward"); args.Add($"tcp://[{IPAddress.IPv6Loopback}]:{session.ClientPort}/{target}");
                args.Add("--port-forward"); args.Add($"udp://[{IPAddress.IPv6Loopback}]:{session.ClientPort}/{target}");
                args.Add("--port-forward"); args.Add($"tcp://{IPAddress.Loopback}:{session.ClientPort}/{target}");
                args.Add("--port-forward"); args.Add($"udp://{IPAddress.Loopback}:{session.ClientPort}/{target}");
            }

            foreach (var peer in peers) { args.Add("-p=" + peer); }
            if (Config.Current.LinkLatencyFirst) args.Add("--latency-first");

            session.CoreProcess = StartProcess(CorePath, args, isHost ? "联机模块（房主）" : "联机模块（加入）");
            _session = session;
            _cliFailCount = 0;

            try
            {
                await WaitForConnectionAsync(session, ct).ConfigureAwait(false);
            }
            catch
            {
                // 启动失败时不要留下孤儿进程（不触发状态事件，保留真正的失败原因）
                KillSession();
                throw;
            }

            // 等待连接稳定，最多 5s（PCL：房主直接跳过）
            if (!isHost)
            {
                Report(LinkState.Loading, "连接优化中……");
                for (var i = 0; i < 50; i++)
                {
                    var server = GetTargetPeer(session);
                    if (server != null && !server.Relay && server.LatencyMs < 100) break;
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
            session.Connected = true;

            if (isHost)
            {
                Report(LinkState.Finished, $"房间已创建，邀请码：{session.InviteCode}");
            }
            else
            {
                // 加入者才需要广播，让本机 Minecraft 的多人游戏页发现房间
                StartBroadcast(session);
                Report(LinkState.Finished, $"已加入房间，本机地址：{session.JoinAddress}");
            }
            return session;
        }

        /// <summary>
        /// 等待与目标节点建立连接（PCL <c>InitLaunch</c> 的等待循环）。
        /// 进度停滞超过 30 秒按「无法启动 / 无法连节点 / 无法连房主」分别给出原因。
        /// </summary>
        private static async Task WaitForConnectionAsync(LinkSession session, CancellationToken ct)
        {
            var timeoutCounter = 0;
            double progress = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(500, ct).ConfigureAwait(false); // 先等半秒，避免核心还没起来就跑 CLI

                // 会话被外部终止（用户点了「停止联机」等）：这不是启动失败，别报成「无法启动」
                if (!ReferenceEquals(_session, session))
                    throw new OperationCanceledException("联机已停止。");

                if (!IsAlive(session.CoreProcess))
                    throw new Exception("联机模块异常退出。近期日志：\n" + string.Join("\n", _logHistory.ToArray()));

                await RefreshPeersAsync(ct).ConfigureAwait(false);

                var ping = GetPeerPing(session);
                if (ping > 0)
                {
                    Log.Info($"已与目标建立连接，当前 Ping 为 {ping:0.0}ms");
                    return;
                }

                // peerCount：-1 = CLI 无返回；0 = 未连到任何节点；>0 = 连到了节点但没连上房主
                var peerCount = session.Peers == null ? -1 : session.Peers.Count(p => p.LatencyMs > 0);
                string title;
                double next;
                if (peerCount == -1)
                {
                    title = "正在启动联机模块……";
                    next = Math.Max(0.15, Math.Min(0.25, progress + 0.02));
                }
                else if (peerCount == 0)
                {
                    title = "正在连接到节点……";
                    next = Math.Max(session.IsHost ? 0.5 : 0.3, Math.Min(session.IsHost ? 0.95 : 0.5, progress + 0.02));
                }
                else
                {
                    title = "正在连接到房主……";
                    next = Math.Max(Math.Min(0.45 + peerCount * 0.05, 0.65), Math.Min(0.95, progress + 0.02));
                }
                Report(LinkState.Loading, title);

                // 超时判定：进度不再前进即计数
                if (next != progress) { progress = next; timeoutCounter = 0; }
                else if (timeoutCounter < 30 * 2) timeoutCounter++;
                else
                {
                    var log = string.Join("\n", _logHistory.ToArray());
                    if (peerCount == -1)
                        throw new Exception(
                            "联机模块已启动，但查询不到节点信息（CLI 无响应）。\n" +
                            "可能的原因：\n" +
                            "- 联机模块文件不完整，请在联机页重新下载或手动导入\n" +
                            "- 本机安全软件拦截了联机模块的本地通信\n\n" +
                            "近期日志：\n" + log);
                    if (peerCount == 0)
                        throw new Exception(
                            "无法连接到任何节点。\n" +
                            "可能的原因：\n" +
                            "- EasyTier 公共节点服务暂时不可用（节点列表接口与内置节点都连不上）\n" +
                            "- 你的网络或安全软件拦截了出站连接\n\n" +
                            "可以在「设置 → 联机 → 自定义节点」里填写自建节点后重试。\n\n" +
                            "近期日志：\n" + log);
                    throw new Exception("无法连接到房主。可能的原因：\n- 你或者房主的网络环境不佳\n- 房主已关闭房间\n- 邀请码输错了");
                }
            }
        }

        private static Process StartProcess(string file, IEnumerable<string> args, string title)
        {
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = ToolDir,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in args) psi.Arguments += Quote(arg) + " ";
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (s, e) => OnProcessLine(e.Data, false);
            proc.ErrorDataReceived += (s, e) => OnProcessLine(e.Data, true);
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            Log.Info($"启动{title}：{file} {psi.Arguments}");
            return proc;
        }

        private static void OnProcessLine(string line, bool isError)
        {
            if (string.IsNullOrEmpty(line)) return;
            if (isError) Log.Warn("[EasyTier] " + line); else Log.Info("[EasyTier] " + line);
            lock (_logHistory)
            {
                _logHistory.Enqueue(line);
                while (_logHistory.Count > 10) _logHistory.Dequeue();
            }
            if (line.IndexOf("new peer connection added", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("peer connection removed", StringComparison.OrdinalIgnoreCase) >= 0)
                Log.Info("联机节点状态变化：" + line);
        }

        private static string Quote(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            if (arg.IndexOf(' ') < 0 && arg.IndexOf('"') < 0) return arg;
            // Windows CRT 引号转义：反斜杠翻倍 + \" + 结尾反斜杠翻倍
            var sb = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1).Append('"');
                    backslashes = 0;
                    continue;
                }
                if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                sb.Append(c);
            }
            sb.Append('\\', backslashes * 2).Append('"');
            return sb.ToString();
        }

        private static bool IsAlive(Process p)
        {
            try { return p != null && !p.HasExited; }
            catch { return false; }
        }

        // ---------------- CLI 节点信息获取（PCL RefreshPeer） ----------------

        /// <summary>CLI 连续失败次数。加载完成后连续失败 4 次则强制断开。</summary>
        private static int _cliFailCount;

        /// <summary>刷新 peer 列表并计算 Ping（PCL <c>RefreshPeer</c> + <c>GetPeerPing</c>）。</summary>
        public static async Task RefreshPeersAsync(CancellationToken ct = default)
        {
            var session = _session;
            if (session == null)
            {
                Log.Warn("刷新节点信息失败：当前没有联机会话");
                return;
            }
            if (CliPath == null)
            {
                Log.Warn("刷新节点信息失败：找不到 easytier-cli.exe");
                return;
            }

            try
            {
                var output = await Task.Run(() =>
                {
                    var psi = new ProcessStartInfo(CliPath)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = ToolDir,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                        Arguments = $"-o json -p 127.0.0.1:{session.RpcPort} peer"
                    };
                    using (var p = Process.Start(psi))
                    {
                        if (p == null) return "";
                        // stdout / stderr 必须同时读，否则管道写满会让 CLI 卡死；整体最多等 3 秒
                        var outTask = p.StandardOutput.ReadToEndAsync();
                        var errTask = p.StandardError.ReadToEndAsync();
                        if (!Task.WaitAll(new Task[] { outTask, errTask }, 3000))
                        {
                            try { p.Kill(); } catch { }
                            Log.Warn("联机模块 CLI 响应超时，已终止");
                            return "";
                        }
                        p.WaitForExit(500);
                        return outTask.Result;
                    }
                }, ct).ConfigureAwait(false);

                if (output.IndexOf("lat_ms", StringComparison.Ordinal) < 0)
                    throw new Exception("CLI 调用失败：" + output);

                var peers = ParsePeers(output, out var selfNat);
                session.Peers = peers;
                if (!string.IsNullOrEmpty(selfNat)) session.SelfNatType = selfNat;
                _cliFailCount = 0;
            }
            catch (Exception ex)
            {
                Log.Warn("获取节点信息失败：" + ex.Message);
                // 只有在已成功连接后才累计失败次数（PCL：LinkState = Finished）
                if (session.Connected && ++_cliFailCount >= 4)
                {
                    Report(LinkState.Failed, "获取节点信息失败：" + ex.Message);
                    Stop();
                    return;
                }
            }

            if (session.Peers == null) return;

            var ping = GetPeerPing(session);
            session.PingMs = ping > 0 ? (int)Math.Round(ping) : -1;

            // 加载阶段不做断线判定（PCL 的 Update 只在 Finished 状态运行），否则会把「还没连上」误判成「已断开」
            if (!session.Connected) return;

            // 断线检查（PCL Update）
            if (!IsAlive(session.CoreProcess))
            {
                Report(LinkState.Failed, "联机模块已崩溃。近期日志：\n" + string.Join("\n", _logHistory.ToArray()));
                Stop();
                return;
            }
            if (session.Peers.Count == 0)
            {
                Report(LinkState.Failed, "网络连接已断开，请检查你的网络环境是否正常。");
                Stop();
                return;
            }
            if (!session.IsHost && !session.Peers.Any(p => p.Kind == "Server"))
            {
                Report(LinkState.Failed, "房主已离开房间！");
                Stop();
            }
        }

        /// <summary>
        /// 解析 <c>easytier-cli -o json peer</c> 的输出（PCL <c>Peer</c> 类）。
        /// 过滤掉自己（cost 为 Local），并返回自己的 NAT 类型。
        /// </summary>
        public static List<EasyTierPeer> ParsePeers(string output, out string selfNatType)
        {
            selfNatType = null;
            var result = new List<EasyTierPeer>();
            if (string.IsNullOrWhiteSpace(output)) return result;

            JArray arr;
            try { arr = JArray.Parse(output); }
            catch (Exception ex) { throw new Exception("CLI 输出不是合法 JSON：" + ex.Message); }

            foreach (var item in arr.OfType<JObject>())
            {
                try
                {
                    var peer = new EasyTierPeer
                    {
                        Hostname = (string)item["hostname"] ?? "",
                        Ip = (string)item["ipv4"],
                        NatType = (string)item["nat_type"]
                    };
                    var cost = (string)item["cost"] ?? "";

                    // 类别判定与 PCL 完全一致
                    if (cost == "Local") peer.Kind = "Self";
                    else if (peer.Hostname.StartsWith("Client", StringComparison.Ordinal)) peer.Kind = "Client";
                    else if (peer.Ip == HostIp) peer.Kind = "Server"; // 只允许这个 IP 作为房主
                    else peer.Kind = "Misc";

                    if (double.TryParse((string)item["lat_ms"], System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture, out var lat))
                        peer.LatencyMs = lat;
                    peer.Relay = cost.IndexOf("relay", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (peer.Kind == "Self") selfNatType = peer.NatType;
                    else result.Add(peer);
                }
                catch (Exception ex)
                {
                    Log.Warn($"错误的节点信息（{item}）：{ex.Message}");
                }
            }
            return result;
        }

        /// <summary>
        /// 目标节点的延迟（ms），0 代表尚不可用（PCL <c>GetPeerPing</c>）。
        /// 房主返回所有节点中 Ping 大于 0 的最低值，加入者返回房主的 Ping。
        /// </summary>
        public static double GetPeerPing(LinkSession session)
        {
            var peer = GetTargetPeer(session);
            return peer == null ? 0 : peer.LatencyMs;
        }

        /// <summary>目标节点；没有则为 null（PCL <c>GetTargetPeer</c>）。</summary>
        public static EasyTierPeer GetTargetPeer(LinkSession session)
        {
            var peers = session?.Peers;
            if (peers == null) return null;

            IEnumerable<EasyTierPeer> targets = session.IsHost
                ? peers.Where(p => p.LatencyMs > 0)
                : peers.Where(p => p.Kind == "Server" && p.LatencyMs > 0);

            var list = targets.ToList();
            if (list.Count == 0) return null;
            var min = list.Min(p => p.LatencyMs);
            return list.First(p => p.LatencyMs == min);
        }

        /// <summary>停止当前联机会话，清理进程与残留（PCL <c>ProcessStop</c>）。</summary>
        public static void Stop()
        {
            KillSession();
            Report(LinkState.Waiting, "联机已停止");
        }

        /// <summary>清理会话与进程，不触发状态事件（启动失败时用，避免覆盖真正的失败原因）。</summary>
        private static void KillSession()
        {
            var session = _session;
            _session = null;
            _cliFailCount = 0;
            try
            {
                session?.BroadcastCts?.Cancel();
                KillTree(session?.CoreProcess);
                // 关闭本启动器目录下未被捕获的残留进程。
                // 必须按路径过滤：直接按进程名杀会误伤其它启动器（PCL / HMCL 等）正在用的联机模块。
                foreach (var name in new[] { "easytier-core", "easytier-cli" })
                {
                    try
                    {
                        foreach (var p in Process.GetProcessesByName(name))
                        {
                            if (session?.CoreProcess != null && p.Id == session.CoreProcess.Id) continue;
                            string path = null;
                            try { path = p.MainModule?.FileName; } catch { }
                            if (string.IsNullOrEmpty(path) ||
                                !path.StartsWith(ToolDir, StringComparison.OrdinalIgnoreCase)) continue;
                            Log.Info($"停止残留的联机模块，PID：{p.Id}，进程名：{p.ProcessName}");
                            try { p.Kill(); p.Close(); } catch { }
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("停止联机失败：" + ex.Message);
            }
        }

        private static void KillTree(Process proc)
        {
            if (proc == null) return;
            try
            {
                if (!proc.HasExited) proc.Kill();
                proc.WaitForExit(2000);
            }
            catch (Exception ex) { Log.Warn("结束联机进程失败：" + ex.Message); }
        }

        // ---------------- UDP 广播（LAN 房间发现） ----------------

        /// <summary>
        /// 加入者每秒向本机 4445 端口广播一次，让 Minecraft 多人游戏页自动出现房间（PCL <c>Update</c>）。
        /// 房主不需要广播：本机已有自己的局域网房间。
        /// </summary>
        private static void StartBroadcast(LinkSession session)
        {
            session.BroadcastCts = new CancellationTokenSource();
            var token = session.BroadcastCts.Token;
            var payload = Encoding.UTF8.GetBytes($"[MOTD]PCL 联机房间[/MOTD][AD]{session.ClientPort}[/AD]");
            Task.Run(async () =>
            {
                try
                {
                    using (var udp = new UdpClient())
                    {
                        udp.EnableBroadcast = true;
                        var endpoint = new IPEndPoint(IPAddress.Loopback, 4445);
                        while (!token.IsCancellationRequested && IsAlive(session.CoreProcess))
                        {
                            try { await udp.SendAsync(payload, payload.Length, endpoint).ConfigureAwait(false); }
                            catch { }
                            await Task.Delay(1000, token).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Log.Warn("UDP 广播失败：" + ex.Message); }
            }, token);
        }
    }
}
