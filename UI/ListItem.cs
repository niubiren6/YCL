using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using YCL.Core;
using Path = System.Windows.Shapes.Path;

namespace YCL.UI
{
    public enum MyListItemType
    {
        /// <summary>纯展示，不响应点击。</summary>
        None,
        /// <summary>可点击，右侧显示箭头。</summary>
        Clickable,
        /// <summary>单选指示点。</summary>
        RadioBox,
        /// <summary>复选方框。</summary>
        CheckBox
    }

    /// <summary>列表项右侧按钮 / 右键菜单项的轻量描述（不创建控件，打开菜单时才实例化）。</summary>
    public class MyListAction
    {
        public string Text { get; set; }
        public string Tag { get; set; }
        public string ToolTip { get; set; }
        public bool IsEnabled { get; set; } = true;

        public MyListAction() { }

        public MyListAction(string text, string tag)
        {
            Text = text;
            Tag = tag;
            ToolTip = text;
        }
    }

    public class MyListActionEventArgs : RoutedEventArgs
    {
        public string Action { get; }
        public MyListItem Item { get; }

        public MyListActionEventArgs(RoutedEvent routedEvent, MyListItem item, string action)
            : base(routedEvent, item)
        {
            Item = item;
            Action = action ?? "";
        }
    }

    /// <summary>
    /// 五列列表项（文档 §4.4 MyListItem）。
    ///
    /// 列：Logo | 勾选指示 | 标题/副标题 | 小标签 | 右侧按钮 + 箭头。
    /// 子控件全部按需创建：只设 Title 的列表项不会有副标题、标签、按钮这些元素；
    /// Logo 支持字符、ImageSource、本地图片路径与 http(s) 地址，后两者在滚进视口后才加载。
    /// 右侧按钮默认透明，鼠标悬停淡入；右键菜单在第一次打开时才根据 MenuItems 生成。
    /// </summary>
    public class MyListItem : ContentControl
    {
        // ---------- 依赖属性 ----------
        public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
            "Title", typeof(string), typeof(MyListItem),
            new PropertyMetadata(null, (d, e) => ((MyListItem)d).ApplyTitle()));

