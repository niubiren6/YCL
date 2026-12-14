using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    public class DeviceCodeInfo
    {
        public string UserCode { get; set; }
        public string DeviceCode { get; set; }
        public string VerificationUri { get; set; }
        public int Interval { get; set; } = 5;
        public int ExpiresIn { get; set; } = 900;
    }

    /// <summary>登录：离线账号 + 微软设备代码流（OAuth → XBL → XSTS → Minecraft）。</summary>
    public static class Auth
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        private const string MsTokenUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";

        /// <summary>生成离线账号（UUID 按 Java 版离线规则由用户名算出）。</summary>
        public static Account CreateOffline(string name)
        {
            name = (name ?? "").Trim();
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("用户名不能为空");
            return new Account
            {
                Type = "offline",
                Name = name,
                Uuid = OfflineUuid(name),
                AccessToken = "0",
                RefreshToken = "",
                ExpiresAt = 0
            };
        }

        /// <summary>
        /// 离线 UUID：与 PCL 的 McLoginLegacyUuid 完全一致
        ///（名字长度 + 稳定哈希，第 13 位固定 3、第 17 位固定 9）。
        /// 这样同一个离线名在 PCL 与 YCL 下 UUID 相同，存档/服务器数据可以互通。
        /// </summary>
        public static string OfflineUuid(string name)
        {
            name = name ?? "";
            var full = name.Length.ToString("X").PadLeft(16, '0') +
                       StableHash(name).ToString("X").PadLeft(16, '0');
            return full.Substring(0, 12) + "3" + full.Substring(13, 3) + "9" + full.Substring(17, 15);
        }

        /// <summary>PCL 的 GetStableHashCode：djb2 变体，结果跨环境稳定。</summary>
        private static ulong StableHash(string text)
        {
            ulong result = 5381;
            foreach (var ch in text) result = (result << 5) ^ result ^ ch;
            return result ^ 0xA98F501BC684032FUL;
        }
        /// <summary>第一步：申请设备代码，需要把 UserCode 展示给用户并打开浏览器。</summary>
        public static async Task<DeviceCodeInfo> StartDeviceCodeAsync(string clientId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(clientId))
                throw new Exception("还没有配置微软登录的 ClientId。\n请在 YCL\\config.json 里填写 MsClientId，或到设置页填写。");

            using (var resp = await Http.PostAsync("https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["scope"] = "XboxLive.signin offline_access"
                }), ct).ConfigureAwait(false))
            {
                var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    throw new Exception("申请设备代码失败：" + ErrorText(text));
                var json = JObject.Parse(text);
                return new DeviceCodeInfo
                {
                    DeviceCode = (string)json["device_code"],
                    UserCode = (string)json["user_code"],
                    VerificationUri = (string)json["verification_uri"],
                    Interval = (int?)json["interval"] ?? 5,
                    ExpiresIn = (int?)json["expires_in"] ?? 900
                };
            }
        }

        /// <summary>第二步：轮询换取 Microsoft access token（用户完成浏览器登录后返回）。</summary>
        public static async Task<(string AccessToken, string RefreshToken)> WaitForTokenAsync(
            string clientId, DeviceCodeInfo code, CancellationToken ct = default)
        {
            var deadline = DateTime.UtcNow.AddSeconds(code.ExpiresIn);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(2, code.Interval)), ct).ConfigureAwait(false);
                using (var resp = await Http.PostAsync(MsTokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["device_code"] = code.DeviceCode
                }), ct).ConfigureAwait(false))
                {
                    var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var json = JObject.Parse(text);
                    if (resp.IsSuccessStatusCode)
                        return ((string)json["access_token"], (string)json["refresh_token"]);

                    var err = (string)json["error"];
                    switch (err)
                    {
                        case "authorization_pending":
                        case "slow_down":
                            continue;
                        case "authorization_declined":
                            throw new Exception("你取消了登录授权。");
                        case "expired_token":
                            throw new Exception("设备代码已过期，请重新登录。");
                        default:
                            throw new Exception("登录失败：" + ErrorText(text));
                    }
                }
            }
            throw new TimeoutException("等待登录超时，请重试。");
        }

        /// <summary>用 refresh_token 刷新 Microsoft access token。</summary>
        public static async Task<(string AccessToken, string RefreshToken)> RefreshMsTokenAsync(
            string clientId, string refreshToken, CancellationToken ct = default)
        {
            using (var resp = await Http.PostAsync(MsTokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["scope"] = "XboxLive.signin offline_access"
            }), ct).ConfigureAwait(false))
            {
                var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) throw new Exception("刷新登录状态失败：" + ErrorText(text));
                var json = JObject.Parse(text);
                return ((string)json["access_token"], (string)json["refresh_token"]);
            }
        }

        /// <summary>完整走一遍：MS token → XBL → XSTS → Minecraft token → 权益校验 → 玩家资料。</summary>
        public static async Task<Account> CompleteMicrosoftLoginAsync(string clientId, string msAccessToken,
            string msRefreshToken, CancellationToken ct = default)
        {
            Log.Info("微软登录：Xbox Live 认证");
            var xblToken = await XboxLiveAuthenticateAsync(msAccessToken, ct).ConfigureAwait(false);

            Log.Info("微软登录：XSTS 授权");
            var (xsts, uhs) = await XstsAuthorizeAsync(xblToken, ct).ConfigureAwait(false);

            Log.Info("微软登录：获取 Minecraft 令牌");
            var (mcToken, expiresIn) = await MinecraftLoginAsync(xsts, uhs, ct).ConfigureAwait(false);

            // PCL ModLaunch.vb:1064-1082：没有 entitlements 就说明没买正版或 XGP 到期。
            // 不校验的话会在启动时才被服务器踢掉，用户完全看不出原因。
            Log.Info("微软登录：校验游戏所有权");
            await CheckEntitlementsAsync(mcToken, ct).ConfigureAwait(false);

            Log.Info("微软登录：读取玩家资料");
            var (uuid, name) = await GetProfileAsync(mcToken, ct).ConfigureAwait(false);

            return new Account
            {
                Type = "ms",
                Name = name,
                Uuid = uuid,
                AccessToken = mcToken,
                RefreshToken = msRefreshToken,
                ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + expiresIn - 3600
            };
        }

        /// <summary>
        /// PCL ModLaunch.vb:1064-1082（步骤 5/6）：验证账号是否持有 Minecraft。
        /// 这一步同时会刷新 Xbox Game Pass 权益，所以不能省。
        /// </summary>
        private static async Task CheckEntitlementsAsync(string mcToken, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get,
                       "https://api.minecraftservices.com/entitlements/mcstore"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mcToken);
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        // 权益接口偶发失败不该拦住已经登录成功的用户，只记日志
                        Log.Warn($"校验游戏所有权失败（{(int)resp.StatusCode}），已跳过：{ErrorText(text)}");
                        return;
                    }
                    JObject json;
                    try { json = JObject.Parse(text); }
                    catch (Exception ex)
                    {
                        Log.Warn("解析所有权信息失败，已跳过：" + ex.Message);
                        return;
                    }
                    var items = json["items"] as JArray;
                    if (items == null || items.Count == 0)
                        throw new Exception("这个微软账号没有购买正版 Minecraft，或者 Xbox Game Pass 已到期。\n" +
                                            "购买地址：https://www.xbox.com/zh-cn/games/store/minecraft-java-bedrock-edition-for-pc/9nxp44l49shj");
                }
            }
        }

        private static async Task<string> XboxLiveAuthenticateAsync(string msAccessToken, CancellationToken ct)
        {
            var body = new JObject
            {
                ["Properties"] = new JObject
                {
                    ["AuthMethod"] = "RPS",
                    ["SiteName"] = "user.auth.xboxlive.com",
                    ["RpsTicket"] = "d=" + msAccessToken
                },
                ["RelyingParty"] = "http://auth.xboxlive.com",
                ["TokenType"] = "JWT"
            };
            var json = await PostJsonAsync("https://user.auth.xboxlive.com/user/authenticate", body, ct).ConfigureAwait(false);
            return (string)json["Token"];
        }

        private static async Task<(string Token, string Uhs)> XstsAuthorizeAsync(string xblToken, CancellationToken ct)
        {
            var body = new JObject
            {
                ["Properties"] = new JObject
                {
                    ["SandboxId"] = "RETAIL",
                    ["UserTokens"] = new JArray(xblToken)
                },
                ["RelyingParty"] = "rp://api.minecraftservices.com/",
                ["TokenType"] = "JWT"
            };
            try
            {
                var json = await PostJsonAsync("https://xsts.auth.xboxlive.com/xsts/authorize", body, ct).ConfigureAwait(false);
                var uhs = (string)json["DisplayClaims"]["xui"][0]["uhs"];
                return ((string)json["Token"], uhs);
            }
            catch (Exception ex)
            {
                // PCL ModLaunch.vb:988-1016：XSTS 的 XErr 码要翻译成可操作的中文
                var xerr = ex.Data["XErr"] as string;
                switch (xerr)
                {
                    case "2148916227":
                        throw new Exception("这个微软账号已被封禁，无法登录。");
                    case "2148916233":
                        throw new Exception("这个微软账号还没有 Xbox 档案。\n请先到 https://signup.live.com/signup 注册 Xbox 账户，然后再试。");
                    case "2148916235":
                        throw new Exception("当前网络所在的国家或地区无法登录微软账号。\n请使用加速器或 VPN 更换节点后再试。");
                    case "2148916238":
                        throw new Exception("这是未成年账号，需要先到 https://account.live.com/editprof.aspx 把出生日期改到 18 岁以上。\n" +
                                            "修改后等待一分钟再回来登录。");
                    default:
                        throw;
                }
            }
        }

        private static async Task<(string Token, int ExpiresIn)> MinecraftLoginAsync(string xsts, string uhs, CancellationToken ct)
        {
            var body = new JObject { ["identityToken"] = $"XBL3.0 x={uhs};{xsts}" };
            try
            {
                var json = await PostJsonAsync("https://api.minecraftservices.com/authentication/login_with_xbox", body, ct).ConfigureAwait(false);
                return ((string)json["access_token"], (int?)json["expires_in"] ?? 86400);
            }
            catch (Exception ex) when (ex.Data["Status"] is int status)
            {
                // PCL ModLaunch.vb:1033-1056：按状态码给出可操作的原因，而不是把原始 JSON 抛给用户
                if (status == 429)
                    throw new Exception("登录尝试太过频繁，请等待几分钟后再试。", ex);
                if (ex.Message.IndexOf("Invalid app registration", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new Exception("这个 Azure 应用还没有获得 Minecraft API 的访问许可。\n" +
                                        "新应用需要在 https://aka.ms/mce-reviewappid 提交申请，审核通过后才能登录。\n" +
                                        "审核期间可以先用「离线」登录，功能不受影响。", ex);
                if (ex.Message.IndexOf("ACCOUNT_SUSPENDED", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new Exception("这个微软账号似乎已被封禁，无法登录。", ex);
                if (status == 403)
                    throw new Exception("当前 IP 的登录尝试异常。\n如果你使用了 VPN 或加速器，请关掉或更换节点后再试。", ex);
                if (status == 503)
                    throw new Exception("Mojang 服务器出现问题，请稍后再试。你的网络和启动器都是正常的。", ex);
                throw;
            }
        }

        private static async Task<(string Uuid, string Name)> GetProfileAsync(string mcToken, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, "https://api.minecraftservices.com/minecraft/profile"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mcToken);
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        // PCL ModLaunch.vb:1096-1105：404 表示账号有正版但还没建玩家档案
                        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                            throw new Exception("这个账号还没有创建 Minecraft 玩家档案。\n" +
                                                "请先到 https://www.minecraft.net/zh-hans/msaprofile/mygames/editprofile 创建档案，然后重新登录。");
                        if ((int)resp.StatusCode == 429)
                            throw new Exception("登录尝试太过频繁，请等待几分钟后再试。");
                        throw new Exception("读取玩家资料失败：" + ErrorText(text));
                    }
                    var json = JObject.Parse(text);
                    return ((string)json["id"], (string)json["name"]);
                }
            }
        }

        private static async Task<JObject> PostJsonAsync(string url, JObject body, CancellationToken ct)
        {
            using (var content = new StringContent(body.ToString(), Encoding.UTF8, "application/json"))
            using (var resp = await Http.PostAsync(url, content, ct).ConfigureAwait(false))
            {
                var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    JObject err = null;
                    try { err = JObject.Parse(text); } catch { }
                    var ex = new Exception("请求失败（" + (int)resp.StatusCode + "）：" + text);
                    ex.Data["Status"] = (int)resp.StatusCode;
                    if (err?["XErr"] != null) ex.Data["XErr"] = (string)err["XErr"];
                    throw ex;
                }
                return JObject.Parse(text);
            }
        }

        private static string ErrorText(string text)
        {
            try
            {
                var json = JObject.Parse(text);
                return (string)json["error_description"] ?? (string)json["errorMessage"] ?? (string)json["error"] ?? text;
            }
            catch
            {
                return text;
            }
        }
    }
}
