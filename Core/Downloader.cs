using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace YCL.Core
{
    /// <summary>带 HTTP 状态码的请求异常：用于区分「可重试」与「立即失败」（401/403/404）。</summary>
    public class HttpStatusException : Exception
    {
        public HttpStatusCode Status { get; private set; }
        public HttpStatusException(HttpStatusCode status, string url)
            : base($"HTTP {(int)status} {status}：{url}")
        {
            Status = status;
        }

        /// <summary>不可重试的状态：鉴权失败、不存在，重试只是浪费时间。</summary>
        public bool IsFatal => Status == HttpStatusCode.Unauthorized || Status == HttpStatusCode.Forbidden
                               || Status == HttpStatusCode.NotFound || Status == HttpStatusCode.Gone;
        public bool IsRateLimited => (int)Status == 429;
    }
    /// <summary>
    /// 全局限速器：令牌桶，每 100~200ms 补充一次。
    /// MaxDownloadSpeed=0 表示不限速；所有下载线程共享同一个桶，限制的是总速度。
    /// </summary>
    internal sealed class SpeedLimiter
    {
        private static SpeedLimiter _current;
        private static double _currentLimit = -1;

        private readonly object _gate = new object();
        private readonly double _bytesPerSecond;
        private double _tokens;
        private DateTime _last = DateTime.UtcNow;

        public static SpeedLimiter Current
        {
            get
            {
                var mbps = Math.Max(0.0, Config.Current.MaxDownloadSpeed);
                lock (typeof(SpeedLimiter))
                {
                    if (_current == null || _currentLimit != mbps)
                    {
                        _current = new SpeedLimiter(mbps);
                        _currentLimit = mbps;
                    }
                    return _current;
                }
            }
        }

        private SpeedLimiter(double mbps)
        {
            _bytesPerSecond = mbps * 1024.0 * 1024.0;
            _tokens = _bytesPerSecond / 4; // 允许 250ms 的突发
        }

        public bool Enabled { get { return _bytesPerSecond > 0; } }

        public async Task WaitAsync(int bytes, CancellationToken ct)
        {
            if (!Enabled) return;
            var capacity = _bytesPerSecond / 4;
            while (true)
            {
                double delayMs;
                lock (_gate)
                {
                    var now = DateTime.UtcNow;
                    _tokens = Math.Min(capacity, _tokens + (now - _last).TotalSeconds * _bytesPerSecond);
                    _last = now;
                    _tokens -= bytes;
                    if (_tokens >= 0) return;
                    delayMs = Math.Min(200.0, -_tokens / _bytesPerSecond * 1000.0);
                }
                await Task.Delay((int)Math.Max(1, delayMs), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 全局下载计量：累计字节、实时速率、活跃连接数。
    /// 任务管理器（§10.7）用它显示「速度 / 已下载 / 线程数」，不必让每个调用方自己统计。
    /// </summary>
    public static class DownloadMeter
    {
        private static readonly object Gate = new object();
        private static long _total;
        private static long _lastSample;
        private static DateTime _lastAt = DateTime.UtcNow;
        private static double _speed;
        private static int _active;
        private static int _peakActive;

        /// <summary>本次运行累计下载字节数。</summary>
        public static long TotalBytes => Interlocked.Read(ref _total);

        /// <summary>当前活跃连接数。</summary>
        public static int ActiveConnections => Volatile.Read(ref _active);

        /// <summary>本次运行出现过的最大并发连接数。</summary>
        public static int PeakConnections => Volatile.Read(ref _peakActive);

        /// <summary>最近一次采样得到的瞬时速度（字节/秒）。</summary>
        public static double Speed
        {
            get { lock (Gate) return _speed; }
        }

        internal static void Add(int bytes)
        {
            if (bytes <= 0) return;
            Interlocked.Add(ref _total, bytes);
        }

        internal static void Enter()
        {
            var now = Interlocked.Increment(ref _active);
            if (now > Volatile.Read(ref _peakActive)) Volatile.Write(ref _peakActive, now);
        }

        internal static void Exit()
        {
            if (Interlocked.Decrement(ref _active) < 0) Interlocked.Exchange(ref _active, 0);
        }

        /// <summary>按已累计字节数计算速率，界面每 300ms 调用一次即可。</summary>
        public static void Sample()
        {
            lock (Gate)
            {
                var now = DateTime.UtcNow;
                var elapsed = (now - _lastAt).TotalSeconds;
                if (elapsed < 0.2) return;
                var total = Interlocked.Read(ref _total);
                _speed = Math.Max(0, (total - _lastSample) / elapsed);
                _lastSample = total;
                _lastAt = now;
            }
        }

        /// <summary>断点续传或跳过已有文件时，把已存在字节计入总量，避免速度曲线从 0 突变。</summary>
        internal static void Seed(long bytes)
        {
            if (bytes <= 0) return;
            Interlocked.Add(ref _total, bytes);
            lock (Gate) _lastSample = Interlocked.Read(ref _total);
        }

        public static string SpeedText
        {
            get
            {
                var s = Speed;
                if (s < 1024) return s <= 0 ? "0 B/s" : s.ToString("F0") + " B/s";
                if (s < 1024 * 1024) return (s / 1024).ToString("F1") + " KB/s";
                return (s / 1024 / 1024).ToString("F2") + " MB/s";
            }
        }

        public static string TotalText
        {
            get
            {
                var t = TotalBytes;
                if (t < 1024 * 1024) return (t / 1024.0).ToString("F1") + " KB";
                if (t < 1024L * 1024 * 1024) return (t / 1024.0 / 1024).ToString("F1") + " MB";
                return (t / 1024.0 / 1024 / 1024).ToString("F2") + " GB";
            }
        }
    }

    /// <summary>统一下载器：镜像替换、重试、SHA1 校验、并发下载。</summary>
    public static class Downloader
    {
        private static readonly HttpClient Client = CreateClient();

        private static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            ServicePointManager.DefaultConnectionLimit = 64;
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                UseCookies = false
            };
            var c = new HttpClient(handler);
            c.Timeout = TimeSpan.FromSeconds(100);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("YCL/0.1");
            return c;
        }

        /// <summary>自动模式测速结果：bmclapi / official。默认先用镜像，测速后再纠正。</summary>
        private static string _fastSource = "bmclapi";

        /// <summary>当前实际使用的源（供界面显示与日志排查）。</summary>
        public static string CurrentSource
        {
            get
            {
                var mode = Config.Current.DownloadSource ?? "auto";
                if (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase)) return _fastSource;
                return string.Equals(mode, "bmclapi", StringComparison.OrdinalIgnoreCase) ? "bmclapi" : "official";
            }
        }

        /// <summary>
        /// 自动模式测速：分别拉一次版本清单，谁先回来用谁。
        /// 只在启动时跑一次，失败就保持默认的 BMCLAPI。
        /// </summary>
        public static async Task ProbeSourceAsync(CancellationToken ct = default)
        {
            if (!string.Equals(Config.Current.DownloadSource ?? "auto", "auto", StringComparison.OrdinalIgnoreCase)) return;
            const string official = "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json";
            const string mirror = "https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json";
            var mirrorMs = await ProbeOneAsync(mirror, ct).ConfigureAwait(false);
            var officialMs = await ProbeOneAsync(official, ct).ConfigureAwait(false);
            if (mirrorMs <= 0 && officialMs <= 0) return;
            _fastSource = mirrorMs > 0 && (officialMs <= 0 || mirrorMs <= officialMs) ? "bmclapi" : "official";
            Log.Info($"下载源测速：BMCLAPI {mirrorMs}ms / 官方 {officialMs}ms → 使用 {_fastSource}");
        }

        private static async Task<long> ProbeOneAsync(string url, CancellationToken ct)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(6000);
                    using (var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return -1;
                        sw.Stop();
                        return sw.ElapsedMilliseconds;
                    }
                }
            }
            catch { return -1; }
        }

        /// <summary>根据设置把官方源替换为 BMCLAPI 镜像。</summary>
        public static string Mirror(string url)
        {
            if (url == null) return null;
            if (!string.Equals(CurrentSource, "bmclapi", StringComparison.OrdinalIgnoreCase))
                return url;
            return url
                .Replace("https://launchermeta.mojang.com", "https://bmclapi2.bangbang93.com")
                .Replace("https://piston-meta.mojang.com", "https://bmclapi2.bangbang93.com")
                .Replace("https://piston-data.mojang.com", "https://bmclapi2.bangbang93.com")
                .Replace("https://launcher.mojang.com", "https://bmclapi2.bangbang93.com")
                .Replace("https://libraries.minecraft.net", "https://bmclapi2.bangbang93.com/maven")
                .Replace("https://resources.download.minecraft.net", "https://bmclapi2.bangbang93.com/assets");
        }

        /// <summary>统一发送 GET 文本请求：镜像失败自动回退官方源。</summary>
        public static async Task<string> GetStringAsync(string url, CancellationToken ct = default,
            IDictionary<string, string> headers = null)
        {
            var mirrored = Mirror(url);
            try
            {
                return await GetStringCoreAsync(url, ct, headers, true).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (mirrored != url)
            {
                // 镜像挂了（DNS/证书/超时）时再试一次官方地址，避免下载页直接空白
                Log.Warn("镜像请求失败，回退官方源：" + url + " → " + ex.Message);
                return await GetStringCoreAsync(url, ct, headers, false).ConfigureAwait(false);
            }
        }

        /// <summary>429 等 10 秒重试，401/403/404 立即失败，其余退避重试 3 次。</summary>
        private static async Task<string> GetStringCoreAsync(string url, CancellationToken ct,
            IDictionary<string, string> headers, bool useMirror)
        {
            Exception last = null;
            for (var i = 0; i < 3; i++)
            {
                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, useMirror ? Mirror(url) : url))
                    {
                        ApplyHeaders(request, headers);
                        using (var resp = await Client.SendAsync(request, ct).ConfigureAwait(false))
                        {
                            if (!resp.IsSuccessStatusCode)
                            {
                                var status = new HttpStatusException(resp.StatusCode, url);
                                // 403 在 CurseForge 上存在「同一 URL 这次 403、下次 200」的抖动
                                // （实测同一 Key 同一地址两次结果不同），因此 JSON 接口重试一次再放弃。
                                if (status.Status == HttpStatusCode.Forbidden && i < 2)
                                {
                                    await Task.Delay(1000, ct).ConfigureAwait(false);
                                    continue;
                                }
                                if (status.IsFatal) throw status;
                                if (status.IsRateLimited)
                                {
                                    last = status;
                                    await Task.Delay(10000, ct).ConfigureAwait(false);
                                    continue;
                                }
                                throw status;
                            }
                            return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        }
                    }
                }
                catch (HttpStatusException ex) when (ex.IsFatal) { throw; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    await Task.Delay(RetryDelay(i), ct).ConfigureAwait(false);
                }
            }
            throw new Exception("请求失败：" + url + "\n" + last?.Message, last);
        }

        /// <summary>退避间隔：首次较长（网络抖动常见），随后缩短再拉长。</summary>
        private static int RetryDelay(int attempt)
        {
            if (attempt == 0) return 2000;
            if (attempt == 1) return 500;
            return 8000;
        }


        /// <summary>把自定义请求头（如 CurseForge 的 x-api-key）附加到请求上。</summary>
        private static void ApplyHeaders(HttpRequestMessage request, IDictionary<string, string> headers)
        {
            if (headers == null) return;
            foreach (var pair in headers)
            {
                if (string.IsNullOrEmpty(pair.Key) || string.IsNullOrEmpty(pair.Value)) continue;
                request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
        }

        /// <summary>
        /// CurseForge 自 2026-07-16 起对 CDN 直链下载强制要求 API Key，
        /// 未携带的请求直接返回 401。这里按目标主机自动附加，密钥不会发给第三方域名。
        /// </summary>
        private static readonly string[] CurseForgeHosts =
        {
            "api.curseforge.com",
            "edge.forgecdn.net",
            "mediafilez.forgecdn.net"
        };

        internal static void ApplyCdnAuth(HttpRequestMessage request, string url)
        {
            if (request == null || string.IsNullOrEmpty(url)) return;
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return;
            if (!CurseForgeHosts.Any(h => string.Equals(uri.Host, h, StringComparison.OrdinalIgnoreCase))) return;

            var key = Environment.GetEnvironmentVariable("PCL_CURSEFORGE_API_KEY");
            if (string.IsNullOrWhiteSpace(key)) key = Config.Current.CurseForgeApiKey;
            if (string.IsNullOrWhiteSpace(key)) return;
            key = key.Trim();

            // cfc_ 开头的新式令牌走 Authorization: Key（API 主机），
            // 而 CDN 直链仍按旧规则用 x-api-key。
            var isApi = string.Equals(uri.Host, "api.curseforge.com", StringComparison.OrdinalIgnoreCase);
            if (isApi && key.StartsWith("cfc_", StringComparison.OrdinalIgnoreCase))
            {
                if (!request.Headers.Contains("Authorization"))
                    request.Headers.TryAddWithoutValidation("Authorization", "Key " + key);
                return;
            }
            if (request.Headers.Contains("x-api-key")) return;
            request.Headers.TryAddWithoutValidation("x-api-key", key);
        }

        /// <summary>POST JSON 并返回解析后的对象（Modrinth 批量查询用）。带 3 次重试。</summary>
        public static async Task<JObject> PostJsonAsync(string url, string json, CancellationToken ct = default,
            IDictionary<string, string> headers = null)
            => JObject.Parse(await PostStringAsync(url, json, ct, headers).ConfigureAwait(false));

        /// <summary>POST JSON 并返回数组，带 3 次重试。</summary>
        public static async Task<JArray> PostJsonArrayAsync(string url, string json, CancellationToken ct = default,
            IDictionary<string, string> headers = null)
            => JArray.Parse(await PostStringAsync(url, json, ct, headers).ConfigureAwait(false));

        private static async Task<string> PostStringAsync(string url, string json, CancellationToken ct,
            IDictionary<string, string> headers)
        {
            Exception last = null;
            for (var i = 0; i < 3; i++)
            {
                try
                {
                    using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
                    using (var request = new HttpRequestMessage(HttpMethod.Post, Mirror(url)) { Content = content })
                    {
                        ApplyHeaders(request, headers);
                        using (var response = await Client.SendAsync(request, ct).ConfigureAwait(false))
                        {
                            if (!response.IsSuccessStatusCode)
                            {
                                var status = new HttpStatusException(response.StatusCode, url);
                                if (status.IsFatal) throw status;
                                if (status.IsRateLimited)
                                {
                                    last = status;
                                    await Task.Delay(10000, ct).ConfigureAwait(false);
                                    continue;
                                }
                                throw status;
                            }
                            return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        }
                    }
                }
                catch (HttpStatusException ex) when (ex.IsFatal) { throw; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    await Task.Delay(RetryDelay(i), ct).ConfigureAwait(false);
                }
            }
            throw new Exception("POST 请求失败：" + url + "\n" + last?.Message, last);
        }

        public static async Task<JObject> GetJsonAsync(string url, CancellationToken ct = default,
            IDictionary<string, string> headers = null)
            => JObject.Parse(await GetStringAsync(url, ct, headers).ConfigureAwait(false));

        /// <summary>
        /// 读取超时：一次 ReadAsync 超过这个时间没有任何数据就判定连接僵死并断开。
        /// PCL ModNet.vb:1025-1032 用「间隔 &gt; 5s 且速度 &lt; 1K/s」判死，
        /// 这里放宽到 30s，避免把慢速但正常的源误杀。
        /// 注意 HttpClient.Timeout 在 ResponseHeadersRead 模式下不覆盖流读取，
        /// 不加这一层的话服务器挂住会导致下载线程永久卡死。
        /// </summary>
        private const int StallTimeoutMs = 30000;

        /// <summary>
        /// 下载单个文件：支持断点续传（.part）与大文件分段并发；镜像失败自动回退官方源。
        /// </summary>
        public static async Task DownloadAsync(string url, string path, string sha1 = null, long size = -1,
            IProgress<double> progress = null, CancellationToken ct = default)
        {
            if (File.Exists(path) && (size < 0 || new FileInfo(path).Length == size))
            {
                var existingLength = new FileInfo(path).Length;
                // size 与 sha1 都未知时 PCL 同样只检查存在性（FileChecker.Check），
                // 但 0 字节文件必然是坏文件，不能信任
                if (existingLength > 0 &&
                    (string.IsNullOrEmpty(sha1) || await Task.Run(() => Sha1Of(path), ct).ConfigureAwait(false) == sha1.ToLowerInvariant()))
                {
                    progress?.Report(1);
                    return;
                }
            }
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }

            Directory.CreateDirectory(Path.GetDirectoryName(path));

            // 磁盘空间预检（文档 §10.6 / §16）：剩余空间不够就立刻失败，避免下到一半写坏文件
            EnsureFreeSpace(path, size);

            var candidates = new List<string> { Mirror(url) };
            if (candidates[0] != url) candidates.Add(url);

            // 断点续传来源标记：.part 文件跨会话保留，但换源/换版本后同一路径可能对应不同内容，
            // 续传前必须确认来源一致，否则会把两次下载的字节拼在一起
            var resumeKey = (url ?? "") + "|" + size;

            Exception last = null;
            var rateLimitedCount = 0;
            foreach (var candidate in candidates)
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    await DownloadCoreAsync(candidate, path, size, resumeKey, progress, ct).ConfigureAwait(false);

                    if (!string.IsNullOrEmpty(sha1))
                    {
                        var actual = await Task.Run(() => Sha1Of(path), ct).ConfigureAwait(false);
                        if (!string.Equals(actual, sha1, StringComparison.OrdinalIgnoreCase))
                            throw new Exception("SHA1 校验失败：" + path);
                    }
                    progress?.Report(1);
                    return;
                }
                catch (HttpStatusException ex) when (ex.IsFatal)
                {
                    last = ex;
                    // 403 偶发（CDN 鉴权抖动）：先重试一次再判定失败
                    if (ex.Status == HttpStatusCode.Forbidden && attempt == 0)
                    {
                        await Task.Delay(1000, ct).ConfigureAwait(false);
                        continue;
                    }
                    // 401/403/404：换源还有机会（镜像 404 不代表官方 404），
                    // 但官方源都失败了就没必要重试，直接抛出明确原因。
                    if (candidate == url) throw new Exception(BuildFatalMessage(ex, path), ex);
                    break;
                }
                catch (HttpStatusException ex) when (ex.IsRateLimited)
                {
                    last = ex;
                    if (++rateLimitedCount > 3)
                        throw new Exception("下载被限流（HTTP 429）：连续 3 次等待后仍被拒绝，请稍后再试或更换下载源。\n" + path, ex);
                    await Task.Delay(10000, ct).ConfigureAwait(false);
                    attempt--; // 429 不计入失败次数，等够时间再来
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    await Task.Delay(RetryDelay(attempt), ct).ConfigureAwait(false);
                }
            }
            throw new Exception("下载失败：" + url + "\n" + last?.Message, last);
        }

        /// <summary>把致命状态码翻译成可操作的中文提示（§16）。</summary>
        private static string BuildFatalMessage(HttpStatusException ex, string path)
        {
            if (ex.Status == HttpStatusCode.Unauthorized || ex.Status == HttpStatusCode.Forbidden)
                return $"下载被拒绝（HTTP {(int)ex.Status}）：CurseForge 资源需要有效的 API Key，请到设置页填写后重试。\n{path}";
            if (ex.Status == HttpStatusCode.NotFound)
                return $"文件不存在（HTTP 404）：该版本可能已被作者删除或更换了文件名。\n{path}";
            return ex.Message;
        }


        private static async Task DownloadCoreAsync(string url, string path, long expectedSize,
            string resumeKey, IProgress<double> progress, CancellationToken ct)
        {
            var total = expectedSize;
            if (total <= 0)
            {
                try
                {
                    var headRequest = new HttpRequestMessage(HttpMethod.Head, url);
                    ApplyCdnAuth(headRequest, url);
                    using (var head = await Client.SendAsync(headRequest, ct).ConfigureAwait(false))
                        total = head.Content.Headers.ContentLength ?? -1;
                }
                catch (OperationCanceledException) { throw; }
                catch { total = -1; }
            }

            // 续传来源校验：.part 是跨会话保留的，但同一路径在不同版本/不同源下可能是不同内容。
            // 来源标记对不上就清掉残留分段，避免把两次下载的字节拼成一个坏文件。
            if (!ResumeKeyMatches(path, resumeKey)) TryDeleteParts(path);
            WriteResumeKey(path, resumeKey);

            // 大文件先尝试分段并发（4 段，支持断点）
            if (total >= 4 * 1024 * 1024)
            {
                try
                {
                    await SegmentedAsync(url, path, total, progress, ct).ConfigureAwait(false);
                    DeleteResumeKey(path);
                    return;
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    // 服务器不支持 Range 或分段失败：清掉残留分段再走单线程
                    TryDeleteParts(path);
                }
            }

            await SingleAsync(url, path, total > 0 ? total : (long?)null, progress, ct).ConfigureAwait(false);
            DeleteResumeKey(path);
        }

        private static string ResumeKeyPath(string path) => path + ".partkey";

        private static bool ResumeKeyMatches(string path, string resumeKey)
        {
            try
            {
                var keyFile = ResumeKeyPath(path);
                if (!File.Exists(keyFile)) return false;
                return string.Equals(File.ReadAllText(keyFile), resumeKey, StringComparison.Ordinal);
            }
            catch { return false; }
        }

        private static void WriteResumeKey(string path, string resumeKey)
        {
            try { File.WriteAllText(ResumeKeyPath(path), resumeKey); }
            catch { /* 写不了就等于没有断点，下次重下即可 */ }
        }

        private static void DeleteResumeKey(string path)
        {
            try { if (File.Exists(ResumeKeyPath(path))) File.Delete(ResumeKeyPath(path)); }
            catch { }
        }

        /// <summary>
        /// 带僵死检测的读取：超过 StallTimeoutMs 没有任何数据就抛超时。
        /// HttpClient.Timeout 在 ResponseHeadersRead 模式下只覆盖到响应头，
        /// 服务器挂住后 ReadAsync 会永久等待，必须自己加这一层。
        /// </summary>
        private static async Task<int> ReadWithStallGuardAsync(System.IO.Stream source, byte[] buffer,
            CancellationToken ct)
        {
            using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                stall.CancelAfter(StallTimeoutMs);
                try
                {
                    return await source.ReadAsync(buffer, 0, buffer.Length, stall.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"下载停滞超过 {StallTimeoutMs / 1000} 秒，已断开连接。");
                }
            }
        }

        /// <summary>单连接下载，支持从 .part 续传。</summary>
        private static async Task SingleAsync(string url, string path, long? total, IProgress<double> progress, CancellationToken ct)
        {
            var part = path + ".part";
            var existing = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (total.HasValue && existing == total.Value)
            {
                MoveOverwrite(part, path);
                progress?.Report(1);
                return;
            }
            // 残留比目标还大说明来源变了，续传没有意义
            if (total.HasValue && existing > total.Value)
            {
                try { File.Delete(part); } catch { }
                existing = 0;
            }

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);
            ApplyCdnAuth(request, url);

            long? responseLength = null;
            using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.PartialContent)
                    throw new HttpStatusException(response.StatusCode, url);
                if (existing > 0 && response.StatusCode == HttpStatusCode.OK) existing = 0; // 忽略 Range，从头开始

                var contentLength = response.Content.Headers.ContentLength;
                // PCL ModNet.vb:944-946：首线程拿到的大小与校验要求不一致就直接失败，
                // 不等下完再发现，省掉整段流量
                if (total.HasValue && existing == 0 && contentLength.HasValue && contentLength.Value != total.Value)
                    throw new Exception($"文件大小不一致：预期 {total.Value}，服务器返回 {contentLength.Value}");

                var totalSize = contentLength.HasValue ? existing + contentLength.Value : total;
                responseLength = contentLength;
                var limiter = SpeedLimiter.Current;

                using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var destination = new FileStream(part, existing > 0 ? FileMode.Append : FileMode.Create,
                           FileAccess.Write, FileShare.Read, 81920, true))
                {
                    var buffer = new byte[81920];
                    long done = existing;
                    int read;
                    if (existing > 0) DownloadMeter.Seed(existing);
                    DownloadMeter.Enter();
                    try
                    {
                        while ((read = await ReadWithStallGuardAsync(source, buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            await destination.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                            done += read;
                            DownloadMeter.Add(read);
                            if (totalSize > 0) progress?.Report((double)done / totalSize.Value);
                            await limiter.WaitAsync(read, ct).ConfigureAwait(false);
                        }
                    }
                    finally { DownloadMeter.Exit(); }
                }
            }

            var finalLength = new FileInfo(part).Length;
            if (total.HasValue && finalLength != total.Value)
                throw new Exception($"下载不完整：{finalLength}/{total.Value}");
            // total 未知时也不能静默接受截断：服务器给了 Content-Length 就必须对上
            if (!total.HasValue && responseLength.HasValue && finalLength != responseLength.Value)
                throw new Exception($"下载被截断：{finalLength}/{responseLength.Value}");

            MoveOverwrite(part, path);
        }

        /// <summary>分段并发下载，每段独立 .part，合并后校验大小。段数取自「下载并发线程数」设置。</summary>
        private static async Task SegmentedAsync(string url, string path, long total, IProgress<double> progress, CancellationToken ct)
        {
            var segments = Math.Max(1, Math.Min(16, Config.Current.DownloadThreads));
            if (segments <= 1) throw new Exception("分段下载已关闭");
            var parts = new string[segments];
            long done = 0;
            var limiter = SpeedLimiter.Current;
            var tasks = new List<Task>();

            for (var i = 0; i < segments; i++)
            {
                var start = total * i / segments;
                var end = total * (i + 1) / segments - 1;
                var part = path + ".part" + i;
                var index = i; // for 的循环变量在闭包里是共享的，错误信息要用独立副本
                parts[i] = part;

                tasks.Add(Task.Run(async () =>
                {
                    var existing = File.Exists(part) ? new FileInfo(part).Length : 0;
                    var length = end - start + 1;
                    if (existing > length) { File.Delete(part); existing = 0; }
                    Interlocked.Add(ref done, existing);

                    if (existing == length) return;

                    var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Range = new RangeHeaderValue(start + existing, end);
                    ApplyCdnAuth(request, url);

                    using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        if (response.StatusCode != HttpStatusCode.PartialContent)
                        {
                            if (!response.IsSuccessStatusCode) throw new HttpStatusException(response.StatusCode, url);
                            throw new Exception("服务器不支持分段下载");
                        }
                        // PCL ModNet.vb:964-972：分段返回的长度必须等于「段长 - 已下载」，
                        // 否则说明源不支持 Range 或返回了错误的区间，续传会拼出坏文件
                        var expectedLength = length - existing;
                        var contentLength = response.Content.Headers.ContentLength;
                        if (contentLength.HasValue && contentLength.Value != expectedLength)
                            throw new Exception($"分段大小不一致：Range {start + existing}~{end} 预期 {expectedLength}，返回 {contentLength.Value}");

                        using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var destination = new FileStream(part, existing > 0 ? FileMode.Append : FileMode.Create,
                                   FileAccess.Write, FileShare.Read, 81920, true))
                        {
                            var buffer = new byte[81920];
                            long written = existing;
                            int read;
                            if (existing > 0) DownloadMeter.Seed(existing);
                            DownloadMeter.Enter();
                            try
                            {
                                while ((read = await ReadWithStallGuardAsync(source, buffer, ct).ConfigureAwait(false)) > 0)
                                {
                                    // 越界保护：有些源会忽略 Range 的结束位置，多给的字节不能写进去
                                    if (written + read > length) read = (int)(length - written);
                                    if (read <= 0) break;
                                    await destination.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                                    written += read;
                                    var current = Interlocked.Add(ref done, read);
                                    DownloadMeter.Add(read);
                                    progress?.Report(Math.Min(1, (double)current / total));
                                    await limiter.WaitAsync(read, ct).ConfigureAwait(false);
                                    if (written >= length) break;
                                }
                            }
                            finally { DownloadMeter.Exit(); }

                            if (written != length)
                                throw new Exception($"分段 {index} 下载不完整：{written}/{length}");
                        }
                    }
                }, ct));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

            // 合并前逐段复核长度，避免某段被截断却混进最终文件
            for (var i = 0; i < segments; i++)
            {
                var start = total * i / segments;
                var end = total * (i + 1) / segments - 1;
                var expected = end - start + 1;
                var actual = File.Exists(parts[i]) ? new FileInfo(parts[i]).Length : -1;
                if (actual != expected)
                    throw new Exception($"分段 {i} 长度不符：{actual}/{expected}");
            }

            var merged = path + ".part.merged";
            using (var output = new FileStream(merged, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                foreach (var part in parts)
                {
                    using (var input = File.OpenRead(part))
                        await input.CopyToAsync(output, 81920, ct).ConfigureAwait(false);
                }
            }

            var lengthCheck = new FileInfo(merged).Length;
            if (lengthCheck != total)
                throw new Exception($"分段合并不完整：{lengthCheck}/{total}");

            MoveOverwrite(merged, path);
            foreach (var part in parts) { try { File.Delete(part); } catch { } }
            progress?.Report(1);
        }
        /// <summary>
        /// 磁盘空间预检：需要 size + 20MB 余量。size 未知时只要求 20MB（避免把盘写满）。
        /// 目标目录所在盘与数据目录不同也按目标盘判断。
        /// </summary>
        private static void EnsureFreeSpace(string path, long size)
        {
            try
            {
                var full = Path.GetFullPath(path);
                var root = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(root)) return;
                var drive = new DriveInfo(root);
                if (!drive.IsReady) return;
                var needed = (size > 0 ? size : 0) + 20L * 1024 * 1024;
                if (drive.AvailableFreeSpace < needed)
                    throw new Exception($"磁盘空间不足：还需要 {needed / 1024.0 / 1024:F0} MB，" +
                                        $"但 {root} 只剩 {drive.AvailableFreeSpace / 1024.0 / 1024:F0} MB。\n请清理磁盘后重试。");
            }
            catch (Exception ex) when (!(ex.Message.StartsWith("磁盘空间不足", StringComparison.Ordinal)))
            {
                // DriveInfo 在部分网络盘上会抛异常，失败时不做拦截
                Log.Warn("磁盘空间检查失败（忽略）：" + ex.Message);
            }
        }

        /// <summary>批量下载（带并发上限），progress 报告总体进度 0~1。</summary>
        public static async Task DownloadManyAsync(IEnumerable<(string Url, string Path, string Sha1, long Size)> files,
            int concurrency = 8, IProgress<double> progress = null, CancellationToken ct = default)
        {
            var list = files.ToList();
            var totalCount = list.Count;
            if (totalCount == 0) { progress?.Report(1); return; }

            var completed = 0;
            var gate = new SemaphoreSlim(concurrency);
            var tasks = list.Select(async f =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await DownloadAsync(f.Url, f.Path, f.Sha1, f.Size, null, ct).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                    var n = Interlocked.Increment(ref completed);
                    progress?.Report((double)n / totalCount);
                }
            });
            await Task.WhenAll(tasks).ConfigureAwait(false);
            progress?.Report(1);
        }

        private static void TryDeleteParts(string path)
        {
            try
            {
                foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path), Path.GetFileName(path) + ".part*"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch { }
        }

        private static void MoveOverwrite(string source, string target)
        {
            if (File.Exists(target)) File.Delete(target);
            File.Move(source, target);
        }

        public static string Sha1Of(string path)
        {
            using (var sha = SHA1.Create())
            using (var fs = File.OpenRead(path))
            {
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            }
        }
    }
}