        public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
            "Description", typeof(string), typeof(MyListItem),
            new PropertyMetadata(null, (d, e) => ((MyListItem)d).ApplyDescription()));

        public static readonly DependencyProperty BadgeProperty = DependencyProperty.Register(
            "Badge", typeof(string), typeof(MyListItem),
            new PropertyMetadata(null, (d, e) => ((MyListItem)d).ApplyBadge()));

        public static readonly DependencyProperty LogoProperty = DependencyProperty.Register(
            "Logo", typeof(object), typeof(MyListItem),
            new PropertyMetadata(null, (d, e) => ((MyListItem)d).ApplyLogo()));

        public static readonly DependencyProperty TypeProperty = DependencyProperty.Register(
            "Type", typeof(MyListItemType), typeof(MyListItem),
            new PropertyMetadata(MyListItemType.None, (d, e) => ((MyListItem)d).ApplyType()));

        public static readonly DependencyProperty IsCheckedProperty = DependencyProperty.Register(
            "IsChecked", typeof(bool), typeof(MyListItem),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                (d, e) => ((MyListItem)d).ApplyChecked(true)));

        public static readonly DependencyProperty ShowArrowProperty = DependencyProperty.Register(
            "ShowArrow", typeof(bool), typeof(MyListItem),
            new PropertyMetadata(false, (d, e) => ((MyListItem)d).ApplyArrow()));

        public static readonly DependencyProperty ShowMoreProperty = DependencyProperty.Register(
            "ShowMore", typeof(bool), typeof(MyListItem),
            new PropertyMetadata(false, (d, e) => ((MyListItem)d).ApplyMore()));

        public static readonly DependencyProperty GroupNameProperty = DependencyProperty.Register(
            "GroupName", typeof(string), typeof(MyListItem), new PropertyMetadata(""));

        // ---------- 路由事件 ----------
        public static readonly RoutedEvent ClickEvent = EventManager.RegisterRoutedEvent(
            "Click", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(MyListItem));

        public static readonly RoutedEvent ActionClickEvent = EventManager.RegisterRoutedEvent(
            "ActionClick", RoutingStrategy.Bubble, typeof(EventHandler<MyListActionEventArgs>), typeof(MyListItem));

        public static readonly RoutedEvent CheckedChangedEvent = EventManager.RegisterRoutedEvent(
            "CheckedChanged", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(MyListItem));

        public event RoutedEventHandler Click
        {
            add { AddHandler(ClickEvent, value); }
            remove { RemoveHandler(ClickEvent, value); }
        }

        public event EventHandler<MyListActionEventArgs> ActionClick
        {
            add { AddHandler(ActionClickEvent, value); }
            remove { RemoveHandler(ActionClickEvent, value); }
        }

        public event RoutedEventHandler CheckedChanged
        {
            add { AddHandler(CheckedChangedEvent, value); }
            remove { RemoveHandler(CheckedChangedEvent, value); }
        }

        // ---------- 结构 ----------
        private readonly Grid _root;
        private Border _logoHost;
        private Path _logoGlyph;
        private TextBlock _logoText;
        private Image _logoImage;
        private string _logoSource;
        private bool _logoLoading;

        private Grid _checkHost;
        private Ellipse _radioRing;
        private Ellipse _radioDot;
        private Border _checkBox;
        private Path _checkMark;

        private StackPanel _textHost;
        private TextBlock _titleBlock;
        private TextBlock _descBlock;

        private Border _badgeHost;
        private TextBlock _badgeText;

        private StackPanel _actionHost;
        private ContextMenu _menu;
        private Button _moreButton;

        private Path _arrow;
        private bool _hover;

        public MyListItem()
        {
            IsTabStop = false;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Center;
            Focusable = false;
            SnapsToDevicePixels = true;

            _root = new Grid { Background = Brushes.Transparent, MinHeight = 34 };
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 0 Logo
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 1 勾选
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 2 文本
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 3 标签
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 4 按钮
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 5 箭头

            Content = _root;

            Buttons = new ObservableCollection<MyListAction>();
            Buttons.CollectionChanged += OnActionsChanged;
            MenuItems = new ObservableCollection<MyListAction>();
            MenuItems.CollectionChanged += (s, e) => { _menu = null; ApplyMore(); };

            MouseEnter += (s, e) => SetHover(true);
            MouseLeave += (s, e) => SetHover(false);
            PreviewMouseRightButtonUp += OnRightButtonUp;
            Unloaded += (s, e) => LazyLoad.Cancel(this);
        }

        // ---------- 公开属性 ----------
        public string Title
        {
            get { return (string)GetValue(TitleProperty); }
            set { SetValue(TitleProperty, value); }
        }

        public string Description
        {
            get { return (string)GetValue(DescriptionProperty); }
            set { SetValue(DescriptionProperty, value); }
        }

        public string Badge
        {
            get { return (string)GetValue(BadgeProperty); }
            set { SetValue(BadgeProperty, value); }
        }

        /// <summary>字符 / ImageSource / 本地图片路径 / http(s) 地址。</summary>
        public object Logo
        {
            get { return GetValue(LogoProperty); }
            set { SetValue(LogoProperty, value); }
        }

        public MyListItemType Type
        {
            get { return (MyListItemType)GetValue(TypeProperty); }
            set { SetValue(TypeProperty, value); }
        }

        public bool IsChecked
        {
            get { return (bool)GetValue(IsCheckedProperty); }
            set { SetValue(IsCheckedProperty, value); }
        }

        public bool ShowArrow
        {
            get { return (bool)GetValue(ShowArrowProperty); }
            set { SetValue(ShowArrowProperty, value); }
        }

        public bool ShowMore
        {
            get { return (bool)GetValue(ShowMoreProperty); }
            set { SetValue(ShowMoreProperty, value); }
        }

        public string GroupName
        {
            get { return (string)GetValue(GroupNameProperty); }
            set { SetValue(GroupNameProperty, value); }
        }

        public ObservableCollection<MyListAction> Buttons { get; }
        public ObservableCollection<MyListAction> MenuItems { get; }

        /// <summary>右侧按钮区，第一次添加按钮时才创建。</summary>
        public StackPanel ButtonsHost
        {
            get
            {
                EnsureActionHost();
                return _actionHost;
            }
        }

        // ---------- 懒创建的列 ----------
        private StackPanel TextHost
        {
            get
            {
                if (_textHost != null) return _textHost;
                _textHost = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(_textHost, 2);
                _root.Children.Add(_textHost);
                return _textHost;
            }
        }

        public TextBlock TitleBlock
        {
            get
            {
                if (_titleBlock != null) return _titleBlock;
                _titleBlock = new TextBlock
                {
                    FontSize = 13.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var host = TextHost;
                if (!host.Children.Contains(_titleBlock)) host.Children.Insert(0, _titleBlock);
                return _titleBlock;
            }
        }

        public TextBlock DescriptionBlock
        {
            get
            {
                if (_descBlock != null) return _descBlock;
                _descBlock = new TextBlock
                {
                    FontSize = 11,
                    Foreground = global::YCL.UI.Theme.Brush("ShMutedForeground"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                TextHost.Children.Add(_descBlock);
                return _descBlock;
            }
        }

        public Border LogoHost
        {
            get
            {
                EnsureLogoHost();
                return _logoHost;
            }
        }

        public StackPanel ActionHost
        {
            get
            {
                EnsureActionHost();
                return _actionHost;
            }
        }

        // ---------- 应用属性 ----------
        private void ApplyTitle()
        {
            if (_titleBlock == null)
            {
                if (string.IsNullOrEmpty(Title)) return;
                TitleBlock.Text = Title;
                return;
            }
            _titleBlock.Text = Title ?? "";
            _titleBlock.Visibility = string.IsNullOrEmpty(Title) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ApplyDescription()
        {
            if (string.IsNullOrEmpty(Description))
            {
                if (_descBlock != null) _descBlock.Visibility = Visibility.Collapsed;
                return;
            }
            DescriptionBlock.Text = Description;
            DescriptionBlock.Visibility = Visibility.Visible;
        }

        private void ApplyBadge()
        {
            if (string.IsNullOrEmpty(Badge))
            {
                if (_badgeHost != null) _badgeHost.Visibility = Visibility.Collapsed;
                return;
            }
            EnsureBadgeHost();
            _badgeText.Text = Badge;
            _badgeHost.Visibility = Visibility.Visible;
        }

        private void EnsureBadgeHost()
        {
            if (_badgeHost != null) return;
            _badgeHost = new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = global::YCL.UI.Theme.Brush("ShMuted"),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            _badgeText = new TextBlock
            {
                FontSize = 11,
                Foreground = global::YCL.UI.Theme.Brush("ShMutedForeground")
            };
            _badgeHost.Child = _badgeText;
            Grid.SetColumn(_badgeHost, 3);
            _root.Children.Add(_badgeHost);
        }

        private void ApplyType()
        {
            if (Type == MyListItemType.None)
            {
                if (_checkHost != null) _checkHost.Visibility = Visibility.Collapsed;
                ApplyArrow();
                return;
            }

            if (Type == MyListItemType.Clickable)
            {
                if (_checkHost != null) _checkHost.Visibility = Visibility.Collapsed;
                ApplyArrow();
                return;
            }

            EnsureCheckHost();
            _checkHost.Visibility = Visibility.Visible;
            var radio = Type == MyListItemType.RadioBox;
            _radioRing.Visibility = radio ? Visibility.Visible : Visibility.Collapsed;
            _radioDot.Visibility = radio ? Visibility.Visible : Visibility.Collapsed;
            _checkBox.Visibility = radio ? Visibility.Collapsed : Visibility.Visible;
            _checkMark.Visibility = radio ? Visibility.Collapsed : Visibility.Visible;
            ApplyChecked(false);
            ApplyArrow();
        }

        private void EnsureCheckHost()
        {
            if (_checkHost != null) return;

            _checkHost = new Grid
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };

            _radioRing = new Ellipse
            {
                Stroke = global::YCL.UI.Theme.Brush("ShBorder"),
                StrokeThickness = 1.5,
                Width = 18,
                Height = 18
            };
            _radioDot = new Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = global::YCL.UI.Theme.Brush("ShForeground"),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(0, 0),
                Visibility = Visibility.Collapsed
            };

            _checkBox = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(5),
                BorderBrush = global::YCL.UI.Theme.Brush("ShBorder"),
                BorderThickness = new Thickness(1.5),
                Background = Brushes.Transparent,
                Visibility = Visibility.Collapsed
            };
            _checkMark = new Path
            {
                Data = Geometry.Parse("M4,9 L7.5,12.5 L14,5.5"),
                Stroke = global::YCL.UI.Theme.Brush("ShPrimaryForeground"),
                StrokeThickness = 2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Visibility = Visibility.Collapsed,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(3.5),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(0, 0)
            };

            _checkHost.Children.Add(_radioRing);
            _checkHost.Children.Add(_radioDot);
            _checkHost.Children.Add(_checkBox);
            _checkHost.Children.Add(_checkMark);

            Grid.SetColumn(_checkHost, 1);
            _root.Children.Add(_checkHost);
        }

        private void ApplyChecked(bool animate)
        {
            if (_checkHost == null) return;
            var radio = Type == MyListItemType.RadioBox;
            var dot = radio ? _radioDot : (FrameworkElement)_checkMark;
            var scale = dot.RenderTransform as ScaleTransform;
            if (scale == null) return;

            if (!IsChecked)
            {
                scale.ScaleX = scale.ScaleY = 0;
                if (radio)
                {
                    _radioRing.Stroke = global::YCL.UI.Theme.Brush("ShBorder");
                    _radioRing.StrokeThickness = 1.5;
                }
                else
                {
                    _checkBox.Background = Brushes.Transparent;
                    _checkBox.BorderBrush = global::YCL.UI.Theme.Brush("ShBorder");
                }
                return;
            }

            if (radio)
            {
                _radioRing.Stroke = global::YCL.UI.Theme.Brush("ShForeground");
                _radioRing.StrokeThickness = 1.6;
            }
            else
            {
                _checkBox.Background = global::YCL.UI.Theme.Brush("ShForeground");
                _checkBox.BorderBrush = global::YCL.UI.Theme.Brush("ShForeground");
            }

            if (!animate)
            {
                scale.ScaleX = scale.ScaleY = 1;
                return;
            }

            var key = "check:" + GetHashCode();
            Anim.Begin(key, 180, Anim.EaseOutBack, v =>
            {
                scale.ScaleX = scale.ScaleY = Math.Max(0, v);
            });
        }

        private void Toggle()
        {
            if (Type == MyListItemType.CheckBox)
            {
                IsChecked = !IsChecked;
            }
            else if (Type == MyListItemType.RadioBox)
            {
                if (IsChecked) return;
                UncheckSiblings();
                IsChecked = true;
            }
        }

        private void UncheckSiblings()
        {
            if (string.IsNullOrEmpty(GroupName)) return;
            var parent = VisualTreeHelper.GetParent(this) as Panel;
            if (parent == null) return;
            foreach (var child in parent.Children)
            {
                if (ReferenceEquals(child, this)) continue;
                if (child is MyListItem other && other.Type == MyListItemType.RadioBox &&
                    string.Equals(other.GroupName, GroupName, StringComparison.Ordinal))
                    other.IsChecked = false;
            }
        }

        private void ApplyArrow()
        {
            var need = ShowArrow || Type == MyListItemType.Clickable;
            if (!need)
            {
                if (_arrow != null) _arrow.Visibility = Visibility.Collapsed;
                return;
            }
            if (_arrow == null)
            {
                _arrow = new Path
                {
                    Data = Geometry.Parse("M8,5 L15,12 L8,19"),
                    Stroke = global::YCL.UI.Theme.Brush("ShBorder"),
                    StrokeThickness = 1.8,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Width = 12,
                    Height = 14,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 2, 0),
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new TranslateTransform(0, 0)
                };
                Grid.SetColumn(_arrow, 5);
                _root.Children.Add(_arrow);
            }
            _arrow.Visibility = Visibility.Visible;
        }

        // ---------- Logo ----------
        private void EnsureLogoHost()
        {
            if (_logoHost != null) return;

            _logoHost = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(8),
                Background = global::YCL.UI.Theme.Brush("ShMuted"),
                ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };

            var inner = new Grid();
            _logoGlyph = new Path
            {
                Data = Geometry.Parse("M12,2 L22,7 L22,17 L12,22 L2,17 L2,7 Z M12,2 L12,12 M12,12 L22,7 M12,12 L2,7"),
                Stroke = global::YCL.UI.Theme.Brush("ShBorder"),
                StrokeThickness = 1.4,
                Width = 18,
                Height = 18,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _logoText = new TextBlock
            {
                FontSize = 15,
                Foreground = global::YCL.UI.Theme.Brush("ShMutedForeground"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Visibility = Visibility.Collapsed
            };
            _logoImage = new Image
            {
                Stretch = Stretch.Uniform,
                Visibility = Visibility.Collapsed
            };
            RenderOptions.SetBitmapScalingMode(_logoImage, BitmapScalingMode.HighQuality);
            inner.Children.Add(_logoGlyph);
            inner.Children.Add(_logoText);
            inner.Children.Add(_logoImage);
            _logoHost.Child = inner;

            Grid.SetColumn(_logoHost, 0);
            _root.Children.Insert(0, _logoHost);
        }

        private void ApplyLogo()
        {
            EnsureLogoHost();
            _logoSource = null;
            _logoLoading = false;
            _logoImage.Visibility = Visibility.Collapsed;
            _logoText.Text = "";
            _logoGlyph.Visibility = Visibility.Visible;
            _logoHost.ToolTip = null;

            var value = Logo;
            if (value == null) return;

            var source = value as ImageSource;
            if (source != null)
            {
                SetLogoImage(source);
                return;
            }

            var text = value as string;
            if (string.IsNullOrWhiteSpace(text)) return;

            if (IsHttp(text))
            {
                _logoSource = text;
                _logoHost.ToolTip = text;
                LazyLoad.Once(this, () => StartLogoLoad(text));
                return;
            }

            if (LooksLikeImageFile(text))
            {
                _logoSource = text;
                LazyLoad.Once(this, () => StartLogoLoad(text));
                return;
            }

            // 短字符（emoji、字母）直接当图标
            _logoText.Text = text.Length > 4 ? text.Substring(0, 4) : text;
            _logoGlyph.Visibility = Visibility.Collapsed;
            _logoText.Visibility = Visibility.Visible;
        }

        private static bool IsHttp(string text)
        {
            return text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksLikeImageFile(string text)
        {
            if (text.IndexOf("\\", StringComparison.Ordinal) < 0 && text.IndexOf("/", StringComparison.Ordinal) < 0)
            {
                if (!File.Exists(text)) return false;
            }
            var ext = System.IO.Path.GetExtension(text);
            if (string.IsNullOrEmpty(ext)) return File.Exists(text);
            return ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".gif", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".webp", StringComparison.OrdinalIgnoreCase);
        }

        private void StartLogoLoad(string source)
        {
            if (_logoLoading || !string.Equals(_logoSource, source, StringComparison.Ordinal)) return;
            _logoLoading = true;

            if (IsHttp(source))
            {
                // 网络图标：统一走 ImageCache（6 并发、内存缓存、磁盘 7 天）
                ImageCache.LoadAsync(source).ContinueWith(task =>
                {
                    var image = task.Status == TaskStatus.RanToCompletion ? task.Result : null;
                    if (image == null) return;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!string.Equals(_logoSource, source, StringComparison.Ordinal)) return;
                        SetLogoImage(image);
                    }));
                });
                return;
            }

            Task.Run(() =>
            {
                try
                {
                    if (!File.Exists(source)) return null;
                    // 统一走 MyBitmap：PNG/JPG/BMP/GIF 之外还支持 WebP 与 SVG 图标
                    return MyBitmap.Scale(MyBitmap.Decode(source), 96);
                }
                catch
                {
                    return null;
                }
            }).ContinueWith(t =>
            {
                if (!t.IsCompleted || t.Result == null) return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!string.Equals(_logoSource, source, StringComparison.Ordinal)) return;
                    SetLogoImage(t.Result);
                }));
            });
        }

        private void SetLogoImage(ImageSource source)
        {
            _logoImage.Source = source;
            _logoImage.Visibility = Visibility.Visible;
            _logoGlyph.Visibility = Visibility.Collapsed;
            _logoText.Visibility = Visibility.Collapsed;
        }

        // ---------- 右侧按钮 / 菜单 ----------
        private void EnsureActionHost()
        {
            if (_actionHost != null) return;
            _actionHost = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
                Opacity = 0,
                IsHitTestVisible = false,
                // 不悬停时收起，避免在窄列表里把标题列挤成 0 宽
                Visibility = _hover ? Visibility.Visible : Visibility.Collapsed
            };
            Grid.SetColumn(_actionHost, 4);
            _root.Children.Add(_actionHost);
            if (_hover) SetHover(true, true);
        }

        private void OnActionsChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (Buttons.Count == 0 && !ShowMore)
            {
                if (_actionHost != null) _actionHost.Children.Clear();
                return;
            }
            EnsureActionHost();
            _actionHost.Children.Clear();
            foreach (var action in Buttons)
                _actionHost.Children.Add(CreateActionButton(action));
            ApplyMore();
        }

        private Button CreateActionButton(MyListAction action)
        {
            var button = new Button
            {
                Content = action.Text,
                Tag = action.Tag,
                FontSize = 11.5,
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Focusable = false,
                IsEnabled = action.IsEnabled,
                ToolTip = string.IsNullOrEmpty(action.ToolTip) ? action.Text : action.ToolTip
            };
            var style = TryFindResource("GhostButton") as Style;
            if (style != null) button.Style = style;
            button.Click += (s, e) =>
            {
                e.Handled = true;
                RaiseAction(action.Tag);
            };
            return button;
        }

        private void ApplyMore()
        {
            var need = ShowMore && MenuItems.Count > 0;
            if (!need)
            {
                if (_moreButton != null) _moreButton.Visibility = Visibility.Collapsed;
                return;
            }
            EnsureActionHost();
            if (_moreButton == null)
            {
                _moreButton = new Button
                {
                    Content = "⋯",
                    FontSize = 13,
                    Padding = new Thickness(7, 1, 7, 1),
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Focusable = false,
                    ToolTip = "更多操作"
                };
                var style = TryFindResource("GhostButton") as Style;
                if (style != null) _moreButton.Style = style;
                _moreButton.Click += (s, e) =>
                {
                    e.Handled = true;
                    OpenMenu(_moreButton);
                };
                _actionHost.Children.Add(_moreButton);
            }
            _moreButton.Visibility = Visibility.Visible;
        }

        private void OnRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (MenuItems.Count == 0) return;
            OpenMenu(this);
            e.Handled = true;
        }

        /// <summary>打开菜单；菜单项在第一次打开时才真正创建（菜单虚拟化）。</summary>
        public void OpenMenu(UIElement target)
        {
            if (MenuItems.Count == 0) return;
            if (_menu == null) _menu = BuildMenu();
            _menu.PlacementTarget = target;
            _menu.Placement = PlacementMode.Bottom;
            _menu.IsOpen = true;
        }

        private ContextMenu BuildMenu()
        {
            var menu = new ContextMenu();
            foreach (var item in MenuItems)
            {
                var mi = new MenuItem
                {
                    Header = item.Text,
                    Tag = item.Tag,
                    IsEnabled = item.IsEnabled
                };
                var tag = item.Tag;
                mi.Click += (s, e) => RaiseAction(tag);
                menu.Items.Add(mi);
            }
            return menu;
        }

        private void RaiseAction(string tag)
        {
            RaiseEvent(new MyListActionEventArgs(ActionClickEvent, this, tag));
        }

        // ---------- 悬停 ----------
        private void SetHover(bool hover, bool immediate = false)
        {
            _hover = hover;
            if (_actionHost == null)
            {
                if (hover && (Buttons.Count > 0 || ShowMore)) EnsureActionHost();
                return;
            }

            _actionHost.IsHitTestVisible = hover;
            if (hover) _actionHost.Visibility = Visibility.Visible;
            if (immediate)
            {
                _actionHost.Opacity = hover ? 1 : 0;
                if (!hover) _actionHost.Visibility = Visibility.Collapsed;
                return;
            }

            var key = "hover:" + GetHashCode();
            var from = _actionHost.Opacity;
            var to = hover ? 1.0 : 0.0;
            Anim.Begin(key, 150, Anim.EaseOut, v => _actionHost.Opacity = from + (to - from) * v, () =>
            {
                if (!_hover && _actionHost != null) _actionHost.Visibility = Visibility.Collapsed;
            });

            if (_arrow != null && _arrow.RenderTransform is TranslateTransform translate)
            {
                var start = translate.X;
                var end = hover ? 2.0 : 0.0;
                Anim.Begin("arrow:" + GetHashCode(), 150, Anim.EaseOut,
                    v => translate.X = start + (end - start) * v);
            }
        }

        // ---------- 交互 ----------
        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (e.Handled) return;
            if (IsInsideAction(e.OriginalSource as DependencyObject)) return;

            Toggle();
            RaiseEvent(new RoutedEventArgs(ClickEvent, this));
        }

        private bool IsInsideAction(DependencyObject source)
        {
            var current = source;
            var guard = 0;
            while (current != null && guard++ < 20)
            {
                if (ReferenceEquals(current, this)) return false;
                if (current is ButtonBase) return true;
                current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == IsCheckedProperty)
                RaiseEvent(new RoutedEventArgs(CheckedChangedEvent, this));
        }
    }
}
