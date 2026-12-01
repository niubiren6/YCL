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
using YCL.UI;

namespace YCL
{
    public partial class MainWindow : Window
    {
        private Account _account;
        private List<McVersion> _installed = new List<McVersion>();
        private List<VersionEntry> _remote = new List<VersionEntry>();
        private CancellationTokenSource _loginCts;
        private bool _suppressFilter;

        private static readonly string[] LoaderNames = { "Fabric", "Forge", "OptiFine" };
        private static readonly string[] FilterNames = { "全部", "正式版", "快照", "旧版本" };
        private static readonly string[] CategoryNames = { "原版游戏", "Mod", "整合包", "资源包", "光影包" };
        private static readonly string[] ResourceTypes = { "", "mod", "modpack", "resourcepack", "shader" };
        private static readonly string[] SourceNames = { "BMCLAPI 镜像（推荐）", "Mojang 官方源" };
        private List<ResourceProject> _projects = new List<ResourceProject>();
        private ResourceProject _currentProject;
        private List<ResourceVersion> _projectVersions = new List<ResourceVersion>();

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
            LoaderType.ItemsSource = LoaderNames;
            LoaderType.SelectedIndex = 0;
            CategoryType.ItemsSource = CategoryNames;
            CategoryType.SelectedIndex = 0;
            FilterType.ItemsSource = FilterNames;
            _suppressFilter = true;
            FilterType.SelectedIndex = 0;
            _suppressFilter = false;

            RestoreAccount();
            RefreshInstalled();
            try
            {
                _remote = await VersionService.GetManifestAsync();
                ApplyRemoteFilter();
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

            if (!string.IsNullOrEmpty(App.AutoSearchType))
            {
                var idx = Array.IndexOf(ResourceTypes, App.AutoSearchType);
                if (idx > 0)
                {
                    ShowPage(PageDownload);
                    CategoryType.SelectedIndex = idx;
                    SearchBox.Text = App.AutoSearchQuery ?? "";
                    await Task.Delay(500);
                    Search_Click(null, null);
                }
            }

            if (!string.IsNullOrEmpty(App.AutoLaunchId))
            {
                var target = _installed.FirstOrDefault(v => v.Id.Equals(App.AutoLaunchId, StringComparison.OrdinalIgnoreCase));
                if (target != null)
                {
                    SelectVersion(target.Id);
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
            if (string.IsNullOrWhiteSpace(clientId))
            {
                MessageBox.Show(this,
                    "还没有填写微软登录的 ClientId。\n\n请到「设置」页填写 Azure 应用的「应用程序(客户端) ID」，保存后再试。\n\n如果只想玩单机，用「离线登录」即可。",
                    "缺少 ClientId", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _loginCts = new CancellationTokenSource();
            DeviceCodeInfo code;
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

        // ---------- 版本列表 ----------
        private void RefreshInstalled()
        {
            _installed = VersionService.ScanInstalled();
            var items = _installed.Select(v => VersionItem.FromVersion(v, true)).ToList();
            VersionList.ItemsSource = items;
            if (items.Count > 0)
            {
                var last = Config.Current.LastVersion;
                var target = items.FirstOrDefault(i => i.Id == last) ?? items[0];
                VersionList.SelectedItem = target;
            }
            Log.Info($"本地已安装 {_installed.Count} 个版本");
        }

        private void SelectVersion(string id)
        {
            var item = (VersionList.ItemsSource as List<VersionItem>)?.FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (item != null) VersionList.SelectedItem = item;
        }

        private async void Launch_Click(object sender, RoutedEventArgs e)
        {
            var item = VersionList.SelectedItem as VersionItem;
            await DoLaunchAsync(item?.Version);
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
                if (java == null)
                    throw new Exception($"这个版本需要 Java {version.JavaVersion} 或更高版本，但本机没有找到。\n请安装对应版本的 JDK，或在设置页指定 java.exe 的路径。");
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
        private void ApplyRemoteFilter()
        {
            var filterIndex = FilterType.SelectedIndex;
            var keyword = (FilterText.Text ?? "").Trim();
            var list = _remote.Where(e =>
            {
                if (filterIndex == 1 && !e.Type.Equals("release", StringComparison.OrdinalIgnoreCase)) return false;
                if (filterIndex == 2 && !e.Type.Equals("snapshot", StringComparison.OrdinalIgnoreCase)) return false;
                if (filterIndex == 3 && !(e.Type.StartsWith("old", StringComparison.OrdinalIgnoreCase))) return false;
                if (keyword.Length > 0 && e.Id.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) return false;
                return true;
            }).Select(VersionItem.FromRemote).ToList();

            RemoteList.ItemsSource = list;
            if (list.Count > 0 && RemoteList.SelectedItem == null) RemoteList.SelectedIndex = 0;
            else if (list.Count == 0)
            {
                RemoteTitle.Text = "没有匹配的版本";
                RemoteInfo.Text = "换个筛选条件或关键词再试试。";
                InstallButton.IsEnabled = false;
            }
        }

        private void FilterType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressFilter || !IsLoaded) return;
            ApplyRemoteFilter();
        }

        private void FilterText_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressFilter || !IsLoaded) return;
            ApplyRemoteFilter();
        }

        private async void RefreshManifest_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _remote = await VersionService.GetManifestAsync(true);
                ApplyRemoteFilter();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "加载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void RemoteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var item = RemoteList.SelectedItem as VersionItem;
            if (item == null) return;
            var entry = _remote.FirstOrDefault(v => v.Id == item.Id) ?? new VersionEntry { Id = item.Id, Type = item.Type };
            RemoteTitle.Text = entry.Id;
            var installed = _installed.Any(v => v.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
            RemoteInfo.Text = $"类型：{entry.Type}\n发布时间：{entry.ReleaseTime:yyyy-MM-dd HH:mm}\n\n" +
                              (installed ? "本版本已安装，可直接在「启动」页运行。" : "点击下方「安装」下载这个版本。");
            InstallButton.IsEnabled = !installed;
            InstallButton.Content = installed ? "已安装" : "安装";
            await ReloadLoaderVersionsAsync();
        }

        private async void Install_Click(object sender, RoutedEventArgs e)
        {
            var item = RemoteList.SelectedItem as VersionItem;
            if (item == null) return;
            InstallButton.IsEnabled = false;
            BeginProgress();
            try
            {
                Log.Info("开始安装：" + item.Id);
                await Installer.InstallAsync(item.Id, CreateProgress());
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
                EndProgress();
            }
        }

        // ---------- 加载器 ----------
        private string SelectedLoaderType()
        {
            switch (LoaderType.SelectedIndex)
            {
                case 1: return LoaderInstaller.Forge;
                case 2: return LoaderInstaller.OptiFine;
                default: return LoaderInstaller.Fabric;
            }
        }

        private async void LoaderType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            await ReloadLoaderVersionsAsync();
        }

        private async Task ReloadLoaderVersionsAsync()
        {
            LoaderVersion.ItemsSource = null;
            LoaderInstallBtn.IsEnabled = false;
            var item = RemoteList.SelectedItem as VersionItem;
            if (item == null) return;
            try
            {
                var type = SelectedLoaderType();
                if (type == LoaderInstaller.OptiFine)
                {
                    LoaderVersion.ItemsSource = new[] { "（选择本地 jar）" };
                    LoaderVersion.SelectedIndex = 0;
                    LoaderInstallBtn.IsEnabled = true;
                    return;
                }
                var list = type == LoaderInstaller.Fabric
                    ? await LoaderInstaller.GetFabricLoadersAsync(item.Id)
                    : await LoaderInstaller.GetForgeVersionsAsync(item.Id);
                LoaderVersion.ItemsSource = list;
                if (list.Count > 0) LoaderVersion.SelectedIndex = 0;
                LoaderInstallBtn.IsEnabled = list.Count > 0;
                if (list.Count == 0) Log.Warn($"{item.Id} 没有找到可用的 {type} 版本");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "加载加载器版本失败");
            }
        }

