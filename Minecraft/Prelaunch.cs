using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>
    /// 预启动环境准备（文档 §8.8）。
    /// 每一小步失败都只记日志、不阻断启动，避免因为配置文件问题导致游戏起不来。
    /// </summary>
    public static class Prelaunch
    {
        private const string SkinPackName = "PCL2 Skin.zip";

        /// <summary>在拼参数之前调用。</summary>
        public static void Prepare(McVersion version, Account account, string gameDir, JavaInfo java)
        {
            if (string.IsNullOrEmpty(gameDir)) return;

            Try("写入 options.txt", () => ConfigureOptionsTxt(gameDir, version, account));
            Try("合并 launcher_profiles.json", () => MergeLauncherProfiles(gameDir, account));
            Try("准备离线皮肤包", () => PrepareOfflineSkin(gameDir, version, account));
            Try("设置独立显卡", () => SetGpuPreference(java?.Path));
        }

        private static void Try(string what, Action action)
        {
            try { action(); }
            catch (Exception ex) { Log.Warn(what + "失败：" + ex.Message); }
        }

        // ---------- options.txt：语言 / 全屏 / 皮肤资源包 ----------

        private static void ConfigureOptionsTxt(string gameDir, McVersion version, Account account)
        {
            var file = Path.Combine(gameDir, "options.txt");
            if (!File.Exists(file)) return;

            var lines = File.ReadAllLines(file).ToList();
            var changed = false;

            // ---- 语言：与 PCL 一致（ModLaunch.vb §8.8③ / #3844）----
            // 只有「没有语言项」或「还没有存档」时才改成中文；玩家自己设过语言就保持不动。
            var currentLang = ReadOption(lines, "lang:");
            var hasSaves = Directory.Exists(Path.Combine(gameDir, "saves"));
            var requiredLang = string.IsNullOrEmpty(currentLang)
                               || string.Equals(currentLang, "none", StringComparison.OrdinalIgnoreCase)
                               || !hasSaves
                ? "zh_cn"
                : currentLang;

            var major = MajorOf(version.Id);
            var minor = MinorOf(version.Id);
            if (major < 1 || (major == 1 && minor <= 10))
            {
                // 1.10 及以前要求语言代码后两位大写，否则会崩溃/显示异常
                if (requiredLang.Length >= 2)
                    requiredLang = requiredLang.Substring(0, requiredLang.Length - 2)
                                   + requiredLang.Substring(requiredLang.Length - 2).ToUpperInvariant();
            }

            if (!string.Equals(currentLang, requiredLang, StringComparison.Ordinal))
            {
                ReplaceLine(lines, "lang:", "lang:" + requiredLang);
                changed = true;
                Log.Info($"options.txt 语言：{currentLang ?? "(空)"} → {requiredLang}");
            }

            // ---- 全屏：只在勾选「启动时全屏」时写 true ----
            // 没勾选就保持玩家自己的设置（PCL 的「默认」分支不写），否则每次启动都会把窗口模式重置。
            if (Config.Current.Fullscreen)
            {
                if (!string.Equals(ReadOption(lines, "fullscreen:"), "true", StringComparison.OrdinalIgnoreCase))
                {
                    ReplaceLine(lines, "fullscreen:", "fullscreen:true");
                    changed = true;
                }
            }

            // ---- 离线皮肤资源包：只增删自己的条目，保留玩家已有材质包 ----
            if (SetResourcePack(lines, ShouldUseSkinPack(account) ? SkinPackName : null)) changed = true;

            if (!changed) return;

            // 备份一次，用户改坏后可以找回原始设置（Yosbr 等 Mod 也会读这个文件）
            var backup = file + ".ycl.bak";
            if (!File.Exists(backup)) File.Copy(file, backup, true);
            File.WriteAllLines(file, lines, new UTF8Encoding(false));
        }

        private static string ReadOption(System.Collections.Generic.List<string> lines, string prefix)
        {
            var line = lines.FirstOrDefault(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            return line == null ? null : line.Substring(prefix.Length).Trim();
        }

        private static void ReplaceLine(System.Collections.Generic.List<string> lines, string prefix, string value)
        {
            var index = lines.FindIndex(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (index < 0) lines.Add(value);
            else lines[index] = value;
        }

        /// <summary>把离线皮肤资源包加进/移出 resourcePacks，保留玩家已有的其他材质包。返回是否修改。</summary>
        private static bool SetResourcePack(System.Collections.Generic.List<string> lines, string addPack)
        {
            var index = lines.FindIndex(l => l.StartsWith("resourcePacks:", StringComparison.OrdinalIgnoreCase));
            var list = new System.Collections.Generic.List<string>();
            if (index >= 0)
            {
                var raw = lines[index].Substring("resourcePacks:".Length).Trim();
                try
                {
                    var arr = JArray.Parse(raw);
                    foreach (var item in arr) list.Add((string)item);
                }
                catch { /* 格式异常时按空列表处理 */ }
            }

            var before = string.Join("|", list);
            list.RemoveAll(p => string.Equals(p, SkinPackName, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(addPack) && !list.Contains(addPack, StringComparer.OrdinalIgnoreCase)) list.Add(addPack);
            var after = string.Join("|", list);
            if (before == after) return false;

            var value = "resourcePacks:" + new JArray(list).ToString(Newtonsoft.Json.Formatting.None);
            if (index < 0) lines.Add(value);
            else lines[index] = value;
            return true;
        }

        // ---------- launcher_profiles.json：仅微软账号 ----------

        private static void MergeLauncherProfiles(string gameDir, Account account)
        {
            if (account == null || !account.IsMs) return;

            var file = Path.Combine(gameDir, "launcher_profiles.json");
            var encoding = Gb18030();
            JObject json;
            try
            {
                json = File.Exists(file) ? JObject.Parse(File.ReadAllText(file, encoding)) : new JObject();
            }
            catch
            {
                // 文件损坏就重建，避免每次启动都报同一个错
                try { File.Delete(file); } catch { }
                json = new JObject();
            }

            if (!(json["authenticationDatabase"] is JObject database))
            {
                database = new JObject();
                json["authenticationDatabase"] = database;
            }
            database[account.Uuid] = new JObject
            {
                ["username"] = account.Name,
                ["accessToken"] = account.AccessToken,
                ["clientToken"] = string.IsNullOrEmpty(account.ClientToken) ? "ycl-client-token" : account.ClientToken,
                ["properties"] = new JArray()
            };
            json["clientToken"] = string.IsNullOrEmpty(account.ClientToken) ? "ycl-client-token" : account.ClientToken;
            json["selectedUser"] = new JObject
            {
                ["account"] = account.Uuid,
                ["profile"] = account.Uuid
            };
            if (json["profiles"] == null) json["profiles"] = new JObject();

            var text = json.ToString(Newtonsoft.Json.Formatting.Indented);
            try { File.WriteAllText(file, text, encoding); }
            catch
            {
                try { File.Delete(file); File.WriteAllText(file, text, encoding); }
                catch (Exception ex) { Log.Warn("重建 launcher_profiles.json 失败：" + ex.Message); }
            }
        }

        private static Encoding Gb18030()
        {
            try { return Encoding.GetEncoding("GB18030"); }
            catch { return Encoding.UTF8; }
        }

        // ---------- 离线皮肤材质包 ----------

        private static bool ShouldUseSkinPack(Account account)
        {
            return account != null && !account.IsMs && !account.IsExternal && Config.Current.OfflineSkinPack;
        }

        private static void PrepareOfflineSkin(string gameDir, McVersion version, Account account)
        {
            var packDir = Path.Combine(gameDir, "resourcepacks");
            var target = Path.Combine(packDir, SkinPackName);

            if (!ShouldUseSkinPack(account))
            {
                if (File.Exists(target)) File.Delete(target);
                return;
            }

            Directory.CreateDirectory(packDir);
            var skinsDir = Path.Combine(Paths.Base, "Assets", "Skins");
            var skinName = SkinService.DefaultSkinName(account.Uuid);
            var skinFile = Path.Combine(skinsDir, skinName + ".png");
            if (!File.Exists(skinFile)) return;

            var major = MajorOf(version.Id);
            var minor = MinorOf(version.Id);
            var modern = major > 1 || (major == 1 && minor >= 19);
            var format = PackFormat(major, minor);

            using (var stream = File.Open(target, FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var meta = new JObject { ["pack"] = new JObject { ["pack_format"] = format, ["description"] = "YCL 离线皮肤" } };
                WriteZip(zip, "pack.mcmeta", Encoding.UTF8.GetBytes(meta.ToString(Newtonsoft.Json.Formatting.None)));
                WriteZip(zip, "pack.png", File.ReadAllBytes(skinFile));

                if (modern)
                {
                    // 1.19.3+ 的 9 种宽/瘦模型，assets 目录自带同名皮肤
                    foreach (var name in new[] { "steve", "alex", "ari", "efe", "kai", "makena", "noor", "sunny", "zuri" })
                    {
                        var file = Path.Combine(skinsDir, char.ToUpperInvariant(name[0]) + name.Substring(1) + ".png");
                        if (!File.Exists(file)) file = skinFile;
                        var bytes = File.ReadAllBytes(file);
                        WriteZip(zip, "assets/minecraft/textures/entity/player/wide/" + name + ".png", bytes);
                        WriteZip(zip, "assets/minecraft/textures/entity/player/slim/" + name + ".png", bytes);
                    }
                }
                else
                {
                    WriteZip(zip, "assets/minecraft/textures/entity/steve.png", File.ReadAllBytes(Path.Combine(skinsDir, "Steve.png")));
                    var alex = Path.Combine(skinsDir, "Alex.png");
                    WriteZip(zip, "assets/minecraft/textures/entity/alex.png", File.Exists(alex) ? File.ReadAllBytes(alex) : File.ReadAllBytes(skinFile));
                }
            }
            Log.Info("离线皮肤包已生成：" + target);
        }

        private static void WriteZip(ZipArchive zip, string name, byte[] bytes)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var output = entry.Open()) output.Write(bytes, 0, bytes.Length);
        }

        private static int PackFormat(int major, int minor)
        {
            if (major > 1 || (major == 1 && minor >= 21)) return 34;
            if (major == 1 && minor == 20) return 26;
            if (major == 1 && minor == 19) return 12;
            if (major == 1 && minor >= 17) return 8;
            if (major == 1 && minor >= 15) return 6;
            if (major == 1 && minor >= 13) return 5;
            if (major == 1 && minor >= 12) return 4;
            return 1;
        }

        // ---------- 独立显卡 ----------

        private static void SetGpuPreference(string javaPath)
        {
            if (string.IsNullOrWhiteSpace(javaPath)) return;
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences"))
            {
                key?.SetValue(javaPath, "GpuPreference=2;", RegistryValueKind.String);
            }
        }

        // ---------- 版本号的简单解析 ----------

        private static int MajorOf(string id)
        {
            var parts = (id ?? "").Split('.');
            return int.TryParse(parts.Length > 0 ? parts[0] : "0", out var v) ? v : 0;
        }

        private static int MinorOf(string id)
        {
            var parts = (id ?? "").Split('.');
            return int.TryParse(parts.Length > 1 ? parts[1] : "0", out var v) ? v : 0;
        }
    }
}
