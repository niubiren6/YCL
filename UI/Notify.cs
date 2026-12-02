using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace YCL.UI
{
    /// <summary>通知类型（对应文档 §3.1 的三套固定色）。</summary>
    public enum NotifyKind
    {
        Info,
        Success,
        Warn,
        Error
    }

    /// <summary>
    /// 左下角通知队列（文档 §3.1）。
    /// 入队后每 50ms 出队一条；相同文本不叠新卡片，而是复用原卡片并抖动、重置停留时间；
    /// 同时最多 20 条；停留时长 = (800 + 字数.Clamp(5,23) * 180) ms。
    /// 可从任意线程调用。
    /// </summary>
    public static class Notify
    {
        private sealed class Entry
        {
            public string Text;
            public NotifyKind Kind;
        }

        private const int MaxAlive = 20;
        private const double CardWidth = 340;

        private static Panel _host;
        private static Dispatcher _ui;
        private static DispatcherTimer _pump;

        private static readonly Queue<Entry> Pending = new Queue<Entry>();
        private static readonly List<Border> Alive = new List<Border>();
        private static readonly Dictionary<Border, DateTime> Deadlines = new Dictionary<Border, DateTime>();
        private static readonly Dictionary<string, Border> ByText = new Dictionary<string, Border>();

        /// <summary>绑定宿主容器（应是一个左下角对齐的 StackPanel）。</summary>
        public static void Attach(Panel host)
        {
            if (host == null) return;
            _host = host;
            _ui = host.Dispatcher;
            if (_pump != null) return;
            _pump = new DispatcherTimer(DispatcherPriority.Background, _ui)
            {
                Interval = TimeSpan.FromMilliseconds(50)
            };
            _pump.Tick += (s, e) => Pump();
            _pump.Start();
        }

        public static void Info(string text) { Show(text, NotifyKind.Info); }
        public static void Success(string text) { Show(text, NotifyKind.Success); }
        public static void Warn(string text) { Show(text, NotifyKind.Warn); }
        public static void Error(string text) { Show(text, NotifyKind.Error); }

        public static void Show(string text, NotifyKind kind = NotifyKind.Info)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (_ui == null || _host == null) return;
            if (_ui.CheckAccess()) Enqueue(text.Trim(), kind);
            else _ui.BeginInvoke(new Action(() => Enqueue(text.Trim(), kind)));
        }

        /// <summary>清空全部通知（文档 §3.1 的 HideAllHint）。</summary>
        public static void Clear()
        {
            if (_ui == null) return;
            if (!_ui.CheckAccess())
            {
                _ui.BeginInvoke(new Action(Clear));
                return;
            }
            Pending.Clear();
            foreach (var card in Alive.ToArray()) Remove(card, false);
        }

        private static void Enqueue(string text, NotifyKind kind)
        {
            Pending.Enqueue(new Entry { Text = text, Kind = kind });
        }

        private static void Pump()
        {
            if (_host == null) return;

            // 1. 到期移除
            var now = DateTime.UtcNow;
            foreach (var pair in new List<KeyValuePair<Border, DateTime>>(Deadlines))
            {
                if (now >= pair.Value) Remove(pair.Key, true);
            }

            // 2. 每 tick 最多出队一条
            if (Pending.Count == 0 || Alive.Count >= MaxAlive) return;
            var entry = Pending.Dequeue();
            Present(entry);
        }

        private static void Present(Entry entry)
        {
            // 相同文本仍在屏上：抖动复用，不新增卡片
            Border existing;
            if (ByText.TryGetValue(entry.Text, out existing) && Alive.Contains(existing))
            {
                Shake(existing);
                Deadlines[existing] = DateTime.UtcNow.AddMilliseconds(Duration(entry.Text));
                return;
            }

            var accent = AccentOf(entry.Kind);

            var bar = new Border
            {
                Width = 3,
                CornerRadius = new CornerRadius(3, 0, 0, 3),
                Background = accent
            };

            var label = new TextBlock
            {
                Text = entry.Text,
                FontSize = 13,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = ThemeBrush("Ink", Color.FromRgb(0x1D, 0x1D, 0x1F)),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = CardWidth - 3 - 26,
                VerticalAlignment = VerticalAlignment.Center
            };
            TextOptions.SetTextFormattingMode(label, TextFormattingMode.Display);

            var inner = new Grid();
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            inner.Children.Add(bar);
            Grid.SetColumn(label, 1);
            label.Margin = new Thickness(13, 0, 13, 0);
            inner.Children.Add(label);

            var translate = new TranslateTransform(0, 0);
            var card = new Border
            {
                Child = inner,
                Background = ThemeBrush("Card", Colors.White),
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 0, 0, 8),
                MinHeight = 40,
                Width = CardWidth,
                HorizontalAlignment = HorizontalAlignment.Left,
                RenderTransform = translate,
                Opacity = 0,
                Effect = new DropShadowEffect
                {
                    BlurRadius = 18,
                    ShadowDepth = 2,
                    Direction = 270,
                    Opacity = 0.10,
                    Color = Colors.Black
                },
                IsHitTestVisible = false
            };

            _host.Children.Add(card);
            Alive.Add(card);
            ByText[entry.Text] = card;
            Deadlines[card] = DateTime.UtcNow.AddMilliseconds(Duration(entry.Text));

            // 入场：上移 10px + 淡入 180ms
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            card.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        }

        private static void Shake(Border card)
        {
            var translate = card.RenderTransform as TranslateTransform;
            if (translate == null) return;
            var anim = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(260) };
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(-4, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60))));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(4, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130))));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(-2, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200))));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260))));
            translate.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        private static void Remove(Border card, bool animate)
        {
            if (card == null) return;
            Deadlines.Remove(card);
            Alive.Remove(card);
            foreach (var pair in new List<KeyValuePair<string, Border>>(ByText))
            {
                if (pair.Value == card) ByText.Remove(pair.Key);
            }

            if (!animate || _host == null)
            {
                if (_host != null) _host.Children.Remove(card);
                return;
            }

            // 退场：下沉 6px + 淡出 180ms
            var translate = card.RenderTransform as TranslateTransform;
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fade = new DoubleAnimation(card.Opacity, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
            fade.Completed += (s, e) => { if (_host != null) _host.Children.Remove(card); };
            card.BeginAnimation(UIElement.OpacityProperty, fade);
            if (translate != null)
            {
                translate.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(0, 6, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            }
        }

        /// <summary>停留时长：字数越多越久，5~23 字之间线性（文档 §3.1）。</summary>
        private static double Duration(string text)
        {
            var length = Math.Max(5, Math.Min(23, text.Length));
            return 800 + length * 180;
        }

        private static Brush AccentOf(NotifyKind kind)
        {
            // shadcn 语义色：成功 / 警告 / 错误 / 默认，深浅色由 Theme 统一切换
            switch (kind)
            {
                case NotifyKind.Success: return ThemeBrush("ShSuccess", Color.FromRgb(0x16, 0xA3, 0x4A));
                case NotifyKind.Warn: return ThemeBrush("ShWarning", Color.FromRgb(0xD9, 0x77, 0x06));
                case NotifyKind.Error: return ThemeBrush("ShDestructive", Color.FromRgb(0xDC, 0x26, 0x26));
                default: return ThemeBrush("ShPrimary", Color.FromRgb(0x26, 0x26, 0x26));
            }
        }

        private static Brush ThemeBrush(string key, Color fallback)
        {
            try
            {
                var found = Application.Current?.TryFindResource(key) as Brush;
                if (found != null) return found;
            }
            catch { }
            return new SolidColorBrush(fallback);
        }
    }
}
