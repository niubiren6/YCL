using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using YCL.Core;
using YCL.Minecraft;

namespace YCL.UI
{
    /// <summary>
    /// 微软正版登录（OAuth 设备代码流）的等待窗口。
    /// shadcn Dialog 风格：无系统标题栏、语义令牌、逐字符代码卡片。
    /// 代码支持「自动复制 / 点代码块复制 / 按钮复制」，网址也可点复制。
    /// </summary>
    public partial class MsLoginDialog : Window
    {
        private readonly DeviceCodeInfo _code;
        private readonly CancellationTokenSource _cts;
        private readonly DateTime _deadline;
        private readonly double _totalSeconds;
        private readonly DispatcherTimer _timer;
        private DispatcherTimer _copyReset;
        private bool _expired;

        public MsLoginDialog(DeviceCodeInfo code, CancellationTokenSource cts)
        {
            InitializeComponent();
            _code = code ?? new DeviceCodeInfo();
            _cts = cts;
            _totalSeconds = Math.Max(1, _code.ExpiresIn);
            _deadline = DateTime.UtcNow.AddSeconds(_totalSeconds);

            UrlText.Text = _code.VerificationUri;
            CodeChars.ItemsSource = (_code.UserCode ?? "").ToCharArray();

            // 自动复制到剪贴板：打开浏览器后直接 Ctrl+V 即可，不必手抄代码
            if (TryCopy(_code.UserCode))
                CopyHint.Text = "已自动复制，打开网页后按 Ctrl+V 粘贴";
            else
                CopyHint.Text = "点击代码块或「复制代码」即可复制";

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (s, e) => Tick();
            _timer.Start();
            Loaded += (s, e) => Tick();   // ActualWidth 要等布局完成才有值
        }

        // ---------- 复制 ----------

        private static bool TryCopy(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn("复制到剪贴板失败：" + ex.Message);
                return false;
            }
        }

        private void ShowCopied(string what)
        {
            CopyBtn.Content = "已复制";
            CopyHint.Text = what + "已复制，打开网页后按 Ctrl+V 粘贴";
            CopyHint.SetResourceReference(ForegroundProperty, "ShSuccess");

            _copyReset?.Stop();
            _copyReset = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
            _copyReset.Tick += (s, e) =>
            {
                _copyReset.Stop();
                CopyBtn.Content = "复制代码";
                CopyHint.SetResourceReference(ForegroundProperty, "ShMutedForeground");
            };
            _copyReset.Start();
        }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            if (TryCopy(_code.UserCode)) ShowCopied("代码");
        }

        private void CodeBox_Click(object sender, MouseButtonEventArgs e)
        {
            if (InsideButton(e.OriginalSource)) return;
            if (TryCopy(_code.UserCode)) ShowCopied("代码");
        }

        private void UrlBox_Click(object sender, MouseButtonEventArgs e)
        {
            if (InsideButton(e.OriginalSource)) return;
            if (TryCopy(_code.VerificationUri)) ShowCopied("网址");
        }

        /// <summary>网址卡片里嵌了「打开浏览器」按钮，避免点按钮时误触发复制。</summary>
        private static bool InsideButton(object source)
        {
            var d = source as DependencyObject;
            while (d != null)
            {
                if (d is System.Windows.Controls.Button) return true;
                d = VisualTreeHelper.GetParent(d);
            }
            return false;
        }

        // ---------- 浏览器 / 取消 ----------

        private void OpenBrowser_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(_code.VerificationUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Warn("打开浏览器失败：" + ex.Message);
            }
        }

        private void Cancel()
        {
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => Cancel();
        private void Close_Click(object sender, RoutedEventArgs e) => Cancel();

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { e.Handled = true; Cancel(); }
        }

        private void Header_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                try { DragMove(); } catch (InvalidOperationException) { }
            }
        }

        // ---------- 倒计时 ----------

        private void Tick()
        {
            var left = (_deadline - DateTime.UtcNow).TotalSeconds;
            if (left < 0) left = 0;
            var secs = (int)left;
            TimeText.Text = string.Format("{0:00}:{1:00}", secs / 60, secs % 60);
            TimeFill.Width = Math.Max(0, TimeTrack.ActualWidth * (left / _totalSeconds));

            if (left > 0 || _expired) return;
            _expired = true;
            _timer.Stop();
            StatusText.Text = "代码已过期，请重新登录";
            StatusText.SetResourceReference(ForegroundProperty, "ShDestructive");
            TimeText.SetResourceReference(ForegroundProperty, "ShDestructive");
            CopyBtn.IsEnabled = false;
        }

        protected override void OnClosed(EventArgs e)
        {
            _timer?.Stop();
            _copyReset?.Stop();
            base.OnClosed(e);
        }
    }
}
