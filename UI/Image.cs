using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using YCL.Core;
using RotateFlipType = System.Drawing.RotateFlipType;

namespace YCL.UI
{
    /// <summary>
    /// 图片编解码工具（文档 §4.8 MyBitmap）：
    /// Image / ImageSource / Bitmap / Brush 互转、WebP 解码（原生 libwebp）、
    /// 文件流读取解除占用、SVG 图标解析、裁剪、旋转翻转、保存。
    /// </summary>
    public static class MyBitmap
    {
        // ---------- 原生 WebP ----------
        [DllImport("libwebp", EntryPoint = "WebPDecodeRGBA", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr WebPDecodeRGBA([In] byte[] data, UIntPtr dataSize, out int width, out int height);

        [DllImport("libwebp", EntryPoint = "WebPFree", CallingConvention = CallingConvention.Cdecl)]
        private static extern void WebPFree(IntPtr pointer);

        private static bool _webpBroken;

        /// <summary>数据是不是 WebP（RIFF....WEBP）。</summary>
        public static bool IsWebP(byte[] data)
        {
            return data != null && data.Length > 12 &&
                   data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
                   data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P';
        }

        /// <summary>数据是不是 SVG 文本。</summary>
        public static bool IsSvg(byte[] data)
        {
            if (data == null || data.Length == 0) return false;
            var text = Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 512)).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            return text.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
                   (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && text.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>按内容自动识别格式解码（PNG/JPG/BMP/GIF/TIFF/WebP/SVG）。失败返回 null。</summary>
        public static BitmapSource Decode(byte[] data)
        {
            if (data == null || data.Length == 0) return null;
            try
            {
                if (IsWebP(data)) return FromWebP(data);
                if (IsSvg(data)) return FromSvg(Encoding.UTF8.GetString(data));
                using (var ms = new MemoryStream(data, false))
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    // 注意：从流解码时不能加 IgnoreImageCache，否则 WPF 会去要 Uri 缓存键并抛异常
                    bmp.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("图片解码失败：" + ex.Message);
                return null;
            }
        }

        /// <summary>读取本地图片，读完立即关闭文件句柄，不占用文件。</summary>
        public static BitmapSource Decode(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            try
            {
                byte[] data;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var ms = new MemoryStream())
                {
                    fs.CopyTo(ms);
                    data = ms.ToArray();
                }
                return Decode(data);
            }
            catch (Exception ex)
            {
                Log.Warn("读取图片失败：" + path + " → " + ex.Message);
                return null;
            }
        }

        /// <summary>从流读取，复制到内存后解码，调用后流可安全释放。</summary>
        public static BitmapSource FromStream(Stream stream)
        {
            if (stream == null) return null;
            using (var ms = new MemoryStream())
            {
                stream.CopyTo(ms);
                return Decode(ms.ToArray());
            }
        }

        /// <summary>WebP → BitmapSource（RGBA 转 BGRA）。libwebp.dll 缺失时返回 null 并只警告一次。</summary>
        public static BitmapSource FromWebP(byte[] data)
        {
            if (data == null || data.Length == 0) return null;
            if (_webpBroken) return null;
            try
            {
                int width, height;
                var ptr = WebPDecodeRGBA(data, (UIntPtr)(uint)data.Length, out width, out height);
                if (ptr == IntPtr.Zero || width <= 0 || height <= 0) return null;
                try
                {
                    var stride = width * 4;
                    var pixels = new byte[stride * height];
                    Marshal.Copy(ptr, pixels, 0, pixels.Length);
                    for (var i = 0; i + 3 < pixels.Length; i += 4)
                    {
                        var r = pixels[i];
                        pixels[i] = pixels[i + 2];
                        pixels[i + 2] = r;
                    }
                    var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
                    bmp.Freeze();
                    return bmp;
                }
                finally
                {
                    WebPFree(ptr);
                }
            }
            catch (Exception ex)
            {
                _webpBroken = true;
                Log.Warn("WebP 解码不可用（缺少 libwebp.dll）：" + ex.Message);
                return null;
            }
        }

        // ---------- SVG ----------
        private static readonly Regex SvgShape = new Regex(@"<\s*(path|rect|circle|ellipse|polygon|polyline)\b([^>]*)>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex SvgAttr = new Regex(@"([\w:-]+)\s*=\s*(?:""([^""]*)""|'([^']*)')",
            RegexOptions.Singleline);

