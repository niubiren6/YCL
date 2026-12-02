using System;
using System.Windows;
using System.Windows.Media;
using YCL.Core;

namespace YCL.UI
{
    /// <summary>
    /// 主题引擎（文档 §4.9 / §5.4）：用 HSL 生成 8 级明度色并覆盖资源，实现不重启的热换肤。
    /// 资源里的画刷是同一实例，能改颜色就直接改，改不了才替换；XAML 侧对主题色统一用 DynamicResource。
    /// </summary>
    public static class Theme
    {
        public class Preset
        {
            public string Name;
            public double Hue;
            public double Sat;
            public double Light;
            public Preset(string name, double hue, double sat, double light)
            {
                Name = name; Hue = hue; Sat = sat; Light = light;
            }
        }

        /// <summary>16 套预设（色相 / 饱和度 / 明度）。首项是 shadcn neutral 原味；
        /// 表面层始终固定为中性灰阶，只有 primary 会跟着用户选的主题色变。</summary>
        public static readonly Preset[] Presets =
        {
            new Preset("中性灰", 220, 0.03, 0.20),
            new Preset("天空蓝", 212, 0.78, 0.50),
            new Preset("湖水青", 188, 0.62, 0.44),
            new Preset("薄荷绿", 152, 0.50, 0.42),
            new Preset("龙猫绿", 128, 0.42, 0.42),
            new Preset("橄榄绿", 88, 0.38, 0.42),
            new Preset("落日橙", 26, 0.82, 0.52),
            new Preset("琥珀黄", 42, 0.78, 0.50),
            new Preset("枫叶红", 6, 0.68, 0.48),
            new Preset("樱花粉", 336, 0.62, 0.58),
            new Preset("葡萄紫", 272, 0.52, 0.48),
            new Preset("雾霭蓝灰", 218, 0.16, 0.44),
            new Preset("石墨灰", 220, 0.06, 0.36),
            new Preset("深海蓝", 232, 0.68, 0.40),
            new Preset("熔岩红", 350, 0.72, 0.44),
            new Preset("青柠", 76, 0.72, 0.44)
        };

        public static Preset Find(string name)
        {
            foreach (var p in Presets)
                if (string.Equals(p.Name, name, StringComparison.Ordinal)) return p;
            return Presets[0];
        }

        /// <summary>按当前配置应用主题。</summary>
        public static void ApplyFromConfig()
        {
            var s = Config.Current;
            var name = string.IsNullOrEmpty(s.ThemeName) ? Presets[0].Name : s.ThemeName;
            // 旧版本默认「天空蓝」且用户从未手动调过 HSL → 升级为 shadcn neutral 原味。
            // 用户在设置页主动选主题后 Hue/Sat/Light 会被写入，不会被迁移。
            if (name == "天空蓝" && s.ThemeHue <= 0 && s.ThemeSat <= 0 && s.ThemeLight <= 0)
                name = Presets[0].Name;
            var preset = Find(name);
            var hue = s.ThemeHue > 0 ? s.ThemeHue : preset.Hue;
            var sat = s.ThemeSat > 0 ? s.ThemeSat : preset.Sat;
            var light = s.ThemeLight > 0 ? s.ThemeLight : preset.Light;
            Refresh(hue, sat, light, s.DarkMode);
        }

