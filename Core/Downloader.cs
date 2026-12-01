using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace YCL.Core
{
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

        /// <summary>根据设置把官方源替换为 BMCLAPI 镜像。</summary>
        public static string Mirror(string url)
        {
            if (url == null) return null;
            if (!string.Equals(Config.Current.DownloadSource, "bmclapi", StringComparison.OrdinalIgnoreCase))
                return url;
            return url
                .Replace("https://launchermeta.mojang.com", "https://bmclapi2.bangbang93.com")
                .Replace("https://piston-meta.mojang.com", "https://bmclapi2.bangbang93.com")
                .Replace("https://piston-data.mojang.com", "https://bmclapi2.bangbang93.com")
                .Replace("https://launcher.mojang.com", "https://bmclapi2.bangbang93.com")
                .Replace("https://libraries.minecraft.net", "https://bmclapi2.bangbang93.com/maven")
                .Replace("https://resources.download.minecraft.net", "https://bmclapi2.bangbang93.com/assets");
        }

        public static async Task<string> GetStringAsync(string url, CancellationToken ct = default)
        {
            Exception last = null;
            for (var i = 0; i < 3; i++)
            {
                try
                {
                    using (var resp = await Client.GetAsync(Mirror(url), ct).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    last = ex;
                    await Task.Delay(400 * (i + 1), ct).ConfigureAwait(false);
                }
            }
            throw new Exception("请求失败：" + url + "\n" + last?.Message, last);
        }

        /// <summary>POST JSON 并返回解析后的对象（Modrinth 批量查询用）。</summary>
        public static async Task<JObject> PostJsonAsync(string url, string json, CancellationToken ct = default)
        {
            using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
            using (var response = await Client.PostAsync(Mirror(url), content, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return JObject.Parse(text);
            }
        }

        /// <summary>POST JSON 并返回数组。</summary>
        public static async Task<JArray> PostJsonArrayAsync(string url, string json, CancellationToken ct = default)
        {
            using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
            using (var response = await Client.PostAsync(Mirror(url), content, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return JArray.Parse(text);
            }
        }
        public static async Task<JObject> GetJsonAsync(string url, CancellationToken ct = default)
            => JObject.Parse(await GetStringAsync(url, ct).ConfigureAwait(false));

        /// <summary>下载单个文件。sha1/size 为空时跳过校验。</summary>
        public static async Task DownloadAsync(string url, string path, string sha1 = null, long size = -1,
            IProgress<double> progress = null, CancellationToken ct = default)
        {
            if (File.Exists(path) && size >= 0 && new FileInfo(path).Length == size)
            {
                if (string.IsNullOrEmpty(sha1) || await Task.Run(() => Sha1Of(path), ct).ConfigureAwait(false) == sha1.ToLowerInvariant())
                {
                    progress?.Report(1);
                    return;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path));

            // 先试镜像，失败再回退官方源
            var candidates = new List<string> { Mirror(url) };
            if (candidates[0] != url) candidates.Add(url);

            Exception last = null;
            foreach (var candidate in candidates)
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (var resp = await Client.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        var total = resp.Content.Headers.ContentLength ?? size;
                        using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                        {
                            var buffer = new byte[81920];
                            long done = 0;
                            int read;
                            while ((read = await src.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                            {
                                await dst.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                                done += read;
                                if (total > 0) progress?.Report((double)done / total);
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(sha1))
                    {
                        var actual = await Task.Run(() => Sha1Of(path), ct).ConfigureAwait(false);
                        if (!string.Equals(actual, sha1, StringComparison.OrdinalIgnoreCase))
                            throw new Exception("SHA1 校验失败：" + path);
                    }
                    progress?.Report(1);
                    return;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    last = ex;
                    await Task.Delay(500 * (attempt + 1), ct).ConfigureAwait(false);
                }
            }
            throw new Exception("下载失败：" + url + "\n" + last?.Message, last);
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
