using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using YCL.Core;

namespace YCL.UI
{
    /// <summary>
    /// 可折叠卡片（文档 §4.4 MyCard）。
    /// 白色圆角 + 阴影，点标题区折叠；内容可以用 SetContentBuilder 延迟构建，
    /// 折叠状态下不会创建里面的控件，适合放资源较多的面板。
    /// XAML 里写在卡片内部的子元素会自动成为 <see cref="CardContent"/>。
    /// </summary>
    [ContentProperty("CardContent")]
    public class MyCard : Border
    {
        private readonly TextBlock _title;
        private readonly TextBlock _subtitle;
        private readonly Path _chevron;
        private readonly ContentPresenter _presenter;
        private readonly ContentControl _content;
        private readonly Grid _header;
        private Func<UIElement> _builder;
        private bool _built;
        private bool _expanded = true;

        public MyCard()
        {
            Background = global::YCL.UI.Theme.Brush("ShCard");
            CornerRadius = new CornerRadius(14);
            Padding = new Thickness(18, 14, 18, 16);
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 2,
                Direction = 270,
                Opacity = 0.07,
                Color = Colors.Black
            };

            _title = new TextBlock { FontSize = 14.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            _subtitle = new TextBlock
            {
                FontSize = 11.5,
                Margin = new Thickness(0, 3, 0, 0),
                Foreground = global::YCL.UI.Theme.Brush("ShMutedForeground"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _chevron = new Path
            {
                Data = Geometry.Parse("M1,1 L6,6 L11,1"),
                Stroke = global::YCL.UI.Theme.Brush("ShMutedForeground"),
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                RenderTransformOrigin = new Point(0.5, 0.5),
                Margin = new Thickness(10, 0, 2, 0)
            };

            var headerText = new StackPanel();
            headerText.Children.Add(_title);
            headerText.Children.Add(_subtitle);

            _header = new Grid();
            _header.ColumnDefinitions.Add(new ColumnDefinition());
            _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _header.Children.Add(headerText);
            Grid.SetColumn(_chevron, 1);
            _header.Children.Add(_chevron);
            _header.Background = Brushes.Transparent;
            _header.Cursor = Cursors.Hand;
            _header.MouseLeftButtonUp += (s, e) => IsExpanded = !IsExpanded;

            _presenter = new ContentPresenter();
            _content = new ContentControl
            {
                Margin = new Thickness(0, 12, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Content = _presenter
            };

            var root = new StackPanel();
            root.Children.Add(_header);
            root.Children.Add(_content);
            Child = root;
        }

        public string Title
        {
            get => _title.Text;
            set => _title.Text = value ?? "";
        }

        public string Subtitle
        {
            get => _subtitle.Text;
            set
            {
                _subtitle.Text = value ?? "";
                _subtitle.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        /// <summary>false 时隐藏折叠箭头，点击标题也不响应。</summary>
        public bool Collapsible { get; set; } = true;

        public bool IsExpanded
        {
            get => _expanded;
            set
            {
                if (_expanded == value) return;
                _expanded = value;
                ApplyExpanded(true);
            }
        }

        /// <summary>XAML 内容；也可以从代码直接塞控件。</summary>
        public object CardContent
        {
            get => _presenter.Content;
            set
            {
                _presenter.Content = value;
                _built = true;
            }
        }

        /// <summary>延迟构建：第一次展开时才调用，避免折叠卡片也去下载图片/读文件。</summary>
        public void SetContentBuilder(Func<UIElement> builder)
        {
            _builder = builder;
            _built = false;
            if (_expanded) EnsureBuilt();
        }

        public void SetContent(UIElement content)
        {
            _builder = () => content;
            _built = false;
            if (_expanded) EnsureBuilt();
        }

        private void EnsureBuilt()
        {
            if (_built || _builder == null) return;
            _built = true;
            try { _presenter.Content = _builder(); }
            catch (Exception ex) { Log.Error(ex, "构建卡片内容失败"); }
        }

        private void ApplyExpanded(bool animate)
        {
            if (!Collapsible)
            {
                _content.Visibility = Visibility.Visible;
                _chevron.Visibility = Visibility.Collapsed;
                return;
            }

            var rotate = _chevron.RenderTransform as RotateTransform ?? new RotateTransform(0, 6, 3.5);
            _chevron.RenderTransform = rotate;
            var targetAngle = _expanded ? 180 : 0;

            if (_expanded) EnsureBuilt();
            var key = "card:" + GetHashCode();
            Anim.Stop(key);

            if (!animate)
            {
                _content.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
                _content.Height = double.NaN;
                rotate.Angle = targetAngle;
                return;
            }

            if (_expanded)
            {
                _content.Visibility = Visibility.Visible;
                _content.Height = double.NaN;
                _content.Measure(new Size(ActualWidth, double.PositiveInfinity));
                var target = _content.DesiredSize.Height;
                _content.Height = 0;
                Anim.Begin(key, 260, Anim.EaseOut, v =>
                {
                    _content.Height = target * v;
                    rotate.Angle = 180 * v;
                }, () => _content.Height = double.NaN);
            }
            else
            {
                var from = Math.Max(0, _content.ActualHeight);
                var startAngle = rotate.Angle;
                Anim.Begin(key, 220, Anim.EaseIn, v =>
                {
                    _content.Height = from * (1 - v);
                    rotate.Angle = startAngle * (1 - v);
                }, () =>
                {
                    _content.Visibility = Visibility.Collapsed;
                    _content.Height = double.NaN;
                    rotate.Angle = 0;
                });
            }
        }
    }

    /// <summary>提示条（文档 §4.4 MyHint）：三色语义，可记住「不再提示」。</summary>
    public class MyHint : Border
    {
        public enum HintKind { Info, Success, Warn, Error }

        private readonly TextBlock _text;
        private readonly TextBlock _close;

        public MyHint()
        {
            CornerRadius = new CornerRadius(10);
            Padding = new Thickness(12, 9, 10, 9);
            BorderThickness = new Thickness(3, 0, 0, 0);

            _text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            _close = new TextBlock
            {
                Text = "不再提示",
                FontSize = 11.5,
                Margin = new Thickness(12, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Foreground = global::YCL.UI.Theme.Brush("ShMutedForeground")
            };
            _close.MouseLeftButtonUp += (s, e) => Dismiss();

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(_text);
            Grid.SetColumn(_close, 1);
            grid.Children.Add(_close);
            Child = grid;

            Kind = HintKind.Info;
            Loaded += (s, e) => ApplyRemembered();
        }

        public string Text
        {
            get => _text.Text;
            set => _text.Text = value ?? "";
        }

        /// <summary>用于记忆「不再提示」，同键只提示一次。</summary>
        public string RememberKey { get; set; }

        public bool CanDismiss { get; set; } = true;

        private HintKind _kind;
        public HintKind Kind
        {
            get => _kind;
            set
            {
                _kind = value;
                // shadcn Alert：统一 card 底 + 1px 语义色边框，深浅色都可读
                string accentKey;
                switch (value)
                {
                    case HintKind.Success: accentKey = "ShSuccess"; break;
                    case HintKind.Warn: accentKey = "ShWarning"; break;
                    case HintKind.Error: accentKey = "ShDestructive"; break;
                    default: accentKey = "ShInfo"; break;
                }
                BorderBrush = global::YCL.UI.Theme.Brush(accentKey);
                Background = global::YCL.UI.Theme.Brush("ShCard");
            }
        }

        /// <summary>按 RememberKey 判断是否已被用户关掉。</summary>
        public bool ApplyRemembered()
        {
            if (!CanDismiss || string.IsNullOrWhiteSpace(RememberKey)) return true;
            var hidden = Config.Current.HiddenHints;
            var dismissed = hidden != null && hidden.Any(x => string.Equals(x, RememberKey, StringComparison.OrdinalIgnoreCase));
            Visibility = dismissed ? Visibility.Collapsed : Visibility.Visible;
            _close.Visibility = CanDismiss ? Visibility.Visible : Visibility.Collapsed;
            return !dismissed;
        }

        private void Dismiss()
        {
            if (!CanDismiss) return;
            if (!string.IsNullOrWhiteSpace(RememberKey))
            {
                if (Config.Current.HiddenHints == null) Config.Current.HiddenHints = new List<string>();
                if (!Config.Current.HiddenHints.Any(x => string.Equals(x, RememberKey, StringComparison.OrdinalIgnoreCase)))
                    Config.Current.HiddenHints.Add(RememberKey);
                try { Config.Save(); } catch { }
            }
            Anim.Begin("hint:" + GetHashCode(), 160, Anim.EaseOut, v => Opacity = 1 - v, () =>
            {
                Visibility = Visibility.Collapsed;
                Opacity = 1;
            });
        }
    }

    /// <summary>
    /// 加载指示器（文档 §4.5 MyLoading 的简化版）：
    /// 圆环旋转 + 进度百分比；错误时画红叉。没有镐子动画，避免引入图片资源。
    /// </summary>
    public class MyLoading : FrameworkElement
    {
        private readonly DispatcherTimer _timer;
        private double _angle;
        private double _progress = -1;

        public MyLoading()
        {
            Width = 34;
            Height = 34;
            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _timer.Tick += (s, e) =>
            {
                _angle = (_angle + 9) % 360;
                InvalidateVisual();
            };
            Loaded += (s, e) => { if (IsActive) _timer.Start(); };
            Unloaded += (s, e) => _timer.Stop();
            IsVisibleChanged += (s, e) =>
            {
                if ((bool)e.NewValue && IsActive) _timer.Start();
                else _timer.Stop();
            };
        }

        /// <summary>0~1；小于 0 表示不确定进度（一直转）。</summary>
        public double Progress
        {
            get => _progress;
            set
            {
                _progress = value;
                InvalidateVisual();
            }
        }

        public bool IsActive { get; set; } = true;

        public bool IsError { get; set; }

        public bool ShowText { get; set; }

        public Brush Accent { get; set; } = global::YCL.UI.Theme.Brush("ShForeground");

        public void Start()
        {
            IsActive = true;
            IsError = false;
            if (IsVisible) _timer.Start();
        }

        public void Stop()
        {
            IsActive = false;
            _timer.Stop();
            InvalidateVisual();
        }

        public void Fail()
        {
            IsActive = false;
            IsError = true;
            _timer.Stop();
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var size = Math.Min(ActualWidth, ActualHeight);
            if (size <= 4) return;

            var thickness = Math.Max(2.0, size / 12);
            var radius = (size - thickness) / 2 - 1;
            var center = new Point(ActualWidth / 2, ActualHeight / 2);
            var track = new Pen(global::YCL.UI.Theme.Brush("ShBorder"), thickness);
            dc.DrawEllipse(null, track, center, radius, radius);

            if (IsError)
            {
                var pen = new Pen(global::YCL.UI.Theme.Brush("ShDestructive"), thickness + 0.4)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                var d = radius * 0.42;
                dc.DrawLine(pen, new Point(center.X - d, center.Y - d), new Point(center.X + d, center.Y + d));
                dc.DrawLine(pen, new Point(center.X + d, center.Y - d), new Point(center.X - d, center.Y + d));
                return;
            }

            if (!IsActive) return;

            var pen2 = new Pen(Accent, thickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            var sweep = _progress >= 0 ? Math.Max(6, 360 * Math.Min(1, _progress)) : 84;
            var start = _angle;
            var end = _angle + sweep;

            var startPoint = new Point(center.X + radius * Math.Cos(start * Math.PI / 180),
                                       center.Y + radius * Math.Sin(start * Math.PI / 180));
            var endPoint = new Point(center.X + radius * Math.Cos(end * Math.PI / 180),
                                     center.Y + radius * Math.Sin(end * Math.PI / 180));

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(startPoint, false, false);
                ctx.ArcTo(endPoint, new Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise, true, false);
            }
            geometry.Freeze();
            dc.DrawGeometry(null, pen2, geometry);

            if (ShowText && _progress >= 0)
            {
                var text = new FormattedText(((int)(_progress * 100)) + "%",
                    CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface("Microsoft YaHei UI"), Math.Max(9, size / 4.6), Accent,
                    VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
            }
        }
    }

    /// <summary>
    /// 平滑滚动（文档 §4.5 MyScrollViewer）：接管滚轮，300ms 缓动到目标偏移。
    /// 鼠标停在 ComboBox、多行 TextBox、Slider 或弹出层里时不接管，避免抢交互。
    /// </summary>
    public static class MyScroll
    {
        public static readonly DependencyProperty SmoothProperty = DependencyProperty.RegisterAttached(
            "Smooth", typeof(bool), typeof(MyScroll), new PropertyMetadata(false, OnSmoothChanged));

        public static bool GetSmooth(DependencyObject d) => (bool)d.GetValue(SmoothProperty);
        public static void SetSmooth(DependencyObject d, bool value) => d.SetValue(SmoothProperty, value);

        private static readonly DependencyProperty WiredProperty = DependencyProperty.RegisterAttached(
            "Wired", typeof(bool), typeof(MyScroll), new PropertyMetadata(false));

        private static void OnSmoothChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (!(d is ScrollViewer viewer) || (bool)viewer.GetValue(WiredProperty)) return;
            viewer.SetValue(WiredProperty, true);
            viewer.PreviewMouseWheel += (s, args) =>
            {
                if (!GetSmooth(viewer) || args.Handled) return;
                if (ShouldSkip(args.OriginalSource as DependencyObject)) return;
                if (viewer.ScrollableHeight <= 0) return;

                args.Handled = true;
                var delta = -args.Delta * 0.9;
                var from = viewer.VerticalOffset;
                var target = Math.Max(0, Math.Min(viewer.ScrollableHeight, from + delta));
                Anim.Begin("scroll:" + viewer.GetHashCode(), 300, Anim.EaseOut,
                    v => viewer.ScrollToVerticalOffset(from + (target - from) * v));
            };
            viewer.PreviewMouseDown += (s, args) => Anim.Stop("scroll:" + viewer.GetHashCode());
        }

        private static bool ShouldSkip(DependencyObject source)
        {
            var current = source;
            var guard = 0;
            while (current != null && guard++ < 40)
            {
                if (current is ComboBox || current is ComboBoxItem) return true;
                if (current is Slider || current is ScrollBar) return true;
                if (current is TextBox text && (text.AcceptsReturn || text.VerticalScrollBarVisibility == ScrollBarVisibility.Auto))
                    return true;
                if (current is Popup) return true;
                current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }
    }
}