        /// <summary>
        /// 热换肤：hue 0~360，sat/light 0~1。
        /// 按 shadcn/ui 的主题模型：background / card / border / muted 等表面层永远是
        /// 中性灰阶（不随主题色染色），只有 primary 与它的前景色由主题决定。
        /// 浅色 / 深色两套语义值全部写进 Application.Resources，组件通过 DynamicResource 热更新。
        /// </summary>
        public static void Refresh(double hue, double sat, double light, bool dark)
        {
            hue = ((hue % 360) + 360) % 360;
            sat = Clamp(sat, 0, 1);
            light = Clamp(light, 0.18, 0.82);

            // ---- shadcn neutral 表面层（oklch 官方值转 sRGB 近似）----
            Color background = Rgb(0xFF, 0xFF, 0xFF);
            Color foreground = Rgb(0x26, 0x26, 0x26);
            Color card = Rgb(0xFF, 0xFF, 0xFF);
            Color popover = Rgb(0xFF, 0xFF, 0xFF);
            Color secondary = Rgb(0xF5, 0xF5, 0xF5);
            Color mutedFg = Rgb(0x73, 0x73, 0x73);
            Color border = Rgb(0xE5, 0xE5, 0xE5);
            Color ring = Rgb(0xA3, 0xA3, 0xA3);
            Color sidebar = Rgb(0xFA, 0xFA, 0xFA);
            if (dark)
            {
                background = Rgb(0x26, 0x26, 0x26);
                foreground = Rgb(0xFA, 0xFA, 0xFA);
                card = Rgb(0x33, 0x33, 0x33);
                popover = Rgb(0x33, 0x33, 0x33);
                secondary = Rgb(0x40, 0x40, 0x40);
                mutedFg = Rgb(0xA3, 0xA3, 0xA3);
                border = Rgb(0x3A, 0x3A, 0x3A);      // oklch(1 0 0 / 10%)
                ring = Rgb(0x73, 0x73, 0x73);
                sidebar = Rgb(0x33, 0x33, 0x33);
            }

            // ---- primary：默认 shadcn neutral，用户选彩色主题才染色 ----
            var neutral = sat < 0.15;
            Color primary, primaryFg, primaryHover, primaryPressed;
            if (neutral)
            {
                primary = dark ? Rgb(0xE5, 0xE5, 0xE5) : Rgb(0x26, 0x26, 0x26);
                primaryFg = dark ? Rgb(0x26, 0x26, 0x26) : Rgb(0xFA, 0xFA, 0xFA);
                primaryHover = dark ? Rgb(0xD4, 0xD4, 0xD4) : Rgb(0x3F, 0x3F, 0x46);
                primaryPressed = dark ? Rgb(0xBF, 0xBF, 0xBF) : Rgb(0x52, 0x52, 0x5B);
            }
            else
            {
                var l = dark ? Clamp(light + 0.06, 0.34, 0.62) : Clamp(light, 0.30, 0.55);
                primary = Hsl(hue, sat, l);
                primaryFg = Rgb(0xFF, 0xFF, 0xFF);
                primaryHover = Hsl(hue, sat, Clamp(l + (dark ? 0.08 : -0.07), 0.22, 0.72));
                primaryPressed = Hsl(hue, sat, Clamp(l + (dark ? 0.02 : -0.12), 0.20, 0.68));
            }

            // ---- 语义令牌 ----
            Set("ShBackground", background);
            Set("ShForeground", foreground);
            Set("ShCard", card);
            Set("ShCardForeground", foreground);
            Set("ShPopover", popover);
            Set("ShPopoverForeground", foreground);
            Set("ShPrimary", primary);
            Set("ShPrimaryForeground", primaryFg);
            Set("ShPrimaryHover", primaryHover);
            Set("ShPrimaryPressed", primaryPressed);
            Set("ShSecondary", secondary);
            Set("ShSecondaryForeground", foreground);
            Set("ShMuted", secondary);
            Set("ShMutedForeground", mutedFg);
            Set("ShAccent", secondary);
            Set("ShAccentForeground", foreground);
            Set("ShDestructive", dark ? Rgb(0xF8, 0x71, 0x71) : Rgb(0xDC, 0x26, 0x26));
            Set("ShDestructiveForeground", dark ? Rgb(0x26, 0x26, 0x26) : Rgb(0xFF, 0xFF, 0xFF));
            Set("ShBorder", border);
            Set("ShInput", dark ? Rgb(0x45, 0x45, 0x45) : border);
            Set("ShRing", ring);
            Set("ShSidebar", sidebar);
            Set("ShSidebarForeground", foreground);
            Set("ShSidebarBorder", border);
            Set("ShSidebarAccent", secondary);
            Set("ShSidebarPrimary", primary);
            Set("ShOverlay", dark ? FromArgb(0xB3, 0, 0, 0) : FromArgb(0x99, 0, 0, 0));
            Set("ShTransparent", Colors.Transparent);
            Set("ShSuccess", dark ? Rgb(0x4A, 0xDE, 0x80) : Rgb(0x16, 0xA3, 0x4A));
            Set("ShWarning", dark ? Rgb(0xFB, 0xBF, 0x24) : Rgb(0xD9, 0x77, 0x06));
            Set("ShInfo", dark ? Rgb(0x60, 0xA5, 0xFA) : Rgb(0x25, 0x63, 0xEB));

            // ---- 兼容层：项目原有资源键统一指向语义色板 ----
            Set("Bg", background);
            Set("Bg0", dark ? Rgb(0x1F, 0x1F, 0x1F) : Rgb(0xFA, 0xFA, 0xFA));
            Set("Bg1", secondary);
            Set("Card", card);
            Set("Surface", secondary);
            Set("Surface2", secondary);
            Set("Ink", foreground);
            Set("Ink2", mutedFg);
            Set("Muted", dark ? Rgb(0x73, 0x73, 0x73) : Rgb(0xA3, 0xA3, 0xA3));
            Set("Line", border);
            Set("Line2", dark ? Rgb(0x45, 0x45, 0x45) : border);
            Set("BarBg", Colors.Transparent);
            Set("BarInk", foreground);
            Set("Accent", primary);
            Set("AccentHover", primaryHover);
            Set("AccentSolid", primary);
            Set("AccentSolidHover", primaryHover);
            Set("Hover", secondary);
            Set("Selected", secondary);
            Set("SidebarLine", border);
            Set("HalfWhite", dark ? FromArgb(0x33, 0xFF, 0xFF, 0xFF) : FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
            Set("BarLine", dark ? FromArgb(0x1F, 0xFF, 0xFF, 0xFF) : FromArgb(0x1F, 0x00, 0x00, 0x00));
            Set("Ring", ring);

            // 纯色平面：shadcn 不用渐变背景、光晕或半透明侧栏
            Set("Backdrop", background);
            Set("BackdropGlow", Colors.Transparent);
            Set("SidebarBg", sidebar);
            Set("GlossBrush", Colors.Transparent);

            // 主按钮改为纯色（旧键名保留给尚未迁移的模板）
            Set("PrimaryGradient", primary);
            Set("PrimaryGradientHover", primaryHover);
            Set("PrimaryGradientPressed", primaryPressed);

            Set("Danger", dark ? Rgb(0xF8, 0x71, 0x71) : Rgb(0xDC, 0x26, 0x26));
            Set("Success", dark ? Rgb(0x4A, 0xDE, 0x80) : Rgb(0x16, 0xA3, 0x4A));
            Set("Transparent", Colors.Transparent);

            // 8 级明度色：中性主题是纯灰阶，彩色主题才带主题色
            for (var i = 1; i <= 8; i++)
            {
                var l = dark ? 0.20 + (i - 1) * 0.055 : 0.94 - (i - 1) * 0.075;
                Set("ColorBrush" + i, Hsl(hue, sat * (i <= 2 ? 0.55 : 0.85), Clamp(l, 0.10, 0.96)));
            }
            for (var i = 1; i <= 8; i++)
            {
                var l = dark ? 0.18 + (i - 1) * 0.075 : 0.97 - (i - 1) * 0.095;
                Set("Gray" + i, Hsl(hue, Math.Min(sat, 0.12), Clamp(l, 0.06, 0.98)));
            }
        }

        /// <summary>把颜色写进资源：优先改已有画刷（StaticResource 的引用会一起变），冻结了才替换。</summary>
        private static void Set(string key, Color color)
        {
            var app = Application.Current;
            if (app == null) return;
            try
            {
                if (app.Resources[key] is SolidColorBrush brush && !brush.IsFrozen)
                {
                    if (brush.Color != color) brush.Color = color;
                    return;
                }
                var next = new SolidColorBrush(color);
                next.Freeze();
                app.Resources[key] = next;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "应用主题色失败：" + key);
            }
        }

