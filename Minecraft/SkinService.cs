using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Newtonsoft.Json.Linq;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>
    /// 皮肤头像：与 PCL 相同的做法——
    /// 1. 通过 sessionserver 取正版皮肤地址（带缓存）；
    /// 2. 下载 64×64 皮肤文件并缓存；
    /// 3. 按 (8,8) 裁头部底色、(40,8) 叠加帽子层，放大成头像；
    /// 4. 离线账号用自带的 Steve / Alex 默认皮肤。
    /// </summary>
    public static class SkinService
    {
        private static string AssetsDir => Path.Combine(Paths.Base, "Assets", "Skins");

        /// <summary>离线 UUID 对应的默认皮肤（Steve / Alex），与 PCL 的判定方式一致。</summary>
        public static string DefaultSkinName(string uuid)
        {
            if (string.IsNullOrEmpty(uuid) || uuid.Length < 32) return "Steve";
            try
            {
                var a = Convert.ToInt32(uuid[7].ToString(), 16);
                var b = Convert.ToInt32(uuid[15].ToString(), 16);
                var c = Convert.ToInt32(uuid[23].ToString(), 16);
                var d = Convert.ToInt32(uuid[31].ToString(), 16);
                return (a ^ b ^ c ^ d) % 2 == 1 ? "Alex" : "Steve";
            }
            catch
            {
                return "Steve";
            }
        }

        /// <summary>离线账号头像：直接裁默认皮肤。</summary>
        public static ImageSource DefaultHead(string uuid, int size = 64)
        {
            var skin = Core.Assets.Load("Skins\\" + DefaultSkinName(uuid) + ".png");
            return skin == null ? null : RenderHeadFrom(skin, size);
        }

        /// <summary>正版账号头像：取皮肤地址 → 下载 → 裁头。</summary>
        public static async Task<ImageSource> MicrosoftHeadAsync(string uuid, int size = 64, CancellationToken ct = default)
        {
            try
            {
                var url = await GetSkinUrlAsync(uuid, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(url)) return null;
                var file = await Task.Run(() => Cache.GetImageFile(url), ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(file)) return null;
                return RenderHead(file, size);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>查询正版皮肤文件地址（结果缓存 3 天）。</summary>
        public static async Task<string> GetSkinUrlAsync(string uuid, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(uuid)) return null;
            var cacheKey = "skinurl|" + uuid;
            var cached = Cache.GetText(cacheKey, TimeSpan.FromDays(3));
            if (cached != null) return cached.Length == 0 ? null : cached;

            try
            {
                var profile = await Downloader.GetJsonAsync(
                    "https://sessionserver.mojang.com/session/minecraft/profile/" + uuid, ct).ConfigureAwait(false);
                var prop = (profile["properties"] as JArray)?.OfType<JObject>()
                    .FirstOrDefault(p => string.Equals((string)p["name"], "textures", StringComparison.Ordinal));
                if (prop == null)
                {
                    Cache.PutText(cacheKey, "");
                    return null;
                }

                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String((string)prop["value"]));
                var skinJson = JObject.Parse(decoded);
                var url = (string)skinJson["textures"]?["skin"]?["url"];
                if (string.IsNullOrEmpty(url))
                {
                    Cache.PutText(cacheKey, "");
                    return null;
                }
                if (url.Contains("minecraft.net/")) url = url.Replace("http://", "https://");
                Cache.PutText(cacheKey, url);
                Log.Info("皮肤地址：" + url);
                return url;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>把皮肤文件的头部（含帽子层）渲染成像素级清晰的头像。</summary>
        public static ImageSource RenderHead(string skinFile, int pixels = 108)
        {
            if (string.IsNullOrEmpty(skinFile) || !File.Exists(skinFile)) return null;
            try
            {
                var skin = new BitmapImage();
                skin.BeginInit();
                skin.CacheOption = BitmapCacheOption.OnLoad;
                skin.UriSource = new Uri(skinFile, UriKind.Absolute);
                skin.EndInit();
                skin.Freeze();
                return RenderHeadFrom(skin, pixels);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 逐像素放大 8×8 的头部贴图（近邻采样，不插值），再叠加 (40,8) 的帽子层。
        /// 这样在任何 DPI 下都是清晰的像素块，而不是模糊插值。
        /// </summary>
        public static ImageSource RenderHeadFrom(BitmapSource skin, int pixels = 108)
        {
            if (skin == null || skin.PixelWidth < 48) return null;
            try
            {
                var source = skin.Format == PixelFormats.Bgra32
                    ? skin
                    : new FormatConvertedBitmap(skin, PixelFormats.Bgra32, null, 0);

                const int region = 8;
                var basePixels = new byte[region * region * 4];
                var overlayPixels = new byte[region * region * 4];
                source.CopyPixels(new Int32Rect(8, 8, region, region), basePixels, region * 4, 0);
                try { source.CopyPixels(new Int32Rect(40, 8, region, region), overlayPixels, region * 4, 0); }
                catch { Array.Clear(overlayPixels, 0, overlayPixels.Length); }

                var stride = pixels * 4;
                var buffer = new byte[stride * pixels];
                for (var y = 0; y < pixels; y++)
                {
                    var sy = y * region / pixels;
                    for (var x = 0; x < pixels; x++)
                    {
                        var sx = x * region / pixels;
                        var si = (sy * region + sx) * 4;
                        var di = y * stride + x * 4;

                        var b = basePixels[si];
                        var g = basePixels[si + 1];
                        var r = basePixels[si + 2];
                        var a = (byte)255;

                        var oa = overlayPixels[si + 3];
                        if (oa == 255)
                        {
                            b = overlayPixels[si];
                            g = overlayPixels[si + 1];
                            r = overlayPixels[si + 2];
                        }
                        else if (oa > 0)
                        {
                            var alpha = oa / 255f;
                            b = (byte)(overlayPixels[si] * alpha + b * (1 - alpha));
                            g = (byte)(overlayPixels[si + 1] * alpha + g * (1 - alpha));
                            r = (byte)(overlayPixels[si + 2] * alpha + r * (1 - alpha));
                        }

                        buffer[di] = b;
                        buffer[di + 1] = g;
                        buffer[di + 2] = r;
                        buffer[di + 3] = a;
                    }
                }

                var bitmap = new WriteableBitmap(pixels, pixels, 144, 144, PixelFormats.Bgra32, null);
                bitmap.WritePixels(new Int32Rect(0, 0, pixels, pixels), buffer, stride, 0);
                bitmap.Freeze();
                return bitmap;
            }
            catch
            {
                return null;
            }
        }

        // ================= §6.7 / §6.8 正版改皮肤与披风 =================

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        private const string ProfileUrl = "https://api.minecraftservices.com/minecraft/profile";
        private const string SkinUrl = "https://api.minecraftservices.com/minecraft/profile/skins";
        private const string CapeUrl = "https://api.minecraftservices.com/minecraft/profile/capes/active";

        /// <summary>Mojang 返回 401：令牌失效，调用方应刷新令牌后重试一次。</summary>
        public class TokenExpiredException : Exception
        {
            public TokenExpiredException(string message) : base(message) { }
        }

        /// <summary>Mojang 返回的其他失败（含 400 校验错误文本）。</summary>
        public class SkinApiException : Exception
        {
            public SkinApiException(string message) : base(message) { }
        }

        public class CapeInfo
        {
            /// <summary>披风 ID，用于 PUT /capes/active。</summary>
            public string Id { get; set; }
            /// <summary>Mojang 的内部别名，例如 Migrator / Minecon2016。</summary>
            public string Alias { get; set; }
            public string Url { get; set; }
            public bool IsActive { get; set; }
            /// <summary>界面上展示的中文名。</summary>
            public string Name => CapeName(Alias);
        }

        public class SkinProfile
        {
            public string Name { get; set; }
            public string Uuid { get; set; }
            /// <summary>ACTIVE 皮肤地址；没有皮肤时为 null。</summary>
            public string SkinUrl { get; set; }
            /// <summary>classic / slim。</summary>
            public string Variant { get; set; }
            public List<CapeInfo> Capes { get; set; } = new List<CapeInfo>();
            public bool HasCape => Capes.Any(c => c.IsActive);
        }

        /// <summary>披风别名的中文名（§6.8：30+ 种映射，未知别名原样返回）。</summary>
        public static string CapeName(string alias)
        {
            if (string.IsNullOrWhiteSpace(alias)) return "披风";
            string name;
            return CapeAliases.TryGetValue(alias.Trim(), out name) ? name : alias;
        }

        private static readonly Dictionary<string, string> CapeAliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Migrator"] = "迁移者披风",
                ["Mojang"] = "Mojang 员工披风",
                ["MojangClassic"] = "Mojang 经典披风",
                ["MojangStudios"] = "Mojang 工作室披风",
                ["MapMaker"] = "地图制作者披风",
                ["Realms"] = "Realms 披风",
                ["RealmsMapMaker"] = "Realms 地图制作者披风",
                ["Moderator"] = "版主披风",
                ["Translator"] = "翻译者披风",
                ["Translator-Chinese"] = "中文翻译者披风",
                ["Translator-Spanish"] = "西班牙语翻译者披风",
                ["Translator-French"] = "法语翻译者披风",
                ["Translator-German"] = "德语翻译者披风",
                ["Translator-Japanese"] = "日语翻译者披风",
                ["Translator-Korean"] = "韩语翻译者披风",
                ["Translator-Russian"] = "俄语翻译者披风",
                ["Translator-Portuguese"] = "葡萄牙语翻译者披风",
                ["Translator-Italian"] = "意大利语翻译者披风",
                ["CrowdinTranslator"] = "Crowdin 翻译者披风",
                ["ChineseTranslator"] = "中译披风",
                ["Minecon2011"] = "MineCon 2011 披风",
                ["Minecon2012"] = "MineCon 2012 披风",
                ["Minecon2013"] = "MineCon 2013 披风",
                ["Minecon2015"] = "MineCon 2015 披风",
                ["Minecon2016"] = "MineCon 2016 披风",
                ["McCape2016"] = "2016 披风",
                ["Turtle"] = "海龟披风",
                ["TurtleCape"] = "海龟披风",
                ["Cobalt"] = "Cobalt 披风",
                ["ScrollsChampion"] = "卷轴冠军披风",
                ["MillionthCustomer"] = "第一百万名玩家披风",
                ["MrMessiah"] = "MrMessiah 披风",
                ["jeb_"] = "Jeb 披风",
                ["Notch"] = "Notch 披风",
                ["dinnerbone"] = "Dinnerbone 披风",
                ["Grumm"] = "Grumm 披风",
                ["JulianClark"] = "JulianClark 披风",
                ["Followers"] = "关注者披风",
                ["CherryBlossom"] = "樱花披风",
                ["Vanilla"] = "原版披风",
                ["Founder"] = "创始人披风",
                ["Founders"] = "创始人披风",
                ["PurpleHeart"] = "紫色心形披风",
                ["RedHeart"] = "红色心形披风",
                ["YellowHeart"] = "黄色心形披风",
                ["BlueHeart"] = "蓝色心形披风",
                ["Common"] = "普通披风",
                ["Home"] = "家园披风",
                ["Menace"] = "威胁披风",
                ["Twitch"] = "Twitch 披风",
                ["TikTok"] = "TikTok 披风",
                ["Movie"] = "电影披风",
                ["Yearn"] = "Yearn 披风",
                ["Copper"] = "铜制披风"
            };

        /// <summary>读取当前账号的皮肤与披风列表（§6.8 需要 ProfileJson.capes）。</summary>
        public static async Task<SkinProfile> GetProfileAsync(string token, CancellationToken ct = default)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, ProfileUrl))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (resp.StatusCode == HttpStatusCode.Unauthorized)
                        throw new TokenExpiredException("登录状态已失效");
                    if (!resp.IsSuccessStatusCode) throw new SkinApiException(ApiError(text, resp.StatusCode));
                    return ParseProfile(JObject.Parse(text));
                }
            }
        }

        /// <summary>解析 profile JSON：skins[0] 为当前皮肤，capes 里 state=ACTIVE 的为已装备披风。</summary>
        public static SkinProfile ParseProfile(JObject json)
        {
            var profile = new SkinProfile
            {
                Name = (string)json["name"],
                Uuid = (string)json["id"]
            };

            var skin = (json["skins"] as JArray)?.OfType<JObject>().FirstOrDefault();
            if (skin != null)
            {
                profile.SkinUrl = (string)skin["url"];
                profile.Variant = (string)skin["variant"] ?? "classic";
            }

            var capes = json["capes"] as JArray;
            if (capes != null)
            {
                foreach (var cape in capes.OfType<JObject>())
                {
                    profile.Capes.Add(new CapeInfo
                    {
                        Id = (string)cape["id"],
                        Alias = (string)cape["alias"],
                        Url = (string)cape["url"],
                        IsActive = string.Equals((string)cape["state"], "ACTIVE", StringComparison.OrdinalIgnoreCase)
                    });
                }
            }
            return profile;
        }

        /// <summary>
        /// 校验皮肤文件（§6.7：仅 64×32 或 64×64 的 PNG，且小于 24KB）。
        /// 返回 null 表示通过，否则返回给用户看的错误描述。
        /// </summary>
        public static string ValidateSkinFile(string file)
        {
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) return "找不到皮肤文件。";
            if (!string.Equals(Path.GetExtension(file), ".png", StringComparison.OrdinalIgnoreCase))
                return "皮肤必须是 PNG 图片（.png）。";

            var size = new FileInfo(file).Length;
            if (size > 24 * 1024) return $"皮肤文件过大（{size / 1024.0:0.#} KB），不能超过 24 KB。";

            try
            {
                using (var stream = File.OpenRead(file))
                {
                    var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    var frame = decoder.Frames[0];
                    var w = frame.PixelWidth;
                    var h = frame.PixelHeight;
                    if (w == 64 && (h == 64 || h == 32)) return null;
                    return $"皮肤尺寸必须是 64×64 或 64×32，当前为 {w}×{h}。";
                }
            }
            catch (Exception ex)
            {
                return "无法读取这张 PNG：" + ex.Message;
            }
        }

        /// <summary>上传皮肤（§6.7：POST multipart 到 /minecraft/profile/skins）。</summary>
        public static async Task<SkinProfile> UploadSkinAsync(string token, string file, bool slim,
            CancellationToken ct = default)
        {
            var bytes = File.ReadAllBytes(file);
            using (var form = new MultipartFormDataContent())
            {
                var content = new ByteArrayContent(bytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(content, "file", Path.GetFileName(file));
                form.Add(new StringContent(slim ? "slim" : "classic"), "variant");

                using (var req = new HttpRequestMessage(HttpMethod.Post, SkinUrl) { Content = form })
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                    {
                        var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (resp.StatusCode == HttpStatusCode.Unauthorized)
                            throw new TokenExpiredException("登录状态已失效");
                        if (!resp.IsSuccessStatusCode) throw new SkinApiException(ApiError(text, resp.StatusCode));
                        Log.Info("皮肤上传成功：" + Path.GetFileName(file) + (slim ? "（纤细）" : "（经典）"));
                        return ParseProfile(JObject.Parse(text));
                    }
                }
            }
        }

        /// <summary>装备披风（§6.8：PUT /capes/active）；capeId 为空表示隐藏披风（DELETE）。</summary>
        public static async Task SetCapeAsync(string token, string capeId, CancellationToken ct = default)
        {
            var hide = string.IsNullOrEmpty(capeId);
            using (var req = new HttpRequestMessage(hide ? HttpMethod.Delete : HttpMethod.Put, CapeUrl))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (!hide)
                {
                    var body = new JObject { ["capeId"] = capeId };
                    req.Content = new StringContent(body.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8,
                        "application/json");
                }

                // Mojang 对“不显示披风”只接受 DELETE；PUT 空内容会 400
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (resp.StatusCode == HttpStatusCode.Unauthorized)
                        throw new TokenExpiredException("登录状态已失效");
                    if (!resp.IsSuccessStatusCode) throw new SkinApiException(ApiError(text, resp.StatusCode));
                    Log.Info(hide ? "已隐藏披风" : "已装备披风（ID " + capeId + "）");
                }
            }
        }

        private static string ApiError(string text, HttpStatusCode code)
        {
            try
            {
                var json = JObject.Parse(text);
                var message = (string)json["errorMessage"] ?? (string)json["error"];
                var detail = (string)json["developerMessage"];
                if (!string.IsNullOrEmpty(message))
                    return message + (string.IsNullOrEmpty(detail) ? "" : "\n" + detail);
            }
            catch { }
            return "Mojang 返回错误（" + (int)code + "）：" + (string.IsNullOrWhiteSpace(text) ? "无内容" : text);
        }

        /// <summary>把皮肤下载到缓存并返回本地文件路径。</summary>
        public static async Task<string> DownloadSkinAsync(string url, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(url)) return null;
            return await Task.Run(() => Cache.GetImageFile(url), ct).ConfigureAwait(false);
        }

        /// <summary>清掉某账号的皮肤地址缓存（上传/换披风后强制重新拉取）。</summary>
        public static void Invalidate(string uuid)
        {
            if (!string.IsNullOrEmpty(uuid)) Cache.Remove("skinurl|" + uuid);
        }

        // ---------- 全身预览 ----------

        /// <summary>把皮肤渲染成正面全身像（§6.7 预览用）。</summary>
        public static ImageSource RenderBody(string skinFile, int scale = 10, bool slim = false)
        {
            if (string.IsNullOrEmpty(skinFile) || !File.Exists(skinFile)) return null;
            try
            {
                var skin = new BitmapImage();
                skin.BeginInit();
                skin.CacheOption = BitmapCacheOption.OnLoad;
                skin.UriSource = new Uri(skinFile, UriKind.Absolute);
                skin.EndInit();
                skin.Freeze();
                return RenderBodyFrom(skin, scale, slim);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 64×64 / 64×32 皮肤 → 16×32 像素的正面全身，再按 scale 近邻放大。
        /// 64×32 旧格式没有独立的左臂左腿，用右臂右腿水平镜像补齐。
        /// </summary>
        public static ImageSource RenderBodyFrom(BitmapSource skin, int scale = 10, bool slim = false)
        {
            if (skin == null || skin.PixelWidth < 64) return null;
            try
            {
                var source = skin.Format == PixelFormats.Bgra32
                    ? skin
                    : new FormatConvertedBitmap(skin, PixelFormats.Bgra32, null, 0);
                var legacy = source.PixelHeight < 64;

                const int cols = 16, rows = 32;
                var canvas = new byte[cols * rows * 4];

                void Blit(int sx, int sy, int sw, int sh, int dx, int dy, bool flip)
                {
                    if (sw <= 0 || sh <= 0) return;
                    byte[] pixels;
                    try
                    {
                        pixels = new byte[sw * sh * 4];
                        source.CopyPixels(new Int32Rect(sx, sy, sw, sh), pixels, sw * 4, 0);
                    }
                    catch { return; }

                    for (var y = 0; y < sh; y++)
                    {
                        var ty = dy + y;
                        if (ty < 0 || ty >= rows) continue;
                        for (var x = 0; x < sw; x++)
                        {
                            var tx = dx + (flip ? sw - 1 - x : x);
                            if (tx < 0 || tx >= cols) continue;
                            var si = (y * sw + (flip ? sw - 1 - x : x)) * 4;
                            var oa = pixels[si + 3];
                            if (oa == 0) continue;
                            var di = (ty * cols + tx) * 4;
                            if (oa == 255)
                            {
                                canvas[di] = pixels[si];
                                canvas[di + 1] = pixels[si + 1];
                                canvas[di + 2] = pixels[si + 2];
                                canvas[di + 3] = 255;
                            }
                            else
                            {
                                var a = oa / 255f;
                                canvas[di] = (byte)(pixels[si] * a + canvas[di] * (1 - a));
                                canvas[di + 1] = (byte)(pixels[si + 1] * a + canvas[di + 1] * (1 - a));
                                canvas[di + 2] = (byte)(pixels[si + 2] * a + canvas[di + 2] * (1 - a));
                                canvas[di + 3] = (byte)Math.Max(canvas[di + 3], oa);
                            }
                        }
                    }
                }

                var arm = slim ? 3 : 4;

                // 腿（画布 y=20..32）
                Blit(4, 20, 4, 12, 4, 20, false);                                  // 右腿
                Blit(4, 36, 4, 12, 4, 20, false);                                  // 右裤腿
                if (legacy) { Blit(4, 20, 4, 12, 8, 20, true); Blit(4, 36, 4, 12, 8, 20, true); }
                else { Blit(20, 52, 4, 12, 8, 20, false); Blit(4, 52, 4, 12, 8, 20, false); }

                // 身体（画布 y=8..20）
                Blit(20, 20, 8, 12, 4, 8, false);
                Blit(20, 36, 8, 12, 4, 8, false);

                // 手臂：右臂在观察者左侧，左臂在右侧
                Blit(44, 20, arm, 12, 4 - arm, 8, false);                          // 右臂
                Blit(44, 36, arm, 12, 4 - arm, 8, false);                          // 右袖
                if (legacy)
                {
                    Blit(44, 20, arm, 12, 12, 8, true);                            // 左臂 = 右臂镜像
                    Blit(44, 36, arm, 12, 12, 8, true);                            // 左袖 = 右袖镜像
                }
                else
                {
                    Blit(36, 52, arm, 12, 12, 8, false);                           // 左臂
                    Blit(52, 52, arm, 12, 12, 8, false);                           // 左袖
                }

                // 头（画布 y=0..8）+ 帽子层
                Blit(8, 8, 8, 8, 4, 0, false);
                Blit(40, 8, 8, 8, 4, 0, false);

                if (scale < 1) scale = 1;
                var width = cols * scale;
                var height = rows * scale;
                var stride = width * 4;
                var buffer = new byte[stride * height];
                for (var y = 0; y < height; y++)
                {
                    var sy = y / scale;
                    for (var x = 0; x < width; x++)
                    {
                        var si = (sy * cols + x / scale) * 4;
                        var di = y * stride + x * 4;
                        buffer[di] = canvas[si];
                        buffer[di + 1] = canvas[si + 1];
                        buffer[di + 2] = canvas[si + 2];
                        buffer[di + 3] = canvas[si + 3];
                    }
                }

                var bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                bitmap.WritePixels(new Int32Rect(0, 0, width, height), buffer, stride, 0);
                bitmap.Freeze();
                return bitmap;
            }
            catch
            {
                return null;
            }
        }
    }
}