        /// <summary>
        /// 极简 SVG 图标解析：支持 path / rect / circle / ellipse / polygon / polyline，
        /// 读取 fill、stroke、stroke-width 与 style 里的同名项，忽略渐变、滤镜与动画。
        /// 只用于网络图标这类简单图形，完整 SVG 请用专门渲染器。
        /// </summary>
        public static BitmapSource FromSvg(string svg)
        {
            if (string.IsNullOrWhiteSpace(svg)) return null;
            try
            {
                double width = 64, height = 64;
                var head = SvgTagAttributes(svg);
                var box = Get(head, "viewBox") ?? Get(head, "viewbox");
                if (!string.IsNullOrWhiteSpace(box))
                {
                    var parts = box.Split(new[] { ' ', ',', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 4 &&
                        double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var w) &&
                        double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var h) &&
                        w > 0 && h > 0)
                    {
                        width = w;
                        height = h;
                    }
                }

                var group = new DrawingGroup();
                var any = false;

                foreach (Match m in SvgShape.Matches(svg))
                {
                    var tag = m.Groups[1].Value.ToLowerInvariant();
                    var attrs = m.Groups[2].Value;
                    var geometry = BuildGeometry(tag, attrs);
                    if (geometry == null) continue;

                    var fill = FillBrush(attrs);
                    var stroke = StrokeBrush(attrs, out var strokeWidth);
                    if (fill == null && stroke == null) continue;

                    group.Children.Add(new GeometryDrawing(fill, stroke == null ? null : new Pen(stroke, strokeWidth), geometry));
                    any = true;
                }

                if (!any) return null;
                var image = new DrawingImage(group);
                image.Freeze();

                // 用 DrawingImage 直接渲染成位图，方便当普通 ImageSource 使用（可缩放但这里按原尺寸输出）
                var pixelWidth = (int)Math.Max(1, Math.Min(1024, Math.Round(width)));
                var pixelHeight = (int)Math.Max(1, Math.Min(1024, Math.Round(height)));
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                    dc.DrawImage(image, new Rect(0, 0, pixelWidth, pixelHeight));
                var rtb = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(visual);
                rtb.Freeze();
                return rtb;
            }
            catch (Exception ex)
            {
                Log.Warn("SVG 解析失败：" + ex.Message);
                return null;
            }
        }

        private static string SvgTagAttributes(string svg)
        {
            var start = svg.IndexOf("<svg", StringComparison.OrdinalIgnoreCase);
            if (start < 0) return "";
            var end = svg.IndexOf('>', start);
            return end < 0 ? svg.Substring(start) : svg.Substring(start, end - start);
        }

        private static string Get(string attrs, string name)
        {
            foreach (Match m in SvgAttr.Matches(attrs))
            {
                if (!string.Equals(m.Groups[1].Value, name, StringComparison.OrdinalIgnoreCase)) continue;
                return m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            }
            return null;
        }

        private static string GetStyle(string attrs, string name)
        {
            var style = Get(attrs, "style");
            if (string.IsNullOrEmpty(style)) return null;
            foreach (var part in style.Split(';'))
            {
                var kv = part.Split(':');
                if (kv.Length == 2 && string.Equals(kv[0].Trim(), name, StringComparison.OrdinalIgnoreCase))
                    return kv[1].Trim();
            }
            return null;
        }

