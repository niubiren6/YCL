using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace YCL.UI
{
    /// <summary>
    /// 轻量动画引擎（对应文档 §4.1 的 ModAnimation）。
    ///
    /// 与 PCL 的 1ms 独立线程不同，这里用 DispatcherTimer（约 15ms/帧，60fps）在 UI 线程推进，
    /// 避免跨线程 Invoke 的开销与抖动；对启动器这种量级的界面完全够用。
    ///
    /// 约定：
    /// - 同一个 key 的动画会先停掉再重建，避免同一元素被两条动画抢着改属性。
    /// - 缓动函数输入输出都是 0~1，越界由调用方自己 clamp。
    /// - <see cref="Speed"/> 大于 1 变慢、小于 1 变快（与 PCL 的 AniSpeed 语义一致）。
    /// </summary>
    public static class Anim
    {
        /// <summary>全局速度倍率：1 为正常，2 为一半速度。</summary>
        public static double Speed { get; set; } = 1.0;

        private static readonly Dictionary<string, DispatcherTimer> Running =
            new Dictionary<string, DispatcherTimer>(StringComparer.Ordinal);

        // ---------- 缓动 ----------
        public static double Linear(double t) => t;
        public static double EaseIn(double t) => t * t * t;
        public static double EaseOut(double t) => 1 - Math.Pow(1 - t, 3);
        public static double EaseInOut(double t) =>
            t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
        public static double EaseOutBack(double t)
        {
            const double c1 = 1.70158, c3 = c1 + 1;
            return 1 + c3 * Math.Pow(t - 1, 3) + c1 * Math.Pow(t - 1, 2);
        }
        public static double EaseInBack(double t)
        {
            const double c1 = 1.70158, c3 = c1 + 1;
            return c3 * t * t * t - c1 * t * t;
        }
        public static double EaseOutElastic(double t)
        {
            if (t <= 0) return 0;
            if (t >= 1) return 1;
            const double c4 = 2 * Math.PI / 3;
            return Math.Pow(2, -10 * t) * Math.Sin((t * 10 - 0.75) * c4) + 1;
        }
        public static double EaseOutQuint(double t) => 1 - Math.Pow(1 - t, 5);

        /// <summary>推进一条动画；duration 为 0 时直接跳到终值。</summary>
        public static void Begin(string key, double milliseconds, Func<double, double> easing,
            Action<double> onTick, Action onDone = null)
        {
            if (onTick == null) return;
            Stop(key);

            var duration = Math.Max(0, milliseconds) * Math.Max(0.05, Speed);
            if (duration <= 1)
            {
                onTick(1);
                onDone?.Invoke();
                return;
            }

            var watch = Stopwatch.StartNew();
            var timer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(15)
            };
            timer.Tick += (s, e) =>
            {
                var raw = Math.Min(1, watch.Elapsed.TotalMilliseconds / duration);
                var value = (easing ?? Linear)(raw);
                try { onTick(value); }
                catch { timer.Stop(); Running.Remove(key); return; }

                if (raw < 1) return;
                timer.Stop();
                Running.Remove(key);
                try { onDone?.Invoke(); } catch { }
            };
            Running[key] = timer;
            try { onTick((easing ?? Linear)(0)); } catch { }
            timer.Start();
        }

        /// <summary>停掉某个 key 的动画（不会恢复属性）。</summary>
        public static void Stop(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (!Running.TryGetValue(key, out var timer)) return;
            timer.Stop();
            Running.Remove(key);
        }

        public static void StopAll()
        {
            foreach (var timer in Running.Values) timer.Stop();
            Running.Clear();
        }

        // ---------- 常用组合 ----------

        /// <summary>淡入；可指定起始不透明度与结束回调。</summary>
        public static void FadeIn(UIElement element, double milliseconds = 200, double from = 0, Action onDone = null)
        {
            if (element == null) return;
            var key = "fade:" + element.GetHashCode();
            Begin(key, milliseconds, EaseOut, v =>
            {
                element.Opacity = from + (1 - from) * v;
            }, onDone);
        }

        /// <summary>淡入 + 轻微上移（默认 12px），用于页面切换与卡片入场。</summary>
        public static void SlideFadeIn(FrameworkElement element, double milliseconds = 220, double offset = 12,
            Action onDone = null)
        {
            if (element == null) return;
            var transform = EnsureTranslate(element);
            var key = "slide:" + element.GetHashCode();
            element.Opacity = 0;
            transform.Y = offset;
            Begin(key, milliseconds, EaseOut, v =>
            {
                element.Opacity = v;
                transform.Y = offset * (1 - v);
            }, () =>
            {
                transform.Y = 0;
                element.Opacity = 1;
                onDone?.Invoke();
            });
        }

        /// <summary>缩放 + 淡出，退场用（结束后不隐藏元素，由调用方决定）。</summary>
        public static void ScaleFadeOut(FrameworkElement element, double milliseconds = 150, double to = 0.96,
            Action onDone = null)
        {
            if (element == null) return;
            var scale = EnsureScale(element);
            var key = "scale:" + element.GetHashCode();
            Begin(key, milliseconds, EaseIn, v =>
            {
                element.Opacity = 1 - v;
                scale.ScaleX = scale.ScaleY = 1 - (1 - to) * v;
            }, () =>
            {
                element.Opacity = 0;
                scale.ScaleX = scale.ScaleY = to;
                onDone?.Invoke();
            });
        }

        /// <summary>数字滚动（内存、进度一类的文本用）。</summary>
        public static void CountTo(string key, double milliseconds, double from, double to, Action<double> onTick,
            Action onDone = null)
        {
            Begin(key, milliseconds, EaseOut, v => onTick(from + (to - from) * v), onDone);
        }

        private static TranslateTransform EnsureTranslate(FrameworkElement element)
        {
            if (element.RenderTransform is TranslateTransform existing &&
                element.RenderTransformOrigin == new Point(0, 0))
                return existing;
            var transform = new TranslateTransform();
            element.RenderTransform = transform;
            element.RenderTransformOrigin = new Point(0, 0);
            return transform;
        }

        private static ScaleTransform EnsureScale(FrameworkElement element)
        {
            if (element.RenderTransform is ScaleTransform existing &&
                element.RenderTransformOrigin != new Point(0, 0))
                return existing;
            var transform = new ScaleTransform(1, 1);
            element.RenderTransform = transform;
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            return transform;
        }
    }
}
