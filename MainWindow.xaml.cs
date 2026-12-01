using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using YCL.Core;
using YCL.Minecraft;
using YCL.UI;

namespace YCL
{
    public partial class MainWindow : Window
    {
        private Account _account;
        private McVersion _currentVersion;
        private string _loginTab = "offline";
        private List<McVersion> _installed = new List<McVersion>();
        private List<VersionEntry> _remote = new List<VersionEntry>();
        private CancellationTokenSource _loginCts;
        private bool _suppressFilter;
        private bool _suppressSort;
        private const int PageSize = 20;
        private int _offset;
        private bool _hasMore;
        private CancellationTokenSource _searchCts;
        private CancellationTokenSource _iconCts;

        private static readonly string[] LoaderNames = { "Fabric", "Forge", "OptiFine" };
        private static readonly string[] FilterNames = { "全部", "正式版", "快照", "旧版本" };
        private static readonly string[] SourceNames = { "BMCLAPI 镜像（推荐）", "Mojang 官方源" };
        private static readonly string[] SortNames = { "相关度", "下载量", "最近更新" };
        private static readonly string[] SortIndexes = { "relevance", "downloads", "newest" };

        private readonly List<CategoryItem> _categories = new List<CategoryItem>
        {
            new CategoryItem { Key = "vanilla", Title = "原版游戏", IconData = "M12,2 L22,7 L22,17 L12,22 L2,17 L2,7 Z M12,2 L12,12 M12,12 L22,7 M12,12 L2,7" },
            new CategoryItem { Key = "mod", Title = "Mod", IconData = "M4,7 H14 V17 H4 Z M10,3 H20 V13" },
            new CategoryItem { Key = "modpack", Title = "整合包", IconData = "M3,8 L12,3 L21,8 V16 L12,21 L3,16 Z M3,8 L12,13 L21,8 M12,13 V21" },
            new CategoryItem { Key = "resourcepack", Title = "资源包", IconData = "M3,5 H21 V19 H3 Z M3,15 L8,10 L13,15 M13,12 L16,9 L21,14" },
            new CategoryItem { Key = "shader", Title = "光影包", IconData = "M12,8 A4,4 0 1 0 12,16 A4,4 0 1 0 12,8 Z M12,2 V4 M12,20 V22 M2,12 H4 M20,12 H22 M5,5 L6.5,6.5 M17.5,17.5 L19,19 M5,19 L6.5,17.5 M17.5,6.5 L19,5" }
        };

        private List<ResourceProject> _projects = new List<ResourceProject>();
        private List<LocalMod> _localMods = new List<LocalMod>();
        private ResourceProject _currentProject;
        private List<ResourceVersion> _projectVersions = new List<ResourceVersion>();

        public MainWindow()
        {
            InitializeComponent();
            Log.Written += OnLogWritten;
            Loaded += async (s, e) => await InitAsync();
            Closing += (s, e) => { _loginCts?.Cancel(); };
            Launcher.GameExited += OnGameExited;
        }

        private async Task InitAsync()
        {
            LoadSettingsToUi();
            await Task.Run(() => JavaFinder.Scan(false));
            LoadJavaList(false);
            LoaderType.ItemsSource = LoaderNames;
            LoaderType.SelectedIndex = 0;
            FilterType.ItemsSource = FilterNames;
            _suppressFilter = true;
            FilterType.SelectedIndex = 0;
            _suppressFilter = false;
            SortType.ItemsSource = SortNames;
            SortType.SelectedIndex = 0;
            CategoryList.ItemsSource = _categories;
            CategoryList.SelectedIndex = 0;

            RestoreAccount();
            await RefreshInstalledAsync();
            PreloadPopular();
            try
            {
                _remote = await VersionService.GetManifestAsync();
                ApplyRemoteFilter();
                PopulateFilters();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "加载版本清单失败");
            }

            if (!string.IsNullOrEmpty(App.AutoPage))
            {
                if (App.AutoPage == "download") ShowPage(PageDownload);
                else if (App.AutoPage == "settings") ShowPage(PageSettings);
                else if (App.AutoPage == "mods" || App.AutoPage == "vsetup") { ShowPage(PageVersionSetup); LoadVersionSetup(); }
                else if (App.AutoPage == "vselect") ShowPage(PageVersionSelect);
                else if (App.AutoPage == "tasks") NavTasks_Click(null, null);
                else if (App.AutoPage == "saves") NavSaves_Click(null, null);
            }

            if (!string.IsNullOrEmpty(App.AutoCategory))
            {
                var cat0 = _categories.FirstOrDefault(c => c.Key == App.AutoCategory);
                if (cat0 != null)
                {
                    ShowPage(PageDownload);
                    CategoryList.SelectedItem = cat0;
                    await Task.Delay(800);
                }
            }

            if (!string.IsNullOrEmpty(App.AutoSearchType))
            {
                var cat = _categories.FirstOrDefault(c => c.Key == App.AutoSearchType);
                if (cat != null)
                {
                    ShowPage(PageDownload);
                    CategoryList.SelectedItem = cat;
                    SearchBox.Text = App.AutoSearchQuery ?? "";
                    await Task.Delay(500);
                    Search_Click(null, null);
                }
            }