        /// <summary>把画刷写进资源（渐变不能改颜色，只能整体替换）。</summary>
        private static void SetBrush(string key, Brush brush)
        {
            var app = Application.Current;
            if (app == null || brush == null) return;
            try
            {
                if (!brush.IsFrozen) brush.Freeze();
                app.Resources[key] = brush;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "应用主题画刷失败：" + key);
            }
        }

        /// <summary>竖直渐变：顶上 rgba → 底下 rgba，用来做「朦胧」的背景与侧栏。</summary>
        private static LinearGradientBrush Gradient(Color top, Color bottom, double start, double end)
        {
            var brush = new LinearGradientBrush { StartPoint = new Point(0, start), EndPoint = new Point(0, end) };
            brush.GradientStops.Add(new GradientStop(top, 0));
            brush.GradientStops.Add(new GradientStop(bottom, 1));
            return brush;
        }

        /// <summary>径向渐变：主色在左上角晕开，边缘透明。</summary>
        private static RadialGradientBrush Radial(Color center, Color edge)
        {
            var brush = new RadialGradientBrush { Center = new Point(0.22, 0.05), GradientOrigin = new Point(0.22, 0.05), RadiusX = 0.95, RadiusY = 0.85 };
            brush.GradientStops.Add(new GradientStop(center, 0));
            brush.GradientStops.Add(new GradientStop(edge, 1));
            return brush;
        }

        private static Color WithAlpha(byte alpha, Color color) => Color.FromArgb(alpha, color.R, color.G, color.B);

        public static Color Hsl(double h, double s, double l)
        {
            h = ((h % 360) + 360) % 360;
            s = Clamp(s, 0, 1);
            l = Clamp(l, 0, 1);
            var c = (1 - Math.Abs(2 * l - 1)) * s;
            var x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
            var m = l - c / 2;
            double r, g, b;
            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return Color.FromRgb(B(r + m), B(g + m), B(b + m));
        }

        /// <summary>取某个明度层级的颜色（给代码里动态生成控件用）。</summary>
        public static Color Level(int index)
        {
            index = Math.Max(1, Math.Min(8, index));
            return ((SolidColorBrush)Application.Current.Resources["ColorBrush" + index]).Color;
        }

        public static Brush Brush(string key)
        {
            var app = Application.Current;
            return app != null && app.Resources[key] is Brush b ? b : Brushes.Transparent;
        }

        /// <summary>取 shadcn 语义颜色（给需要 Color 的动态绘制代码用，替代硬编码 RGB）。</summary>
        public static Color ShC(string key)
        {
            var app = Application.Current;
            return app != null && app.Resources[key] is SolidColorBrush b ? b.Color : Colors.Transparent;
        }

        private static byte B(double v) => (byte)Math.Round(Clamp(v, 0, 1) * 255);
        private static double Clamp(double v, double min, double max) => v < min ? min : (v > max ? max : v);
        private static Color FromArgb(byte a, byte r, byte g, byte b) => Color.FromArgb(a, r, g, b);
        private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
    }
}
