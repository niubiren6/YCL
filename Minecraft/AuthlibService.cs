using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>
    /// 外置登录（authlib-injector / Nide）与启动 agent（文档 §8.4 / §8.6）。
    /// 走标准 Yggdrasil 接口：validate → refresh → authenticate。
    /// </summary>
    public static class AuthlibService
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        public const string AuthlibAgent = "authlib-injector.jar";
        public const string NideAgent = "nide8auth.jar";
        private const string AuthlibUrl = "https://github.com/yushijinhun/authlib-injector/releases/latest/download/authlib-injector.jar";
        private const string NideUrl = "https://auth.mc-user.com:233/nide8auth.jar";

        public static string NormalizeServer(string server)
        {
            var text = (server ?? "").Trim().TrimEnd('/');
            if (text.Length == 0) throw new Exception("请填写外置登录服务器地址。");
            if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                text = "https://" + text;
            return text;
        }

        public static string AgentPath(bool nide) => Path.Combine(Paths.Data, nide ? NideAgent : AuthlibAgent);

        /// <summary>取认证服务器元数据；authlib-injector 用它做 prefetched，省一次网络请求。</summary>
        public static async Task<string> GetMetadataAsync(string server, CancellationToken ct = default)
        {
            using (var resp = await Http.GetAsync(server, ct).ConfigureAwait(false))
            {
                var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    throw new Exception("无法连接认证服务器（HTTP " + (int)resp.StatusCode + "）。");
                JObject.Parse(text);
                return text;
            }
        }

        private static async Task<JObject> PostAsync(string url, JObject body, CancellationToken ct)
        {
            using (var content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"))
            using (var resp = await Http.PostAsync(url, content, ct).ConfigureAwait(false))
            {
                var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    throw new Exception(ExplainError(text, (int)resp.StatusCode));
                return JObject.Parse(text);
            }
        }

        private static string ExplainError(string text, int status)
        {
            try
            {
                var json = JObject.Parse(text);
                var msg = (string)json["errorMessage"] ?? (string)json["error"] ?? text;
                if (status == 403)
                {
                    if (msg.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0 || msg.Contains("密码"))
                        return "密码错误或账号不存在。";
                    if (msg.IndexOf("rate", StringComparison.OrdinalIgnoreCase) >= 0 || msg.Contains("频繁"))
                        return "请求太频繁，请稍后再试。";
                    if (msg.Contains("角色") || msg.IndexOf("profile", StringComparison.OrdinalIgnoreCase) >= 0)
                        return "这个账号还没有创建角色，请先到皮肤站创建。";
                }
                return "认证失败：" + msg;
            }
            catch { return "认证失败（HTTP " + status + "）：" + text; }
        }

        /// <summary>登录并返回一个可直接用于启动的外置账号。</summary>
        public static async Task<Account> LoginAsync(string server, string type, string username,
            string password, CancellationToken ct = default)
        {
            server = NormalizeServer(server);
            var nide = string.Equals(type, "nide", StringComparison.OrdinalIgnoreCase);
            var clientToken = Guid.NewGuid().ToString("N");
            var json = await PostAsync(server + "/authserver/authenticate", new JObject
            {
                ["agent"] = new JObject { ["name"] = "Minecraft", ["version"] = 1 },
                ["username"] = username,
                ["password"] = password,
                ["clientToken"] = clientToken,
                ["requestUser"] = true
            }, ct).ConfigureAwait(false);

            var profile = json["selectedProfile"] as JObject
                          ?? (json["availableProfiles"] as JArray)?.OfType<JObject>().FirstOrDefault();
            if (profile == null)
                throw new Exception("这个账号没有可用的游戏角色，请先到皮肤站创建角色。");

            var account = new Account
            {
                Type = nide ? "nide" : "auth",
                Name = (string)profile["name"] ?? username,
                Uuid = (string)profile["id"] ?? "",
                AccessToken = (string)json["accessToken"] ?? "",
                ClientToken = (string)json["clientToken"] ?? clientToken,
                ServerUrl = server,
                ProfileJson = json.ToString(Formatting.None)
            };
            if (string.IsNullOrEmpty(account.AccessToken)) throw new Exception("认证服务器没有返回 AccessToken。");
            await PrepareAgentAsync(account, ct).ConfigureAwait(false);
            return account;
        }

        /// <summary>先 validate，失败则 refresh；成功返回新账号，失败返回 null（需要重新登录）。</summary>
        public static async Task<Account> RefreshAsync(Account account, CancellationToken ct = default)
        {
            if (account == null || !account.IsExternal || string.IsNullOrEmpty(account.ServerUrl)) return null;
            var server = NormalizeServer(account.ServerUrl);
            var body = new JObject
            {
                ["accessToken"] = account.AccessToken,
                ["clientToken"] = string.IsNullOrEmpty(account.ClientToken) ? "ycl-client-token" : account.ClientToken
            };

            try
            {
                using (var resp = await Http.PostAsync(server + "/authserver/validate",
                    new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"), ct).ConfigureAwait(false))
                    if (resp.IsSuccessStatusCode) return account;
            }
            catch { /* 网络失败时继续尝试 refresh */ }

            try
            {
                body["selectedProfile"] = new JObject { ["id"] = account.Uuid, ["name"] = account.Name };
                body["requestUser"] = true;
                var json = await PostAsync(server + "/authserver/refresh", body, ct).ConfigureAwait(false);
                var profile = json["selectedProfile"] as JObject;
                account.AccessToken = (string)json["accessToken"] ?? account.AccessToken;
                account.ClientToken = (string)json["clientToken"] ?? account.ClientToken;
                if (profile != null) account.Name = (string)profile["name"] ?? account.Name;
                account.ProfileJson = json.ToString(Formatting.None);
                return account;
            }
            catch (Exception ex)
            {
                Log.Warn("外置登录刷新失败：" + ex.Message);
                return null;
            }
        }

        /// <summary>登录成功后下载 agent jar 并缓存元数据，启动阶段只做同步拼接。</summary>
        public static async Task PrepareAgentAsync(Account account, CancellationToken ct = default)
        {
            if (account == null || !account.IsExternal) return;
            var nide = account.IsNide;
            var target = AgentPath(nide);
            if (!File.Exists(target) || new FileInfo(target).Length < 1024)
            {
                var url = nide ? NideUrl : AuthlibUrl;
                Log.Info("下载登录 agent：" + url);
                Directory.CreateDirectory(Paths.Data);
                using (var resp = await Http.GetAsync(url, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                        throw new Exception("下载 " + (nide ? "Nide" : "authlib-injector") + " 失败（HTTP " + (int)resp.StatusCode + "）。\n请检查网络后重新登录。");
                    var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    var temp = target + ".tmp";
                    File.WriteAllBytes(temp, bytes);
                    File.Move(temp, target);
                }
            }

            if (!nide)
            {
                try
                {
                    var metadata = await GetMetadataAsync(account.ServerUrl, ct).ConfigureAwait(false);
                    Cache.PutText("authlib-prefetch|" + account.ServerUrl, metadata);
                }
                catch (Exception ex) { Log.Warn("预取认证服务器信息失败：" + ex.Message); }
            }
        }

        /// <summary>把 -javaagent 等参数插到 JVM 参数前面（必须在 -cp / mainClass 之前）。</summary>
        public static void AppendJvmArgs(System.Collections.Generic.List<string> args, Account account)
        {
            if (account == null || !account.IsExternal) return;
            var nide = account.IsNide;
            var agent = AgentPath(nide);
            if (!File.Exists(agent))
                throw new Exception("缺少登录组件 " + Path.GetFileName(agent) + "，请重新进行一次外置登录。");

            if (nide)
            {
                args.Add("-javaagent:" + agent);
            }
            else
            {
                args.Add("-javaagent:" + agent + "=" + NormalizeServer(account.ServerUrl));
                var prefetched = Cache.GetText("authlib-prefetch|" + account.ServerUrl, TimeSpan.FromDays(1));
                if (!string.IsNullOrEmpty(prefetched))
                {
                    var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(prefetched));
                    args.Add("-Dauthlibinjector.yggdrasil.prefetched=" + base64);
                }
            }
            args.Add("-Dauthlibinjector.side=client");
        }
    }
}
