using System;
using System.IO;
using System.Linq;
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
            var file = Path.Combine(AssetsDir, DefaultSkinName(uuid) + ".png");
            return RenderHead(file, size);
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
        }    }
}