        private async void InstallLoader_Click(object sender, RoutedEventArgs e)
        {
            var item = RemoteList.SelectedItem as VersionItem;
            if (item == null) return;
            if (!_installed.Any(v => v.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(this, $"请先在「安装」里装好 {item.Id} 的原版，再装模组加载器。", "YCL");
                return;
            }

            var type = SelectedLoaderType();
            string installerJar = null;
            if (type == LoaderInstaller.OptiFine)
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "OptiFine 安装包|*.jar", Title = "选择 OptiFine 安装包" };
                if (dlg.ShowDialog(this) != true) return;
                installerJar = dlg.FileName;
            }

            LoaderInstallBtn.IsEnabled = false;
            BeginProgress();
            try
            {
                var java = await Task.Run(() => JavaFinder.Best(8));
                var loaderVersion = LoaderVersion.SelectedItem as string;
                string id;
                if (type == LoaderInstaller.Fabric)
                    id = await LoaderInstaller.InstallFabricAsync(item.Id, loaderVersion, CreateProgress());
                else if (type == LoaderInstaller.Forge)
                    id = await LoaderInstaller.InstallForgeAsync(item.Id, loaderVersion, java, CreateProgress());
                else
                    id = await LoaderInstaller.InstallOptiFineAsync(installerJar, java, CreateProgress());

                DownloadLog.AppendText("安装完成：" + id + "\r\n");
                RefreshInstalled();
                SelectVersion(id);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "安装加载器失败");
                DownloadLog.AppendText("失败：" + ex.Message + "\r\n");
                MessageBox.Show(this, ex.Message, "安装加载器失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                LoaderInstallBtn.IsEnabled = true;
                EndProgress();
            }
        }

