using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    public class LaunchPreflightResult
    {
        /// <summary>可能已刷新过的账号（微软 token 过期时）。</summary>
        public Account Account { get; set; }
        /// <summary>非中文系统使用离线账号时，需要让用户选择是否试玩。</summary>
        public bool NeedsDemoChoice { get; set; }
    }

    /// <summary>启动前的危险检查（文档 §8.3）。</summary>
    public static class LaunchPreflight
    {
        public static async Task<LaunchPreflightResult> CheckAsync(McVersion version, Account account,
            CancellationToken ct = default)
        {
            if (version == null) throw new Exception("还没有选择版本。");

            CheckPath(Paths.Base, "启动器目录");
            CheckPath(Paths.McDir, "Minecraft 目录");
            CheckPath(version.Folder, "版本目录");

            if (!File.Exists(version.JsonPath)) throw new Exception("版本 JSON 不存在，请先安装或补全这个版本。");
            JObject json;
            try { json = JObject.Parse(File.ReadAllText(version.JsonPath)); }
            catch (Exception ex) { throw new Exception("版本 JSON 损坏，无法启动：" + ex.Message, ex); }

            // mainClass 必须存在（PCL ModMinecraft.vb:592）。原来只要有 minecraftArguments 就放行，
            // 结果会在 Launcher 里静默回退到 net.minecraft.client.main.Main，把真实问题盖掉。
            if (string.IsNullOrWhiteSpace(version.MainClass) &&
                string.IsNullOrWhiteSpace((string)json["mainClass"]))
                throw new Exception("版本 JSON 缺少 mainClass，版本状态异常，无法启动。请重新安装该版本。");

            // 前置版本必须存在（PCL ModMinecraft.vb:612-617 会直接标 Error）
            var parentId = (string)json["inheritsFrom"];
            if (!string.IsNullOrWhiteSpace(parentId))
            {
                var parentJson = Paths.Versions + parentId + "\\" + parentId + ".json";
                if (!File.Exists(parentJson))
                    throw new Exception($"需要安装 {parentId} 作为前置版本（它的 JSON 不存在）。\n" +
                                        "请在版本页点「检查并补全」，或先安装该前置版本。");
            }

            // 路径里带 ! 或 ; 会让 Java 的 classpath / 资源路径解析出错
            CheckPath(version.ResolvedJarPath, "客户端 jar 路径");

            if (account == null) throw new Exception("还没有登录账号。");
            if (string.IsNullOrWhiteSpace(account.Name)) throw new Exception("账号名称为空，请重新登录。");

            var refreshed = await RefreshIfNeededAsync(account, ct).ConfigureAwait(false);
            return new LaunchPreflightResult
            {
                Account = refreshed,
                NeedsDemoChoice = !refreshed.IsMs && !refreshed.IsExternal && !IsChineseUi()
            };
        }

        private static void CheckPath(string path, string label)
        {
            if (!string.IsNullOrEmpty(path) && path.IndexOfAny(new[] { '!', ';' }) >= 0)
                throw new Exception(label + "包含 ! 或 ;，Java 无法正确处理该路径。\n请把 YCL / .minecraft 移到不含这两个字符的目录。\n当前路径：" + path);
        }

        public static bool IsChineseUi()
        {
            var name = CultureInfo.CurrentUICulture.Name ?? "";
            return name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>微软 AccessToken 提前一小时视为过期，自动走 refresh → XBL → XSTS → MC 全链路。</summary>
        public static async Task<Account> RefreshIfNeededAsync(Account account, CancellationToken ct = default)
        {
            if (account == null) return account;

            if (account.IsExternal)
            {
                ct.ThrowIfCancellationRequested();
                Log.Info("检查外置登录状态：" + account.ServerUrl);
                var externalAccount = await AuthlibService.RefreshAsync(account, ct).ConfigureAwait(false);
                if (externalAccount == null) throw new Exception("外置登录已失效，请到启动页重新登录。");
                Save(externalAccount);
                return externalAccount;
            }

            if (!account.IsMs || account.ExpiresAt <= 0) return account;
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600 < account.ExpiresAt) return account;

            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(Config.Current.MsClientId) || string.IsNullOrWhiteSpace(account.RefreshToken))
                throw new Exception("微软登录已过期，且没有可用的刷新凭据，请重新登录。");

            Log.Info("微软登录已过期，正在自动刷新");
            var (msToken, refreshToken) = await Auth.RefreshMsTokenAsync(
                Config.Current.MsClientId, account.RefreshToken, ct).ConfigureAwait(false);
            var renewed = await Auth.CompleteMicrosoftLoginAsync(
                Config.Current.MsClientId, msToken, refreshToken, ct).ConfigureAwait(false);
            renewed.RefreshToken = refreshToken;

            Save(renewed);
            Log.Info("微软登录刷新成功：" + renewed.Name);
            return renewed;
        }

        private static void Save(Account account)
        {
            var index = Config.Current.Accounts.FindIndex(a =>
                string.Equals(a.Type, account.Type, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.Name, account.Name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.ServerUrl ?? "", account.ServerUrl ?? "", StringComparison.OrdinalIgnoreCase));
            if (index >= 0) Config.Current.Accounts[index] = account;
            else Config.Current.Accounts.Add(account);
            Config.Save();
        }
    }
}