        private static Geometry BuildGeometry(string tag, string attrs)
        {
            switch (tag)
            {
                case "path":
                    {
                        var d = Get(attrs, "d");
                        if (string.IsNullOrWhiteSpace(d)) return null;
                        try { return Geometry.Parse(d); } catch { return null; }
                    }
                case "rect":
                    {
                        var x = Num(Get(attrs, "x"), 0);
                        var y = Num(Get(attrs, "y"), 0);
                        var w = Num(Get(attrs, "width"), 0);
                        var h = Num(Get(attrs, "height"), 0);
                        if (w <= 0 || h <= 0) return null;
                        var r = Math.Max(Num(Get(attrs, "rx"), 0), Num(Get(attrs, "ry"), 0));
                        return r > 0 ? new RectangleGeometry(new Rect(x, y, w, h), r, r) : new RectangleGeometry(new Rect(x, y, w, h));
                    }
                case "circle":
                    {
                        var cx = Num(Get(attrs, "cx"), 0);
                        var cy = Num(Get(attrs, "cy"), 0);
                        var r = Num(Get(attrs, "r"), 0);
                        return r <= 0 ? null : (Geometry)new EllipseGeometry(new Point(cx, cy), r, r);
                    }
                case "ellipse":
                    {
                        var cx = Num(Get(attrs, "cx"), 0);
                        var cy = Num(Get(attrs, "cy"), 0);
                        var rx = Num(Get(attrs, "rx"), 0);
                        var ry = Num(Get(attrs, "ry"), 0);
                        return rx <= 0 || ry <= 0 ? null : new EllipseGeometry(new Point(cx, cy), rx, ry);
                    }
                case "polygon":
                case "polyline":
                    {
                        var points = Get(attrs, "points");
                        if (string.IsNullOrWhiteSpace(points)) return null;
                        var nums = new List<double>();
                        foreach (var piece in points.Split(new[] { ' ', ',', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (double.TryParse(piece, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) nums.Add(v);
                        }
                        if (nums.Count < 4) return null;
                        var geo = new StreamGeometry();
                        using (var ctx = geo.Open())
                        {
                            ctx.BeginFigure(new Point(nums[0], nums[1]), tag == "polygon", true);
                            for (var i = 2; i + 1 < nums.Count; i += 2)
                                ctx.LineTo(new Point(nums[i], nums[i + 1]), true, false);
                        }
                        geo.Freeze();
                        return geo;
                    }
            }
            return null;
        }

        private static double Num(string text, double fallback)
        {
            if (string.IsNullOrWhiteSpace(text)) return fallback;
            if (text.EndsWith("px", StringComparison.OrdinalIgnoreCase)) text = text.Substring(0, text.Length - 2);
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
        }

        private static Brush FillBrush(string attrs)
        {
            var fill = GetStyle(attrs, "fill") ?? Get(attrs, "fill");
            if (string.Equals(fill, "none", StringComparison.OrdinalIgnoreCase)) return null;
            if (string.IsNullOrWhiteSpace(fill))
            {
                // 规范默认填充黑色；纯线条图标只给了 stroke 时不填充，避免糊成一团
                var stroke = GetStyle(attrs, "stroke") ?? Get(attrs, "stroke");
                return string.IsNullOrWhiteSpace(stroke) ? new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)) : null;
            }
            var color = ParseColor(fill);
            return color.HasValue ? new SolidColorBrush(color.Value) : null;
        }

        private static Brush StrokeBrush(string attrs, out double width)
        {
            width = Num(GetStyle(attrs, "stroke-width") ?? Get(attrs, "stroke-width"), 1);
            if (width <= 0) width = 1;
            var stroke = GetStyle(attrs, "stroke") ?? Get(attrs, "stroke");
            if (string.IsNullOrWhiteSpace(stroke) || string.Equals(stroke, "none", StringComparison.OrdinalIgnoreCase)) return null;
            var color = ParseColor(stroke);
            return color.HasValue ? new SolidColorBrush(color.Value) : null;
        }

        /// <summary>把 #RGB / #RRGGBB / #AARRGGBB / rgb() / 常见颜色名转成 Color。</summary>
        public static Color? ParseColor(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            text = text.Trim();
            if (text.StartsWith("#"))
            {
                var hex = text.Substring(1);
                try
                {
                    if (hex.Length == 3)
                        return Color.FromRgb((byte)(Convert.ToInt32(hex[0].ToString() + hex[0], 16)),
                                             (byte)(Convert.ToInt32(hex[1].ToString() + hex[1], 16)),
                                             (byte)(Convert.ToInt32(hex[2].ToString() + hex[2], 16)));
                    if (hex.Length == 6)
                        return Color.FromRgb(Convert.ToByte(hex.Substring(0, 2), 16),
                                             Convert.ToByte(hex.Substring(2, 2), 16),
                                             Convert.ToByte(hex.Substring(4, 2), 16));
                    if (hex.Length == 8)
                        return Color.FromArgb(Convert.ToByte(hex.Substring(0, 2), 16),
                                              Convert.ToByte(hex.Substring(2, 2), 16),
                                              Convert.ToByte(hex.Substring(4, 2), 16),
                                              Convert.ToByte(hex.Substring(6, 2), 16));
                }
                catch { return null; }
            }
            if (text.StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
            {
                var open = text.IndexOf('(');
                var close = text.IndexOf(')');
                if (open >= 0 && close > open)
                {
                    var parts = text.Substring(open + 1, close - open - 1).Split(',');
                    if (parts.Length >= 3 &&
                        double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var r) &&
                        double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var g) &&
                        double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var b))
                        return Color.FromRgb((byte)r, (byte)g, (byte)b);
                }
            }
            switch (text.ToLowerInvariant())
            {
                case "white": return Colors.White;
                case "black": return Colors.Black;
                case "red": return Colors.Red;
                case "green": return Colors.Green;
                case "blue": return Colors.Blue;
                case "gray":
                case "grey": return Colors.Gray;
                case "currentcolor": return Color.FromRgb(0x33, 0x33, 0x33);
            }
            return null;
        }

        // ---------- 互转与变换 ----------
        /// <summary>任意常见图片表示 → ImageSource。认不出的返回 null。</summary>
        public static ImageSource ToImageSource(object value)
        {
            if (value == null) return null;
            if (value is ImageSource source) return source;
            if (value is byte[] bytes) return Decode(bytes);
            if (value is string text)
            {
                if (File.Exists(text)) return Decode(text);
                if (text.TrimStart().StartsWith("<svg", StringComparison.OrdinalIgnoreCase)) return FromSvg(text);
            }
            if (value is Image image) return image.Source;
            if (value is Brush brush) return BrushToImageSource(brush);
            return null;
        }

        /// <summary>把单色 Brush 变成 1×1 的 ImageSource。</summary>
        public static ImageSource BrushToImageSource(Brush brush)
        {
            if (brush == null) return null;
            if (brush is ImageBrush imageBrush) return imageBrush.ImageSource;
            var solid = brush as SolidColorBrush;
            var color = solid != null ? solid.Color : Color.FromRgb(0xF2, 0xF2, 0xF7);
            var bmp = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null,
                new[] { color.B, color.G, color.R, color.A }, 4);
            bmp.Freeze();
            return bmp;
        }

        /// <summary>裁剪一块区域。</summary>
        public static BitmapSource Clip(BitmapSource source, Int32Rect rect)
        {
            if (source == null) return null;
            var x = Math.Max(0, rect.X);
            var y = Math.Max(0, rect.Y);
            var w = Math.Min(rect.Width, source.PixelWidth - x);
            var h = Math.Min(rect.Height, source.PixelHeight - y);
            if (w <= 0 || h <= 0) return null;
            var cropped = new CroppedBitmap(source, new Int32Rect(x, y, w, h));
            cropped.Freeze();
            return cropped;
        }

        /// <summary>
        /// 旋转/翻转（对应 WinForms 同名枚举）。
        /// GDI+ 里同一个操作有多个别名（例如 180 旋转 + 水平翻转 == 垂直翻转），
        /// 枚举底层只有 0~7 八个值，所以这里按整数值处理，不能按名字 switch。
        /// </summary>
        public static BitmapSource RotateFlip(BitmapSource source, RotateFlipType type)
        {
            if (source == null) return null;
            var value = (int)type & 7;

            var angle = value == 1 || value == 5 ? 90
                      : value == 2 ? 180
                      : value == 3 || value == 7 ? 270
                      : 0;
            var flipX = value == 4 || value == 5 || value == 7;
            var flipY = value == 6;

            var current = angle == 0 ? source : Rotate(source, angle);
            if (flipX || flipY)
            {
                var transform = new ScaleTransform(flipX ? -1 : 1, flipY ? -1 : 1, current.PixelWidth / 2.0, current.PixelHeight / 2.0);
                var flipped = new TransformedBitmap(current, transform);
                flipped.Freeze();
                current = flipped;
            }
            return current;
        }

        private static BitmapSource Rotate(BitmapSource source, int angle)
        {
            var rotated = new TransformedBitmap(source, new RotateTransform(angle));
            rotated.Freeze();
            return rotated;
        }

        /// <summary>保存为 PNG。</summary>
        public static void Save(BitmapSource source, string path)
        {
            if (source == null || string.IsNullOrWhiteSpace(path)) return;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                encoder.Save(fs);
            }
        }

        /// <summary>按最长边缩放到指定尺寸（不放大），保持比例。用于列表缩略图。</summary>
        public static BitmapSource Scale(BitmapSource source, int maxSize)
        {
            if (source == null || maxSize <= 0) return source;
            var longest = Math.Max(source.PixelWidth, source.PixelHeight);
            if (longest <= maxSize) return source;
            var scale = (double)maxSize / longest;
            var scaled = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            scaled.Freeze();
            return scaled;
        }
    }

    /// <summary>
    /// 网络图片缓存（文档 §4.8 MyImage 的 7 天缓存）。
    /// 同一个 URL 只下载一次；磁盘文件按 URL 的 SHA1 命名，7 天内直接读盘。
    /// </summary>
    public static class ImageCache
    {
        public static readonly TimeSpan Ttl = TimeSpan.FromDays(7);
        private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(10);

        private static string Dir => Paths.Data + "cache\\images\\";

        private static readonly ConcurrentDictionary<string, ImageSource> Memory = new ConcurrentDictionary<string, ImageSource>();
        private static readonly ConcurrentDictionary<string, DateTime> MemoryAt = new ConcurrentDictionary<string, DateTime>();
        private static readonly ConcurrentDictionary<string, Task<ImageSource>> Inflight = new ConcurrentDictionary<string, Task<ImageSource>>();
        private static readonly ConcurrentDictionary<string, DateTime> Failed = new ConcurrentDictionary<string, DateTime>();
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(6);
        private static readonly object FileLock = new object();
        private static readonly HttpClient Client = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            try
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "YCL/0.1 (Minecraft Launcher)");
                client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/webp,image/png,image/*,*/*;q=0.8");
            }
            catch { }
            return client;
        }

        /// <summary>URL → 磁盘缓存文件路径（内容格式靠嗅探，不依赖扩展名）。</summary>
        public static string LocalPath(string url)
        {
            using (var sha = SHA1.Create())
            {
                var hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(url))).Replace("-", "").ToLowerInvariant();
                return Dir + hash + ".img";
            }
        }

        /// <summary>只读缓存（不联网）：内存新鲜 → 磁盘（含过期，先显示旧图）。没有返回 null。</summary>
        public static ImageSource TryGet(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            lock (FileLock)
            {
                if (Memory.TryGetValue(url, out var cached) &&
                    MemoryAt.TryGetValue(url, out var at) && DateTime.UtcNow - at < Ttl)
                    return cached;
            }
            try
            {
                var file = LocalPath(url);
                if (!File.Exists(file) || new FileInfo(file).Length == 0) return null;
                var image = MyBitmap.Decode(file);
                if (image != null) Remember(url, image);
                return image;
            }
            catch { return null; }
        }

        /// <summary>取缓存或联网下载。失败返回 null（有旧图时返回旧图）。</summary>
        public static Task<ImageSource> LoadAsync(string url)
        {
            if (string.IsNullOrEmpty(url)) return Task.FromResult<ImageSource>(null);
            if (Failed.TryGetValue(url, out var failedAt) && DateTime.UtcNow - failedAt < RetryAfterFailure)
            {
                var old = TryGet(url);
                return Task.FromResult(old);
            }
            return Inflight.GetOrAdd(url, key => Task.Run(() => DoLoad(key)));
        }

        private static ImageSource DoLoad(string url)
        {
            ImageSource stale = null;
            try
            {
                var file = LocalPath(url);
                if (File.Exists(file) && new FileInfo(file).Length > 0)
                {
                    var fresh = DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < Ttl;
                    var local = MyBitmap.Decode(file);
                    if (local != null && fresh)
                    {
                        Remember(url, local);
                        return local;
                    }
                    stale = local;
                }

                var bytes = Download(url);
                if (bytes == null || bytes.Length == 0)
                {
                    Failed[url] = DateTime.UtcNow;
                    return stale;
                }

                var image = MyBitmap.Decode(bytes);
                if (image == null)
                {
                    Failed[url] = DateTime.UtcNow;
                    return stale;
                }

                WriteAtomic(file, bytes);
                Remember(url, image);
                return image;
            }
            catch (Exception ex)
            {
                Log.Warn("下载图片失败：" + url + " → " + ex.Message);
                Failed[url] = DateTime.UtcNow;
                return stale;
            }
            finally
            {
                Inflight.TryRemove(url, out _);
            }
        }

        private static byte[] Download(string url)
        {
            Gate.Wait();
            try
            {
                using (var response = Client.GetAsync(url, HttpCompletionOption.ResponseContentRead).Result)
                {
                    if (!response.IsSuccessStatusCode) return null;
                    return response.Content.ReadAsByteArrayAsync().Result;
                }
            }
            finally
            {
                Gate.Release();
            }
        }

        private static void WriteAtomic(string file, byte[] bytes)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                var temp = file + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                File.WriteAllBytes(temp, bytes);
                if (File.Exists(file)) File.Delete(file);
                File.Move(temp, file);
            }
            catch (Exception ex)
            {
                Log.Warn("写图片缓存失败：" + ex.Message);
            }
        }

        private static void Remember(string url, ImageSource image)
        {
            lock (FileLock)
            {
                if (Memory.Count > 240)
                {
                    // 简单粗暴的清一半，避免长列表越攒越多
                    Memory.Clear();
                    MemoryAt.Clear();
                }
                Memory[url] = image;
                MemoryAt[url] = DateTime.UtcNow;
            }
        }

        /// <summary>让某个 URL 的缓存失效（右键刷新图标时用）。</summary>
        public static void Invalidate(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            lock (FileLock)
            {
                Memory.TryRemove(url, out _);
                MemoryAt.TryRemove(url, out _);
            }
            Failed.TryRemove(url, out _);
            try
            {
                var file = LocalPath(url);
                if (File.Exists(file)) File.Delete(file);
            }
            catch { }
        }

        /// <summary>清空全部图片缓存。</summary>
        public static void Clear()
        {
            lock (FileLock)
            {
                Memory.Clear();
                MemoryAt.Clear();
            }
            Failed.Clear();
            try
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            }
            catch (Exception ex)
            {
                Log.Warn("清理图片缓存失败：" + ex.Message);
            }
        }

        /// <summary>缓存目录占用大小（字节）。</summary>
        public static long Size()
        {
            try
            {
                if (!Directory.Exists(Dir)) return 0;
                long total = 0;
                foreach (var file in Directory.GetFiles(Dir)) total += new FileInfo(file).Length;
                return total;
            }
            catch { return 0; }
        }
    }

    /// <summary>
    /// 图片控件（文档 §4.8 MyImage）。Source 可以直接给 http(s) 地址、本地路径、byte[] 或 ImageSource：
    /// 网络图片后台下载并缓存 7 天；加载中显示 NoIcon，失败回退 FallbackSource。
    /// </summary>
    public class MyImage : Image
    {
        private static ImageSource _noIcon;

        /// <summary>加载中 / 加载失败的占位图。</summary>
        public static ImageSource NoIcon
        {
            get
            {
                if (_noIcon != null) return _noIcon;
                _noIcon = LoadNoIcon() ?? DrawNoIcon();
                return _noIcon;
            }
        }

        private object _source;
        private string _loadingKey;
        private int _version;
        private bool _delay = true;
        private bool _showNoIcon = true;

        /// <summary>XAML/绑定入口。独立于基类的 Image.Source 依赖属性，才能接受字符串。</summary>
        public static readonly DependencyProperty SrcProperty = DependencyProperty.Register(
            "Src", typeof(object), typeof(MyImage),
            new PropertyMetadata(null, (d, e) => ((MyImage)d).OnSrcChanged(e.NewValue)));

        public MyImage()
        {
            Stretch = Stretch.Uniform;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
            base.Source = NoIcon;
        }

        /// <summary>可以用字符串（http/本地路径）、byte[] 或 ImageSource 赋值。</summary>
        public new object Source
        {
            get { return _source; }
            set { ApplySource(value); }
        }

        /// <summary>
        /// XAML 专用入口，等价于 Source。
        /// Image.Source 本身是依赖属性，XAML 解析时会优先命中基类的 DP（把字符串当 Uri 直接加载），
        /// 绕不过缓存与占位图，所以 XAML 里请写 Src="https://..."。
        /// </summary>
        public object Src
        {
            get { return GetValue(SrcProperty); }
            set { SetValue(SrcProperty, value); }
        }

        private void OnSrcChanged(object value)
        {
            // 从 XAML/绑定进来时，DP 已经存了值，只需要走加载流程
            _source = value;
            _loadingKey = null;
            _version++;
            Apply(value, _version);
        }

        /// <summary>代码赋值入口：DP 值相同时 SetValue 不会回调，这里补一次。</summary>
        private void ApplySource(object value)
        {
            if (!Equals(GetValue(SrcProperty), value)) SetValue(SrcProperty, value);
            else OnSrcChanged(value);
        }

        /// <summary>加载失败时显示的图，默认 NoIcon。</summary>
        public ImageSource FallbackSource { get; set; }

        /// <summary>是否等到进入视口再联网（列表里保持 true）。</summary>
        public bool Delay
        {
            get { return _delay; }
            set
            {
                if (_delay == value) return;
                _delay = value;
                // XAML 里属性是按书写顺序应用的，Src 可能先于 Delay 赋值：
                // 这时把已经进入“等视口”的源重新走一遍立即加载。
                if (!value && _source != null)
                {
                    _version++;
                    Apply(_source, _version);
                }
            }
        }

        /// <summary>加载中和失败时是否显示占位图（false 时保持透明）。</summary>
        public bool ShowNoIcon
        {
            get { return _showNoIcon; }
            set
            {
                _showNoIcon = value;
                if (_source == null) SetPlaceholder();
            }
        }

        /// <summary>是否在 URL 前加时间戳强制刷新。调用后下次赋值会重新下载。</summary>
        public void Refresh()
        {
            var url = _source as string;
            if (!string.IsNullOrEmpty(url) && IsHttp(url)) ImageCache.Invalidate(url);
            var value = _source;
            _source = null;
            Source = value;
        }

        private void Apply(object value, int version)
        {
            if (value is ImageSource image)
            {
                SetImage(image);
                return;
            }
            if (value is byte[] bytes)
            {
                SetPlaceholder();
                Run(() => MyBitmap.Decode(bytes), version, null);
                return;
            }

            var text = value as string;
            if (string.IsNullOrWhiteSpace(text))
            {
                SetPlaceholder();
                return;
            }

            if (IsHttp(text))
            {
                _loadingKey = text;
                var cached = ImageCache.TryGet(text);
                if (cached != null) SetImage(cached);
                else SetPlaceholder();

                if (Delay) LazyLoad.Once(this, () => LoadUrl(text, version));
                else LoadUrl(text, version);
                return;
            }

            if (File.Exists(text))
            {
                _loadingKey = text;
                SetPlaceholder();
                if (Delay) LazyLoad.Once(this, () => Run(() => MyBitmap.Decode(text), version, text));
                else Run(() => MyBitmap.Decode(text), version, text);
                return;
            }

            // 内联 SVG 文本
            if (text.TrimStart().StartsWith("<svg", StringComparison.OrdinalIgnoreCase))
            {
                SetPlaceholder();
                Run(() => MyBitmap.FromSvg(text), version, null);
                return;
            }

            SetPlaceholder();
        }

        private void LoadUrl(string url, int version)
        {
            if (version != _version || !string.Equals(_loadingKey, url, StringComparison.Ordinal)) return;
            // 不用 async/await：控件可能在任意线程被设置，统一回到自己的 Dispatcher 再改 Source
            ImageCache.LoadAsync(url).ContinueWith(task =>
            {
                var image = task.Status == TaskStatus.RanToCompletion ? task.Result : null;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (version != _version) return;
                    if (image != null) SetImage(image);
                    else SetFallback();
                }));
            });
        }

        private void Run(Func<BitmapSource> factory, int version, string key)
        {
            Task.Run(factory).ContinueWith(t =>
            {
                if (version != _version) return;
                if (key != null && !string.Equals(_loadingKey, key, StringComparison.Ordinal)) return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (version != _version) return;
                    if (t.Status == TaskStatus.RanToCompletion && t.Result != null) SetImage(t.Result);
                    else SetFallback();
                }));
            });
        }

        private void SetImage(ImageSource image)
        {
            base.Source = image;
            Opacity = 1;
        }

        private void SetPlaceholder()
        {
            base.Source = ShowNoIcon ? NoIcon : null;
            Opacity = ShowNoIcon ? 1 : 0;
        }

        private void SetFallback()
        {
            if (FallbackSource != null)
            {
                base.Source = FallbackSource;
                Opacity = 1;
            }
            else
            {
                SetPlaceholder();
            }
        }

        private static bool IsHttp(string text)
        {
            return text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        private static ImageSource LoadNoIcon()
        {
            try
            {
                // 优先读输出目录里的 Assets\NoIcon.png（不依赖 pack URI 的入口程序集）
                var file = Paths.Base + "Assets\\NoIcon.png";
                if (File.Exists(file)) return MyBitmap.Decode(file);
                var uri = new Uri("pack://application:,,,/YCL;component/Assets/NoIcon.png", UriKind.Absolute);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = uri;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>资源缺失时现画一个灰底问号，保证不会白块。</summary>
        private static ImageSource DrawNoIcon()
        {
            const int size = 64;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF6)), null,
                    new Rect(0, 0, size, size), 12, 12);
                var text = new FormattedText("?", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 34, new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xC0)), 1.0);
                dc.DrawText(text, new Point((size - text.Width) / 2, (size - text.Height) / 2 - 3));
            }
            var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }
    }
}