        // ---------- 进度 ----------
        private void BeginProgress()
        {
            InstallProgress.Visibility = Visibility.Visible;
            InstallProgress.Value = 0;
            ProgressText.Visibility = Visibility.Visible;
            ProgressText.Text = "0%";
            DownloadLog.Clear();
        }

        private void EndProgress()
        {
            InstallProgress.Visibility = Visibility.Collapsed;
            ProgressText.Visibility = Visibility.Collapsed;
        }

        private IProgress<InstallProgress> CreateProgress()
        {
            return new Progress<InstallProgress>(p =>
            {
                InstallProgress.Value = p.Percent;
                ProgressText.Text = p.Percent.ToString("P0");
                DownloadLog.AppendText(string.IsNullOrEmpty(p.Detail)
                    ? $"{p.Stage} {p.Percent:P0}\r\n"
                    : $"{p.Stage}：{p.Detail}（{p.Percent:P0}）\r\n");
                DownloadLog.ScrollToEnd();
            });
        }

        // ---------- 社区资源 ----------
        private void CategoryType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            var vanilla = CategoryType.SelectedIndex <= 0;
            VersionPanel.Visibility = vanilla ? Visibility.Visible : Visibility.Collapsed;
            SearchPanel.Visibility = vanilla ? Visibility.Collapsed : Visibility.Visible;
            VersionDetail.Visibility = vanilla ? Visibility.Visible : Visibility.Collapsed;
            ResourceDetail.Visibility = vanilla ? Visibility.Collapsed : Visibility.Visible;
            if (!vanilla)
            {
                SearchBox.Focus();
                ProjectList.ItemsSource = _projects.Count > 0 ? _projects : null;
            }
        }

        private void SearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) Search_Click(sender, null);
        }

        private async void Search_Click(object sender, RoutedEventArgs e)
        {
            var index = CategoryType.SelectedIndex;
            if (index <= 0) return;
            var type = ResourceTypes[index];
            try
            {
                ResHint.Text = "";
                ProjectList.ItemsSource = null;
                _projects = await Modrinth.SearchAsync(type, SearchBox.Text.Trim());
                ProjectList.ItemsSource = _projects;
                if (_projects.Count == 0) ResHint.Text = "没有找到结果，换个关键词试试。";
                else ProjectList.SelectedIndex = 0;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "搜索失败");
                MessageBox.Show(this, ex.Message, "搜索失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void ProjectList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var project = ProjectList.SelectedItem as ResourceProject;
            if (project == null) return;
            _currentProject = project;
            ResTitle.Text = project.Title + (string.IsNullOrEmpty(project.Author) ? "" : "  ·  " + project.Author);
            ResMeta.Text = $"{project.Downloads:N0} 次下载";
            ResDesc.Text = project.Description;
            ResVersion.ItemsSource = null;
            ResInstallBtn.IsEnabled = false;
            ResHint.Text = "正在读取版本列表…";
            try
            {
                _projectVersions = await Modrinth.GetVersionsAsync(project.Id);
                ResVersion.ItemsSource = _projectVersions;
                if (_projectVersions.Count > 0) ResVersion.SelectedIndex = 0;
                ResInstallBtn.IsEnabled = _projectVersions.Count > 0;
                ResInstallBtn.Content = project.ProjectType == "modpack" ? "安装整合包" : "下载";
                ResHint.Text = _projectVersions.Count == 0 ? "这个项目没有可下载的文件。" : "";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "读取资源版本失败");
                ResHint.Text = "读取失败：" + ex.Message;
            }
        }

        private async void ResInstall_Click(object sender, RoutedEventArgs e)
        {
            if (_currentProject == null) return;
            var version = ResVersion.SelectedItem as ResourceVersion;
            if (version == null) return;

            ResInstallBtn.IsEnabled = false;
            BeginProgress();
            try
            {
                if (_currentProject.ProjectType == "modpack")
                {
                    var id = await ResourceInstaller.InstallModpackAsync(_currentProject, version, CreateProgress());
                    DownloadLog.AppendText("整合包安装完成：" + id + "\r\n");
                    RefreshInstalled();
                    SelectVersion(id);
                    ResHint.Text = "已安装为版本：" + id;
                }
                else
                {
                    var path = await ResourceInstaller.DownloadAsync(_currentProject, version, CreateProgress());
                    ResHint.Text = "已保存到 " + path;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "下载资源失败");
                DownloadLog.AppendText("失败：" + ex.Message + "\r\n");
                MessageBox.Show(this, ex.Message, "下载失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                ResInstallBtn.IsEnabled = true;
                EndProgress();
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
            SetSource.ItemsSource = SourceNames;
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
                s.DownloadSource = SetSource.SelectedIndex == 1 ? "official" : "bmclapi";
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
