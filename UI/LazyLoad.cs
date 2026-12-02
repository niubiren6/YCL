using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace YCL.UI
{
    /// <summary>
    /// 懒加载工具（文档 §4.7 LazyLoadBehavior）。
    /// 元素第一次真正进入滚动视口时再执行构建/加载，避免一次把所有图片、卡片都建出来。
    /// </summary>
    public static class LazyLoad
    {
        private static readonly HashSet<FrameworkElement> Pending = new HashSet<FrameworkElement>();
        private static readonly object Sync = new object();

        /// <summary>元素是否已经出现在 ScrollViewer 的可视区域里（没有滚动容器时视为可见）。</summary>
        public static bool IsInViewport(FrameworkElement element)
        {
            if (element == null || !element.IsVisible) return false;
            if (element.ActualHeight <= 0 && element.ActualWidth <= 0) return false;

            var scroll = FindAncestor<ScrollViewer>(element);
            if (scroll == null) return true;

            try
            {
                var bounds = element.TransformToAncestor(scroll)
                    .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                var height = scroll.ViewportHeight > 0 ? scroll.ViewportHeight : scroll.ActualHeight;
                return bounds.Bottom > 0 && bounds.Top < height;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// 首次进入视口后执行一次 action。已经可见时立即执行；否则挂到 LayoutUpdated 上等待。
        /// 对于被虚拟化回收又复用的元素，调用方需要自己重新 Attach（key 用元素本身）。
        /// </summary>
        public static void Once(FrameworkElement element, Action action)
        {
            if (element == null || action == null) return;

            if (element.IsLoaded && IsInViewport(element))
            {
                action();
                return;
            }

            lock (Sync)
            {
                if (!Pending.Add(element)) return;
            }

            EventHandler onLayout = null;
            RoutedEventHandler onLoaded = null;
            var done = false;

            Action finish = () =>
            {
                if (done) return;
                done = true;
                lock (Sync) Pending.Remove(element);
                element.LayoutUpdated -= onLayout;
                element.Loaded -= onLoaded;
                try { action(); } catch (Exception ex) { Core.Log.Warn("懒加载执行失败：" + ex.Message); }
            };

            onLayout = (s, e) =>
            {
                if (!element.IsVisible) return;
                if (IsInViewport(element)) finish();
            };
            onLoaded = (s, e) =>
            {
                // 布局还没算出来，推迟一帧再判断
                element.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (IsInViewport(element)) finish();
                }), DispatcherPriority.Loaded);
            };

            element.LayoutUpdated += onLayout;
            element.Loaded += onLoaded;
            if (element.IsLoaded)
                element.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (IsInViewport(element)) finish();
                }), DispatcherPriority.Loaded);
        }

        /// <summary>元素离开可视树时取消挂起的任务（虚拟化回收时调用）。</summary>
        public static void Cancel(FrameworkElement element)
        {
            if (element == null) return;
            lock (Sync) Pending.Remove(element);
        }

        public static T FindAncestor<T>(DependencyObject start) where T : DependencyObject
        {
            var current = start;
            var guard = 0;
            while (current != null && guard++ < 80)
            {
                if (current is T match) return match;
                current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return null;
        }
    }

    /// <summary>
    /// 占位元素（文档 §4.7 MyVirtualizingElement）：先占住高度，第一次进入视口后
    /// 用 Builder 建出真正的控件并替换自身内容。适合放图多、构造慢的列表项。
    /// </summary>
    public class MyVirtualizingElement : ContentControl
    {
        private Func<UIElement> _builder;
        private bool _built;

        public MyVirtualizingElement()
        {
            MinHeight = 40;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Center;
            Loaded += (s, e) =>
            {
                if (_built) return;
                LazyLoad.Once(this, Build);
            };
            Unloaded += (s, e) => LazyLoad.Cancel(this);
        }

        /// <summary>占位高度，避免未构建时列表高度跳动。</summary>
        public double PlaceholderHeight
        {
            get { return MinHeight; }
            set { MinHeight = value; }
        }

        public void SetBuilder(Func<UIElement> builder)
        {
            _builder = builder;
            if (IsLoaded && !_built) LazyLoad.Once(this, Build);
        }

        public bool IsBuilt => _built;

        /// <summary>手动立即构建（测试或需要强制刷新时用）。</summary>
        public void BuildNow()
        {
            if (!_built) Build();
        }

        private void Build()
        {
            if (_built) return;
            _built = true;
            try
            {
                Content = _builder != null ? _builder() : null;
            }
            catch (Exception ex)
            {
                Core.Log.Error(ex, "构建虚拟化内容失败");
                Content = new TextBlock
                {
                    Text = "内容加载失败：" + ex.Message,
                    Foreground = global::YCL.UI.Theme.Brush("ShMutedForeground"),
                    TextWrapping = TextWrapping.Wrap
                };
            }
        }
    }
}