            if (!string.IsNullOrEmpty(App.AutoExportVersion))
            {
                var exportVersion = _installed.FirstOrDefault(v => v.Id.Equals(App.AutoExportVersion, StringComparison.OrdinalIgnoreCase));
                if (exportVersion == null) Log.Warn("找不到要导出的版本：" + App.AutoExportVersion);
                else
                {
                    try
                    {
                        var task = TaskCenter.Begin("导出整合包 " + exportVersion.Id);
                        var path = await ModpackExporter.ExportAsync(exportVersion, App.AutoExportPath, exportVersion.Id, "1.0.0",
                            new Progress<InstallProgress>(p => TaskCenter.Report(task, p.Percent, "进行中", p.Stage)));
                        TaskCenter.Complete(task, path);
                        Log.Info("整合包导出完成：" + path);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "导出整合包失败");
                    }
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

        private void OnGameExited(McVersion version, int exitCode)
        {
            if (exitCode == 0) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    var report = CrashAnalyzer.Analyze(version);
                    Log.Warn("崩溃分析：" + report.Summary);
                    var text = report.Summary +
                               (string.IsNullOrEmpty(report.ReportPath) ? "" : "\n\n报告已保存到：\n" + report.ReportPath) +
                               "\n\n点「取消」打开报告目录。";
                    var result = MessageBox.Show(this, text, "游戏异常退出（退出码 " + exitCode + "）",
                        MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                    if (result == MessageBoxResult.Cancel)
                        Process.Start("explorer.exe", "\"" + Paths.Data + "crash\\\"");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "崩溃分析失败");
                }
            }));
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
            PageVersionSelect.Visibility = page == PageVersionSelect ? Visibility.Visible : Visibility.Collapsed;
            PageVersionSetup.Visibility = page == PageVersionSetup ? Visibility.Visible : Visibility.Collapsed;
            PageTasks.Visibility = page == PageTasks ? Visibility.Visible : Visibility.Collapsed;
            PageSaves.Visibility = page == PageSaves ? Visibility.Visible : Visibility.Collapsed;
        }

        private void NavLaunch_Click(object sender, RoutedEventArgs e) => ShowPage(PageLaunch);
        private void NavDownload_Click(object sender, RoutedEventArgs e) => ShowPage(PageDownload);
        private void NavSettings_Click(object sender, RoutedEventArgs e) => ShowPage(PageSettings);

        private void NavSaves_Click(object sender, RoutedEventArgs e)
        {
            ShowPage(PageSaves);
            SavesVersionList.ItemsSource = VersionSelectList.ItemsSource;
            var current = (VersionSelectList.ItemsSource as System.Collections.Generic.List<VersionItem>)?
                .FirstOrDefault(i => _currentVersion != null && i.Id == _currentVersion.Id);
            if (current != null) SavesVersionList.SelectedItem = current;
            else if (SavesVersionList.SelectedItem == null) SavesVersionList.SelectedIndex = 0;
            else LoadSaves();
        }

        private void SavesVersionList_SelectionChanged(object sender, SelectionChangedEventArgs e) => LoadSaves();

        private void LoadSaves()
        {
            try
            {
                var item = SavesVersionList.SelectedItem as VersionItem;
                if (item?.Version == null)
                {
                    SavesStatus.Text = "先选择一个版本";
                    SavesList.ItemsSource = null;
                    return;
                }
                var folder = SavesService.SavesFolder(item.Version);
                SavesPathText.Text = "存档目录：" + folder;
                var saves = SavesService.List(item.Version);
                SavesList.ItemsSource = saves;
                SavesStatus.Text = saves.Count == 0 ? "还没有存档" : $"共 {saves.Count} 个存档";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "读取存档失败");
                SavesStatus.Text = "读取失败：" + ex.Message;
            }
        }

        private void SavesRefresh_Click(object sender, RoutedEventArgs e) => LoadSaves();

        private void SavesOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            var item = SavesVersionList.SelectedItem as VersionItem;
            if (item?.Version == null) return;
            try
            {
                var folder = SavesService.SavesFolder(item.Version);
                Directory.CreateDirectory(folder);
                Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch (Exception ex) { Log.Error(ex, "打开存档目录失败"); }
        }

        private void SavesBackup_Click(object sender, RoutedEventArgs e)
        {
            var selected = SavesList.SelectedItems.OfType<LocalSave>().ToList();
            if (selected.Count == 0)
            {
                SavesStatus.Text = "先选中要备份的存档";
                return;
            }
            var done = 0;
            foreach (var save in selected)
            {
                try { SavesService.Backup(save); done++; }
                catch (Exception ex) { Log.Error(ex, "备份存档失败：" + save.Name); }
            }
            SavesStatus.Text = $"已备份 {done}/{selected.Count} 个存档到 YCL\\backups";
        }

        private void SavesImport_Click(object sender, RoutedEventArgs e)
        {
            var item = SavesVersionList.SelectedItem as VersionItem;
            if (item?.Version == null) return;
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "存档压缩包|*.zip", Title = "导入存档" };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                var path = SavesService.Import(item.Version, dialog.FileName);
                LoadSaves();
                SavesStatus.Text = "已导入：" + System.IO.Path.GetFileName(path);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "导入存档失败");
                MessageBox.Show(this, ex.Message, "导入失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void SavesDelete_Click(object sender, RoutedEventArgs e)
        {
            var selected = SavesList.SelectedItems.OfType<LocalSave>().ToList();
            if (selected.Count == 0) return;
            if (MessageBox.Show(this, $"确定删除 {selected.Count} 个存档？此操作不可恢复。", "删除存档",
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            foreach (var save in selected)
            {
                try { SavesService.Delete(save); }
                catch (Exception ex) { Log.Error(ex, "删除存档失败：" + save.Name); }
            }
            LoadSaves();
            SavesStatus.Text = "已删除";
        }

        private void NavTasks_Click(object sender, RoutedEventArgs e)
        {
            ShowPage(PageTasks);
            TaskList.ItemsSource = TaskCenter.Tasks;
            RefreshTaskSummary();
        }

        private void TasksClear_Click(object sender, RoutedEventArgs e)
        {
            TaskCenter.ClearFinished();
            RefreshTaskSummary();
        }

        private void RefreshTaskSummary()
        {
            var total = TaskCenter.Tasks.Count;
            var running = TaskCenter.Tasks.Count(t => t.IsRunning);
            TasksSummary.Text = total == 0
                ? "暂无任务，安装版本或下载资源后会出现在这里。"
                : $"共 {total} 个任务，进行中 {running} 个";
        }

        private void VersionSelect_Click(object sender, RoutedEventArgs e) => ShowPage(PageVersionSelect);

        private void VersionSetup_Click(object sender, RoutedEventArgs e)
        {
            ShowPage(PageVersionSetup);
            LoadVersionSetup();
        }

        private void BackToLaunch_Click(object sender, RoutedEventArgs e) => ShowPage(PageLaunch);

        private void VersionSelectList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var item = VersionSelectList.SelectedItem as VersionItem;
            if (item == null) return;
            SetCurrentVersion(item.Version);
            ShowPage(PageLaunch);
        }

        /// <summary>切换当前版本并刷新各处显示。</summary>
        private void SetCurrentVersion(McVersion version)
        {
            _currentVersion = version;
            if (version == null)
            {
                CurrentVersionText.Text = "未选择版本";
                LaunchSubText.Text = "未选择版本";
                InfoId.Text = "-";
                InfoType.Text = "-";
                InfoLoader.Text = "-";
                InfoPath.Text = "-";
                InfoMods.Text = "";
                return;
            }
            CurrentVersionText.Text = version.Id;
            LaunchSubText.Text = version.Id;
            InfoId.Text = version.Id;
            InfoType.Text = version.Type;
            var loader = LoaderName(version.Id);
            InfoLoader.Text = loader ?? "原版";
            InfoPath.Text = version.Folder;
            var mods = ModService.List(version);
            InfoMods.Text = mods.Count == 0 ? "mods：空" : $"mods：{mods.Count} 个（启用 {mods.Count(m => m.Enabled)}）";
            Config.Current.LastVersion = version.Id;
            Config.Save();
            if (PageVersionSetup.Visibility == Visibility.Visible) LoadVersionSetup();
        }

        private static string LoaderName(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (id.IndexOf("optifabric", StringComparison.OrdinalIgnoreCase) >= 0) return "OptiFabric";
            if (id.IndexOf("fabric", StringComparison.OrdinalIgnoreCase) >= 0) return "Fabric";
            if (id.IndexOf("neoforge", StringComparison.OrdinalIgnoreCase) >= 0) return "NeoForge";
            if (id.IndexOf("forge", StringComparison.OrdinalIgnoreCase) >= 0) return "Forge";
            if (id.IndexOf("quilt", StringComparison.OrdinalIgnoreCase) >= 0) return "Quilt";
            if (id.IndexOf("optifine", StringComparison.OrdinalIgnoreCase) >= 0) return "OptiFine";
            return null;
        }

        private void OpenVersionFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_currentVersion == null) return;
            try { Process.Start("explorer.exe", "\"" + _currentVersion.Folder + "\""); }
            catch (Exception ex) { Log.Error(ex, "打开版本文件夹失败"); }
        }

        private void LoadVersionSetup()
        {
            SetupVersionText.Text = _currentVersion == null
                ? "未选择版本"
                : $"{_currentVersion.Id}（{_currentVersion.Type}）\n{(_currentVersion.InheritsFrom == null ? "" : "继承自 " + _currentVersion.InheritsFrom + "\n")}{_currentVersion.Folder}";
            SetupMemory.Text = _currentVersion != null && Config.Current.InstanceMemory.TryGetValue(_currentVersion.Id, out var mem)
                ? mem.ToString() : "";
            SetupJava.Text = _currentVersion != null && Config.Current.InstanceJava.TryGetValue(_currentVersion.Id, out var java)
                ? java : "";
            SetupJvm.Text = _currentVersion != null && Config.Current.InstanceJvmArgs.TryGetValue(_currentVersion.Id, out var jvm)
                ? jvm : "";
            SetupServer.Text = _currentVersion != null && Config.Current.InstanceServer.TryGetValue(_currentVersion.Id, out var server)
                ? server : "";
            SetupHint.Text = "";
            LoadMods();
        }

        private async void ExportModpack_Click(object sender, RoutedEventArgs e)
        {
            if (_currentVersion == null)
            {
                SetupHint.Text = "先选择一个版本";
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "Modrinth 整合包|*.mrpack",
                FileName = _currentVersion.Id + ".mrpack",
                Title = "导出整合包"
            };
            if (dialog.ShowDialog(this) != true) return;

            SetupHint.Text = "正在导出…";
            var task = TaskCenter.Begin("导出整合包 " + _currentVersion.Id);
            try
            {
                var progress = new Progress<InstallProgress>(p =>
                {
                    SetupHint.Text = p.Stage;
                    TaskCenter.Report(task, p.Percent, "进行中", string.IsNullOrEmpty(p.Detail) ? p.Stage : p.Stage + " · " + p.Detail);
                });
                var path = await ModpackExporter.ExportAsync(_currentVersion, dialog.FileName, _currentVersion.Id, "1.0.0", progress);
                TaskCenter.Complete(task, path);
                SetupHint.Text = "已导出";
                Log.Info("整合包导出完成：" + path);
                try { Process.Start("explorer.exe", "/select,\"" + path + "\""); } catch { }
            }
            catch (Exception ex)
            {
                TaskCenter.Fail(task, ex.Message);
                SetupHint.Text = "导出失败";
                Log.Error(ex, "导出整合包失败");
                MessageBox.Show(this, ex.Message, "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        private void SaveVersionSetup_Click(object sender, RoutedEventArgs e)
        {
            if (_currentVersion == null) return;
            var id = _currentVersion.Id;
            if (int.TryParse(SetupMemory.Text.Trim(), out var mem) && mem > 0)
                Config.Current.InstanceMemory[id] = mem;
            else
                Config.Current.InstanceMemory.Remove(id);

            var java = SetupJava.Text.Trim();
            if (java.Length > 0) Config.Current.InstanceJava[id] = java;
            else Config.Current.InstanceJava.Remove(id);

            var jvm = SetupJvm.Text.Trim();
            if (jvm.Length > 0) Config.Current.InstanceJvmArgs[id] = jvm;
            else Config.Current.InstanceJvmArgs.Remove(id);

            var server = SetupServer.Text.Trim();
            if (server.Length > 0) Config.Current.InstanceServer[id] = server;
            else Config.Current.InstanceServer.Remove(id);

            Config.Save();
            SetupHint.Text = "已保存";
            Log.Info($"已保存版本设置：{id}");
        }

        private void LoadMods()
        {
            try
            {
                if (_currentVersion == null)
                {
                    ModStatus.Text = "先选择一个已安装的版本";
                    ModList.ItemsSource = null;
                    return;
                }
                var folder = ModService.ModsFolder(_currentVersion);
                ModsPathText.Text = "mods 目录：" + folder;
                var mods = ModService.List(_currentVersion);
                _localMods = mods;
                ModList.ItemsSource = mods;
                var enabled = mods.Count(m => m.Enabled);
                ModStatus.Text = $"{mods.Count} 个文件（启用 {enabled} / 禁用 {mods.Count - enabled}）";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "加载 Mod 列表失败");
                ModStatus.Text = "加载失败：" + ex.Message;
            }
        }

        private void ModEnable_Click(object sender, RoutedEventArgs e) => ToggleMods(true);
        private void ModDisable_Click(object sender, RoutedEventArgs e) => ToggleMods(false);

        private void ToggleMods(bool enabled)
        {
            var selected = ModList.SelectedItems.OfType<LocalMod>().ToList();
            if (selected.Count == 0) return;
            foreach (var mod in selected)
            {
                try { ModService.SetEnabled(mod, enabled); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
            }
            LoadMods();
        }

        private void ModDelete_Click(object sender, RoutedEventArgs e)
        {
            var selected = ModList.SelectedItems.OfType<LocalMod>().ToList();
            if (selected.Count == 0) return;
            if (MessageBox.Show(this, $"确定删除选中的 {selected.Count} 个文件？", "删除 Mod",
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            foreach (var mod in selected)
            {
                try { ModService.Delete(mod); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "删除失败", MessageBoxButton.OK, MessageBoxImage.Error); }
            }
            LoadMods();
        }

        private void ModOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_currentVersion == null) return;
            var folder = ModService.ModsFolder(_currentVersion);
            try
            {
                Directory.CreateDirectory(folder);
                Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch (Exception ex) { Log.Error(ex, "打开文件夹失败"); }
        }

        private void ModRefresh_Click(object sender, RoutedEventArgs e) => LoadMods();

        private void ModSelectAll_Click(object sender, RoutedEventArgs e) => ModList.SelectAll();

        private async void ModCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_currentVersion == null) return;
            if (_localMods.Count == 0)
            {
                ModStatus.Text = "mods 目录里没有 jar 文件";
                return;
            }
            ModStatus.Text = "正在检查更新…";
            try
            {
                var loader = LoaderName(_currentVersion.Id);
                var count = await ModService.CheckUpdatesAsync(_localMods, _currentVersion.Id, loader);
                ModStatus.Text = count == 0
                    ? $"{_localMods.Count} 个 Mod，全部已是最新"
                    : $"{_localMods.Count} 个 Mod，其中 {count} 个可更新（选中后点「更新所选」）";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "检查 Mod 更新失败");
                ModStatus.Text = "检查失败：" + ex.Message;
            }
        }

        private async void ModUpdate_Click(object sender, RoutedEventArgs e)
        {
            var selected = ModList.SelectedItems.OfType<LocalMod>().Where(m => m.Update != null).ToList();
            if (selected.Count == 0)
            {
                ModStatus.Text = "没有可更新的条目：先点「检查更新」，再选中要更新的 Mod";
                return;
            }

            var ok = 0;
            foreach (var mod in selected)
            {
                try
                {
                    var update = mod.Update;
                    if (string.IsNullOrEmpty(update?.DownloadUrl)) continue;
                    ModStatus.Text = $"正在更新 {mod.Name} → {update.VersionNumber}…";
                    var folder = Path.GetDirectoryName(mod.FullPath);
                    var target = Path.Combine(folder, Path.GetFileName(string.IsNullOrEmpty(update.FileName) ? mod.Name : update.FileName));
                    await Downloader.DownloadAsync(update.DownloadUrl, target, update.Sha1, update.Size);
                    ModService.Delete(mod);
                    ok++;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "更新 Mod 失败：" + mod.Name);
                }
            }
            LoadMods();
            ModStatus.Text = $"已更新 {ok}/{selected.Count} 个 Mod";
        }

        // ---------- 账号 ----------
        private void RestoreAccount()
        {
            _account = Config.Current.Accounts.LastOrDefault();
            _loginTab = _account != null && _account.IsMs ? "ms" : "offline";
            UpdateAccountUi();
            if (!string.IsNullOrEmpty(App.AutoLoginTab)) _loginTab = App.AutoLoginTab;
            UpdateTabs();
            OfflineName.Text = _account != null && !_account.IsMs ? _account.Name : "Steve";
        }

        private void TabMs_Click(object sender, RoutedEventArgs e)
        {
            _loginTab = "ms";
            UpdateTabs();
        }

        private void TabOffline_Click(object sender, RoutedEventArgs e)
        {
            _loginTab = "offline";
            UpdateTabs();
        }

        private void UpdateTabs()
        {
            var ms = _loginTab == "ms";
            MsPanel.Visibility = ms ? Visibility.Visible : Visibility.Collapsed;
            OfflinePanel.Visibility = ms ? Visibility.Collapsed : Visibility.Visible;
            StyleTab(TabMs, ms);
            StyleTab(TabOffline, !ms);
        }

        private static void StyleTab(Button button, bool active)
        {
            button.Background = active ? new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F)) : Brushes.Transparent;
            button.Foreground = active ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F));
        }

        private void UpdateAccountUi()
        {
            var isMs = _account != null && _account.IsMs;
            if (isMs)
            {
                AvatarName.Text = _account.Name;
                AvatarSub.Text = "微软账号 · " + _account.Uuid;
                MsAction.Content = "退出登录";
                LoadMsAvatar(_account.Uuid);
            }
            else
            {
                AvatarName.Text = string.IsNullOrWhiteSpace(OfflineName.Text) ? "Steve" : OfflineName.Text.Trim();
                AvatarSub.Text = "离线账号";
                MsAction.Content = "登录";
                AvatarImage.Source = SkinService.DefaultHead(_account?.Uuid ?? "", 108);
            }
        }

        private void LoadMsAvatar(string uuid)
        {
            if (string.IsNullOrEmpty(uuid))
            {
                AvatarImage.Source = null;
                return;
            }
            Task.Run(async () =>
            {
                var head = await SkinService.MicrosoftHeadAsync(uuid, 108);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (head != null) AvatarImage.Source = head;
                }));
            });
        }
        private void MsAction_Click(object sender, RoutedEventArgs e)
        {
            if (_account != null && _account.IsMs)
            {
                if (MessageBox.Show(this, "确定退出当前微软账号？", "退出登录", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                    return;
                Config.Current.Accounts.RemoveAll(a => a.IsMs);
                Config.Save();
                _account = null;
                UpdateAccountUi();
                return;
            }
            MsLogin_Click(sender, e);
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
                _loginTab = "ms";
                UpdateAccountUi();
                UpdateTabs();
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
        private async Task RefreshInstalledAsync()
        {
            _installed = await Task.Run(() => VersionService.ScanInstalled());
            var items = _installed.Select(v => VersionItem.FromVersion(v, true)).ToList();
            VersionSelectList.ItemsSource = items;
            if (items.Count > 0)
            {
                var last = Config.Current.LastVersion;
                var target = items.FirstOrDefault(i => i.Id == last) ?? items[0];
                VersionSelectList.SelectedItem = target;
                SetCurrentVersion(target.Version);
            }
            else
            {
                SetCurrentVersion(null);
            }
            Log.Info($"本地已安装 {_installed.Count} 个版本");
        }

        private void SelectVersion(string id)
        {
            var item = (VersionSelectList.ItemsSource as List<VersionItem>)?.FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (item != null)
            {
                VersionSelectList.SelectedItem = item;
                SetCurrentVersion(item.Version);
            }
        }

        private async void Launch_Click(object sender, RoutedEventArgs e)
        {
            await DoLaunchAsync(_currentVersion);
        }

        private async Task DoLaunchAsync(McVersion version)
        {
            try
            {
                if (version == null)
                {
                    MessageBox.Show(this, "还没有选择版本。\n点「版本选择」挑一个，或去「下载」页安装一个。", "YCL");
                    return;
                }

                if (_account == null)
                {
                    _account = Auth.CreateOffline(string.IsNullOrWhiteSpace(OfflineName.Text) ? "Steve" : OfflineName.Text.Trim());
                    UpdateAccountUi();
                }

                LaunchButton.IsEnabled = false;
                LaunchMainText.Text = "正在启动…";
                Config.Current.LastVersion = version.Id;
                Config.Save();

                var java = await Task.Run(() =>
                {
                    if (Config.Current.InstanceJava.TryGetValue(version.Id, out var customJava) && File.Exists(customJava))
                    {
                        var probe = JavaFinder.Probe(customJava);
                        if (probe != null) return probe;
                    }
                    return JavaFinder.Best(version.JavaVersion > 0 ? version.JavaVersion : 8);
                });

                if (java == null)
                {
                    // 缺 Java 时自动下载 Mojang 运行时（文档 §7.3）
                    var required = version.JavaVersion > 0 ? version.JavaVersion : 8;
                    Log.Warn($"没有找到 Java {required}+，尝试自动下载运行时");
                    var javaPath = await JavaRuntime.EnsureAsync(required, new Progress<InstallProgress>(p =>
                    {
                        LaunchSubText.Text = $"{p.Stage} {p.Percent:P0}";
                    }));
                    if (!string.IsNullOrEmpty(javaPath)) java = JavaFinder.Probe(javaPath);
                }

                if (java == null)
                    throw new Exception($"这个版本需要 Java {version.JavaVersion} 或更高版本，自动下载也没有成功。\n请安装对应版本的 JDK，或在设置页指定 java.exe 的路径。");
                Log.Info("使用 Java：" + java);

                Launcher.Launch(version, _account, java);
                LaunchMainText.Text = "已启动";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "启动失败");
                MessageBox.Show(this, ex.Message, "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
                LaunchMainText.Text = "启动游戏";
            }
            finally
            {
                LaunchButton.IsEnabled = true;
                if (LaunchMainText.Text == "已启动")
                {
                    await Task.Delay(2000);
                    LaunchMainText.Text = "启动游戏";
                }
            }
        }

        // ---------- 下载：分类 ----------
        private async void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            var item = CategoryList.SelectedItem as CategoryItem;
            if (item == null) return;
            var vanilla = item.Key == "vanilla";
            VanillaPane.Visibility = vanilla ? Visibility.Visible : Visibility.Collapsed;
            ResourcePane.Visibility = vanilla ? Visibility.Collapsed : Visibility.Visible;
            if (!vanilla)
            {
                ResourceListPane.Visibility = Visibility.Visible;
                ResourceDetailPane.Visibility = Visibility.Collapsed;
                ProjectList.ItemsSource = null;
                SearchBox.Text = "";
                await LoadPopularAsync();
            }
        }

        private string CategoryTitle(string key)
        {
            var c = _categories.FirstOrDefault(x => x.Key == key);
            return c?.Title ?? key;
        }

        private string CurrentCategoryKey()
        {
            var item = CategoryList.SelectedItem as CategoryItem;
            return item?.Key ?? "vanilla";
        }

        // ---------- 下载：原版 ----------
        private void ApplyRemoteFilter()
        {
            var filterIndex = FilterType.SelectedIndex;
            var keyword = (FilterText.Text ?? "").Trim();
            var list = _remote.Where(e =>
            {
                if (filterIndex == 1 && !e.Type.Equals("release", StringComparison.OrdinalIgnoreCase)) return false;
                if (filterIndex == 2 && !e.Type.Equals("snapshot", StringComparison.OrdinalIgnoreCase)) return false;
                if (filterIndex == 3 && !e.Type.StartsWith("old", StringComparison.OrdinalIgnoreCase)) return false;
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
                PopulateFilters();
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
            BeginProgress(InstallProgress, InstallProgressText, DownloadLog);
            var installTask = TaskCenter.Begin("安装 " + item.Id);
            try
            {
                Log.Info("开始安装：" + item.Id);
                await Installer.InstallAsync(item.Id, CreateProgress(InstallProgress, InstallProgressText, DownloadLog, installTask));
                TaskCenter.Complete(installTask);
                DownloadLog.AppendText("安装完成。\r\n");
                await RefreshInstalledAsync();
                InstallButton.Content = "已安装";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "安装失败");
                TaskCenter.Fail(installTask, ex.Message);
                DownloadLog.AppendText("安装失败：" + ex.Message + "\r\n");
                MessageBox.Show(this, ex.Message, "安装失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                InstallButton.IsEnabled = true;
                EndProgress(InstallProgress, InstallProgressText);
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
            BeginProgress(InstallProgress, InstallProgressText, DownloadLog);
            var loaderTask = TaskCenter.Begin("安装 " + type + "（" + item.Id + "）");
            try
            {
                var java = await Task.Run(() => JavaFinder.Best(8));
                var loaderVersion = LoaderVersion.SelectedItem as string;
                string id;
                if (type == LoaderInstaller.Fabric)
                    id = await LoaderInstaller.InstallFabricAsync(item.Id, loaderVersion, CreateProgress(InstallProgress, InstallProgressText, DownloadLog));
                else if (type == LoaderInstaller.Forge)
                    id = await LoaderInstaller.InstallForgeAsync(item.Id, loaderVersion, java, CreateProgress(InstallProgress, InstallProgressText, DownloadLog));
                else
                    id = await LoaderInstaller.InstallOptiFineAsync(installerJar, java, CreateProgress(InstallProgress, InstallProgressText, DownloadLog));

                TaskCenter.Complete(loaderTask, id);
                DownloadLog.AppendText("安装完成：" + id + "\r\n");
                await RefreshInstalledAsync();
                SelectVersion(id);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "安装加载器失败");
                TaskCenter.Fail(loaderTask, ex.Message);
                DownloadLog.AppendText("失败：" + ex.Message + "\r\n");
                MessageBox.Show(this, ex.Message, "安装加载器失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                LoaderInstallBtn.IsEnabled = true;
                EndProgress(InstallProgress, InstallProgressText);
            }
        }

        /// <summary>进入分类时先展示下载量最高的内容（走统一的检索逻辑，支持筛选/翻页）。</summary>
        private async Task LoadPopularAsync()
        {
            var category = CurrentCategoryKey();
            if (category == "vanilla") return;
            if (SortType.SelectedIndex != 1)
            {
                _suppressSort = true;
                SortType.SelectedIndex = 1;
                _suppressSort = false;
            }
            CategoryFilter.Visibility = category == "mod" ? Visibility.Visible : Visibility.Collapsed;
            await RunSearchAsync(false);
        }
        private string SelectedGameVersion()
        {
            if (GameVersionFilter.SelectedIndex <= 0) return null;
            return GameVersionFilter.SelectedItem as string;
        }

        private string SelectedLoader()
        {
            if (LoaderFilter.SelectedIndex <= 0) return null;
            return LoaderFilter.SelectedItem as string;
        }

        private string SelectedCategoryFacet()
        {
            if (CategoryFilter.SelectedIndex <= 0) return null;
            return CategoryFilter.SelectedItem as string;
        }

        private void PopulateFilters()
        {
            var versions = new List<string> { "全部版本" };
            versions.AddRange(_remote.Where(v => v.Type == "release").Take(80).Select(v => v.Id));
            GameVersionFilter.ItemsSource = versions;
            GameVersionFilter.SelectedIndex = 0;
            LoaderFilter.ItemsSource = new[] { "全部加载器", "fabric", "forge", "neoforge", "quilt" };
            LoaderFilter.SelectedIndex = 0;
            CategoryFilter.ItemsSource = new[] { "全部分类", "optimization", "technology", "magic", "adventure", "decoration", "utility", "worldgen", "storage", "library" };
            CategoryFilter.SelectedIndex = 0;
        }

        private async void FilterChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            var category = CurrentCategoryKey();
            if (category == "vanilla") return;
            CategoryFilter.Visibility = category == "mod" ? Visibility.Visible : Visibility.Collapsed;
            await RunSearchAsync(false);
        }

        private async void SortType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSort || !IsLoaded) return;
            if (CurrentCategoryKey() == "vanilla") return;
            await RunSearchAsync(false);
        }

        private void SearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) Search_Click(sender, null);
        }

        private async void Search_Click(object sender, RoutedEventArgs e)
        {
            if (CurrentCategoryKey() == "vanilla") return;
            await RunSearchAsync(false);
        }

        private async void LoadMore_Click(object sender, RoutedEventArgs e)
        {
            await RunSearchAsync(true);
        }

        /// <summary>统一的资源检索：普通搜索、热门、筛选、翻页都走这里。</summary>
        private async Task RunSearchAsync(bool append)
        {
            var category = CurrentCategoryKey();
            if (category == "vanilla") return;

            var query = SearchBox.Text.Trim();
            var sort = query.Length == 0 ? "downloads" : SortIndexes[Math.Max(0, SortType.SelectedIndex)];
            var gameVersion = SelectedGameVersion();
            var loader = SelectedLoader();
            var facetCategory = SelectedCategoryFacet() == null ? null : SelectedCategoryFacet();

            try
            {
                if (!append)
                {
                    _offset = 0;
                    SearchStatus.Text = "加载中…";
                    ResourceListPane.Visibility = Visibility.Visible;
                    ResourceDetailPane.Visibility = Visibility.Collapsed;
                }
                else
                {
                    LoadMoreBtn.IsEnabled = false;
                    LoadMoreBtn.Content = "加载中…";
                }

                _searchCts?.Cancel();
                _searchCts = new CancellationTokenSource();
                var list = await Modrinth.SearchAsync(category, query, PageSize, sort, gameVersion, loader,
                    facetCategory, _offset, _searchCts.Token);

                if (append)
                {
                    _projects.AddRange(list);
                    ProjectList.ItemsSource = null;
                    ProjectList.ItemsSource = _projects;
                }
                else
                {
                    _projects = list;
                    ProjectList.ItemsSource = _projects;
                    PrefetchIcons(list);
                }

                _offset += list.Count;
                _hasMore = list.Count == PageSize;
                LoadMoreBtn.Visibility = _hasMore ? Visibility.Visible : Visibility.Collapsed;

                var desc = query.Length == 0 ? $"热门 {CategoryTitle(category)}" : $"「{query}」";
                var filters = new List<string>();
                if (gameVersion != null) filters.Add(gameVersion);
                if (loader != null) filters.Add(loader);
                SearchStatus.Text = $"{desc} · 共 {_projects.Count} 个" +
                                    (filters.Count > 0 ? " · " + string.Join(" / ", filters) : "");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error(ex, "搜索失败");
                SearchStatus.Text = "搜索失败：" + ex.Message;
            }
            finally
            {
                LoadMoreBtn.IsEnabled = true;
                LoadMoreBtn.Content = "加载更多";
            }
        }

        private async void ProjectList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var project = ProjectList.SelectedItem as ResourceProject;
            if (project == null) return;
            _currentProject = project;
            ResTitle.Text = project.Title;
            ResMeta.Text = $"{project.Downloads:N0} 次下载  ·  {project.Author}";
            ResDesc.Text = project.Description;
            ResHint.Text = "读取版本列表…";
            ResVersion.ItemsSource = null;
            ResInstallBtn.IsEnabled = false;

            ResourceListPane.Visibility = Visibility.Collapsed;
            ResourceDetailPane.Visibility = Visibility.Visible;

            try
            {
                var gameVersion = SelectedGameVersion();
                _projectVersions = await Modrinth.GetVersionsAsync(project.Id, gameVersion);
                var fallback = false;
                if (_projectVersions.Count == 0 && gameVersion != null)
                {
                    _projectVersions = await Modrinth.GetVersionsAsync(project.Id);
                    fallback = true;
                }
                ResVersion.ItemsSource = _projectVersions;
                var preferred = _projectVersions.FirstOrDefault(v => string.Equals(v.VersionType, "release", StringComparison.OrdinalIgnoreCase))
                                ?? _projectVersions.FirstOrDefault();
                if (preferred != null) ResVersion.SelectedItem = preferred;
                ResInstallBtn.IsEnabled = _projectVersions.Count > 0;
                ResInstallBtn.Content = project.ProjectType == "modpack" ? "安装整合包" : "下载";
                ResHint.Text = _projectVersions.Count == 0
                    ? "没有可下载的文件"
                    : fallback ? $"该资源没有适配 {gameVersion} 的版本，已显示全部" : "";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "读取资源版本失败");
                ResHint.Text = "读取失败：" + ex.Message;
            }
        }

        private void ResBack_Click(object sender, RoutedEventArgs e)
        {
            ResourceDetailPane.Visibility = Visibility.Collapsed;
            ResourceListPane.Visibility = Visibility.Visible;
            ProjectList.Focus();
        }

        private async void ResInstall_Click(object sender, RoutedEventArgs e)
        {
            if (_currentProject == null) return;
            var version = ResVersion.SelectedItem as ResourceVersion;
            if (version == null) return;

            ResInstallBtn.IsEnabled = false;
            BeginProgress(ResProgress, ResProgressText, ResLog);
            var resourceTask = TaskCenter.Begin("下载 " + _currentProject.Title);
            try
            {
                if (_currentProject.ProjectType == "modpack")
                {
                    var id = await ResourceInstaller.InstallModpackAsync(_currentProject, version, CreateProgress(ResProgress, ResProgressText, ResLog));
                    ResLog.AppendText("整合包安装完成：" + id + "\r\n");
                    await RefreshInstalledAsync();
                    SelectVersion(id);
                    ResHint.Text = "已安装为版本：" + id;
                }
                else
                {
                    var files = await ResourceInstaller.DownloadWithDependenciesAsync(_currentProject, version, CreateProgress(ResProgress, ResProgressText, ResLog, resourceTask));
                    ResHint.Text = files.Count > 1 ? $"已下载 {files.Count} 个文件（含依赖）" : "已下载到 " + files[0];
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "下载资源失败");
                TaskCenter.Fail(resourceTask, ex.Message);
                ResLog.AppendText("失败：" + ex.Message + "\r\n");
                MessageBox.Show(this, ex.Message, "下载失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                ResInstallBtn.IsEnabled = true;
                EndProgress(ResProgress, ResProgressText);
            }
        }
        /// <summary>把远程图标下载到本地缓存，之后绑定直接读文件，不再逐张联网。</summary>
        private void PrefetchIcons(IEnumerable<ResourceProject> projects)
        {
            _iconCts?.Cancel();
            _iconCts = new CancellationTokenSource();
            var token = _iconCts.Token;
            var list = projects.ToList();
            Task.Run(() =>
            {
                foreach (var p in list)
                {
                    if (token.IsCancellationRequested) return;
                    if (string.IsNullOrEmpty(p.IconUrl) || p.IconUrl.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                        || p.IconUrl.IndexOf("\\\\", StringComparison.Ordinal) >= 0) continue;
                    var local = Cache.GetImageFile(p.IconUrl);
                    if (string.IsNullOrEmpty(local)) continue;
                    Dispatcher.BeginInvoke(new Action(() => { try { p.IconUrl = local; } catch { } }));
                }
            }, token);
        }

        /// <summary>后台预热四个资源分类的热门列表，切分类时直接命中缓存。</summary>
        private void PreloadPopular()
        {
            Task.Run(async () =>
            {
                foreach (var key in new[] { "mod", "modpack", "resourcepack", "shader" })
                {
                    try { await Modrinth.SearchAsync(key, "", 20, "downloads"); } catch { }
                    await Task.Delay(300);
                }
            });
        }

        // ---------- 进度 ----------
        private void BeginProgress(ProgressBar bar, TextBlock text, TextBox log)
        {
            bar.Visibility = Visibility.Visible;
            bar.Value = 0;
            text.Visibility = Visibility.Visible;
            text.Text = "0%";
            log.Visibility = Visibility.Visible;
            log.Clear();
        }

        private void EndProgress(ProgressBar bar, TextBlock text)
        {
            bar.Visibility = Visibility.Collapsed;
            text.Visibility = Visibility.Collapsed;
        }

        private IProgress<InstallProgress> CreateProgress(ProgressBar bar, TextBlock text, TextBox log, DownloadTask task = null)
        {
            return new Progress<InstallProgress>(p =>
            {
                if (task != null)
                    TaskCenter.Report(task, p.Percent, "进行中", string.IsNullOrEmpty(p.Detail) ? p.Stage : p.Stage + " · " + p.Detail);
                bar.Value = p.Percent;
                text.Text = p.Percent.ToString("P0");
                log.AppendText(string.IsNullOrEmpty(p.Detail)
                    ? $"{p.Stage} {p.Percent:P0}\r\n"
                    : $"{p.Stage}：{p.Detail}（{p.Percent:P0}）\r\n");
                log.ScrollToEnd();
            });
        }

        // ---------- 设置 ----------
        private void LoadSettingsToUi()
        {
            var s = Config.Current;
            SetMcDir.Text = s.McDir;
            SetJava.Text = s.JavaPath;
            SetMemorySlider.Maximum = MaxMemoryMb();
            SetMemorySlider.Value = Math.Max(SetMemorySlider.Minimum, Math.Min(SetMemorySlider.Maximum, s.MemoryMB));
            SetMsClient.Text = s.MsClientId;
            SetSource.ItemsSource = SourceNames;
            SetSource.SelectedIndex = string.Equals(s.DownloadSource, "official", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            SetBackground.Text = s.BackgroundPath ?? "";
            SetBgOpacity.Value = Math.Max(0, Math.Min(1, s.BackgroundOpacity));
            ApplyBackground();
            SetGc.ItemsSource = new[] { "默认（不指定）", "G1GC（推荐）", "ZGC" };
            SetGc.SelectedIndex = Math.Max(0, Math.Min(2, s.GcMode));
            SetIsolate.ItemsSource = new[] { "自动（有 mods 即隔离）", "关闭隔离", "强制隔离" };
            SetIsolate.SelectedIndex = Math.Max(0, Math.Min(2, s.IsolateMode));
            SetThreads.Text = Math.Max(1, s.DownloadThreads).ToString();
            SetJvm.Text = s.JvmArgs ?? "";
            SetWinW.Text = s.WindowWidth.ToString();
            SetWinH.Text = s.WindowHeight.ToString();
            SetFullscreen.IsChecked = s.Fullscreen;
        }

        private void ApplyBackground()
        {
            var path = Config.Current.BackgroundPath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                BackgroundImage.Source = null;
                BackgroundImage.Opacity = 0;
                return;
            }
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(path, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
                BackgroundImage.Source = image;
                BackgroundImage.Opacity = Math.Max(0, Math.Min(1, Config.Current.BackgroundOpacity));
            }
            catch (Exception ex)
            {
                Log.Warn("加载背景图失败：" + ex.Message);
            }
        }

        private void BackgroundBrowse_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.webp|所有文件|*.*", Title = "选择背景图片" };
            if (dialog.ShowDialog(this) != true) return;
            Config.Current.BackgroundPath = dialog.FileName;
            SetBackground.Text = dialog.FileName;
            Config.Save();
            ApplyBackground();
        }

        private void BackgroundClear_Click(object sender, RoutedEventArgs e)
        {
            Config.Current.BackgroundPath = "";
            SetBackground.Text = "";
            Config.Save();
            ApplyBackground();
        }

        private void SetBgOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (BackgroundImage == null) return;
            Config.Current.BackgroundOpacity = e.NewValue;
            ApplyBackground();
        }

        private void SetMemorySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (SetMemoryText != null) SetMemoryText.Text = ((int)e.NewValue) + " MB";
        }

        private static long _totalMemoryMb;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        private static long TotalMemoryMb()
        {
            if (_totalMemoryMb > 0) return _totalMemoryMb;
            try
            {
                var status = new MemoryStatusEx { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(MemoryStatusEx)) };
                if (GlobalMemoryStatusEx(ref status)) _totalMemoryMb = (long)(status.TotalPhys / 1024 / 1024);
            }
            catch { }
            if (_totalMemoryMb <= 0) _totalMemoryMb = 8192;
            return _totalMemoryMb;
        }

        /// <summary>内存上限：留 1GB 给系统，向下取整到 256MB。</summary>
        private static int MaxMemoryMb()
        {
            var max = (int)((TotalMemoryMb() - 1024) / 256 * 256);
            return Math.Max(1024, Math.Min(65536, max));
        }

        private void JavaRescan_Click(object sender, RoutedEventArgs e) => LoadJavaList(true);

        private void LoadJavaList(bool force)
        {
            try
            {
                var list = JavaFinder.Scan(force);
                SetJavaList.ItemsSource = list;
                var current = Config.Current.JavaPath;
                SetJavaList.SelectedItem = list.FirstOrDefault(j => string.Equals(j.Path, current, StringComparison.OrdinalIgnoreCase));
                if (SetJavaList.SelectedItem == null && list.Count > 0) SetJavaList.SelectedIndex = 0;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "扫描 Java 失败");
            }
        }

        private void JavaUse_Click(object sender, RoutedEventArgs e)
        {
            if (SetJavaList.SelectedItem is JavaInfo java)
            {
                Config.Current.JavaPath = java.Path;
                SetJava.Text = java.Path;
                Config.Save();
                Log.Info("已选择 Java：" + java.Path);
            }
        }

        private void JavaBrowse_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "java.exe|java.exe|所有文件|*.*", Title = "选择 java.exe" };
            if (dialog.ShowDialog(this) != true) return;
            var info = JavaFinder.Probe(dialog.FileName);
            if (info == null)
            {
                MessageBox.Show(this, "这个文件不是可用的 java.exe。", "YCL", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Config.Current.JavaPath = dialog.FileName;
            SetJava.Text = dialog.FileName;
            Config.Save();
            LoadJavaList(true);
        }

        private void JavaOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (SetJavaList.SelectedItem is JavaInfo java && File.Exists(java.Path))
                Process.Start("explorer.exe", "/select,\"" + java.Path + "\"");
        }
        private async void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var s = Config.Current;
                s.McDir = SetMcDir.Text.Trim();
                s.JavaPath = SetJava.Text.Trim();
                s.MemoryMB = Math.Max(512, (int)SetMemorySlider.Value);
                s.MsClientId = SetMsClient.Text.Trim();
                s.DownloadSource = SetSource.SelectedIndex == 1 ? "official" : "bmclapi";
                s.GcMode = Math.Max(0, SetGc.SelectedIndex);
                s.IsolateMode = Math.Max(0, SetIsolate.SelectedIndex);
                s.DownloadThreads = int.TryParse(SetThreads.Text.Trim(), out var threads) ? Math.Max(1, Math.Min(64, threads)) : 8;
                s.BackgroundPath = SetBackground.Text.Trim();
                s.BackgroundOpacity = SetBgOpacity.Value;
                ApplyBackground();
                s.JvmArgs = SetJvm.Text.Trim();
                s.WindowWidth = int.TryParse(SetWinW.Text.Trim(), out var w) ? Math.Max(320, w) : 854;
                s.WindowHeight = int.TryParse(SetWinH.Text.Trim(), out var h) ? Math.Max(240, h) : 480;
                s.Fullscreen = SetFullscreen.IsChecked == true;
                Config.Save();
                await Task.Run(() => JavaFinder.Scan(true));
                await RefreshInstalledAsync();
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
