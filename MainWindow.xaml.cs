using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using YCL.Core;
using YCL.Minecraft;

namespace YCL
{
    public partial class MainWindow : Window
    {
        private Account _account;
        private List<McVersion> _installed = new List<McVersion>();
        private List<VersionEntry> _remote = new List<VersionEntry>();
        private CancellationTokenSource _loginCts;

        public MainWindow()
        {
            InitializeComponent();
            Log.Written += OnLogWritten;
            Loaded += async (s, e) => await InitAsync();
            Closing += (s, e) => { _loginCts?.Cancel(); };
        }

        private async Task InitAsync()
        {
            LoadSettingsToUi();
            RestoreAccount();
            RefreshInstalled();
            try
            {
                _remote = await VersionService.GetManifestAsync();
                RemoteList.ItemsSource = _remote.Select(v => v.Id).ToList();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "加载版本清单失败");
            }

            if (!string.IsNullOrEmpty(App.AutoPage))
            {
                if (App.AutoPage == "download") ShowPage(PageDownload);
                else if (App.AutoPage == "settings") ShowPage(PageSettings);
            }

            if (!string.IsNullOrEmpty(App.AutoLaunchId))
            {
                var target = _installed.FirstOrDefault(v => v.Id.Equals(App.AutoLaunchId, StringComparison.OrdinalIgnoreCase));
                if (target != null)
                {
                    VersionList.SelectedItem = target;
                    await Task.Delay(300);
                    await DoLaunchAsync(target);
                }
                else Log.Warn("找不到要自动启动的版本：" + App.AutoLaunchId);
            }
        }

