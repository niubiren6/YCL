using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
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

    /// <summary>解析出的邀请码。</summary>
    public class InviteCode
    {
        public int Port { get; set; }
        public string NetworkName { get; set; }
        public string Secret { get; set; }
        /// <summary>发现节点 ID：-1 自动，-2 需自定义节点。</summary>
        public int NodeId { get; set; } = -1;
        public string Raw { get; set; }
        public string Error { get; set; }
        public bool Valid => string.IsNullOrEmpty(Error);
    }

    /// <summary>发现节点（来自 uptime.easytier.cn 或自定义）。</summary>
    public class EasyTierNode
    {
        public string Id { get; set; }
        public string Url { get; set; }
        public string Name { get; set; }
        public double Health { get; set; } = 100;
        public double Usage { get; set; }
        public bool Active { get; set; } = true;
        public string Display => $"{Name}  (负载 {Usage:F0}% / 健康 {Health:F0}%)";
    }

    /// <summary>一个 peer 连接信息。</summary>
    public class EasyTierPeer
    {
        public string Hostname { get; set; }
        public string Ip { get; set; }
        public double LatencyMs { get; set; } = -1;
        public string NatType { get; set; }
        public bool Relay { get; set; }
        public string Kind { get; set; } = "Misc"; // Client / Server / Misc / Self
    }

    /// <summary>联机会话（正在运行的一场房间）。</summary>
    public class LinkSession
    {
        public bool IsHost { get; set; }
        public string NetworkName { get; set; }
        public string Secret { get; set; }
        public int GamePort { get; set; }
        public string InviteCode { get; set; }
        public string VirtualIp { get; set; }
        public List<EasyTierPeer> Peers { get; set; } = new List<EasyTierPeer>();
        public int PingMs { get; set; } = -1;
        public DateTime Started { get; set; } = DateTime.Now;
        public Process CoreProcess { get; set; }
        public int RpcPort { get; set; }
        public CancellationTokenSource BroadcastCts { get; set; }
        public string JoinableIp => IsHost ? VirtualIp : (Peers.FirstOrDefault(p => p.Kind == "Server")?.Ip ?? VirtualIp);
    }

    /// <summary>
    /// 联机核心（§14）：邀请码编解码、EasyTier 二进制准备、发现节点选取、
    /// 服务端/客户端进程管理、peer 刷新与 Ping、UDP 广播 LAN 发现。
    /// </summary>
    public static class EasyTierService
    {
        private const string HostIp = "10.114.114.114";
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

        // ---------------- 邀请码 ----------------

        /// <summary>
        /// 创建房间并生成邀请码：P + 端口4位十六进制 + '-' + 5位36进制随机码 + '-' + 5位密码。
        /// 例：P1F40-A7K2M-Q9W3R
        /// </summary>
        public static InviteCode Create(int port)
        {
            if (port < 1024 || port > 65535)
                throw new Exception("端口须在 1024–65535 之间。请在 Minecraft 多人游戏页开启「对局域网开放」后填写显示的端口。");

            var networkName = "P" + port.ToString("X4") + "-" + RandomCode(5);
            var secret = RandomCode(5);
            var code = networkName + "-" + secret;
            return new InviteCode
            {
                Port = port,
                NetworkName = networkName,
                Secret = secret,
                NodeId = -1,
                Raw = code
            };
        }

        /// <summary>
        /// 解析邀请码，兼容【】/[]、小写、O/I 混淆、版本标记与旧格式。
        /// </summary>
        public static InviteCode Parse(string raw)
        {
            var code = (raw ?? "").Trim();
            // 去掉包裹符与空白
            code = code.Replace("【", "").Replace("】", "").Replace("[", "").Replace("]", "").Replace(" ", "");
            // 纠正易混字符：O→0、I→1（Code39/Base36 惯例）
            code = code.ToUpperInvariant().Replace('O', '0').Replace('I', '1');

            var result = new InviteCode { Raw = raw, NodeId = -1 };

            // 兼容 v2 版本标记：末尾 -0105E 之类视为节点 ID 提示，先剥掉
            var versionMark = Regex.Match(code, @"-(\d{4})[A-Z0-9]$");
            var body = versionMark.Success ? code.Substring(0, versionMark.Index) : code;

            // 标准格式：PXXXX-XXXXXXX-XXXXX（网络名 5 位 + 密码 5 位）
            var match = Regex.Match(body, @"^P([0-9A-F]{4})-([0-9A-Z]{5})-([0-9A-Z]{5})$");
            if (match.Success)
            {
                result.Port = Convert.ToInt32(match.Groups[1].Value, 16);
                result.NetworkName = "P" + match.Groups[1].Value + "-" + match.Groups[2].Value;
                result.Secret = match.Groups[3].Value;
                if (result.Port < 1024 || result.Port > 65535)
                    result.Error = "邀请码里的端口无效。";
                return result;
            }

            // v1 兼容：PXXXX-XXXXXXX（无密码段），补 -0105E
            var legacy = Regex.Match(body, @"^P([0-9A-F]{4})-([0-9A-Z]{5})$");
            if (legacy.Success)
            {
                result.Port = Convert.ToInt32(legacy.Groups[1].Value, 16);
                result.NetworkName = "P" + legacy.Groups[1].Value + "-" + legacy.Groups[2].Value;
                result.Secret = "0105E";
                result.NodeId = -2; // 旧格式需自定义节点
                result.Error = null;
                Log.Warn("识别为旧版邀请码，已补默认密码；若无法连接请让房主重新分享邀请码。");
                return result;
            }

            // HMCL U/ 前缀：提示改用 PCL 房主
            if (body.StartsWith("U/") || body.StartsWith("U"))
                result.Error = "这是 HMCL 的邀请码，请让房主改用 PCL / YCL 创建房间后重新分享。";
            else
                result.Error = "邀请码格式不正确，应类似 P1F40-A7K2M-Q9W3R。";
            return result;
        }

        private static string RandomCode(int length)
        {
            const string chars = "0123456789ABCDEFGHJKLMNPQRSTUVWXYZ"; // 去掉 I/O避免混淆
            var bytes = new byte[length];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);
            var sb = new StringBuilder(length);
            foreach (var b in bytes) sb.Append(chars[b % chars.Length]);
            return sb.ToString();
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

        /// <summary>不经过同步上下文的进度转发，保证下载线程里也能立刻刷新界面。</summary>
        private sealed class ProgressSink : IProgress<double>
        {
            private readonly Action<double> _report;
            public ProgressSink(Action<double> report) { _report = report; }
            public void Report(double value) { try { _report(value); } catch { } }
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

        // ---------------- 发现节点 ----------------

        /// <summary>公共备用节点（API 不可用时使用；均为 easytier 官方/社区公共节点）。</summary>
        private static readonly string[] FallbackNodes =
        {
            "tcp://public.easytier.cn:11010",
            "tcp://public2.easytier.cn:11010",
            "udp://public.easytier.top:11010"
        };

        /// <summary>获取发现节点：优先自定义 → API → 内置回退，按负载与健康排序。</summary>
        public static async Task<List<EasyTierNode>> GetNodesAsync(CancellationToken ct = default)
        {
            var custom = (Config.Current.LinkNodes ?? "").Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => !string.IsNullOrEmpty(x)).ToList();
            if (custom.Count > 0)
                return custom.Select((url, i) => new EasyTierNode { Id = "custom" + i, Url = url, Name = "自定义节点 " + (i + 1), Active = true }).ToList();

            var list = new List<EasyTierNode>();
            // 开源版不强制联网取配置；API 失败静默回退内置节点。
            try
            {
                var json = await Downloader.GetJsonAsync("https://uptime.easytier.cn/api/nodes", ct).ConfigureAwait(false);
                var arr = json["data"] as JArray ?? new JArray();
                foreach (var item in arr.OfType<JObject>())
                {
                    var url = (string)item["url"] ?? (string)item["address"];
                    if (string.IsNullOrEmpty(url)) continue;
                    var node = new EasyTierNode
                    {
                        Id = (string)item["id"] ?? (string)item["node_id"] ?? url,
                        Url = url,
                        Name = (string)item["name"] ?? (string)item["display_name"] ?? url,
                        Health = (double?)item["health"] ?? 100,
                        Usage = (double?)item["usage_percentage"] ?? 0,
                        Active = (bool?)item["is_active"] ?? true,
                    };
                    var tags = item["tags"] as JArray;
                    var tagText = tags == null ? "" : string.Join(" ", tags.Select(t => (string)t));
                    if (!node.Active || (bool?)item["is_approved"] == false || node.Usage <= 0) continue;
                    if (tagText.Contains("国内") && tagText.Contains("MC中继")) node.Health += 20; // 优先国内 MC 中继
                    list.Add(node);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("获取 EasyTier 节点失败，使用内置节点：" + ex.Message);
            }

            if (list.Count == 0)
                list.AddRange(FallbackNodes.Select((url, i) => new EasyTierNode
                {
                    Id = "fallback" + i, Url = url, Name = "公共节点 " + (i + 1), Active = true
                }));

            return list.OrderByDescending(n => n.Health - n.Usage).ToList();
        }

        // ---------------- 端口与进程 ----------------

        /// <summary>查找若干个空闲 UDP/TCP 端口。</summary>
        public static int[] FindFreePorts(int count)
        {
            var listeners = new List<TcpListener>();
            var ports = new List<int>();
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    listeners.Add(listener);
                    ports.Add(((IPEndPoint)listener.LocalEndpoint).Port);
                }
            }
            finally
            {
                foreach (var l in listeners) l.Stop();
            }
            return ports.ToArray();
        }

        /// <summary>作为房主启动房间。</summary>
        public static async Task<LinkSession> StartHostAsync(InviteCode invite, EasyTierNode node, CancellationToken ct = default)
        {
            await EnsureBinaryAsync(ct).ConfigureAwait(false);
            var ports = FindFreePorts(2);
            var session = new LinkSession
            {
                IsHost = true,
                NetworkName = invite.NetworkName,
                Secret = invite.Secret,
                GamePort = invite.Port,
                InviteCode = invite.Raw,
                VirtualIp = HostIp,
                RpcPort = ports[0]
            };

            var args = new List<string>
            {
                "--network-name", session.NetworkName,
                "--network-secret", session.Secret,
                "-i", session.VirtualIp,
                "--rpc-portal", $"127.0.0.1:{session.RpcPort}",
                "--tcp-whitelist", session.GamePort.ToString(),
                "--udp-whitelist", session.GamePort.ToString()
            };
            if (node != null && !string.IsNullOrEmpty(node.Url))
            {
                args.Add("--peers"); args.Add(node.Url);
            }
            if (Config.Current.LinkLatencyFirst) args.Add("--latency-first");

            session.CoreProcess = StartProcess(CorePath, args, "联机模块（房主）");
            _session = session;
            Report(LinkState.Loading, "联机模块已启动，等待玩家加入…");
            StartBroadcast(session);
            return session;
        }

        /// <summary>作为加入者连接房间。</summary>
        public static async Task<LinkSession> StartJoinAsync(InviteCode invite, EasyTierNode node, CancellationToken ct = default)
        {
            await EnsureBinaryAsync(ct).ConfigureAwait(false);
            var ports = FindFreePorts(4);
            var session = new LinkSession
            {
                IsHost = false,
                NetworkName = invite.NetworkName,
                Secret = invite.Secret,
                GamePort = invite.Port,
                InviteCode = invite.Raw,
                RpcPort = ports[0]
            };

            var args = new List<string>
            {
                "--network-name", session.NetworkName,
                "--network-secret", session.Secret,
                "-d", // DHCP 自动分配虚拟 IP
                "--rpc-portal", $"127.0.0.1:{session.RpcPort}"
            };
            if (node != null && !string.IsNullOrEmpty(node.Url))
            {
                args.Add("--peers"); args.Add(node.Url);
            }
            // 端口转发：把本机游戏端口转发到虚拟网内的房主
            foreach (var p in new[] { session.GamePort, session.GamePort + 1 })
            {
                args.Add("--port-forward"); args.Add($"tcp://0.0.0.0:{p}");
                args.Add("--port-forward"); args.Add($"udp://0.0.0.0:{p}");
            }
            if (Config.Current.LinkLatencyFirst) args.Add("--latency-first");

            session.CoreProcess = StartProcess(CorePath, args, "联机模块（加入）");
            _session = session;
            Report(LinkState.Loading, "正在连接房主…");
            return session;
        }

        private static Process StartProcess(string file, IEnumerable<string> args, string title)
        {
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = ToolDir
            };
            foreach (var arg in args) psi.Arguments += Quote(arg) + " ";
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) Log.Info("[EasyTier] " + e.Data); };
            proc.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) Log.Warn("[EasyTier] " + e.Data); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            Log.Info($"启动{title}：{file} {psi.Arguments}");
            return proc;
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

        /// <summary>刷新 peer 列表并计算 Ping；返回当前会话。</summary>
        public static async Task RefreshPeersAsync(CancellationToken ct = default)
        {
            var session = _session;
            if (session == null || CliPath == null) return;

            var psi = new ProcessStartInfo(CliPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = ToolDir,
                Arguments = $"peer -p {session.RpcPort}"
            };
            try
            {
                var output = await Task.Run(() =>
                {
                    using (var p = Process.Start(psi))
                    {
                        if (p == null) return "";
                        var text = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(3000);
                        return text;
                    }
                }, ct).ConfigureAwait(false);

                var peers = ParsePeers(output);
                session.Peers = peers;
                var valid = peers.Where(p => p.LatencyMs >= 0).ToList();
                session.PingMs = valid.Count > 0 ? (int)valid.Min(p => p.LatencyMs) : -1;
            }
            catch (Exception ex)
            {
                Log.Warn("刷新联机节点失败：" + ex.Message);
            }
        }

        private static List<EasyTierPeer> ParsePeers(string output)
        {
            var result = new List<EasyTierPeer>();
            if (string.IsNullOrWhiteSpace(output)) return result;
            foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var peer = new EasyTierPeer();
                var latency = Regex.Match(line, @"(\d+(?:\.\d+)?)\s*(?:ms|毫秒)");
                if (latency.Success) peer.LatencyMs = double.Parse(latency.Groups[1].Value);
                var ip = Regex.Match(line, @"\b(10\.\d+\.\d+\.\d+)\b");
                if (ip.Success) peer.Ip = ip.Groups[1].Value;
                if (line.IndexOf("relay", StringComparison.OrdinalIgnoreCase) >= 0) peer.Relay = true;
                if (line.IndexOf("client", StringComparison.OrdinalIgnoreCase) >= 0) peer.Kind = "Client";
                else if (line.IndexOf("server", StringComparison.OrdinalIgnoreCase) >= 0) peer.Kind = "Server";
                else if (line.IndexOf("self", StringComparison.OrdinalIgnoreCase) >= 0) peer.Kind = "Self";
                // 主机名：取首个非表格列文本
                var nameMatch = Regex.Match(line, @"^\s*([A-Za-z0-9_-]{3,})\s+");
                if (nameMatch.Success) peer.Hostname = nameMatch.Groups[1].Value;
                if (!string.IsNullOrEmpty(peer.Ip) || latency.Success)
                {
                    peer.NatType = Regex.Match(line, @"(Full|Cone|Symmetric|Easy|Hard)\s*NAT").Groups[0].Value;
                    result.Add(peer);
                }
            }
            return result;
        }

        /// <summary>停止当前联机会话，清理进程与残留。</summary>
        public static void Stop()
        {
            var session = _session;
            if (session == null) return;
            try
            {
                session.BroadcastCts?.Cancel();
                KillTree(session.CoreProcess);
                _session = null;
                Report(LinkState.Waiting, "联机已停止");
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

        private static void StartBroadcast(LinkSession session)
        {
            session.BroadcastCts = new CancellationTokenSource();
            var token = session.BroadcastCts.Token;
            var payload = Encoding.UTF8.GetBytes($"[MOTD]PCL 联机房间[/MOTD][AD]{session.GamePort}[/AD]");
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
