using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace YCL.UI
{
    /// <summary>页面/加载层的状态（文档 §4.5 MyPageRight 九状态中的核心部分）。</summary>
    public enum PageState
    {
        /// <summary>空，什么都不显示。</summary>
        Empty,
        /// <summary>加载层已经创建，等待开始。</summary>
        LoaderWait,
        /// <summary>加载层正在淡入。</summary>
        LoaderEnter,
        /// <summary>加载层停留（转圈中）。</summary>
        LoaderStay,
        /// <summary>加载层淡出（内容即将进入）。</summary>
        Exit,
        /// <summary>内容逐控件淡入。</summary>
        ContentEnter,
        /// <summary>内容稳定显示。</summary>
        Stay,
        /// <summary>整页退场。</summary>
        PageExit
    }

    /// <summary>
    /// 页面加载遮罩（文档 §4.5 PageLoaderInit / PageLoaderRestart）。
    /// 用法：PageLoaderInit("正在扫描…") → PageLoaderRestart() → 数据好了以后 LoaderExit()。
    /// </summary>
    public class MyPageLoader : Grid
    {
        private readonly StackPanel _panel;
        private readonly MyLoading _ring;
        private readonly TextBlock _text;
        private bool _initialized;

        public MyPageLoader()
        {
            // 用主题里的卡片色，深色模式下不会突然冒出一块白
            SetResourceReference(BackgroundProperty, "Card");
            Opacity = 1;
            Visibility = Visibility.Collapsed;
            Opacity = 0;

            _ring = new MyLoading
            {
                Width = 36,
                Height = 36,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            _text = new TextBlock
            {
                Text = "正在加载…",
                Margin = new Thickness(0, 10, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                FontSize = 12,
                Foreground = global::YCL.UI.Theme.Brush("ShMutedForeground")
            };
            _panel = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _text.SetResourceReference(TextBlock.ForegroundProperty, "Ink2");
            _panel.Children.Add(_ring);
            _panel.Children.Add(_text);
            Children.Add(_panel);

            State = PageState.Empty;
        }

        public PageState State { get; private set; }

        public string Text
        {
            get { return _text.Text; }
            set { _text.Text = value ?? ""; }
        }

        /// <summary>创建并显示加载层，停在 LoaderWait（不播动画）。</summary>
        public void PageLoaderInit(string text = null)
        {
            if (text != null) _text.Text = text;
            _initialized = true;
            State = PageState.LoaderWait;
            Visibility = Visibility.Visible;
            Opacity = 0;
            _ring.Stop();
            _ring.Visibility = Visibility.Visible;
        }

        /// <summary>开始（或重新开始）加载动画：LoaderEnter → LoaderStay。</summary>
        public void PageLoaderRestart()
        {
            if (!_initialized) PageLoaderInit();
            State = PageState.LoaderEnter;
            Visibility = Visibility.Visible;
            _ring.Start();
            _ring.Visibility = Visibility.Visible;
            _text.Visibility = Visibility.Visible;
            Anim.FadeIn(this, 140, 0, () =>
            {
                if (State == PageState.LoaderEnter) State = PageState.LoaderStay;
            });
        }

        /// <summary>加载层退场（Exit），结束后隐藏。onDone 在动画结束后调用。</summary>
        public void LoaderExit(Action onDone = null)
        {
            if (Visibility != Visibility.Visible)
            {
                State = PageState.Empty;
                onDone?.Invoke();
                return;
            }

            State = PageState.Exit;
            _ring.Stop();
            var key = "pageloader:" + GetHashCode();
            var from = Opacity;
            Anim.Begin(key, 140, Anim.EaseIn, v => Opacity = from * (1 - v), () =>
            {
                Visibility = Visibility.Collapsed;
                Opacity = 0;
                State = PageState.Empty;
                onDone?.Invoke();
            });
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
        }
    }

    /// <summary>
    /// 页面过渡（文档 §4.5 MyPageLeft / MyPageRight）。
    /// 进场时子元素按 25ms 递增依次上移淡入；退场时整页淡出上移。
    /// 所有动画都按元素记 token，连续切页时旧动画会被取消，不会互相抢属性。
    /// </summary>
    public static class PageTransition
    {
        private static readonly Dictionary<FrameworkElement, int> Tokens =
            new Dictionary<FrameworkElement, int>();

        private static int _sequence;

        /// <summary>整页进场：子元素逐个 ±offset 位移 + 淡入，间隔 stagger 毫秒。</summary>
        public static void Enter(FrameworkElement page, double offset = 16, int stagger = 25,
            double milliseconds = 240)
        {
            if (page == null) return;
            Cancel(page);
            page.Opacity = 1;

            var targets = Collect(page);
            for (var i = 0; i < targets.Count; i++)
                AnimateChild(targets[i], i * stagger, offset, milliseconds);
        }

        /// <summary>整页退场：淡出 + 上移，结束后隐藏。onDone 在动画结束后调用。</summary>
        public static void Exit(FrameworkElement page, Action onDone = null, double offset = -10,
            double milliseconds = 130)
        {
            if (page == null) return;
            var token = ++_sequence;
            Tokens[page] = token;
            var translate = EnsureTranslate(page);
            var from = page.Opacity;
            Anim.Begin("pageexit:" + page.GetHashCode(), milliseconds, Anim.EaseIn, v =>
            {
                page.Opacity = from * (1 - v);
                translate.Y = offset * v;
            }, () =>
            {
                if (!Tokens.TryGetValue(page, out var current) || current != token) return;
                translate.Y = 0;
                page.Opacity = 1;
                page.Visibility = Visibility.Collapsed;
                onDone?.Invoke();
            });
        }

        /// <summary>左栏进场：整块轻微缩放 + 淡入（MyPageLeft）。</summary>
        public static void LeftEnter(FrameworkElement panel, double milliseconds = 200)
        {
            if (panel == null) return;
            Cancel(panel);
            var scale = panel.RenderTransform as ScaleTransform;
            if (scale == null)
            {
                scale = new ScaleTransform(1, 1);
                panel.RenderTransform = scale;
                panel.RenderTransformOrigin = new Point(0.5, 0.5);
            }
            Anim.Begin("leftenter:" + panel.GetHashCode(), milliseconds, Anim.EaseOut, v =>
            {
                panel.Opacity = v;
                var s = 0.985 + 0.015 * v;
                scale.ScaleX = scale.ScaleY = s;
            }, () =>
            {
                panel.Opacity = 1;
                scale.ScaleX = scale.ScaleY = 1;
            });
        }

        /// <summary>取消某个元素上正在进行的进场/退场动画，并复位不透明度与位移。</summary>
        public static void Cancel(FrameworkElement element)
        {
            if (element == null) return;
            Tokens[element] = ++_sequence;
            Anim.Stop("page:" + element.GetHashCode());
            Anim.Stop("pageexit:" + element.GetHashCode());
            element.Opacity = 1;
            if (element.RenderTransform is TranslateTransform translate) translate.Y = 0;
        }

        private static void AnimateChild(FrameworkElement child, int delay, double offset, double milliseconds)
        {
            if (child == null) return;

            var token = ++_sequence;
            Tokens[child] = token;
            Anim.Stop("page:" + child.GetHashCode());

            var translate = EnsureTranslate(child);
            child.Opacity = 0;
            translate.Y = offset;

            Action run = () =>
            {
                if (!Tokens.TryGetValue(child, out var current) || current != token) return;
                Anim.Begin("page:" + child.GetHashCode(), milliseconds, Anim.EaseOut, v =>
                {
                    child.Opacity = v;
                    translate.Y = offset * (1 - v);
                }, () =>
                {
                    translate.Y = 0;
                    child.Opacity = 1;
                });
            };

            if (delay <= 0)
            {
                run();
                return;
            }

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delay) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                run();
            };
            timer.Start();
        }

        /// <summary>取页面的顶层子元素；如果只有一层容器，就再往里取一层，避免只动一个壳。</summary>
        private static List<FrameworkElement> Collect(FrameworkElement page)
        {
            var list = new List<FrameworkElement>();
            if (page is Panel root)
            {
                foreach (var child in root.Children)
                    if (child is FrameworkElement element) list.Add(element);
            }

            if (list.Count == 1 && list[0] is Panel single && single.Children.Count > 1)
            {
                list.Clear();
                foreach (var child in single.Children)
                    if (child is FrameworkElement element) list.Add(element);
            }

            if (list.Count == 0) list.Add(page);
            return list;
        }

        private static TranslateTransform EnsureTranslate(FrameworkElement element)
        {
            if (element.RenderTransform is TranslateTransform existing) return existing;
            var transform = new TranslateTransform();
            element.RenderTransform = transform;
            element.RenderTransformOrigin = new Point(0, 0);
            return transform;
        }
    }
}