        private void OnLogWritten(string line)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LogBox.AppendText(line + Environment.NewLine);
                LogBox.ScrollToEnd();
            }), DispatcherPriority.Background);
        }

        // ---------- 窗口 ----------
        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        // ---------- 导航 ----------
        private void ShowPage(Grid page)
        {
            PageLaunch.Visibility = page == PageLaunch ? Visibility.Visible : Visibility.Collapsed;
            PageDownload.Visibility = page == PageDownload ? Visibility.Visible : Visibility.Collapsed;
            PageSettings.Visibility = page == PageSettings ? Visibility.Visible : Visibility.Collapsed;
        }

        private void NavLaunch_Click(object sender, RoutedEventArgs e) => ShowPage(PageLaunch);
        private void NavDownload_Click(object sender, RoutedEventArgs e) => ShowPage(PageDownload);
        private void NavSettings_Click(object sender, RoutedEventArgs e) => ShowPage(PageSettings);

        // ---------- 账号 ----------
        private void RestoreAccount()
        {
            _account = Config.Current.Accounts.LastOrDefault();
            UpdateAccountUi();
            OfflineName.Text = _account != null && !_account.IsMs ? _account.Name : "Steve";
        }

        private void UpdateAccountUi()
        {
            AccountText.Text = _account == null
                ? "未登录（离线）"
                : $"{_account.Name}（{(_account.IsMs ? "微软账号" : "离线")}）\nUUID：{_account.Uuid}";
        }

        private void OfflineLogin_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var name = string.IsNullOrWhiteSpace(OfflineName.Text) ? "Steve" : OfflineName.Text.Trim();
                _account = Auth.CreateOffline(name);
                SaveAccount(_account);
                UpdateAccountUi();
                Log.Info("已登录离线账号：" + name);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "离线登录失败");
                MessageBox.Show(this, ex.Message, "离线登录失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void MsLogin_Click(object sender, RoutedEventArgs e)
        {
            var clientId = Config.Current.MsClientId;
            if (string.IsNullOrWhiteSpace(clientId) || clientId.Contains("在这里"))
            {
                MessageBox.Show(this,
                    "还没有填写微软登录的 ClientId。\n\n请到「设置」页填写 Azure 应用的「应用程序(客户端) ID」，保存后再试。\n\n如果只想玩单机，用「离线登录」即可。",
                    "缺少 ClientId", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _loginCts = new CancellationTokenSource();
            DeviceCodeInfo code = null;
            Window dialog = null;
            try
            {
                code = await Auth.StartDeviceCodeAsync(clientId, _loginCts.Token);
                dialog = CreateCodeWindow(code, _loginCts);
                dialog.Show();
                try { Process.Start(new ProcessStartInfo(code.VerificationUri) { UseShellExecute = true }); } catch { }

                var (msToken, refresh) = await Auth.WaitForTokenAsync(clientId, code, _loginCts.Token);
                dialog.Close();
                dialog = null;

                var account = await Auth.CompleteMicrosoftLoginAsync(clientId, msToken, refresh, _loginCts.Token);
                _account = account;
                SaveAccount(account);
                UpdateAccountUi();
                Log.Info($"微软登录成功：{account.Name}（{account.Uuid}）");
            }
            catch (OperationCanceledException)
            {
                Log.Warn("已取消微软登录");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "微软登录失败");
                MessageBox.Show(this, ex.Message, "微软登录失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                dialog?.Close();
                _loginCts?.Dispose();
                _loginCts = null;
            }
        }

        private Window CreateCodeWindow(DeviceCodeInfo code, CancellationTokenSource cts)
        {
            var panel = new StackPanel { Margin = new Thickness(24) };
            panel.Children.Add(new TextBlock { Text = "在浏览器中打开下面的网址，输入代码：", FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0x6E, 0x6E, 0x73)) });
            panel.Children.Add(new TextBlock { Text = code.VerificationUri, FontSize = 14, Margin = new Thickness(0, 8, 0, 0) });
            panel.Children.Add(new TextBlock
            {
                Text = code.UserCode,
                FontSize = 34,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 18, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            var cancel = new Button { Content = "取消", Width = 90, Margin = new Thickness(0, 20, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
            cancel.Click += (s, e) => cts.Cancel();
            panel.Children.Add(cancel);

            return new Window
            {
                Title = "微软登录",
                Content = panel,
                Width = 480,
                Height = 300,
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF7))
            };
        }

        private void SaveAccount(Account account)
        {
            Config.Current.Accounts.RemoveAll(a => a.Type == account.Type && a.Name == account.Name);
            Config.Current.Accounts.Add(account);
            Config.Save();
        }

        // ---------- 启动 ----------
        private void RefreshInstalled()
        {
            _installed = VersionService.ScanInstalled();
            VersionList.ItemsSource = _installed;
            if (_installed.Count > 0)
            {
                var last = Config.Current.LastVersion;
                VersionList.SelectedItem = _installed.FirstOrDefault(v => v.Id == last) ?? _installed[0];
            }
            Log.Info($"本地已安装 {_installed.Count} 个版本");
        }

        private async void Launch_Click(object sender, RoutedEventArgs e)
        {
            var version = VersionList.SelectedItem as McVersion;
            await DoLaunchAsync(version);
        }

        private async Task DoLaunchAsync(McVersion version)
        {
            try
            {
                if (version == null)
                {
                    MessageBox.Show(this, "请先在左侧选择一个已安装的版本。\n没有版本的话，去「下载」页安装一个。", "YCL");
                    return;
                }

                if (_account == null)
                {
                    _account = Auth.CreateOffline(string.IsNullOrWhiteSpace(OfflineName.Text) ? "Steve" : OfflineName.Text.Trim());
                    UpdateAccountUi();
                }

                LaunchButton.IsEnabled = false;
                LaunchButton.Content = "正在启动…";
                Config.Current.LastVersion = version.Id;
                Config.Save();

                var java = await Task.Run(() => JavaFinder.Best(version.JavaVersion > 0 ? version.JavaVersion : 8));
                if (java == null) throw new Exception($"这个版本需要 Java {version.JavaVersion} 或更高版本，但本机没有找到。\n请安装对应版本的 JDK，或在设置页指定 java.exe 的路径。");
                Log.Info("使用 Java：" + java);

                Launcher.Launch(version, _account, java);
                LaunchButton.Content = "已启动";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "启动失败");
                MessageBox.Show(this, ex.Message, "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
                LaunchButton.Content = "启动游戏";
            }
            finally
            {
                LaunchButton.IsEnabled = true;
                if (LaunchButton.Content as string == "已启动")
                {
                    await Task.Delay(2000);
                    LaunchButton.Content = "启动游戏";
                }
            }
        }

        // ---------- 下载 ----------
        private async void RefreshManifest_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _remote = await VersionService.GetManifestAsync(true);
                RemoteList.ItemsSource = _remote.Select(v => v.Id).ToList();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "加载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void RemoteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var id = RemoteList.SelectedItem as string;
            if (string.IsNullOrEmpty(id)) return;
            var entry = _remote.FirstOrDefault(v => v.Id == id);
            if (entry == null) return;
            RemoteTitle.Text = entry.Id;
            var installed = _installed.Any(v => v.Id == entry.Id);
            RemoteInfo.Text = $"类型：{entry.Type}\n发布时间：{entry.ReleaseTime:yyyy-MM-dd HH:mm}\n\n" +
                              (installed ? "本版本已安装，可直接在「启动」页运行。" : "点击下方「安装」下载这个版本。");
            InstallButton.IsEnabled = !installed;
            InstallButton.Content = installed ? "已安装" : "安装";
        }

        private async void Install_Click(object sender, RoutedEventArgs e)
        {
            var id = RemoteList.SelectedItem as string;
            if (string.IsNullOrEmpty(id)) return;
            InstallButton.IsEnabled = false;
            InstallProgress.Visibility = Visibility.Visible;
            InstallProgress.Value = 0;
            DownloadLog.Clear();
            var progress = new Progress<InstallProgress>(p =>
            {
                InstallProgress.Value = p.Percent;
                if (!string.IsNullOrEmpty(p.Detail))
                    DownloadLog.AppendText($"{p.Stage}：{p.Detail}（{p.Percent:P0}）\r\n");
                else
                    DownloadLog.AppendText($"{p.Stage} {p.Percent:P0}\r\n");
                DownloadLog.ScrollToEnd();
            });

            try
            {
                Log.Info("开始安装：" + id);
                await Installer.InstallAsync(id, progress);
                DownloadLog.AppendText("安装完成。\r\n");
                RefreshInstalled();
                InstallButton.Content = "已安装";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "安装失败");
                DownloadLog.AppendText("安装失败：" + ex.Message + "\r\n");
                MessageBox.Show(this, ex.Message, "安装失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                InstallButton.IsEnabled = true;
                InstallProgress.Visibility = Visibility.Collapsed;
            }
        }

        // ---------- 设置 ----------
        private void LoadSettingsToUi()
        {
            var s = Config.Current;
            SetMcDir.Text = s.McDir;
            SetJava.Text = s.JavaPath;
            SetMemory.Text = s.MemoryMB.ToString();
            SetMsClient.Text = s.MsClientId;
            SetSource.SelectedIndex = string.Equals(s.DownloadSource, "official", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        }

        private void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var s = Config.Current;
                s.McDir = SetMcDir.Text.Trim();
                s.JavaPath = SetJava.Text.Trim();
                s.MemoryMB = int.TryParse(SetMemory.Text.Trim(), out var mem) ? Math.Max(512, mem) : 2048;
                s.MsClientId = SetMsClient.Text.Trim();
                s.DownloadSource = (SetSource.SelectedItem as ComboBoxItem)?.Tag as string ?? "bmclapi";
                Config.Save();
                JavaFinder.Scan(true);
                RefreshInstalled();
                SaveHint.Text = "已保存";
                Log.Info("设置已保存");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "保存设置失败");
            }
        }
    }
}
