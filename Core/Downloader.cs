using System;
using System.Collections.Generic;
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

        /// <summary>
        /// 下载单个文件：支持断点续传（.part）与大文件分段并发；镜像失败自动回退官方源。
        /// </summary>
        public static async Task DownloadAsync(string url, string path, string sha1 = null, long size = -1,
            IProgress<double> progress = null, CancellationToken ct = default)
        {
            if (File.Exists(path) && (size < 0 || new FileInfo(path).Length == size))
            {
                if (string.IsNullOrEmpty(sha1) || await Task.Run(() => Sha1Of(path), ct).ConfigureAwait(false) == sha1.ToLowerInvariant())
                {
                    progress?.Report(1);
                    return;
                }
            }
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }

            Directory.CreateDirectory(Path.GetDirectoryName(path));

            var candidates = new List<string> { Mirror(url) };
            if (candidates[0] != url) candidates.Add(url);

            Exception last = null;
            foreach (var candidate in candidates)
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    await DownloadCoreAsync(candidate, path, size, progress, ct).ConfigureAwait(false);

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

        private static async Task DownloadCoreAsync(string url, string path, long expectedSize,
            IProgress<double> progress, CancellationToken ct)
        {
            var total = expectedSize;
            if (total <= 0)
            {
                try
                {
                    using (var head = await Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, url), ct).ConfigureAwait(false))
                        total = head.Content.Headers.ContentLength ?? -1;
                }
                catch { total = -1; }
            }

            // 大文件先尝试分段并发（4 段，支持断点）
            if (total >= 4 * 1024 * 1024)
            {
                try
                {
                    await SegmentedAsync(url, path, total, progress, ct).ConfigureAwait(false);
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

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);

            using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (existing > 0 && response.StatusCode == HttpStatusCode.OK) existing = 0; // 忽略 Range，从头开始
                response.EnsureSuccessStatusCode();

                var contentLength = response.Content.Headers.ContentLength;
                var totalSize = contentLength.HasValue ? existing + contentLength.Value : total;

                using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var destination = new FileStream(part, existing > 0 ? FileMode.Append : FileMode.Create,
                           FileAccess.Write, FileShare.Read, 81920, true))
                {
                    var buffer = new byte[81920];
                    long done = existing;
                    int read;
                    while ((read = await source.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        await destination.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                        done += read;
                        if (totalSize > 0) progress?.Report((double)done / totalSize.Value);
                    }
                }
            }

            if (total.HasValue && new FileInfo(part).Length != total.Value)
                throw new Exception($"下载不完整：{new FileInfo(part).Length}/{total.Value}");

            MoveOverwrite(part, path);
        }

        /// <summary>分段并发下载，每段独立 .part，合并后校验大小。</summary>
        private static async Task SegmentedAsync(string url, string path, long total, IProgress<double> progress, CancellationToken ct)
        {
            const int segments = 4;
            var parts = new string[segments];
            long done = 0;
            var tasks = new List<Task>();

            for (var i = 0; i < segments; i++)
            {
                var start = total * i / segments;
                var end = total * (i + 1) / segments - 1;
                var part = path + ".part" + i;
                parts[i] = part;
                var index = i;

                tasks.Add(Task.Run(async () =>
                {
                    var existing = File.Exists(part) ? new FileInfo(part).Length : 0;
                    var length = end - start + 1;
                    if (existing > length) { File.Delete(part); existing = 0; }
                    Interlocked.Add(ref done, existing);

                    if (existing == length) return;

                    var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Range = new RangeHeaderValue(start + existing, end);

                    using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        if (response.StatusCode != HttpStatusCode.PartialContent)
                            throw new Exception("服务器不支持分段下载");
                        using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var destination = new FileStream(part, existing > 0 ? FileMode.Append : FileMode.Create,
                                   FileAccess.Write, FileShare.Read, 81920, true))
                        {
                            var buffer = new byte[81920];
                            int read;
                            while ((read = await source.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                            {
                                await destination.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                                var current = Interlocked.Add(ref done, read);
                                progress?.Report(Math.Min(1, (double)current / total));
                            }
                        }
                    }
                }, ct));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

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
