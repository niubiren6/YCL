using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace YCL.UI
{
    /// <summary>自绘消息框的按钮结果。</summary>
    public enum MsgBoxResult
    {
        Primary,
        Secondary,
        Cancel
    }

    /// <summary>自绘消息框的图标语义（只影响强调色，不画图标）。</summary>
    public enum MsgBoxIcon
    {
        None,
        Info,
        Warn,
        Error,
        Question
    }

    /// <summary>
    /// 自绘模态消息框（文档 §3.2）。
    /// 全部入口都是同步的：内部用 DispatcherFrame 建立嵌套消息循环，
    /// 因此调用点可以直接把 MessageBox.Show 换成 MsgBox.Xxx 而不必改成 async。
    /// Enter 触发主按钮，Esc 依次退到 取消 → 次按钮 → 主按钮。
    /// 主窗尚未加载时回退系统消息框。
    /// </summary>
    public static class MsgBox
    {
        private const double CardWidth = 430;

        // ---------- 便捷入口 ----------

        public static void Info(string text, string caption = "YCL")
        {
            Show(caption, text, "知道了", null, null, MsgBoxIcon.Info);
        }

        public static void Warn(string text, string caption = "提示")
        {
            Show(caption, text, "知道了", null, null, MsgBoxIcon.Warn);
        }

        public static void Error(string text, string caption = "出错了")
        {
            Show(caption, text, "知道了", null, null, MsgBoxIcon.Error);
        }

        /// <summary>确定 / 取消。返回 true 表示点了确定。</summary>
        public static bool Confirm(string text, string caption = "确认")
        {
            return Show(caption, text, "确定", null, "取消", MsgBoxIcon.Question) == MsgBoxResult.Primary;
        }

        /// <summary>是 / 否。返回 true 表示点了是。</summary>
        public static bool YesNo(string text, string caption = "确认")
        {
            return Show(caption, text, "是", "否", null, MsgBoxIcon.Question) == MsgBoxResult.Primary;
        }

        /// <summary>带三个按钮的确认框（文档 §3.2 的 Button1/2/3）。</summary>
        public static MsgBoxResult Show(string caption, string text,
            string primary, string secondary = null, string cancel = null,
            MsgBoxIcon icon = MsgBoxIcon.None)
        {
            var result = Run(caption, text, icon, null, null,
                primary, secondary, cancel, icon == MsgBoxIcon.Error);
            return result.Item1;
        }

        /// <summary>单行输入框。取消返回 null。</summary>
        public static string Input(string caption, string hint, string defaultValue = "", string text = null)
        {
            var box = new TextBox
            {
                Text = defaultValue ?? "",
                MinWidth = 300,
                FontSize = 13,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Height = 36
            };
            box.SelectAll();

            var body = new StackPanel();
            if (!string.IsNullOrEmpty(hint))
            {
                body.Children.Add(new TextBlock
                {
                    Text = hint,
                    FontSize = 12,
                    Foreground = ThemeBrush("Ink2", Color.FromRgb(0x6E, 0x6E, 0x73)),
                    Margin = new Thickness(0, 0, 0, 6)
                });
            }
            body.Children.Add(box);

            var result = Run(caption, text, MsgBoxIcon.Question, body,
                r => r == MsgBoxResult.Primary ? (object)box.Text : null,
                "确定", null, "取消", false);

            return result.Item1 == MsgBoxResult.Primary ? (result.Item2 as string ?? "") : null;
        }

        /// <summary>从若干选项中挑一个。取消返回 -1。</summary>
        public static int Select(string caption, string hint, IList<string> options, int defaultIndex = -1)
        {
            if (options == null || options.Count == 0) return -1;

            var list = new ListBox
            {
                Height = Math.Min(260, 34 * options.Count + 8),
                BorderThickness = new Thickness(1),
                BorderBrush = global::YCL.UI.Theme.Brush("ShBorder"),
                Background = global::YCL.UI.Theme.Brush("ShPopover"),
                FontSize = 13,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI")
            };
            foreach (var option in options) list.Items.Add(option);
            if (defaultIndex >= 0 && defaultIndex < options.Count) list.SelectedIndex = defaultIndex;

            var body = new StackPanel();
            if (!string.IsNullOrEmpty(hint))
            {
                body.Children.Add(new TextBlock
                {
                    Text = hint,
                    FontSize = 12,
                    Foreground = ThemeBrush("Ink2", Color.FromRgb(0x6E, 0x6E, 0x73)),
                    Margin = new Thickness(0, 0, 0, 8)
                });
            }
            body.Children.Add(list);

            var result = Run(caption, null, MsgBoxIcon.Question, body,
                r => r == MsgBoxResult.Primary ? (object)list.SelectedIndex : -1,
                "确定", null, "取消", false);

            if (result.Item1 != MsgBoxResult.Primary) return -1;
            return result.Item2 is int index ? index : -1;
        }

        // ---------- 内部实现 ----------

        private static Tuple<MsgBoxResult, object> Run(string caption, string text, MsgBoxIcon icon,
            FrameworkElement body, Func<MsgBoxResult, object> collect,
            string primary, string secondary, string cancel, bool primaryIsWarn)
        {
            var owner = Application.Current != null ? Application.Current.MainWindow : null;
            if (owner == null || !owner.IsLoaded)
                return Fallback(text, caption, collect, primary, secondary, cancel);

            return (Tuple<MsgBoxResult, object>)owner.Dispatcher.Invoke(
                new Func<Tuple<MsgBoxResult, object>>(
                    () => RunOnUi(owner, caption, text, icon, body, collect, primary, secondary, cancel, primaryIsWarn)));
        }

        private static Tuple<MsgBoxResult, object> Fallback(string text, string caption,
            Func<MsgBoxResult, object> collect, string primary, string secondary, string cancel)
        {
            // 主窗未加载：退回系统消息框（文档 §3.2）
            try
            {
                var buttons = cancel != null
                    ? (secondary != null ? MessageBoxButton.YesNoCancel : MessageBoxButton.OKCancel)
                    : (secondary != null ? MessageBoxButton.YesNo : MessageBoxButton.OK);
                var answer = System.Windows.MessageBox.Show(text ?? caption, caption ?? "YCL", buttons,
                    MessageBoxImage.None);
                MsgBoxResult mapped;
                switch (answer)
                {
                    case MessageBoxResult.Yes:
                    case MessageBoxResult.OK:
                        mapped = MsgBoxResult.Primary;
                        break;
                    case MessageBoxResult.No:
                        mapped = secondary != null ? MsgBoxResult.Secondary : MsgBoxResult.Cancel;
                        break;
                    default:
                        mapped = MsgBoxResult.Cancel;
                        break;
                }
                return Tuple.Create(mapped, collect != null ? collect(mapped) : null);
            }
            catch
            {
                return Tuple.Create(MsgBoxResult.Primary, (object)null);
            }
        }

        private static Tuple<MsgBoxResult, object> RunOnUi(Window owner, string caption, string text,
            MsgBoxIcon icon, FrameworkElement body, Func<MsgBoxResult, object> collect,
            string primary, string secondary, string cancel, bool primaryIsWarn)
        {
            var root = GetRoot(owner);
            if (root == null) return Fallback(text, caption, collect, primary, secondary, cancel);

            var answer = MsgBoxResult.Cancel;

            // 遮罩：吃掉整窗点击，形成真正的模态
            var overlay = new Grid
            {
                Background = global::YCL.UI.Theme.Brush("ShOverlay"),
                Focusable = true
            };
            Panel.SetZIndex(overlay, 200);

            // 根容器是「侧栏 + 内容」的 Grid：遮罩必须跨全部行列，否则只会盖住侧栏那条
            var rootGrid = root as Grid;
            if (rootGrid != null)
            {
                if (rootGrid.RowDefinitions.Count > 1)
                    Grid.SetRowSpan(overlay, rootGrid.RowDefinitions.Count);
                if (rootGrid.ColumnDefinitions.Count > 1)
                    Grid.SetColumnSpan(overlay, rootGrid.ColumnDefinitions.Count);
            }

            var stack = new StackPanel();

            var title = new TextBlock
            {
                Text = caption ?? "YCL",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = ThemeBrush("Ink", Color.FromRgb(0x1D, 0x1D, 0x1F)),
                TextWrapping = TextWrapping.Wrap
            };
            stack.Children.Add(title);

            if (!string.IsNullOrWhiteSpace(text))
            {
                var bodyText = new TextBlock
                {
                    Text = text,
                    FontSize = 13,
                    LineHeight = 21,
                    FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                    Foreground = ThemeBrush("Ink2", Color.FromRgb(0x50, 0x50, 0x55)),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 10, 0, 0)
                };

                // 崩溃分析这类长文本会超出窗口，套一层滚动区域并限高
                if (text.Length > 420)
                {
                    stack.Children.Add(new ScrollViewer
                    {
                        Content = bodyText,
                        MaxHeight = 330,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Margin = new Thickness(0, 10, 0, 0)
                    });
                    bodyText.Margin = new Thickness(0);
                }
                else
                {
                    stack.Children.Add(bodyText);
                }
            }

            if (body != null)
            {
                body.Margin = new Thickness(0, 16, 0, 0);
                stack.Children.Add(body);
            }

            var buttonRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 22, 0, 0)
            };

            var translate = new TranslateTransform(0, 10);
            var scale = new ScaleTransform(0.96, 0.96);
            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(translate);

            var card = new Border
            {
                Child = stack,
                Width = CardWidth,
                Background = ThemeBrush("Card", Colors.White),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(24, 22, 24, 20),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransform = group,
                RenderTransformOrigin = new Point(0.5, 0.5),
                Opacity = 0,
                Effect = new DropShadowEffect
                {
                    BlurRadius = 34,
                    ShadowDepth = 6,
                    Direction = 270,
                    Opacity = 0.20,
                    Color = Colors.Black
                }
            };

            var frame = new DispatcherFrame();
            var closed = false;
            Action closeAction = null;

            void Close(MsgBoxResult result)
            {
                if (closed) return;
                closed = true;
                answer = result;
                if (closeAction != null) closeAction();
            }

            closeAction = () =>
            {
                // 退场：缩到 0.97 + 淡出 130ms，然后摘掉遮罩
                var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
                var fade = new DoubleAnimation(card.Opacity, 0, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease };
                fade.Completed += (s2, e2) =>
                {
                    if (root.Children.Contains(overlay)) root.Children.Remove(overlay);
                    frame.Continue = false;
                };
                card.BeginAnimation(UIElement.OpacityProperty, fade);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(1, 0.97, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                    new DoubleAnimation(1, 0.97, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease });
            };

            Button primaryButton = null;
            var added = false;

            // 按钮顺序：从左到右 取消 → 次按钮 → 主按钮
            if (cancel != null)
            {
                var cancelButton = BuildButton(cancel, false, false);
                cancelButton.Margin = new Thickness(0, 0, 8, 0);
                cancelButton.Click += (s, e) => Close(MsgBoxResult.Cancel);
                buttonRow.Children.Add(cancelButton);
                added = true;
            }
            if (secondary != null)
            {
                var secondaryButton = BuildButton(secondary, false, false);
                secondaryButton.Margin = new Thickness(0, 0, 8, 0);
                secondaryButton.Click += (s, e) => Close(MsgBoxResult.Secondary);
                buttonRow.Children.Add(secondaryButton);
                added = true;
            }
            if (primary != null)
            {
                primaryButton = BuildButton(primary, true, primaryIsWarn);
                primaryButton.Click += (s, e) => Close(MsgBoxResult.Primary);
                buttonRow.Children.Add(primaryButton);
                added = true;
            }

            if (!added)
            {
                primaryButton = BuildButton("知道了", true, false);
                primaryButton.Click += (s, e) => Close(MsgBoxResult.Primary);
                buttonRow.Children.Add(primaryButton);
            }

            stack.Children.Add(buttonRow);
            overlay.Children.Add(card);

            KeyEventHandler keyHandler = (s, e) =>
            {
                if (closed) return;
                if (e.Key == Key.Enter)
                {
                    Close(primary != null ? MsgBoxResult.Primary : MsgBoxResult.Cancel);
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape)
                {
                    // 文档 §3.2：Esc 依次 取消 → 次按钮 → 主按钮
                    Close(cancel != null ? MsgBoxResult.Cancel
                        : secondary != null ? MsgBoxResult.Secondary
                        : MsgBoxResult.Primary);
                    e.Handled = true;
                }
            };

            root.Children.Add(overlay);

            // 入场
            var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
            card.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = easeOut });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = easeOut });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = easeOut });
            translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = easeOut });

            var host = Window.GetWindow(overlay) ?? owner;
            host.PreviewKeyDown += keyHandler;
            try
            {
                var focusTarget = FindFocusTarget(body) ?? primaryButton;
                if (focusTarget != null) focusTarget.Focus();
                Dispatcher.PushFrame(frame);
            }
            finally
            {
                host.PreviewKeyDown -= keyHandler;
                if (root.Children.Contains(overlay)) root.Children.Remove(overlay);
            }

            object payload = null;
            try { payload = collect != null ? collect(answer) : null; } catch { }
            return Tuple.Create(answer, payload);
        }

        private static Button BuildButton(string content, bool isPrimary, bool isDanger)
        {
            var button = new Button
            {
                Content = content,
                MinWidth = 84,
                Height = 36,
                FontSize = 13,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Cursor = Cursors.Hand
            };

            if (isPrimary && !isDanger)
            {
                var style = Application.Current?.TryFindResource("PrimaryButton") as Style;
                if (style != null) button.Style = style;
            }
            else if (isDanger)
            {
                // 危险操作：红字描边，不做抢眼实心，避免误触
                var style = Application.Current?.TryFindResource("GhostButton") as Style;
                if (style != null) button.Style = style;
                button.Foreground = global::YCL.UI.Theme.Brush("ShDestructive");
                button.BorderBrush = global::YCL.UI.Theme.Brush("ShBorder");
            }
            else
            {
                var style = Application.Current?.TryFindResource("GhostButton") as Style;
                if (style != null) button.Style = style;
            }

            return button;
        }

        /// <summary>取主窗的根容器（MainWindow 的 Content 是 Border，里面是根 Grid）。</summary>
        private static Panel GetRoot(Window owner)
        {
            if (owner == null) return null;
            var panel = owner.Content as Panel;
            if (panel != null) return panel;
            var border = owner.Content as Border;
            return border != null ? border.Child as Panel : null;
        }

        /// <summary>输入框优先聚焦文本框，选择框优先聚焦列表，其余聚焦主按钮。</summary>
        private static Control FindFocusTarget(FrameworkElement body)
        {
            if (body == null) return null;
            var queue = new Queue<DependencyObject>();
            queue.Enqueue(body);
            Control fallback = null;
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (current is TextBox || current is ListBox) return current as Control;
                if (fallback == null && current is Control) fallback = current as Control;
                var count = VisualTreeHelper.GetChildrenCount(current);
                for (var i = 0; i < count; i++) queue.Enqueue(VisualTreeHelper.GetChild(current, i));
            }
            return fallback;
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
