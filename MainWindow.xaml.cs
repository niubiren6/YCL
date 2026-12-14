using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Newtonsoft.Json.Linq;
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
        private int _launching;
        private const int PageSize = 20;
        private const int PopularPageSize = 50;
        private bool _suppressRemoteNav;
        private int _offset;
        private bool _hasMore;
        private CancellationTokenSource _searchCts;
        private CancellationTokenSource _launchCts;

        private static readonly string[] LoaderNames = { "Fabric", "Quilt", "Forge", "NeoForge", "OptiFine" };
        private static readonly string[] FilterNames = { "正式版", "全部", "快照", "旧版本" };
        private static readonly string[] SourceNames = { "自动（测速优选）", "BMCLAPI 镜像", "Mojang 官方源" };
        private static readonly string[] SortNames = { "相关度", "下载量", "最近更新" };
        private static readonly string[] SortIndexes = { "relevance", "downloads", "newest" };

        private readonly List<CategoryItem> _categories = new List<CategoryItem>
        {
            new CategoryItem { Key = "vanilla", Title = "原版游戏", IconData = "M12,2 L22,7 L22,17 L12,22 L2,17 L2,7 Z M12,2 L12,12 M12,12 L22,7 M12,12 L2,7" },
            new CategoryItem { Key = "mod", Title = "Mod", IconData = "M4,7 H14 V17 H4 Z M10,3 H20 V13" },
            new CategoryItem { Key = "modpack", Title = "整合包", IconData = "M3,8 L12,3 L21,8 V16 L12,21 L3,16 Z M3,8 L12,13 L21,8 M12,13 V21" },
            new CategoryItem { Key = "datapack", Title = "数据包", IconData = "M4,4 H20 V20 H4 Z M4,9 H20 M4,15 H20 M9,4 V20 M15,4 V20" },
            new CategoryItem { Key = "resourcepack", Title = "资源包", IconData = "M3,5 H21 V19 H3 Z M3,15 L8,10 L13,15 M13,12 L16,9 L21,14" },
            new CategoryItem { Key = "shader", Title = "光影包", IconData = "M12,8 A4,4 0 1 0 12,16 A4,4 0 1 0 12,8 Z M12,2 V4 M12,20 V22 M2,12 H4 M20,12 H22 M5,5 L6.5,6.5 M17.5,17.5 L19,19 M5,19 L6.5,17.5 M17.5,6.5 L19,5" }
        };

        private List<ResourceProject> _projects = new List<ResourceProject>();
        private List<LocalMod> _localMods = new List<LocalMod>();
        private ResourceProject _currentProject;
        private List<ResourceVersion> _projectVersions = new List<ResourceVersion>();
        private bool _linkTabCreate = true;
        private CancellationTokenSource _linkRefreshCts;
        private List<EasyTierNode> _linkNodes = new List<EasyTierNode>();

        public MainWindow()
        {
            InitializeComponent();
            Notify.Attach(HintHost);
            UpdateSetupTabs();
            EasyTierService.DownloadProgress += OnLinkDownloadProgress;
            EasyTierService.DownloadBusyChanged += OnLinkDownloadBusy;
            LinkToolPath.Text = "联机模块目录：" + EasyTierService.ToolDirectory.TrimEnd('\\');
            RootContent.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(RootContent_ScrollChanged));
            Log.Written += OnLogWritten;
            CustomEvent.Host = new CustomEventHost(this);
            Loaded += async (s, e) =>
            {
                PlayEnterAnimation();
                await InitAsync();
            };
            Closing += (s, e) => { _loginCts?.Cancel(); };
            Launcher.GameExited += OnGameExited;

            // 整合包可选文件逐项询问；点「取消」等于跳过后续所有可选文件
            ResourceInstaller.AskOptionalFile = path =>
            {
                if (_skipOptionalFiles) return false;
                var answer = Dispatcher.Invoke(() => MsgBox.Show("可选文件",
                    "整合包包含可选文件：\n" + path + "\n\n要一并下载吗？\n（选「取消」将跳过后面所有可选文件）",
                    "下载", "跳过", "全部跳过", MsgBoxIcon.Question));
                if (answer == MsgBoxResult.Cancel) { _skipOptionalFiles = true; return false; }
                return answer == MsgBoxResult.Primary;
            };
        }

        private bool _skipOptionalFiles;
        private bool _loadingSettings;

        /// <summary>窗口入场（§1.7）：淡入 + 上移，带一点回弹。</summary>
        private void PlayEnterAnimation()
        {
            try
            {
                var transform = new TranslateTransform(0, 46);
                RootContent.RenderTransform = transform;
                Opacity = 0;
                Anim.Begin("window-in", 330, Anim.EaseOutBack, v =>
                {
                    Opacity = Math.Max(0, Math.Min(1, v));
                    transform.Y = 46 * (1 - v);
                }, () =>
                {
                    Opacity = 1;
                    transform.Y = 0;
                });
            }
            catch (Exception ex) { Log.Warn("窗口入场动画失败：" + ex.Message); Opacity = 1; }
        }

        private async Task InitAsync()
        {
            Theme.ApplyFromConfig();
            BuildThemeSwatches();
            LoadSettingsToUi();
            SetSettingTab(0);
            // Java 扫描要翻磁盘（实测 5~6 秒），放后台跑，先让窗口和版本列表出来
            _ = Task.Run(() =>
            {
                try
                {
                    JavaFinder.Scan(false);
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        LoadJavaList(false);
                        UpdateStartupSummary();
                    }));
                }
                catch (Exception ex) { Log.Error(ex, "扫描 Java 失败"); }
            });
            LoaderType.ItemsSource = LoaderNames;
            LoaderType.SelectedIndex = 0;
            FilterType.ItemsSource = FilterNames;
            _suppressFilter = true;
            FilterType.SelectedIndex = 0;
            _suppressFilter = false;
            SortType.ItemsSource = SortNames;
            SortType.SelectedIndex = 0;
            SourcePlatform.ItemsSource = new[] { "全部平台", "仅 Modrinth", "仅 CurseForge" };
            SourcePlatform.SelectedIndex = new[] { "all", "modrinth", "curseforge" }
                .ToList().IndexOf((Config.Current.ResourcePlatform ?? "all").ToLowerInvariant());
            if (SourcePlatform.SelectedIndex < 0) SourcePlatform.SelectedIndex = 0;
            CategoryList.ItemsSource = _categories;
            CategoryList.SelectedIndex = 0;

            RestoreAccount();
            await RefreshInstalledAsync();
            await InitCustomHomeAsync();
            PreloadPopular();
            ManifestLoading.PageLoaderInit("正在获取版本清单…");
            ManifestLoading.PageLoaderRestart();
            try
            {
                _remote = await VersionService.GetManifestAsync();
                ApplyRemoteFilter();
                PopulateFilters();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "加载版本清单失败");
                RemoteTitle.Text = "版本清单获取失败";
                RemoteInfo.Text = "检查网络后点右上角「刷新清单」重试，或在设置里切换下载源。";
            }
            finally
            {
                ManifestLoading.LoaderExit();
            }

            if (!string.IsNullOrEmpty(App.AutoTheme))
            {
                var preset = Theme.Find(App.AutoTheme);
                _themeName = preset.Name;
                _loadingSettings = true;
                SetThemeHue.Value = preset.Hue;
                SetThemeSat.Value = Math.Round(preset.Sat * 100);
                SetThemeLight.Value = Math.Round(preset.Light * 100);
                _loadingSettings = false;
                ApplyThemeNow();
                Log.Info("自检：已热换肤为 " + preset.Name);
            }

            // 初始页就是启动页，这里补一次导航高亮（ShowPage 在 ReferenceEquals 时会提前返回）
            _currentPage = PageLaunch;
            UpdateNavHighlight();
            UpdateStartupSummary();

            if (!string.IsNullOrEmpty(App.AutoPage))
            {
                if (App.AutoPage == "download") ShowPage(PageDownload);
                else if (App.AutoPage == "settings")
                {
                    ShowPage(PageSettings);
                    if (App.AutoSettingTab >= 0) SetSettingTab(App.AutoSettingTab);
                }
                else if (App.AutoPage == "mods" || App.AutoPage == "vsetup")
                {
                    _setupTabMods = App.AutoPage == "mods";
                    UpdateSetupTabs();
                    ShowPage(PageVersionSetup);
                    LoadVersionSetup();
                }
                else if (App.AutoPage == "vselect") VersionSelect_Click(null, null);
                else if (App.AutoPage == "tasks") NavTasks_Click(null, null);
                else if (App.AutoPage == "saves") NavSaves_Click(null, null);
                else if (App.AutoPage == "link") NavLink_Click(null, null);
                else if (App.AutoPage == "help") NavHelp_Click(null, null);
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
                            new Progress<InstallProgress>(p => TaskCenter.Report(task, p.Percent, "进行中", p.Stage)), task.Token);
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

            // 启动参数与环境检查（§1.3 / §1.4）
            if (App.AutoSkinPanel) ShowSkinPanelForTest();
            if (App.AutoCrash) ShowCrashForTest();
            if (App.AutoLinkProgress)
            {
                LinkStatusChanged(LinkState.Loading, "正在下载联机模块… 42%");
                OnLinkDownloadBusy(true);
                OnLinkDownloadProgress(0.42, "42%  ·  已用 00:12");
            }
            if (!string.IsNullOrEmpty(App.AutoLinkImport))
                _ = Task.Run(() =>
                {
                    var ok = EasyTierService.InstallFromLocalZip(App.AutoLinkImport, out var err);
                    Log.Info("手动导入联机模块自检：" + (ok ? "成功" : "失败 " + err));
                });
            if (App.AutoLinkStart)
                _ = Dispatcher.BeginInvoke(new Action(() => LinkStart_Click(null, null)), DispatcherPriority.Background);
            if (McFolders.MigratedToPortable)
                _ = Dispatcher.BeginInvoke(new Action(() =>
                    Notify.Info("游戏目录已改为启动器所在文件夹；原来的目录仍保留在「设置 → 游戏目录」里，可随时切回")),
                    DispatcherPriority.Background);
            App.AfterStartup();
        }

        /// <summary>--skin 自检：不联网，直接用本地默认皮肤展示面板布局。</summary>
        private void ShowSkinPanelForTest()
        {
            const string uuid = "069a79f444e94726a5befca90e38aaf5";
            _account = new Account { Type = "ms", Name = "TestPlayer", Uuid = uuid, AccessToken = "test" };
            _loginTab = "ms";
            UpdateTabs();
            AvatarName.Text = "TestPlayer";
            AvatarSub.Text = "微软账号 · " + uuid;
            MsAction.Content = "退出登录";
            AvatarImage.Source = SkinService.DefaultHead(uuid, 108);
            SkinButton.Visibility = Visibility.Visible;

            SkinOverlay.Visibility = Visibility.Visible;
            SkinAccountText.Text = "TestPlayer · " + uuid;
            SkinModelCombo.SelectedIndex = 0;
            _skinProfile = new SkinService.SkinProfile { Name = "TestPlayer", Uuid = uuid, Variant = "classic" };
            foreach (var item in new[]
            {
                ("c1", "Migrator"), ("c2", "Minecon2016"), ("c3", "CherryBlossom"), ("c4", "Turtle")
            })
                _skinProfile.Capes.Add(new SkinService.CapeInfo { Id = item.Item1, Alias = item.Item2, IsActive = item.Item1 == "c2" });
            FillCapes(_skinProfile);

            var file = Path.Combine(Paths.Base, "Assets", "Skins", "Steve.png");
            SkinFileBox.Text = file;
            ShowSkinPreview(file, false);
            SkinStatus.Text = "自检：本地预览，未联网。";
            Log.Info("自检：已打开皮肤面板");
        }

        private async void OnGameExited(McVersion version, int exitCode)
        {
            // 进程退出后把按钮恢复成「启动游戏」
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                try { UpdateLaunchButtonState(); } catch { }
            }));
            if (exitCode == 0) return;
            try
            {
                // 崩溃分析会读大量日志，放后台线程避免卡住界面
                var report = await Task.Run(() => CrashAnalyzer.Analyze(version, GameWatcher.LastOutput));
                var tail = await Task.Run(() => ReadGameLogTail(version));
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        Log.Warn("崩溃分析：" + report.Summary);
                        CrashTitle.Text = "游戏异常退出（退出码 " + exitCode + "）";
                        CrashSubTitle.Text = version.Id + " · " + version.Folder;
                        CrashSummary.Text = report.Summary +
                                            (string.IsNullOrEmpty(report.ReportPath) ? "" : "\n报告已保存到：" + report.ReportPath);
                        var launcherTail = TailText(6000);
                        CrashLogBox.Text = string.IsNullOrEmpty(tail)
                            ? launcherTail
                            : tail + "\n\n===== 启动器日志 =====\n" + launcherTail;
                        CrashLogBox.ScrollToEnd();
                        CrashOverlay.Visibility = Visibility.Visible;
                    }
                    catch (Exception ex) { Log.Error(ex, "显示崩溃报告失败"); }
                }));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "崩溃分析失败");
            }
        }

        /// <summary>读游戏 latest.log 末尾 200 行（没有就返回空串）。</summary>
        private static string ReadGameLogTail(McVersion version)
        {
            try
            {
                var path = Path.Combine(version.Folder, "logs", "latest.log");
                if (!File.Exists(path)) return "";
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(fs, Encoding.UTF8))
                {
                    var lines = new Queue<string>(220);
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        lines.Enqueue(line);
                        if (lines.Count > 200) lines.Dequeue();
                    }
                    return string.Join(Environment.NewLine, lines);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取游戏日志失败：" + ex.Message);
                return "";
            }
        }

        // ---------- 崩溃提示 ----------
        private void CrashCopy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (string.IsNullOrEmpty(CrashLogBox.Text)) { Notify.Info("没有可复制的日志"); return; }
                Clipboard.SetText(CrashLogBox.Text);
                Notify.Success("日志已复制");
            }
            catch (Exception ex) { Notify.Error("复制失败：" + ex.Message); }
        }

        private void CrashOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dir = Paths.Data + "crash\\";
                Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", "\"" + dir.TrimEnd('\\') + "\"");
            }
            catch (Exception ex) { Notify.Error("打开目录失败：" + ex.Message); }
        }

        private void CrashClose_Click(object sender, RoutedEventArgs e) => CrashOverlay.Visibility = Visibility.Collapsed;

        /// <summary>--crash 自检：填示例内容打开提示框，不启动游戏。</summary>
        private void ShowCrashForTest()
        {
            CrashTitle.Text = "游戏异常退出（退出码 -1）";
            CrashSubTitle.Text = @"1.20.1-forge · C:\Users\Lenovo\AppData\Roaming\.minecraft\versions\1.20.1-forge\";
            CrashSummary.Text = "可能是模组冲突：create 与 flywheel 版本不匹配。\n建议先禁用最近安装的模组再试；" +
                                "报告已保存到 crash 目录。";
            CrashLogBox.Text = "[15:04:22] [main/INFO]: ModLauncher running: args [...]\n" +
                               "[15:04:26] [main/ERROR]: Mixin apply failed create.mixins.json:ContraptionMixin\n" +
                               "java.lang.NoSuchMethodError: com.simibubi.create.content.contraptions.Contraption.getRenderBoundingBox()\n" +
                               "\tat com.jozufozu.flywheel.backend.instancing.…\n" +
                               "[15:04:27] [main/ERROR]: Crash report saved to crash-reports/crash-2026-12-02_15.04.27-client.txt\n" +
                               "[15:04:27] [Render thread/INFO]: Stopping!";
            CrashOverlay.Visibility = Visibility.Visible;
        }

        /// <summary>日志尾部缓冲：只在内存里留最近 600 行，崩溃时一次性展示。</summary>
        private readonly Queue<string> _logTail = new Queue<string>();
        private const int LogTailMax = 600;

        private void OnLogWritten(string line)
        {
            lock (_logTail)
            {
                _logTail.Enqueue(line);
                while (_logTail.Count > LogTailMax) _logTail.Dequeue();
            }
        }

        private string TailText(int maxChars = 12000)
        {
            string text;
            lock (_logTail) text = string.Join(Environment.NewLine, _logTail);
            if (text.Length > maxChars) text = "…\n" + text.Substring(text.Length - maxChars);
            return text;
        }

        // ---------- 窗口 ----------
        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        // ---------- 导航 ----------
        private Grid _currentPage;
        private int _pageToken;

        private void ShowPage(Grid page)
        {
            if (page == null || ReferenceEquals(_currentPage, page)) return;

            var old = _currentPage;
            var token = ++_pageToken;

            PageLaunch.Visibility = page == PageLaunch ? Visibility.Visible : Visibility.Collapsed;
            PageDownload.Visibility = page == PageDownload ? Visibility.Visible : Visibility.Collapsed;
            PageInstall.Visibility = page == PageInstall ? Visibility.Visible : Visibility.Collapsed;
            PageSettings.Visibility = page == PageSettings ? Visibility.Visible : Visibility.Collapsed;
            PageVersionSelect.Visibility = page == PageVersionSelect ? Visibility.Visible : Visibility.Collapsed;
            PageVersionSetup.Visibility = page == PageVersionSetup ? Visibility.Visible : Visibility.Collapsed;
            PageTasks.Visibility = page == PageTasks ? Visibility.Visible : Visibility.Collapsed;
            PageSaves.Visibility = page == PageSaves ? Visibility.Visible : Visibility.Collapsed;
            PageLink.Visibility = page == PageLink ? Visibility.Visible : Visibility.Collapsed;
            PageHelp.Visibility = page == PageHelp ? Visibility.Visible : Visibility.Collapsed;
            _currentPage = page;

            HeaderTitle.Text = PageTitle(page);

            // §4.5 页过渡：旧页盖在上层淡出，新页子元素逐个 ±16px 递增 25ms 进场。
            if (old != null)
            {
                PageTransition.Cancel(old);
                Panel.SetZIndex(old, 1);
                old.Visibility = Visibility.Visible;
                PageTransition.Exit(old, () =>
                {
                    if (token != _pageToken) return;
                    old.Visibility = Visibility.Collapsed;
                });
            }

            Panel.SetZIndex(page, 0);
            PageTransition.Enter(page);
            UpdateNavHighlight();
        }

        /// <summary>标题条文字：侧栏负责导航，顶部只做位置提示。</summary>
        private string PageTitle(Grid page)
        {
            if (ReferenceEquals(page, PageDownload)) return "下载";
            if (ReferenceEquals(page, PageInstall)) return "下载 · 安装";
            if (ReferenceEquals(page, PageTasks)) return "任务";
            if (ReferenceEquals(page, PageSaves)) return "存档";
            if (ReferenceEquals(page, PageLink)) return "联机";
            if (ReferenceEquals(page, PageSettings)) return "设置";
            if (ReferenceEquals(page, PageHelp)) return "帮助";
            if (ReferenceEquals(page, PageVersionSelect)) return "启动 · 版本选择";
            if (ReferenceEquals(page, PageVersionSetup)) return "启动 · 版本设置";
            return "启动";
        }

        /// <summary>侧栏当前页高亮：子页（版本选择/版本设置/安装）归到父级菜单下。</summary>
        private void UpdateNavHighlight()
        {
            var map = new (Grid Page, Button Nav)[]
            {
                (PageLaunch, NavLaunch),
                (PageVersionSelect, NavLaunch),
                (PageVersionSetup, NavLaunch),
                (PageDownload, NavDownload),
                (PageInstall, NavDownload),
                (PageTasks, NavTasks),
                (PageSaves, NavSaves),
                (PageLink, NavLink),
                (PageSettings, NavSettings),
                (PageHelp, NavHelp)
            };
            var active = new HashSet<Button>();
            foreach (var item in map)
                if (ReferenceEquals(item.Page, _currentPage) && item.Nav != null) active.Add(item.Nav);
            foreach (var item in map)
                if (item.Nav != null) item.Nav.Tag = active.Contains(item.Nav) ? "1" : null;
        }

        private void NavLaunch_Click(object sender, RoutedEventArgs e) => ShowPage(PageLaunch);
        private void NavDownload_Click(object sender, RoutedEventArgs e) => ShowPage(PageDownload);
        private void NavSettings_Click(object sender, RoutedEventArgs e) => ShowPage(PageSettings);

        private async void NavLink_Click(object sender, RoutedEventArgs e)
        {
            ShowPage(PageLink);
            // 分段页签的选中态靠 Tag，进入页面时补一次
            StyleTab(TabCreateRoom, _linkTabCreate);
            StyleTab(TabJoinRoom, !_linkTabCreate);
            LinkStatusChanged(EasyTierService.IsRunning ? LinkState.Finished : LinkState.Waiting,
                EasyTierService.IsRunning ? "联机进行中" : "就绪");
            if (_linkNodes.Count == 0) await LoadLinkNodesAsync();
        }

        // ---------- 帮助中心（§3.5） ----------
        private List<HelpEntry> _helpEntries = new List<HelpEntry>();

        private void NavHelp_Click(object sender, RoutedEventArgs e)
        {
            ShowPage(PageHelp);
            if (HelpType.ItemsSource == null)
            {
                HelpType.ItemsSource = new[] { "全部", "指南", "常见问题" };
                HelpType.SelectedIndex = 0;
            }
            LoadHelp(true);
        }

        private void LoadHelp(bool force = false)
        {
            try
            {
                var query = (HelpSearch.Text ?? "").Trim();
                var type = HelpType.SelectedIndex == 1 ? "guide" : HelpType.SelectedIndex == 2 ? "faq" : "all";
                _helpEntries = HelpCenter.Search(query, type, force);
                HelpList.ItemsSource = _helpEntries;
                if (_helpEntries.Count > 0)
                {
                    HelpList.SelectedIndex = 0;
                    return;
                }

                HelpTitle.Text = "没有匹配的条目";
                HelpDesc.Text = string.IsNullOrEmpty(query)
                    ? "帮助目录是空的：" + HelpCenter.Dir
                    : "换个关键词试试，或者清空搜索框查看全部条目。";
                HelpBody.Content = null;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "加载帮助失败");
                HelpDesc.Text = "加载帮助失败：" + ex.Message;
            }
        }

        private void HelpSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded || PageHelp.Visibility != Visibility.Visible) return;
            LoadHelp();
        }

        private void HelpType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || PageHelp.Visibility != Visibility.Visible) return;
            LoadHelp();
        }

        private void HelpList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(HelpList.SelectedItem is HelpEntry entry)) return;
            try
            {
                HelpTitle.Text = entry.Title;
                HelpDesc.Text = entry.Description + "　·　" + entry.TypeLabel;
                HelpBody.Content = HelpCenter.Render(entry);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "显示帮助条目失败：" + entry.Id);
                HelpBody.Content = new TextBlock
                {
                    Text = "这个条目渲染失败了：" + ex.Message,
                    TextWrapping = TextWrapping.Wrap
                };
            }
        }

        // ---------- 联机 ----------

        private void TabCreateRoom_Click(object sender, RoutedEventArgs e)
        {
            _linkTabCreate = true;
            CreateRoomPanel.Visibility = Visibility.Visible;
            JoinRoomPanel.Visibility = Visibility.Collapsed;
            LinkStartBtn.Content = "创建房间";
            StyleTab(TabCreateRoom, true);
            StyleTab(TabJoinRoom, false);
        }

        private void TabJoinRoom_Click(object sender, RoutedEventArgs e)
        {
            _linkTabCreate = false;
            CreateRoomPanel.Visibility = Visibility.Collapsed;
            JoinRoomPanel.Visibility = Visibility.Visible;
            LinkStartBtn.Content = "加入房间";
            StyleTab(TabCreateRoom, false);
            StyleTab(TabJoinRoom, true);
        }

        private async Task LoadLinkNodesAsync()
        {
            LinkNode.ItemsSource = new[] { "正在获取节点…" };
            LinkNode.SelectedIndex = 0;
            try
            {
                var nodes = await EasyTierService.GetNodesAsync();
                // 首项固定为「自动选择」：房主按 PCL 的负载公式挑节点，加入者一律按邀请码里的节点 ID
                _linkNodes = new List<EasyTierNode>
                {
                    new EasyTierNode { NodeId = -1, Name = "自动选择（按负载均衡）", Url = null }
                };
                _linkNodes.AddRange(nodes);
                LinkNode.ItemsSource = _linkNodes.Select(n => n.Display).ToList();
                LinkNode.SelectedIndex = 0;
            }
            catch (Exception ex)
            {
                Log.Warn("获取联机节点失败：" + ex.Message);
                _linkNodes = new List<EasyTierNode>
                {
                    new EasyTierNode { NodeId = -1, Name = "自动选择（按负载均衡）", Url = null }
                };
                LinkNode.ItemsSource = _linkNodes.Select(n => n.Display).ToList();
                LinkNode.SelectedIndex = 0;
            }
        }

        private EasyTierNode SelectedLinkNode()
        {
            var i = LinkNode.SelectedIndex;
            if (i < 0 || i >= _linkNodes.Count) return null;
            var node = _linkNodes[i];
            // 没有地址（自动选择 / 占位项）时返回 null，交给 PCL 的负载均衡逻辑
            return string.IsNullOrEmpty(node.Url) ? null : node;
        }

        private void AppendLinkLog(string text)
        {
            LinkLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}\r\n");
            LinkLog.ScrollToEnd();
        }

        private void LinkStatusChanged(LinkState state, string message)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LinkStatus.Text = message;
                AppendLinkLog(message);
                var running = EasyTierService.IsRunning;
                LinkStartBtn.IsEnabled = !running && state != LinkState.Loading;
                LinkStopBtn.IsEnabled = running;
                if (state == LinkState.Failed) LinkStatus.Foreground = global::YCL.UI.Theme.Brush("ShDestructive");
                else LinkStatus.SetResourceReference(TextBlock.ForegroundProperty, "Ink2");
            }));
        }

        private async void LinkStart_Click(object sender, RoutedEventArgs e)
        {
            if (EasyTierService.IsRunning)
            {
                MsgBox.Info("已有联机会话在运行，请先停止。", "联机");
                return;
            }
            EasyTierService.StateChanged += LinkStatusChanged;
            LinkStartBtn.IsEnabled = false;
            try
            {
                InviteCode invite;
                if (_linkTabCreate)
                {
                    if (!int.TryParse(LinkPort.Text.Trim(), out var port))
                        throw new Exception("端口必须是数字（1024–65535）。");
                    invite = EasyTierService.Create(port);
                }
                else
                {
                    var raw = LinkLastInviteCheck.IsChecked == true && !string.IsNullOrWhiteSpace(Config.Current.LinkLastInvite)
                        ? Config.Current.LinkLastInvite : LinkInvite.Text.Trim();
                    if (string.IsNullOrWhiteSpace(raw)) throw new Exception("请输入好友分享的邀请码。");
                    invite = EasyTierService.Parse(raw);
                    if (!invite.Valid) throw new Exception(invite.Error);
                    Config.Current.LinkLastInvite = invite.Raw;
                    Config.Save();
                }

                LinkStatusChanged(LinkState.Loading, _linkTabCreate ? "正在创建房间…" : "正在加入房间…");
                var node = SelectedLinkNode();
                // 加入者一律按邀请码里的发现节点 ID 连接，界面上的节点选择只对房主生效
                var session = _linkTabCreate
                    ? await EasyTierService.StartHostAsync(invite, node)
                    : await EasyTierService.StartJoinAsync(invite);

                LinkInviteOut.Text = session.InviteCode;
                LinkEmptyHint.Visibility = Visibility.Collapsed;
                LinkInfoPanel.Visibility = Visibility.Visible;
                LinkStatusChanged(LinkState.Finished,
                    _linkTabCreate ? $"房间已创建，邀请码：{session.InviteCode}" : $"已加入房间，本机地址：{session.JoinAddress}");

                StartLinkRefresh();
            }
            catch (OperationCanceledException)
            {
                LinkStatusChanged(LinkState.Waiting, "已取消，可以重试或点「手动导入模块…」");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "联机失败");
                LinkStatusChanged(LinkState.Failed, "联机失败：" + ex.Message);
                MsgBox.Error(ex.Message, "联机失败");
            }
            finally
            {
                LinkStartBtn.IsEnabled = !EasyTierService.IsRunning;
            }
        }

        // ---------- 联机模块下载进度与兜底 ----------
        private void OnLinkDownloadBusy(bool busy)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LinkDownloadPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
                LinkCancelBtn.IsEnabled = busy;
                if (busy)
                {
                    LinkDownloadScale.ScaleX = 0;
                    LinkDownloadText.Text = "0%  ·  正在连接…";
                }
            }));
        }

        private void OnLinkDownloadProgress(double p, string text)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LinkDownloadScale.ScaleX = Math.Max(0, Math.Min(1, p));
                LinkDownloadText.Text = text ?? "";
            }), DispatcherPriority.Background);
        }

        private void LinkCancel_Click(object sender, RoutedEventArgs e)
        {
            EasyTierService.CancelDownload();
            LinkStatusChanged(LinkState.Waiting, "已取消下载，可以重新创建房间或手动导入模块");
        }

        private void LinkImport_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择 EasyTier 的 Windows 压缩包",
                    Filter = "EasyTier 压缩包 (*.zip)|*.zip|所有文件 (*.*)|*.*"
                };
                if (dlg.ShowDialog() != true) return;
                if (EasyTierService.InstallFromLocalZip(dlg.FileName, out var error))
                {
                    LinkStatusChanged(LinkState.Waiting, "联机模块已就绪，可以创建房间了");
                    Notify.Success("联机模块已安装到启动器目录");
                }
                else MsgBox.Warn(error, "导入失败");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "手动导入联机模块失败");
                MsgBox.Warn(ex.Message, "导入失败");
            }
        }

        private void LinkOpenTool_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dir = EasyTierService.ToolDirectory.TrimEnd('\\');
                Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex) { Log.Error(ex, "打开联机模块目录失败"); }
        }

        private void StartLinkRefresh()
        {
            _linkRefreshCts?.Cancel();
            _linkRefreshCts = new CancellationTokenSource();
            var token = _linkRefreshCts.Token;
            Task.Run(async () =>
            {
                while (!token.IsCancellationRequested && EasyTierService.IsRunning)
                {
                    await EasyTierService.RefreshPeersAsync(token);
                    var session = EasyTierService.Session;
                    if (session == null) break;
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        LinkPing.Text = session.PingMs <= 0 ? "延迟：—" : $"延迟：{session.PingMs} ms";
                        LinkPeers.Text = $"房间人数：{session.PeopleCount}";
                        LinkIpOut.Text = session.JoinAddress ?? "（房主本机直接进入局域网房间）";
                    }));
                    await Task.Delay(2000, token).ConfigureAwait(false);
                }
            }, token);
        }

        private void LinkStop_Click(object sender, RoutedEventArgs e)
        {
            _linkRefreshCts?.Cancel();
            EasyTierService.Stop();
            LinkEmptyHint.Visibility = Visibility.Visible;
            LinkInfoPanel.Visibility = Visibility.Collapsed;
            LinkPing.Text = "延迟：—";
            LinkPeers.Text = "房间人数：0";
        }

        private void LinkCopyInvite_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(LinkInviteOut.Text)) Clipboard.SetText(LinkInviteOut.Text);
        }

        private void LinkCopyIp_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(LinkIpOut.Text)) Clipboard.SetText(LinkIpOut.Text);
        }

        private async void LinkLaunchGame_Click(object sender, RoutedEventArgs e)
        {
            var session = EasyTierService.Session;
            if (session == null)
            {
                MsgBox.Info("请先创建或加入房间。", "联机");
                return;
            }
            // 加入者走本机端口转发（localhost:ClientPort）；房主本机直接连自己开放的局域网端口
            var address = session.JoinAddress ?? ("localhost:" + session.GamePort);
            // 用联机地址覆盖自动进服地址后启动
            var version = _currentVersion;
            if (version == null)
            {
                MsgBox.Info("请先在启动页选择游戏版本。", "联机");
                return;
            }
            var options = new LaunchOptions { ServerIp = address };
            ShowPage(PageLaunch);
            await DoLaunchAsync(version, options);
        }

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
                MsgBox.Error(ex.Message, "导入失败");
            }
        }

        private void SavesDelete_Click(object sender, RoutedEventArgs e)
        {
            var selected = SavesList.SelectedItems.OfType<LocalSave>().ToList();
            if (selected.Count == 0) return;
            if ((!MsgBox.Confirm($"确定删除 {selected.Count} 个存档？此操作不可恢复。", "删除存档"))) return;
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
            if (!_taskHooksReady)
            {
                // 任务行模板在 App.xaml 里，无法直接写事件处理器；
                // 用路由事件在 ListBox 上统一捕获「取消按钮」与「失败详情」的点击。
                TaskList.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent,
                    new RoutedEventHandler(TaskCancelButton_Click));
                TaskList.PreviewMouseLeftButtonUp += TaskList_PreviewMouseLeftButtonUp;
                TaskCenter.Changed += OnTaskCenterChanged;
                _taskHooksReady = true;
            }
            RefreshTaskSummary();
            StartTaskTicker();
        }

        private bool _taskHooksReady;
        private System.Windows.Threading.DispatcherTimer _taskTicker;

        /// <summary>§10.7：任务页每 300ms 刷新平均进度、速度、连接数与线程上限。</summary>
        private void StartTaskTicker()
        {
            if (_taskTicker == null)
            {
                _taskTicker = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                _taskTicker.Tick += (s, e) =>
                {
                    if (PageTasks.Visibility != Visibility.Visible) return;
                    RefreshTaskSummary();
                };
            }
            _taskTicker.Start();
        }

        private void OnTaskCenterChanged()
        {
            if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(OnTaskCenterChanged)); return; }
            if (PageTasks.Visibility == Visibility.Visible) RefreshTaskSummary();
        }

        private void TasksBack_Click(object sender, RoutedEventArgs e) => ShowPage(PageLaunch);

        private void TaskCancelButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as System.Windows.Controls.Button;
            var task = button?.Tag as DownloadTask;
            if (task == null) return;
            if ((!MsgBox.YesNo("确定取消任务「" + task.Title + "」吗？", "取消任务"))) return;
            TaskCenter.Cancel(task);
            RefreshTaskSummary();
        }

        /// <summary>点击失败任务的错误详情 → 复制到剪贴板（PCL 的「点文本复制错误」）。</summary>
        private void TaskList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            var text = e.OriginalSource as System.Windows.Controls.TextBlock;
            var task = text?.Tag as DownloadTask;
            if (task == null || !task.IsFailed || string.IsNullOrEmpty(task.Detail)) return;
            try
            {
                Clipboard.SetText(task.Detail);
                TasksHint.Text = "错误详情已复制到剪贴板。";
            }
            catch
            {
                TasksHint.Text = "复制失败，请手动选中文本复制。";
            }
            e.Handled = true;
        }

        private void TasksClear_Click(object sender, RoutedEventArgs e)
        {
            TaskCenter.ClearFinished();
            RefreshTaskSummary();
        }

        private void RefreshTaskSummary()
        {
            DownloadMeter.Sample();
            var total = TaskCenter.Tasks.Count;
            var running = TaskCenter.RunningCount;

            TasksSummary.Text = total == 0
                ? "暂无任务，安装版本或下载资源后会出现在这里。"
                : $"共 {total} 个任务，进行中 {running} 个，已完成 {total - running} 个";

            TasksProgress.Value = TaskCenter.RunningProgress;
            TaskSpeed.Text = running > 0 ? DownloadMeter.SpeedText : "0 B/s";
            TaskTotal.Text = DownloadMeter.TotalText;
            TaskConn.Text = DownloadMeter.ActiveConnections + " / " + Math.Max(1, Config.Current.DownloadThreads);
            TaskLimit.Text = Math.Max(1, Config.Current.DownloadThreads).ToString();
            TaskZeroHint.Visibility = running > 0 ? Visibility.Collapsed : Visibility.Visible;
            TasksEmpty.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;

            // 任务全部结束且列表清空时，自动退回上一页（§10.7）；空列表主动打开则停留
            if (total == 0 && _tasksHadItems && PageTasks.Visibility == Visibility.Visible)
            {
                _tasksHadItems = false;
                ShowPage(PageLaunch);
            }
            if (total > 0) _tasksHadItems = true;
        }

        private bool _tasksHadItems;

        private async void VersionSelect_Click(object sender, RoutedEventArgs e)
        {
            ShowPage(PageVersionSelect);
            LoadVersionFolders();
            await RefreshWithLoadingAsync();
            LoadVersionFolders();
        }

        private bool _versionFolderBusy;

        /// <summary>刷新左栏「文件夹列表」（对应 PCL 的版本选择左栏）。</summary>
        private void LoadVersionFolders()
        {
            try
            {
                _versionFolderBusy = true;
                McFolders.EnsureInitialized();
                var current = McFolders.Current;
                var defaultPath = McFolders.DefaultPath;
                var items = McFolders.List
                    .Select(p => FolderItem.Create(p, current, defaultPath))
                    .OrderByDescending(f => f.IsCurrent)
                    .ToList();
                VersionFolderList.ItemsSource = items;
                VersionFolderList.SelectedItem = items.FirstOrDefault(f => f.IsCurrent) ?? items.FirstOrDefault();

                if (VersionFolderHint != null)
                {
                    var count = McFolders.CountVersions(current);
                    VersionFolderHint.Text = "当前：" + current + "\n共 " + count + " 个版本";
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "加载文件夹列表失败");
            }
            finally
            {
                _versionFolderBusy = false;
            }
        }

        private async void VersionFolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_versionFolderBusy) return;
            if (!(VersionFolderList.SelectedItem is FolderItem item)) return;
            if (McFolders.Same(item.Path, Config.Current.McDir)) return;

            var busy = McFolders.BusyReason();
            if (busy != null)
            {
                MsgBox.Warn(busy, "无法切换游戏目录");
                LoadVersionFolders();
                return;
            }

            McFolders.Switch(item.Path);
            Log.Info("切换游戏目录：" + item.Path);
            await RefreshWithLoadingAsync();
            LoadVersionFolders();
            Notify.Success("已切换到 " + item.Path);
        }

        private void VersionAddFolder_Click(object sender, RoutedEventArgs e)
        {
            FolderBrowse_Click(sender, e);
            LoadVersionFolders();
        }

        private void VersionImportPack_Click(object sender, RoutedEventArgs e)
        {
            if (CustomEvent.Host is ICustomEventHost host) host.ImportModpack();
        }

        private void VersionSetup_Click(object sender, RoutedEventArgs e)
        {
            ShowPage(PageVersionSetup);
            LoadVersionSetup();
        }

        private void BackToLaunch_Click(object sender, RoutedEventArgs e) => ShowPage(PageLaunch);

        private VersionItem SelectedVersionItem() => VersionSelectList.SelectedItem as VersionItem;

        /// <summary>游戏运行中或任务进行中不允许改版本目录（对应 PCL 的 McInstanceLock）。</summary>
        private static void EnsureVersionEditable()
        {
            if (Launcher.AnyGameRunning)
                throw new Exception("游戏正在运行，关闭游戏后才能修改版本。");
            if (TaskCenter.Tasks.Any(t => t.IsRunning))
                throw new Exception("还有下载/安装任务正在进行，请等任务结束后再修改版本。");
        }

        private void VersionFolder_Click(object sender, RoutedEventArgs e)
        {
            var version = (SelectedVersionItem()?.Version ?? _currentVersion);
            if (version == null)
            {
                VersionManageStatus.Text = "先选择一个版本";
                return;
            }
            var folder = version.Folder.TrimEnd('\\');
            if (!Directory.Exists(folder))
            {
                VersionManageStatus.Text = "版本目录不存在：" + folder;
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
                VersionManageStatus.Text = "已打开：" + folder;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "打开版本目录失败");
                VersionManageStatus.Text = "打开失败：" + ex.Message;
            }
        }

        private async void VersionRename_Click(object sender, RoutedEventArgs e)
        {
            var item = SelectedVersionItem();
            if (item?.Version == null)
            {
                VersionManageStatus.Text = "先选择一个版本";
                return;
            }

            var oldId = item.Id;
            var newId = PromptInput("重命名版本", "新的版本名称（文件夹名）", oldId);
            if (string.IsNullOrWhiteSpace(newId)) return;
            newId = newId.Trim();
            if (string.Equals(newId, oldId, StringComparison.Ordinal)) return;

            var inputError = Validate.FolderName(newId, "版本名称");
            if (inputError != null)
            {
                VersionManageStatus.Text = inputError;
                MsgBox.Warn(inputError, "重命名版本");
                return;
            }

            try
            {
                EnsureVersionEditable();
                RenameVersion(item, newId);
                VersionManageStatus.Text = $"已重命名：{oldId} → {newId}";
                await RefreshInstalledAsync();
                SelectVersion(newId);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "重命名版本失败");
                MsgBox.Error(ex.Message, "重命名失败");
            }
        }

        private static bool IsReservedVersionName(string name)
        {
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CON", "PRN", "AUX", "NUL",
                "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
            };
            return reserved.Contains(name);
        }

        private void RenameVersion(VersionItem item, string newId)
        {
            if (Path.GetInvalidFileNameChars().Any(c => newId.Contains(c.ToString()))
                || newId.IndexOfAny(new[] { '!', ';' }) >= 0
                || newId == "." || newId == ".."
                || newId.Trim() != newId || IsReservedVersionName(newId))
                throw new Exception("版本名称不合法：不能用 \\ / : * ? \" < > | ! ; 等字符，也不能是 . / .. 或系统保留名。");
            if (newId.Length > 80) throw new Exception("版本名称太长（最多 80 个字符）。");
            Validate.EnsureFolderName(newId, "版本名称");

            var version = item.Version;
            var oldId = version.Id;
            var oldFolder = version.Folder.TrimEnd('\\');
            var newFolder = (Paths.Versions + newId).TrimEnd('\\');
            if (!Directory.Exists(oldFolder)) throw new Exception("版本目录不存在：" + oldFolder);
            if (Directory.Exists(newFolder)) throw new Exception("同名版本已存在：" + newId);

            Directory.Move(oldFolder, newFolder);
            try
            {
                var oldJson = Path.Combine(newFolder, oldId + ".json");
                var newJson = Path.Combine(newFolder, newId + ".json");
                if (File.Exists(oldJson) && !string.Equals(oldJson, newJson, StringComparison.OrdinalIgnoreCase))
                    File.Move(oldJson, newJson);
                var oldJar = Path.Combine(newFolder, oldId + ".jar");
                var newJar = Path.Combine(newFolder, newId + ".jar");
                if (File.Exists(oldJar) && !string.Equals(oldJar, newJar, StringComparison.OrdinalIgnoreCase))
                    File.Move(oldJar, newJar);

                if (File.Exists(newJson))
                {
                    var json = JObject.Parse(File.ReadAllText(newJson));
                    json["id"] = newId;
                    File.WriteAllText(newJson, json.ToString());
                }

                // 子版本的 inheritsFrom 指向旧目录，需要一起改，否则会提示缺少前置版本
                foreach (var dir in Directory.GetDirectories(Paths.Versions))
                {
                    var childId = Path.GetFileName(dir);
                    if (string.Equals(childId, newId, StringComparison.OrdinalIgnoreCase)) continue;
                    var childJson = Path.Combine(dir, childId + ".json");
                    if (!File.Exists(childJson)) continue;
                    try
                    {
                        var j = JObject.Parse(File.ReadAllText(childJson));
                        if (!string.Equals((string)j["inheritsFrom"], oldId, StringComparison.OrdinalIgnoreCase)) continue;
                        j["inheritsFrom"] = newId;
                        File.WriteAllText(childJson, j.ToString());
                        Log.Info($"更新 {childId} 的前置版本：{oldId} → {newId}");
                    }
                    catch (Exception ex) { Log.Warn($"更新 {childId} 的 inheritsFrom 失败：{ex.Message}"); }
                }
            }
            catch
            {
                // 尽量回滚目录移动，避免留下半改状态
                try { if (Directory.Exists(newFolder) && !Directory.Exists(oldFolder)) Directory.Move(newFolder, oldFolder); }
                catch (Exception ex) { Log.Warn("重命名回滚失败：" + ex.Message); }
                throw;
            }

            MoveKey(Config.Current.InstanceMemory, oldId, newId);
            MoveKey(Config.Current.InstanceJava, oldId, newId);
            MoveKey(Config.Current.InstanceJvmArgs, oldId, newId);
            MoveKey(Config.Current.InstanceServer, oldId, newId);
            if (string.Equals(Config.Current.LastVersion, oldId, StringComparison.Ordinal)) Config.Current.LastVersion = newId;
            Config.Save();
            Log.Info($"版本重命名：{oldId} → {newId}");
        }

        private static void MoveKey<T>(Dictionary<string, T> map, string oldKey, string newKey)
        {
            if (map == null) return;
            if (map.TryGetValue(oldKey, out var value))
            {
                map.Remove(oldKey);
                map[newKey] = value;
            }
        }

        private async void VersionDelete_Click(object sender, RoutedEventArgs e)
        {
            var item = SelectedVersionItem();
            if (item?.Version == null)
            {
                VersionManageStatus.Text = "先选择一个版本";
                return;
            }

            var version = item.Version;
            var folder = version.Folder.TrimEnd('\\');
            if (!Directory.Exists(folder))
            {
                VersionManageStatus.Text = "版本目录不存在：" + folder;
                return;
            }

            try { EnsureVersionEditable(); }
            catch (Exception ex) { MsgBox.Warn(ex.Message, "无法删除"); return; }

            var savesDir = Path.Combine(folder, "saves");
            var saveCount = Directory.Exists(savesDir) ? Directory.GetDirectories(savesDir).Length : 0;
            var modsDir = Path.Combine(folder, "mods");
            var modCount = Directory.Exists(modsDir) ? Directory.GetFiles(modsDir).Length : 0;
            var permanent = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

            var detail = $"确定删除版本「{version.Id}」？\n\n" +
                         $"该目录内有 {saveCount} 个存档、{modCount} 个 Mod 文件，版本设置也会一起清除。\n" +
                         (permanent
                             ? "你按住了 Shift：此操作将永久删除，无法恢复！"
                             : "默认移入回收站，仍可从回收站恢复。");
            if ((!MsgBox.Confirm(detail, "删除版本")))
            {
                VersionManageStatus.Text = "已取消删除";
                return;
            }
            if (permanent && PromptInput("永久删除", "不可恢复！输入 Potato 确认永久删除：", "") != "Potato")
            {
                VersionManageStatus.Text = "已取消永久删除";
                return;
            }

            try
            {
                if (permanent)
                    Directory.Delete(folder, true);
                else
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(folder,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                        Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);

                var cfg = Config.Current;
                cfg.InstanceMemory?.Remove(version.Id);
                cfg.InstanceJava?.Remove(version.Id);
                cfg.InstanceJvmArgs?.Remove(version.Id);
                cfg.InstanceServer?.Remove(version.Id);
                if (string.Equals(cfg.LastVersion, version.Id, StringComparison.Ordinal)) cfg.LastVersion = "";
                Config.Save();

                var message = permanent ? "已永久删除：" + version.Id : "已移入回收站：" + version.Id;
                VersionManageStatus.Text = message;
                Log.Info(message);
                await RefreshInstalledAsync();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "删除版本失败");
                MsgBox.Error(ex.Message, "删除失败");
            }
        }

        private async void VersionCheck_Click(object sender, RoutedEventArgs e)
        {
            var version = SelectedVersionItem()?.Version ?? _currentVersion;
            if (version == null)
            {
                VersionManageStatus.Text = "先选择一个版本";
                return;
            }
            try
            {
                EnsureVersionEditable();
                VersionManageStatus.Text = "正在检查…";
                var missing = await Task.Run(() => VersionIntegrity.Check(version));
                if (missing.Count == 0)
                {
                    VersionManageStatus.Text = "文件完整";
                    return;
                }

                var detail = VersionIntegrity.Describe(missing) + $"（共 {missing.Count} 项）";
                if ((!MsgBox.Confirm($"检测到文件缺失或损坏：{detail}。\n\n是否自动补全？", "检查版本文件")))
                {
                    VersionManageStatus.Text = "已取消补全";
                    return;
                }

                await RepairVersionAsync(version);
                await RefreshInstalledAsync();
                version = _installed.FirstOrDefault(v => string.Equals(v.Id, version.Id, StringComparison.OrdinalIgnoreCase)) ?? version;
                var after = await Task.Run(() => VersionIntegrity.Check(version));
                VersionManageStatus.Text = after.Count == 0 ? "补全完成，文件完整" : "仍有缺失：" + VersionIntegrity.Describe(after);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "检查/补全版本文件失败");
                VersionManageStatus.Text = "失败：" + ex.Message;
                MsgBox.Error(ex.Message, "补全失败");
            }
        }

        /// <summary>只补缺失/损坏文件，不重装整个版本；登记到任务中心并显示进度。</summary>
        private async Task RepairVersionAsync(McVersion version, CancellationToken ct = default)
        {
            var repairTask = TaskCenter.Begin("补全 " + version.Id);
            BeginProgress(InstallProgress, InstallProgressText, DownloadLog);
            try
            {
                var token = ct.CanBeCanceled ? ct : repairTask.Token;
                await VersionIntegrity.RepairAsync(version,
                    CreateProgress(InstallProgress, InstallProgressText, DownloadLog, repairTask), token);
                TaskCenter.Complete(repairTask, version.Id);
            }
            catch (OperationCanceledException)
            {
                TaskCenter.Fail(repairTask, "用户取消");
            }
            catch (Exception ex)
            {
                TaskCenter.Fail(repairTask, ex.Message);
                throw;
            }
            finally
            {
                EndProgress(InstallProgress, InstallProgressText);
            }
        }

        /// <summary>简单的单行输入对话框。</summary>
        private string PromptInput(string title, string label, string defaultValue)
        {
            var panel = new StackPanel { Margin = new Thickness(20) };
            panel.Children.Add(new TextBlock { Text = label, Foreground = global::YCL.UI.Theme.Brush("ShMutedForeground"), Margin = new Thickness(0, 0, 0, 8) });
            var box = new TextBox { Text = defaultValue ?? "" };
            panel.Children.Add(box);
            string result = null;

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var ok = new Button { Content = "确定", Width = 80, IsDefault = true };
            var cancel = new Button { Content = "取消", Width = 80, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);

            var window = new Window
            {
                Title = title,
                Content = panel,
                Width = 400,
                Height = 190,
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                Background = global::YCL.UI.Theme.Brush("ShMuted")
            };
            ok.Click += (s, e) => { result = box.Text; window.Close(); };
            window.Loaded += (s, e) => { box.Focus(); box.SelectAll(); };
            window.ShowDialog();
            return result;
        }
        private void VersionSelectList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 单击只选中，留在本页做重命名/删除/打开目录；双击才切回启动页。
            var item = VersionSelectList.SelectedItem as VersionItem;
            if (item != null) SetCurrentVersion(item.Version);
        }

        /// <summary>版本行的悬停按钮 / 右键菜单（§4.4 MyListItem）。</summary>
        private void VersionRow_Action(object sender, MyListActionEventArgs e)
        {
            var row = sender as MyListItem;
            var item = row?.DataContext as VersionItem;
            if (item?.Version == null) return;

            // 只有本地已安装的版本才有这些操作（下载页的远程版本用的是只读模板）
            var installed = (VersionSelectList.ItemsSource as List<VersionItem>)?
                .FirstOrDefault(i => i.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
            if (installed == null) return;

            SelectVersion(item.Id);
            switch ((e.Action ?? "").ToLowerInvariant())
            {
                case "launch":
                    Launch_Click(null, null);
                    break;
                case "setup":
                    VersionSetup_Click(null, null);
                    break;
                case "folder":
                    VersionFolder_Click(null, null);
                    break;
                case "rename":
                    VersionRename_Click(null, null);
                    break;
                case "delete":
                    VersionDelete_Click(null, null);
                    break;
                case "favorite":
                case "unfavorite":
                {
                    var favorites = Config.Current.FavoriteVersions ?? (Config.Current.FavoriteVersions = new List<string>());
                    var key = (e.Action ?? "").ToLowerInvariant();
                    if (key == "favorite")
                    {
                        if (!favorites.Contains(item.Id)) favorites.Add(item.Id);
                    }
                    else favorites.Remove(item.Id);
                    Config.Save();
                    _ = RefreshInstalledAsync();
                    break;
                }
            }
        }

        private void VersionSelectList_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            var item = (sender as ListBox)?.SelectedItem as VersionItem;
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
                return;
            }
            // 版本信息只在「版本设置」里展示，启动页只留一行版本名
            CurrentVersionText.Text = version.Id;
            LaunchSubText.Text = version.Id;
            Config.Current.LastVersion = version.Id;
            Config.Save();
            UpdateStartupSummary();
            if (PageVersionSetup.Visibility == Visibility.Visible) LoadVersionSetup();
        }

        /// <summary>启动摘要：内存分配与 Java 选择，改动设置后也要刷新。</summary>
        private void UpdateStartupSummary()
        {
            if (SummaryMemory == null) return;
            var mb = Math.Max(512, Config.Current.MemoryMB);
            SummaryMemory.Text = mb % 1024 == 0
                ? (mb / 1024) + " GB"
                : (mb / 1024.0).ToString("0.#") + " GB";
            var java = Config.Current.JavaPath;
            if (string.IsNullOrWhiteSpace(java))
            {
                SummaryJava.Text = "自动选择";
                SummaryJava.ToolTip = "启动时按游戏版本自动匹配 Java";
            }
            else
            {
                var name = System.IO.Path.GetFileName(java);
                SummaryJava.Text = string.IsNullOrEmpty(name) ? java : name;
                SummaryJava.ToolTip = java;
            }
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

        // ---------- 版本设置子页签（常规设置 / Mod 管理） ----------
        private bool _setupTabMods;

        private void SetupTab_Click(object sender, RoutedEventArgs e)
        {
            _setupTabMods = ReferenceEquals(sender, SetupTabMods);
            UpdateSetupTabs();
        }

        /// <summary>Tag="1" 交给 TextTab 模板画选中下划线；两个面板按子页切换。</summary>
        private void UpdateSetupTabs()
        {
            if (SetupTabSettings == null) return;
            SetupTabSettings.Tag = _setupTabMods ? null : "1";
            SetupTabMods.Tag = _setupTabMods ? "1" : null;
            SetupPaneSettings.Visibility = _setupTabMods ? Visibility.Collapsed : Visibility.Visible;
            SetupPaneMods.Visibility = _setupTabMods ? Visibility.Visible : Visibility.Collapsed;
        }

        private void LoadVersionSetup()
        {
            SetupVersionText.Text = _currentVersion == null
                ? "未选择版本"
                : $"{_currentVersion.Id}（{_currentVersion.Type}）  ·  {_currentVersion.Folder}";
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

        // ---------- 修改版本（§11.7） ----------
        private async void EditVersion_Click(object sender, RoutedEventArgs e)
        {
            if (_currentVersion == null)
            {
                SetupHint.Text = "先选择一个版本";
                return;
            }
            var version = _currentVersion;
            var detail = VersionEditor.Inspect(version);

            var options = new List<string>
            {
                "重命名版本（只改名字，文件原地保留）",
                "更换 / 添加模组加载器（重建版本）",
                "修复缺失或损坏的文件",
                "打开版本文件夹"
            };
            var pick = MsgBox.Select("修改版本 · " + version.Id,
                "当前构成：" + detail.McVersion + " · " + detail.LoaderLabel, options);
            if (pick < 0) return;

            switch (pick)
            {
                case 0:
                    await RenameVersionAsync(version);
                    break;
                case 1:
                    await ChangeLoaderAsync(version, detail);
                    break;
                case 2:
                    await RepairVersionAsync(version);
                    break;
                case 3:
                    OpenVersionFolder_Click(null, null);
                    break;
            }
        }

        private async Task RenameVersionAsync(McVersion version)
        {
            var name = MsgBox.Input("重命名版本",
                "版本文件夹、JSON 与 jar 会一起改名，存档和 Mod 不会丢。\n\n新名字：", version.Id);
            if (name == null) return;
            name = name.Trim();
            if (name.Length == 0 || name == version.Id) return;

            if (!VersionEditor.Rename(version, name, out var error))
            {
                MsgBox.Warn(error, "重命名失败");
                return;
            }
            await RefreshInstalledAsync();
            SelectVersion(name);
            SetupHint.Text = "已重命名为 " + name;
            Notify.Success("已重命名为 " + name);
        }

        private async Task RepairVersionAsync(McVersion version)
        {
            SetupHint.Text = "正在校验文件…";
            List<string> missing;
            try
            {
                missing = await Task.Run(() => VersionIntegrity.Check(version));
            }
            catch (Exception ex)
            {
                SetupHint.Text = "校验失败";
                MsgBox.Error(ex.Message, "校验失败");
                return;
            }

            if (missing.Count == 0)
            {
                SetupHint.Text = "文件完整";
                MsgBox.Info("没有发现缺失或损坏的文件，这个版本可以直接启动。", "文件完整");
                return;
            }

            if (!MsgBox.Confirm("检测到 " + missing.Count + " 个文件缺失或损坏：\n\n" +
                                VersionIntegrity.Describe(missing, 6) +
                                "\n\n开始修复？修复会重新下载这些文件，已有的文件会自动跳过。", "修复版本"))
                return;

            var task = TaskCenter.Begin("修复 " + version.Id);
            SetupHint.Text = "正在修复…";
            try
            {
                var progress = new Progress<InstallProgress>(p =>
                {
                    SetupHint.Text = p.Stage;
                    TaskCenter.Report(task, p.Percent, "修复中", string.IsNullOrEmpty(p.Detail) ? p.Stage : p.Stage + " · " + p.Detail);
                });
                await VersionIntegrity.RepairAsync(version, progress, task.Token);
                TaskCenter.Complete(task, "修复完成");
                SetupHint.Text = "修复完成";
                Notify.Success("已修复 " + missing.Count + " 个文件");
            }
            catch (OperationCanceledException)
            {
                TaskCenter.Fail(task, "用户取消");
                SetupHint.Text = "已取消修复";
            }
            catch (Exception ex)
            {
                TaskCenter.Fail(task, ex.Message);
                SetupHint.Text = "修复失败";
                Log.Error(ex, "修复版本失败");
                MsgBox.Error(ex.Message, "修复失败");
            }
        }

        private async Task ChangeLoaderAsync(McVersion version, VersionDetail detail)
        {
            var names = new List<string> { "Fabric", "Quilt", "Forge", "NeoForge", "OptiFine（本地 jar）" };
            var types = new[]
            {
                LoaderInstaller.Fabric, LoaderInstaller.Quilt, LoaderInstaller.Forge,
                LoaderInstaller.NeoForge, LoaderInstaller.OptiFine
            };

            var pick = MsgBox.Select("更换 / 添加加载器",
                "当前：" + detail.McVersion + " · " + detail.LoaderLabel + "\n\n" +
                "会先安装「原版 + 新加载器」的版本，再把存档、Mod 与配置迁过去，最后把旧版本目录移入回收站。",
                names);
            if (pick < 0) return;
            var type = types[pick];

            string optifineJar = null;
            if (type == LoaderInstaller.OptiFine)
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "OptiFine 安装包|*.jar", Title = "选择 OptiFine 安装包" };
                if (dlg.ShowDialog(this) != true) return;
                optifineJar = dlg.FileName;
            }

            string loaderVersion = null;
            if (type != LoaderInstaller.OptiFine)
            {
                SetupHint.Text = "正在获取版本列表…";
                List<string> versions;
                try
                {
                    versions = type == LoaderInstaller.Fabric ? await LoaderInstaller.GetFabricLoadersAsync(detail.McVersion)
                        : type == LoaderInstaller.Quilt ? await LoaderInstaller.GetQuiltLoadersAsync(detail.McVersion)
                        : type == LoaderInstaller.NeoForge ? await LoaderInstaller.GetNeoForgeVersionsAsync(detail.McVersion)
                        : await LoaderInstaller.GetForgeVersionsAsync(detail.McVersion);
                }
                catch (Exception ex)
                {
                    SetupHint.Text = "获取失败";
                    Log.Error(ex, "获取加载器版本失败");
                    MsgBox.Error(ex.Message, "获取加载器版本失败");
                    return;
                }
                if (versions.Count == 0)
                {
                    SetupHint.Text = "没有可用版本";
                    MsgBox.Warn("Minecraft " + detail.McVersion + " 没有可用的 " + names[pick] + " 版本。", "没有可用版本");
                    return;
                }

                var defaultIndex = 0;
                if (type == detail.Loader)
                {
                    var hit = versions.FindIndex(v => string.Equals(v, detail.LoaderVersion, StringComparison.OrdinalIgnoreCase));
                    if (hit >= 0) defaultIndex = hit;
                }
                var vi = MsgBox.Select("选择 " + names[pick] + " 版本",
                    "为 Minecraft " + detail.McVersion + " 选择加载器版本：", versions, defaultIndex);
                if (vi < 0) return;
                loaderVersion = versions[vi];
            }

            var target = names[pick] + (string.IsNullOrEmpty(loaderVersion) ? "" : " " + loaderVersion);
            if (!MsgBox.Confirm(
                "将重建版本 " + version.Id + "：\n\n" +
                "· 新组合：" + detail.McVersion + " + " + target + "\n" +
                "· 存档、Mod、资源包、配置会迁移到新版本\n" +
                "· 旧版本目录移入回收站（可还原）\n\n" +
                "风险：未开启版本隔离时，旧版本里的 Mod 可能与新加载器不兼容；第三方工具改过的版本文件可能丢失。继续吗？",
                "确认重建版本"))
                return;

            var task = TaskCenter.Begin("重建 " + version.Id);
            SetupHint.Text = "正在重建…";
            try
            {
                var progress = new Progress<InstallProgress>(p =>
                {
                    SetupHint.Text = p.Stage + (string.IsNullOrEmpty(p.Detail) ? "" : " · " + p.Detail);
                    TaskCenter.Report(task, p.Percent, p.Stage, p.Detail);
                });
                var newId = await VersionEditor.RebuildAsync(version, type, loaderVersion, optifineJar, progress, task.Token);
                TaskCenter.Complete(task, newId);
                await RefreshInstalledAsync();
                SelectVersion(newId);
                SetupHint.Text = "已重建为 " + newId;
                Notify.Success("版本已重建：" + newId);
            }
            catch (OperationCanceledException)
            {
                TaskCenter.Fail(task, "用户取消");
                SetupHint.Text = "已取消重建";
            }
            catch (Exception ex)
            {
                TaskCenter.Fail(task, ex.Message);
                SetupHint.Text = "重建失败";
                Log.Error(ex, "重建版本失败");
                MsgBox.Error(ex.Message, "重建版本失败");
            }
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
                var path = await ModpackExporter.ExportAsync(_currentVersion, dialog.FileName, _currentVersion.Id, "1.0.0", progress, task.Token);
                TaskCenter.Complete(task, path);
                SetupHint.Text = "已导出";
                Log.Info("整合包导出完成：" + path);
                try { Process.Start("explorer.exe", "/select,\"" + path + "\""); } catch { }
            }
            catch (OperationCanceledException)
            {
                TaskCenter.Fail(task, "用户取消");
                SetupHint.Text = "已取消导出";
            }
            catch (Exception ex)
            {
                TaskCenter.Fail(task, ex.Message);
                SetupHint.Text = "导出失败";
                Log.Error(ex, "导出整合包失败");
                MsgBox.Error(ex.Message, "导出失败");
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
                var shown = ModService.Search(mods, ModSearch.Text);
                ModList.ItemsSource = shown;
                var enabled = mods.Count(m => m.Enabled);
                ModStatus.Text = $"{mods.Count} 个文件（启用 {enabled} / 禁用 {mods.Count - enabled}）" +
                                 (shown.Count != mods.Count ? $"，搜索到 {shown.Count} 个" : "");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "加载 Mod 列表失败");
                ModStatus.Text = "加载失败：" + ex.Message;
            }
        }

        private void ModSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded || _localMods == null) return;
            ModList.ItemsSource = ModService.Search(_localMods, ModSearch.Text);
        }

        private void ModInstall_Click(object sender, RoutedEventArgs e)
        {
            if (_currentVersion == null) { ModStatus.Text = "先选择一个已安装的版本"; return; }
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Mod 文件|*.jar;*.litemod|所有文件|*.*",
                Multiselect = true,
                Title = "选择要安装的 Mod"
            };
            if (dlg.ShowDialog(this) != true) return;
            var count = ModService.InstallFiles(dlg.FileNames, _currentVersion);
            LoadMods();
            ModStatus.Text = $"已安装 {count} 个 Mod（同名文件已跳过）";
        }

        private void ModEnable_Click(object sender, RoutedEventArgs e) => ToggleMods(true);
        private void ModDisable_Click(object sender, RoutedEventArgs e) => ToggleMods(false);

        private void ToggleMods(bool enabled)
        {
            var selected = ModList.SelectedItems.OfType<LocalMod>().ToList();
            if (selected.Count == 0) return;
            var errors = new List<string>();
            foreach (var mod in selected)
            {
                try { ModService.SetEnabled(mod, enabled); }
                catch (Exception ex) { errors.Add(Path.GetFileName(mod.FullPath) + "：" + ex.Message); }
            }
            LoadMods();
            if (errors.Count > 0)
                MsgBox.Warn(string.Join("\n\n", errors), "部分操作未完成");
        }

        private void ModDelete_Click(object sender, RoutedEventArgs e)
        {
            var selected = ModList.SelectedItems.OfType<LocalMod>().ToList();
            if (selected.Count == 0) return;
            var permanent = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            var hint = permanent ? "Shift 永久删除：不进回收站，无法恢复。" : "将送入回收站，可恢复。";
            if ((!MsgBox.Confirm($"确定删除选中的 {selected.Count} 个 Mod？\n\n{hint}", "删除 Mod"))) return;
            var errors = new List<string>();
            foreach (var mod in selected)
            {
                try { ModService.Delete(mod, permanent); }
                catch (Exception ex) { errors.Add(Path.GetFileName(mod.FullPath) + "：" + ex.Message); }
            }
            LoadMods();
            if (errors.Count > 0)
                MsgBox.Error(string.Join("\n\n", errors), "部分删除失败");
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

            if (selected.Count >= 15 && (!MsgBox.Confirm($"一次更新 {selected.Count} 个 Mod，失败风险较高，且部分 Mod 可能不兼容更新后的版本。\n\n确定继续？", "批量更新提醒"))) return;

            var ok = 0;
            foreach (var mod in selected)
            {
                try
                {
                    var update = mod.Update;
                    if (string.IsNullOrEmpty(update?.DownloadUrl)) continue;
                    ModStatus.Text = $"正在更新 {mod.Name} → {update.VersionNumber}…";
                    await ModService.UpdateAsync(mod, update,
                        new Progress<string>(text => ModStatus.Text = text));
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
        /// <summary>恢复账号 / 自动保存回写时抑制 TextChanged，避免循环。</summary>
        private bool _suppressOfflineSync;
        private DispatcherTimer _offlineNameTimer;

        /// <summary>昵称输入后自动保存，不再需要点「离线登录」按钮。</summary>
        private void OfflineName_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressOfflineSync || _loginTab != "offline") return;
            if (_offlineNameTimer == null)
            {
                _offlineNameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
                _offlineNameTimer.Tick += (s, a) => { _offlineNameTimer.Stop(); ApplyOfflineName(false); };
            }
            _offlineNameTimer.Stop();
            _offlineNameTimer.Start();
        }

        /// <summary>把当前昵称落成离线账号。silent 时不弹错误框（打字过程中自动保存）。</summary>
        private bool ApplyOfflineName(bool showError = true)
        {
            try
            {
                var name = string.IsNullOrWhiteSpace(OfflineName.Text) ? "Steve" : OfflineName.Text.Trim();
                var valid = name.Length > 0 && name.Length <= 16 &&
                            name.All(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                                          (c >= '0' && c <= '9') || c == '_');
                if (!valid)
                {
                    if (showError) MsgBox.Warn("昵称只能用 1~16 位英文、数字或下划线。", "昵称不合法");
                    return false;
                }
                _account = Auth.CreateOffline(name);
                SaveAccount(_account);
                UpdateAccountUi();
                Log.Info("离线账号已保存：" + name);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "保存离线账号失败");
                if (showError) MsgBox.Warn(ex.Message, "离线登录失败");
                return false;
            }
        }

        private void RestoreAccount()
        {
            _account = Config.Current.Accounts.LastOrDefault();
            _loginTab = _account == null ? "offline"
                : _account.IsMs ? "ms"
                : _account.IsExternal ? "external" : "offline";
            UpdateAccountUi();
            if (!string.IsNullOrEmpty(App.AutoLoginTab)) _loginTab = App.AutoLoginTab;
            _suppressOfflineSync = true;
            OfflineName.Text = _account != null && !_account.IsMs && !_account.IsExternal ? _account.Name : "Steve";
            _suppressOfflineSync = false;
            AuthServerBox.Text = Config.Current.AuthServer ?? "";
            AuthTypeBox.SelectedIndex = string.Equals(Config.Current.AuthType, "nide", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            UpdateTabs();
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

        private void TabExternal_Click(object sender, RoutedEventArgs e)
        {
            _loginTab = "external";
            UpdateTabs();
        }

        private void UpdateTabs()
        {
            // 只保留正版 / 离线两种登录；外置登录已下线
            var mode = Math.Max(0, Math.Min(1, Config.Current.ServerLogin));
            var allowMs = mode == 0 || mode == 1;
            var allowOffline = mode == 0;
            var allowExternal = false;

            if (_loginTab == "external") _loginTab = allowMs ? "ms" : "offline";
            if ((_loginTab == "ms" && !allowMs) || (_loginTab == "offline" && !allowOffline))
                _loginTab = allowMs ? "ms" : "offline";

            TabMs.Visibility = allowMs ? Visibility.Visible : Visibility.Collapsed;
            TabOffline.Visibility = allowOffline ? Visibility.Visible : Visibility.Collapsed;
            TabExternal.Visibility = allowExternal ? Visibility.Visible : Visibility.Collapsed;

            var ms = _loginTab == "ms";
            var external = _loginTab == "external";
            MsPanel.Visibility = ms ? Visibility.Visible : Visibility.Collapsed;
            OfflinePanel.Visibility = !ms && !external ? Visibility.Visible : Visibility.Collapsed;
            ExternalPanel.Visibility = external ? Visibility.Visible : Visibility.Collapsed;
            StyleSegment(TabMs, ms);
            StyleSegment(TabOffline, !ms && !external);
            StyleSegment(TabExternal, external);
        }

        /// <summary>分段控件的选中态：靠 Tag 交给 ControlTemplate，别直接改 Background（会盖掉触发器）。</summary>
        private static void StyleSegment(Button button, bool active)
        {
            button.Tag = active ? "1" : null;
        }

        private static void StyleTab(Button button, bool active)
        {
            button.Tag = active ? "1" : null;
        }

        private void UpdateAccountUi()
        {
            var isMs = _account != null && _account.IsMs;
            SkinButton.Visibility = isMs ? Visibility.Visible : Visibility.Collapsed;
            if (isMs)
            {
                AvatarName.Text = _account.Name;
                AvatarSub.Text = "微软账号 · " + _account.Uuid;
                MsAction.Content = "退出登录";
                LoadMsAvatar(_account.Uuid);
            }
            else if (_account != null && _account.IsExternal)
            {
                AvatarName.Text = _account.Name;
                AvatarSub.Text = (_account.IsNide ? "Nide" : "外置登录") + " · " +
                                 (!string.IsNullOrEmpty(_account.ServerUrl) ? _account.ServerUrl : "皮肤站");
                MsAction.Content = "登录";
                AvatarImage.Source = SkinService.DefaultHead(_account.Uuid, 108);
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
            _ = Task.Run(async () =>
            {
                var head = await SkinService.MicrosoftHeadAsync(uuid, 108);
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (head != null) AvatarImage.Source = head;
                }));
            });
        }

        // ---------- 皮肤与披风（§6.7 / §6.8） ----------

        private SkinService.SkinProfile _skinProfile;
        private string _skinPickedFile;
        private string _skinPreviewFile;
        private bool _skinBusy;

        private void SkinButton_Click(object sender, RoutedEventArgs e)
        {
            if (_account == null || !_account.IsMs)
            {
                MsgBox.Info("只有正版（微软）账号可以在启动器内更换皮肤。\n\n外置登录请到对应皮肤站的衣柜页更换。", "皮肤与披风");
                return;
            }

            _skinPickedFile = null;
            _skinPreviewFile = null;
            _skinProfile = null;
            SkinFileBox.Text = "";
            SkinStatus.Text = "";
            SkinAccountText.Text = _account.Name + " · " + _account.Uuid;
            SkinModelCombo.SelectedIndex = 0;
            CapeCombo.Items.Clear();
            CapeHint.Text = "正在读取披风列表…";
            SkinBodyImage.Source = null;
            SkinHeadImage.Source = null;
            SkinOverlay.Visibility = Visibility.Visible;

            var card = SkinCard;
            card.Opacity = 0;
            card.RenderTransform = new ScaleTransform(0.97, 0.97);
            card.BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            var scale = (ScaleTransform)card.RenderTransform;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0.97, 1, TimeSpan.FromMilliseconds(160)));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0.97, 1, TimeSpan.FromMilliseconds(160)));

            _ = LoadSkinAsync(false);
        }

        private void SkinOverlay_Click(object sender, MouseButtonEventArgs e)
        {
            CloseSkinPanel();
        }

        private void SkinClose_Click(object sender, RoutedEventArgs e)
        {
            CloseSkinPanel();
        }

        private void CloseSkinPanel()
        {
            if (SkinOverlay.Visibility != Visibility.Visible) return;
            SkinOverlay.Visibility = Visibility.Collapsed;
            SkinBodyImage.Source = null;
            SkinHeadImage.Source = null;
            _skinProfile = null;
            _skinPreviewFile = null;
        }

        /// <summary>取一个可用的 Minecraft 令牌；令牌过期或 401 时用 refresh_token 换新的。</summary>
        private async Task<string> EnsureMsTokenAsync(bool force)
        {
            var account = _account;
            if (account == null || !account.IsMs) throw new Exception("当前不是正版账号。");

            var expired = account.ExpiresAt > 0 &&
                          DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= account.ExpiresAt;
            if (!force && !expired) return account.AccessToken;

            var clientId = Config.Current.MsClientId;
            if (string.IsNullOrWhiteSpace(account.RefreshToken) || string.IsNullOrWhiteSpace(clientId))
                throw new SkinService.TokenExpiredException("登录状态已失效，请重新登录微软账号。");

            Log.Info("皮肤：刷新微软登录令牌");
            var (msToken, refresh) = await Auth.RefreshMsTokenAsync(clientId, account.RefreshToken);
            var fresh = await Auth.CompleteMicrosoftLoginAsync(clientId, msToken, refresh);
            _account = fresh;
            SaveAccount(fresh);
            UpdateAccountUi();
            return fresh.AccessToken;
        }

        /// <summary>先按现有令牌调用；401 时刷新令牌重试一次（§6.7 / §6.8 的强制重登）。</summary>
        private async Task<T> WithMsTokenAsync<T>(Func<string, Task<T>> action)
        {
            var token = await EnsureMsTokenAsync(false);
            try
            {
                return await action(token);
            }
            catch (SkinService.TokenExpiredException)
            {
                Log.Warn("皮肤接口返回 401，刷新令牌后重试");
                token = await EnsureMsTokenAsync(true);
                return await action(token);
            }
        }

        private async Task LoadSkinAsync(bool forceToken)
        {
            if (_account == null || !_account.IsMs) return;
            try
            {
                SetSkinStatus("正在读取皮肤与披风…");
                var profile = await WithMsTokenAsync(t => SkinService.GetProfileAsync(t));
                if (profile == null) throw new Exception("无法读取账号资料。");

                _skinProfile = profile;
                SkinModelCombo.SelectedIndex =
                    string.Equals(profile.Variant, "slim", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                FillCapes(profile);

                var file = await SkinService.DownloadSkinAsync(profile.SkinUrl);
                if (!string.IsNullOrEmpty(file))
                {
                    ShowSkinPreview(file, SkinModelCombo.SelectedIndex == 1);
                    SetSkinStatus("");
                }
                else
                {
                    ShowDefaultSkin();
                    SetSkinStatus("这个账号还没有自定义皮肤。");
                }
                if (forceToken) Log.Info("皮肤：令牌已刷新");
            }
            catch (SkinService.TokenExpiredException ex)
            {
                Log.Warn("皮肤：令牌失效 " + ex.Message);
                SetSkinStatus(ex.Message);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "读取皮肤失败");
                SetSkinStatus("读取失败：" + ex.Message);
            }
        }

        private void FillCapes(SkinService.SkinProfile profile)
        {
            CapeCombo.Items.Clear();
            CapeCombo.Items.Add("不显示披风");

            var selected = 0;
            foreach (var cape in profile.Capes)
            {
                CapeCombo.Items.Add(cape.Name);
                if (cape.IsActive) selected = CapeCombo.Items.Count - 1;
            }
            CapeCombo.SelectedIndex = selected;

            CapeHint.Text = profile.Capes.Count == 0
                ? "这个账号还没有任何披风。迁移账号、参加 MineCon 等官方活动可以获得披风。"
                : "共 " + profile.Capes.Count + " 件披风，选择后点「应用」立即生效。";
        }

        private void ShowSkinPreview(string file, bool slim)
        {
            _skinPreviewFile = file;
            SkinVariantText.Text = slim ? "纤细模型（Alex）" : "经典模型（Steve）";
            SkinBodyImage.Source = SkinService.RenderBody(file, 12, slim);
            SkinHeadImage.Source = SkinService.RenderHead(file, 92);
        }

        /// <summary>切换经典/纤细时按同一张图重新渲染（手臂宽度不同）。</summary>
        private void SkinModelChanged(object sender, SelectionChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(_skinPreviewFile)) return;
            ShowSkinPreview(_skinPreviewFile, SkinModelCombo.SelectedIndex == 1);
        }

        private void ShowDefaultSkin()
        {
            var name = SkinService.DefaultSkinName(_account?.Uuid ?? "");
            var file = Path.Combine(Paths.Base, "Assets", "Skins", name + ".png");
            ShowSkinPreview(file, string.Equals(name, "Alex", StringComparison.OrdinalIgnoreCase));
        }

        private void SetSkinStatus(string text)
        {
            SkinStatus.Text = text ?? "";
        }

        private void SkinPick_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "皮肤图片|*.png",
                Title = "选择皮肤文件"
            };
            if (dialog.ShowDialog(this) != true) return;

            var error = SkinService.ValidateSkinFile(dialog.FileName);
            if (error != null)
            {
                MsgBox.Warn(error, "皮肤文件不可用");
                return;
            }

            _skinPickedFile = dialog.FileName;
            SkinFileBox.Text = dialog.FileName;
            ShowSkinPreview(dialog.FileName, SkinModelCombo.SelectedIndex == 1);
            SetSkinStatus("已选择本地皮肤，点「上传到 Mojang」生效。");
        }

        private async void SkinUpload_Click(object sender, RoutedEventArgs e)
        {
            if (_skinBusy) return;
            if (_account == null || !_account.IsMs) return;

            var file = _skinPickedFile;
            if (string.IsNullOrEmpty(file) || !File.Exists(file))
            {
                MsgBox.Info("请先点「选择…」挑一张皮肤图片。", "更换皮肤");
                return;
            }
            var error = SkinService.ValidateSkinFile(file);
            if (error != null)
            {
                MsgBox.Warn(error, "皮肤文件不可用");
                return;
            }

            _skinBusy = true;
            var slim = SkinModelCombo.SelectedIndex == 1;
            try
            {
                SetSkinStatus("正在上传，请稍候…");
                var profile = await WithMsTokenAsync(t => SkinService.UploadSkinAsync(t, file, slim));
                _skinProfile = profile;
                FillCapes(profile);

                SkinService.Invalidate(_account.Uuid);
                if (!string.IsNullOrEmpty(profile.SkinUrl)) Cache.RemoveImage(profile.SkinUrl);

                ShowSkinPreview(file, slim);
                SetSkinStatus("皮肤已更新，重新进入游戏即可看到效果。");
                Notify.Show("皮肤已更新，重新进入游戏后生效", NotifyKind.Success);
                LoadMsAvatar(_account.Uuid);
                Log.Info($"皮肤已上传：{Path.GetFileName(file)}（{(slim ? "slim" : "classic")}）");
            }
            catch (SkinService.TokenExpiredException ex)
            {
                Log.Warn("上传皮肤：令牌失效");
                MsgBox.Warn(ex.Message, "上传失败");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "上传皮肤失败");
                MsgBox.Warn(ex.Message, "上传失败");
                SetSkinStatus("上传失败：" + ex.Message);
            }
            finally
            {
                _skinBusy = false;
            }
        }

        private async void SkinReset_Click(object sender, RoutedEventArgs e)
        {
            if (_skinBusy || _account == null || !_account.IsMs) return;

            _skinBusy = true;
            try
            {
                SetSkinStatus("正在恢复默认皮肤…");
                var temp = Path.Combine(Path.GetTempPath(), "YCL-TransparentSkin.png");
                WriteTransparentSkin(temp);

                var slim = SkinModelCombo.SelectedIndex == 1;
                var profile = await WithMsTokenAsync(t => SkinService.UploadSkinAsync(t, temp, slim));
                _skinProfile = profile;
                FillCapes(profile);

                SkinService.Invalidate(_account.Uuid);
                if (!string.IsNullOrEmpty(profile.SkinUrl)) Cache.RemoveImage(profile.SkinUrl);

                ShowDefaultSkin();
                SetSkinStatus("已恢复默认皮肤。");
                LoadMsAvatar(_account.Uuid);
                Log.Info("已恢复默认皮肤");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "恢复默认皮肤失败");
                MsgBox.Warn(ex.Message, "恢复失败");
                SetSkinStatus("恢复失败：" + ex.Message);
            }
            finally
            {
                _skinBusy = false;
            }
        }

        /// <summary>生成一张 64×64 全透明皮肤，上传后效果等于不穿皮肤。</summary>
        private static void WriteTransparentSkin(string path)
        {
            var bitmap = new WriteableBitmap(64, 64, 96, 96, PixelFormats.Bgra32, null);
            bitmap.WritePixels(new Int32Rect(0, 0, 64, 64), new byte[64 * 64 * 4], 64 * 4, 0);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(path)) encoder.Save(stream);
        }

        private async void CapeRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (_skinBusy) return;
            _skinBusy = true;
            try
            {
                await LoadSkinAsync(false);
            }
            finally
            {
                _skinBusy = false;
            }
        }

        private async void CapeApply_Click(object sender, RoutedEventArgs e)
        {
            if (_skinBusy || _account == null || !_account.IsMs) return;

            var index = CapeCombo.SelectedIndex;
            if (index < 0) return;

            string capeId = null;
            string capeName = "不显示披风";
            if (index > 0)
            {
                var cape = _skinProfile?.Capes.ElementAtOrDefault(index - 1);
                if (cape == null) return;
                capeId = cape.Id;
                capeName = cape.Name;
            }

            _skinBusy = true;
            try
            {
                SetSkinStatus(capeId == null ? "正在隐藏披风…" : "正在装备披风…");
                await WithMsTokenAsync(async t =>
                {
                    await SkinService.SetCapeAsync(t, capeId);
                    return true;
                });

                if (_skinProfile != null)
                    foreach (var cape in _skinProfile.Capes)
                        cape.IsActive = capeId != null && string.Equals(cape.Id, capeId, StringComparison.Ordinal);

                SetSkinStatus(capeId == null ? "已隐藏披风。" : "已装备披风：" + capeName);
                Notify.Show("披风已更新：" + capeName, NotifyKind.Success);
            }
            catch (SkinService.TokenExpiredException ex)
            {
                Log.Warn("设置披风：令牌失效");
                MsgBox.Warn(ex.Message, "披风设置失败");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "设置披风失败");
                MsgBox.Warn(ex.Message, "披风设置失败");
                SetSkinStatus("设置失败：" + ex.Message);
            }
            finally
            {
                _skinBusy = false;
            }
        }

        private void MsAction_Click(object sender, RoutedEventArgs e)
        {
            if (_account != null && _account.IsMs)
            {
                if ((!MsgBox.Confirm("确定退出当前微软账号？", "退出登录")))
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
            // 界面已去掉这个按钮；保留入口供自定义主页事件调用
            ApplyOfflineName();
        }

        private async void ExternalLogin_Click(object sender, RoutedEventArgs e)
        {
            var server = string.IsNullOrWhiteSpace(AuthServerBox.Text) ? Config.Current.AuthServer : AuthServerBox.Text.Trim();
            var type = AuthTypeBox.SelectedIndex == 1 ? "nide" : "authlib";
            var user = AuthUserBox.Text.Trim();
            var pass = AuthPassBox.Password;
            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
            {
                MsgBox.Info("请填写皮肤站账号和密码。", "外置登录");
                return;
            }

            try
            {
                Config.Current.AuthServer = server;
                Config.Current.AuthType = type;
                Config.Save();

                var account = await AuthlibService.LoginAsync(server, type, user, pass);
                _account = account;
                SaveAccount(account);
                _loginTab = "external";
                AuthPassBox.Password = "";
                AuthServerBox.Text = account.ServerUrl;
                UpdateAccountUi();
                UpdateTabs();
                Log.Info($"外置登录成功：{account.Name}（{account.ServerUrl}）");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "外置登录失败");
                MsgBox.Warn(ex.Message, "外置登录失败");
            }
        }

        private async void MsLogin_Click(object sender, RoutedEventArgs e)
        {
            var clientId = Config.Current.MsClientId;
            if (string.IsNullOrWhiteSpace(clientId))
            {
                MsgBox.Info("还没有填写微软登录的 ClientId。\n\n请到「设置」页填写 Azure 应用的「应用程序(客户端) ID」，保存后再试。\n\n如果只想玩单机，用「离线登录」即可。", "缺少 ClientId");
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
                MsgBox.Warn(ex.Message, "微软登录失败");
            }
            finally
            {
                dialog?.Close();
                _loginCts?.Dispose();
                _loginCts = null;
            }
        }

        private MsLoginDialog CreateCodeWindow(DeviceCodeInfo code, CancellationTokenSource cts)
        {
            return new MsLoginDialog(code, cts) { Owner = this };
        }

        /// <summary>--mslogin：用示例代码显示正版登录窗口，只做界面自检，不发起网络请求。</summary>
        public void ShowMsLoginPreview()
        {
            var code = new DeviceCodeInfo
            {
                UserCode = "KSLKPHU8",
                VerificationUri = "https://www.microsoft.com/link",
                Interval = 5,
                ExpiresIn = 900
            };
            new MsLoginDialog(code, null) { Owner = this }.Show();
        }

        private void SaveAccount(Account account)
        {
            Config.Current.Accounts.RemoveAll(a =>
                string.Equals(a.Type, account.Type, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.Name, account.Name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.ServerUrl ?? "", account.ServerUrl ?? "", StringComparison.OrdinalIgnoreCase));
            Config.Current.Accounts.Add(account);
            Config.Save();
        }

        // ---------- 版本列表 ----------
        private async Task RefreshInstalledAsync()
        {
            _installed = await Task.Run(() => VersionService.ScanInstalled());
            var items = _installed.Select(v => VersionItem.FromVersion(v, true)).ToList();
            VersionSelectList.ItemsSource = items;
            if (VersionCountText != null) VersionCountText.Text = items.Count == 0 ? "（空）" : $"共 {items.Count} 个";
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

        /// <summary>带加载指示的版本扫描（§4.5 MyLoading）；至少显示 350ms，避免闪一下。</summary>
        private async Task RefreshWithLoadingAsync()
        {
            if (VersionLoading == null)
            {
                await RefreshInstalledAsync();
                return;
            }

            VersionLoading.PageLoaderInit("正在扫描版本…");
            VersionLoading.PageLoaderRestart();
            var watch = Stopwatch.StartNew();
            try
            {
                await RefreshInstalledAsync();
            }
            finally
            {
                var wait = 350 - (int)watch.ElapsedMilliseconds;
                if (wait > 0) await Task.Delay(wait);
                VersionLoading.LoaderExit();
            }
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
            if (Launcher.AnyGameRunning)
            {
                if ((!MsgBox.YesNo("游戏正在运行，确定要结束它吗？\n未保存的游戏进度会丢失。", "结束游戏"))) return;
                var killed = Launcher.KillAll();
                LaunchSubText.Text = killed > 0 ? "已结束游戏" : "没有找到运行中的游戏进程";
                await Task.Delay(800);
                UpdateLaunchButtonState();
                return;
            }
            await DoLaunchAsync(_currentVersion);
        }

        /// <summary>游戏运行期间把启动按钮切换成「结束游戏」（文档 §9.1）。</summary>
        private void UpdateLaunchButtonState()
        {
            if (Launcher.AnyGameRunning)
            {
                LaunchMainText.Text = "结束游戏";
                LaunchSubText.Text = _currentVersion == null ? "游戏正在运行" : "正在运行 · " + _currentVersion.Id;
            }
            else if (LaunchMainText.Text == "结束游戏" || LaunchMainText.Text == "已启动")
            {
                LaunchMainText.Text = "启动游戏";
                LaunchSubText.Text = _currentVersion == null ? "未选择版本" : _currentVersion.Id;
            }
            if (EndGameButton != null)
                EndGameButton.Visibility = Launcher.AnyGameRunning ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Esc：启动中取消启动，副页返回上级（文档 §2.5）
            if (e.Key == Key.Escape)
            {
                if (SkinOverlay.Visibility == Visibility.Visible)
                {
                    CloseSkinPanel();
                    e.Handled = true;
                    return;
                }
                if (Volatile.Read(ref _launching) == 1)
                {
                    try { _launchCts?.Cancel(); } catch (ObjectDisposedException) { }
                    LaunchSubText.Text = "正在取消启动…";
                    e.Handled = true;
                }
                else if (PageVersionSelect.Visibility == Visibility.Visible)
                {
                    ShowPage(PageLaunch);
                    e.Handled = true;
                }
                return;
            }

            // Enter：启动页直接开游戏（焦点在输入控件时不抢）
            if (e.Key == Key.Enter)
            {
                if (SkinOverlay.Visibility == Visibility.Visible) return;
                if (PageLaunch.Visibility == Visibility.Visible && !IsTextInputFocused())
                {
                    if (LaunchButton.IsEnabled) { Launch_Click(LaunchButton, null); e.Handled = true; }
                }
                return;
            }

            // F5：刷新当前页（文档 §2.5 IRefreshable）
            if (e.Key == Key.F5)
            {
                RefreshCurrentPage();
                e.Handled = true;
                return;
            }

            // F11：最大化 / 还原（文档 §2.5）
            if (e.Key == Key.F11)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                e.Handled = true;
                return;
            }

            // F12：强制显示被「功能隐藏」的页面（文档 §5.4）
            if (e.Key == Key.F12)
            {
                ToggleForceNav();
                e.Handled = true;
            }
        }

        /// <summary>鼠标侧键返回上级（文档 §2.5）。</summary>
        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.XButton1 && e.ChangedButton != MouseButton.XButton2) return;
            if (PageVersionSelect.Visibility == Visibility.Visible)
            {
                ShowPage(PageLaunch);
                e.Handled = true;
            }
            else if (PageVersionSetup.Visibility == Visibility.Visible)
            {
                ShowPage(PageLaunch);
                e.Handled = true;
            }
            else if (ResourceDetailPane != null && ResourceDetailPane.Visibility == Visibility.Visible)
            {
                ResBack_Click(null, null);
                e.Handled = true;
            }
        }

        /// <summary>焦点是否在会吃掉按键的输入控件里。</summary>
        private static bool IsTextInputFocused()
        {
            var focused = Keyboard.FocusedElement as DependencyObject;
            while (focused != null)
            {
                if (focused is TextBox || focused is PasswordBox || focused is ComboBox || focused is ListBox)
                    return true;
                focused = VisualTreeHelper.GetParent(focused);
            }
            return false;
        }

        /// <summary>F5 刷新当前可见页面。</summary>
        private async void RefreshCurrentPage()
        {
            try
            {
                if (PageVersionSelect.Visibility == Visibility.Visible)
                {
                    await RefreshInstalledAsync();
                    Notify.Info("版本列表已刷新");
                }
                else if (PageSaves.Visibility == Visibility.Visible)
                {
                    LoadSaves();
                    Notify.Info("存档列表已刷新");
                }
                else if (PageTasks.Visibility == Visibility.Visible)
                {
                    RefreshTaskSummary();
                    Notify.Info("任务列表已刷新");
                }
                else if (PageLaunch.Visibility == Visibility.Visible)
                {
                    await RefreshInstalledAsync();
                    if (PageVersionSetup.Visibility == Visibility.Visible) LoadVersionSetup();
                    Notify.Info("已刷新");
                }
                else if (PageDownload.Visibility == Visibility.Visible)
                {
                    if (_currentVersion != null) LoadMods();
                    Notify.Info("已刷新");
                }
                else if (PageSettings.Visibility == Visibility.Visible)
                {
                    LoadSettingsToUi();
                    Notify.Info("设置已重新读取");
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "刷新页面失败");
                Notify.Error("刷新失败：" + ex.Message);
            }
        }

        // ---------- 拖放（文档 §2.6） ----------

        private static bool HasExt(string path, params string[] exts)
        {
            return path != null && exts.Any(x => path.EndsWith(x, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsModLike(string path)
        {
            return HasExt(path, ".jar", ".litemod", ".disabled", ".old");
        }

        private static bool IsPackLike(string path)
        {
            return HasExt(path, ".zip", ".mrpack");
        }

        private static bool IsLogLike(string path)
        {
            return HasExt(path, ".log", ".txt");
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = DragDropEffects.None;
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0)
                {
                    if (files.All(IsModLike)) e.Effects = DragDropEffects.Copy;
                    else if (files.Length == 1 && IsPackLike(files[0])) e.Effects = DragDropEffects.Copy;
                    else if (files.All(IsLogLike)) e.Effects = DragDropEffects.Copy;
                    else if (HasExt(files[0], ".xaml")) e.Effects = DragDropEffects.Copy;
                }
            }
            else if (e.Data.GetDataPresent(DataFormats.Text))
            {
                var text = e.Data.GetData(DataFormats.Text) as string;
                if (text != null && text.TrimStart().StartsWith("authlib-injector:yggdrasil-server:",
                        StringComparison.OrdinalIgnoreCase))
                    e.Effects = DragDropEffects.Copy;
            }
            e.Handled = true;
        }

        private async void Window_Drop(object sender, DragEventArgs e)
        {
            e.Handled = true;

            // 1. 认证服务器文本：authlib-injector:yggdrasil-server:<url>
            if (e.Data.GetDataPresent(DataFormats.Text) && !e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var text = (e.Data.GetData(DataFormats.Text) as string ?? "").Trim();
                const string prefix = "authlib-injector:yggdrasil-server:";
                if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var url = text.Substring(prefix.Length).Trim();
                    SetAuthServerFromDrop(url);
                }
                return;
            }

            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;

            // 2. .xaml：自定义主页（§5.4）
            if (files.Length == 1 && HasExt(files[0], ".xaml"))
            {
                TryImportCustomHome(files[0]);
                return;
            }

            try
            {
                // 3. 全是 Mod：装到当前版本的 mods 目录
                if (files.All(IsModLike))
                {
                    if (_currentVersion == null)
                    {
                        MsgBox.Warn("请先在启动页选择要安装 Mod 的版本，再拖入文件。", "还没有选择版本");
                        return;
                    }
                    var count = ModService.InstallFiles(files, _currentVersion);
                    LoadMods();
                    Notify.Success($"已安装 {count} 个 Mod 到 {_currentVersion.Id}");
                    return;
                }

                // 4. 整合包：先确认压缩包内确实有整合包标志文件
                if (files.Length == 1 && IsPackLike(files[0]))
                {
                    var format = ResourceInstaller.DetectFormat(files[0]);
                    if (format != null)
                    {
                        await InstallDroppedPackAsync(files[0], format);
                        return;
                    }
                }

                // 5. 日志：交给崩溃分析
                if (files.All(IsLogLike) || (files.Length == 1 && IsPackLike(files[0]) && ResourceInstaller.DetectFormat(files[0]) == null))
                {
                    await AnalyzeDroppedLogsAsync(files);
                    return;
                }

                MsgBox.Warn("无法识别拖入的内容。\n\n可拖入：Mod（.jar/.litemod）、整合包（.zip/.mrpack）、日志（.log/.txt）。", "拖放");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "拖放处理失败");
                MsgBox.Error(ex.Message, "拖放失败");
            }
        }

        private void SetAuthServerFromDrop(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                MsgBox.Warn("拖入的认证服务器地址为空。", "外置登录");
                return;
            }
            Config.Current.AuthServer = url.TrimEnd('/');
            Config.Current.AuthType = "authlib";
            Config.Save();
            AuthServerBox.Text = Config.Current.AuthServer;
            AuthTypeBox.SelectedIndex = 0;
            ShowPage(PageLaunch);
            TabExternal_Click(TabExternal, null);
            Notify.Success("已设置认证服务器：" + Config.Current.AuthServer);
        }

        private async Task InstallDroppedPackAsync(string packFile, string format)
        {
            var name = Path.GetFileName(packFile);
            if (!MsgBox.Confirm($"安装整合包「{name}」（{format} 格式）？\n\n会新建一个独立版本，不会影响现有版本。", "安装整合包"))
                return;

            var task = TaskCenter.Begin("安装整合包 " + name);
            ShowPage(PageTasks);
            TaskList.ItemsSource = TaskCenter.Tasks;
            RefreshTaskSummary();
            try
            {
                var id = await ResourceInstaller.InstallLocalPackAsync(packFile,
                    new Progress<InstallProgress>(p => TaskCenter.Report(task, p.Percent, "进行中", p.Stage)),
                    task.Token);
                TaskCenter.Complete(task, id);
                Notify.Success("整合包安装完成：" + id);
                await RefreshInstalledAsync();
                SelectVersion(id);
            }
            catch (OperationCanceledException)
            {
                TaskCenter.Cancel(task);
            }
            catch (Exception ex)
            {
                TaskCenter.Fail(task, ex.Message);
                Log.Error(ex, "拖入整合包安装失败");
            }
        }

        private async Task AnalyzeDroppedLogsAsync(string[] files)
        {
            Notify.Info("正在分析日志…");
            try
            {
                var report = await Task.Run(() => CrashAnalyzer.AnalyzeFiles(files, _currentVersion));
                var text = report.Summary +
                           (string.IsNullOrEmpty(report.ReportPath) ? "" : "\n\n报告已保存到：\n" + report.ReportPath) +
                           "\n\n点「取消」打开报告目录。";
                var result = MsgBox.Show("崩溃分析结果", text, "确定", null, "取消");
                if (result == MsgBoxResult.Cancel)
                    Process.Start("explorer.exe", "\"" + Paths.Data + "crash\\\"");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "拖放日志分析失败");
                MsgBox.Error(ex.Message, "分析失败");
            }
        }

        private async Task DoLaunchAsync(McVersion version, LaunchOptions options = null)
        {
            // 防止手动点击与 --launch 自动启动并发（文档 §8.2）
            if (Interlocked.CompareExchange(ref _launching, 1, 0) != 0) return;
            options = options ?? new LaunchOptions();
            _launchCts = CancellationTokenSource.CreateLinkedTokenSource(options.CancelToken);
            options.CancelToken = _launchCts.Token;
            try
            {
                if (version == null)
                {
                    MsgBox.Info("还没有选择版本。\n点「版本选择」挑一个，或去「下载」页安装一个。", "YCL");
                    return;
                }

                if (_account == null)
                {
                    _account = Auth.CreateOffline(string.IsNullOrWhiteSpace(OfflineName.Text) ? "Steve" : OfflineName.Text.Trim());
                    UpdateAccountUi();
                }

                // 启动前预检（文档 §8.3）
                var preflight = await LaunchPreflight.CheckAsync(version, _account, options.CancelToken);
                if (!ReferenceEquals(preflight.Account, _account))
                {
                    _account = preflight.Account;
                    UpdateAccountUi();
                }
                if (preflight.NeedsDemoChoice)
                {
                    // 三按钮：试玩 / 正常启动 / 不启动（文档 §8.3）
                    var demo = MsgBox.Show("离线账号",
                        "你正在使用离线账号，部分联机功能不可用。\n\n试玩：以试玩（Demo）模式启动\n正常启动：直接开游戏\n取消：不启动",
                        "试玩", "正常启动", "取消", MsgBoxIcon.Question);
                    if (demo == MsgBoxResult.Cancel) return;
                    options.Demo = demo == MsgBoxResult.Primary;
                }

                LaunchButton.IsEnabled = false;
                LaunchMainText.Text = "正在启动…";
                Config.Current.LastVersion = version.Id;
                Config.Save();

                // 启动前完整性检查 + 自动补全（文档 §8.5）
                var missing = await Task.Run(() => VersionIntegrity.Check(version));
                if (missing.Count > 0)
                {
                    var detail = VersionIntegrity.Describe(missing) + $"（共 {missing.Count} 项）";
                    var answer = MsgBox.Confirm($"检测到版本文件缺失或损坏：{detail}。\n\n是否自动补全后再启动？", "文件不完整");
                    if (!answer)
                    {
                        LaunchMainText.Text = "启动游戏";
                        return;
                    }

                    await RepairVersionAsync(version, options.CancelToken);
                    await RefreshInstalledAsync();
                    version = _installed.FirstOrDefault(v => string.Equals(v.Id, version.Id, StringComparison.OrdinalIgnoreCase)) ?? version;
                    var still = await Task.Run(() => VersionIntegrity.Check(version));
                    if (still.Count > 0)
                        throw new Exception("补全后仍有文件缺失：" + VersionIntegrity.Describe(still));
                }
                var requirement = JavaRequirement.For(version);
                var java = await Task.Run(() =>
                {
                    // 版本级强制指定的 Java 也要过版本范围校验（PCL ModJava.vb:303-335），
                    // 否则给 1.20.5 指定 Java 8 会直接崩
                    if (Config.Current.InstanceJava.TryGetValue(version.Id, out var customJava) && File.Exists(customJava))
                    {
                        var probe = JavaFinder.Probe(customJava);
                        if (probe != null)
                        {
                            if (probe.Major >= requirement.Min && (requirement.Max <= 0 || probe.Major <= requirement.Max))
                                return probe;
                            Log.Warn($"版本 {version.Id} 指定的 Java {probe.Major} 不在要求范围 " +
                                     $"Java {requirement.Min}~{(requirement.Max > 0 ? requirement.Max.ToString() : "∞")} 内，改用自动选择");
                        }
                    }
                    return JavaFinder.Best(requirement.Min, requirement.Max);
                });

                if (java == null)
                {
                    // 缺 Java 时自动下载 Mojang 运行时（文档 §7.3）
                    var required = requirement.Min;
                    Log.Warn($"没有找到 {JavaRequirement.Describe(version)}，尝试自动下载运行时");
                    var javaPath = await JavaRuntime.EnsureAsync(required, new Progress<InstallProgress>(p =>
                    {
                        LaunchSubText.Text = $"{p.Stage} {p.Percent:P0}";
                    }));
                    if (!string.IsNullOrEmpty(javaPath)) java = JavaFinder.Probe(javaPath);
                }

                if (java == null)
                    throw new Exception($"这个版本需要 {JavaRequirement.Describe(version)}，自动下载也没有成功。\n" +
                                        "请安装对应版本的 JDK，或在设置页指定 java.exe 的路径。");
                Log.Info("使用 Java：" + java);

                options.CancelToken.ThrowIfCancellationRequested();
                var proc = Launcher.Launch(version, _account, java, options);
                if (proc == null)
                {
                    LaunchMainText.Text = "已导出";
                    LaunchSubText.Text = "启动脚本已保存到指定位置";
                }
                else
                {
                    var watcher = new GameWatcher(proc, version.ReleaseTime);
                    watcher.StatusChanged += text => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!string.IsNullOrEmpty(text)) LaunchSubText.Text = text;
                    }));
                    watcher.Crashed += reason => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        Log.Warn("检测到游戏崩溃特征：" + reason);
                        LaunchSubText.Text = "检测到崩溃特征：" + reason;
                    }));
                    watcher.Start();

                    var ready = await watcher.WaitForWindowAsync(TimeSpan.FromSeconds(90), options.CancelToken);
                    options.CancelToken.ThrowIfCancellationRequested();
                    if (!ready)
                    {
                        if (watcher.HasExited)
                            throw new Exception("游戏在窗口出现前就退出了，请查看 Log.txt 或崩溃分析窗口。");
                        LaunchMainText.Text = "已启动";
                        LaunchSubText.Text = "游戏已启动，仍在等待窗口…";
                    }
                    else
                    {
                        LaunchMainText.Text = "已启动";
                        LaunchSubText.Text = "游戏窗口已就绪 · " + watcher.WindowTitle;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                LaunchMainText.Text = "启动游戏";
                LaunchSubText.Text = "已取消启动";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "启动失败");
                MsgBox.Error(ex.Message, "启动失败");
                LaunchMainText.Text = "启动游戏";
            }
            finally
            {
                Interlocked.Exchange(ref _launching, 0);
                _launchCts?.Dispose();
                _launchCts = null;
                LaunchButton.IsEnabled = true;
                if (Launcher.AnyGameRunning)
                {
                    UpdateLaunchButtonState(); // 游戏起来了：按钮变成「结束游戏」
                }
                else if (LaunchMainText.Text == "已启动" || LaunchMainText.Text == "已导出")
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
                // 默认「正式版」：原版页打开时先给玩家能直接开的稳定版本
                if (filterIndex == 0 && !e.Type.Equals("release", StringComparison.OrdinalIgnoreCase)) return false;
                if (filterIndex == 2 && !e.Type.Equals("snapshot", StringComparison.OrdinalIgnoreCase)) return false;
                if (filterIndex == 3 && !e.Type.StartsWith("old", StringComparison.OrdinalIgnoreCase)) return false;
                if (keyword.Length > 0 && e.Id.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) return false;
                return true;
            }).Select(VersionItem.FromRemote).ToList();

            _suppressRemoteNav = true;
            RemoteList.ItemsSource = list;
            RemoteList.SelectedIndex = -1;
            _suppressRemoteNav = false;
            if (list.Count == 0)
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
            ManifestLoading.PageLoaderInit("正在刷新版本清单…");
            ManifestLoading.PageLoaderRestart();
            try
            {
                _remote = await VersionService.GetManifestAsync(true);
                ApplyRemoteFilter();
                PopulateFilters();
            }
            catch (Exception ex)
            {
                MsgBox.Warn(ex.Message, "加载失败");
            }
            finally
            {
                ManifestLoading.LoaderExit();
            }
        }

        /// <summary>选中版本后不再在右侧堆信息，而是跳到独立的安装页挑加载器。</summary>
        private async void RemoteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var item = RemoteList.SelectedItem as VersionItem;
            if (item == null || _suppressRemoteNav) return;
            LoadInstallPage(item);
            await ReloadLoaderVersionsAsync();
            ShowPage(PageInstall);
        }

        /// <summary>把选中的版本填进安装页。</summary>
        private void LoadInstallPage(VersionItem item)
        {
            var entry = _remote.FirstOrDefault(v => v.Id == item.Id) ?? new VersionEntry { Id = item.Id, Type = item.Type };
            var installed = _installed.Any(v => v.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
            RemoteTitle.Text = entry.Id;
            var typeName = entry.Type == "release" ? "正式版" : entry.Type == "snapshot" ? "快照" : "旧版本";
            RemoteInfo.Text = $"{typeName} · 发布于 {entry.ReleaseTime:yyyy-MM-dd HH:mm}" +
                              (installed ? " · 本版本已安装，可直接在「启动」页运行。" : " · 先装原版，再按需追加加载器。");
            InstallButton.IsEnabled = !installed;
            InstallButton.Content = installed ? "已安装" : "安装";
            DownloadLog.Visibility = Visibility.Collapsed;
            DownloadLog.Clear();
            LoaderHint.Text = "";
        }

        private void BackToDownload_Click(object sender, RoutedEventArgs e)
        {
            _suppressRemoteNav = true;
            RemoteList.SelectedIndex = -1;
            _suppressRemoteNav = false;
            ShowPage(PageDownload);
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
                await Installer.InstallAsync(item.Id, CreateProgress(InstallProgress, InstallProgressText, DownloadLog, installTask), installTask.Token);
                TaskCenter.Complete(installTask);
                DownloadLog.AppendText("安装完成。\r\n");
                await RefreshInstalledAsync();
                InstallButton.Content = "已安装";
            }
            catch (OperationCanceledException)
            {
                TaskCenter.Fail(installTask, "用户取消");
                DownloadLog.AppendText("安装已取消。\r\n");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "安装失败");
                TaskCenter.Fail(installTask, ex.Message);
                DownloadLog.AppendText("安装失败：" + ex.Message + "\r\n");
                MsgBox.Error(ex.Message, "安装失败");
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
                case 1: return LoaderInstaller.Quilt;
                case 2: return LoaderInstaller.Forge;
                case 3: return LoaderInstaller.NeoForge;
                case 4: return LoaderInstaller.OptiFine;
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
            // 列表在取回前先给出「加载中」提示，避免下拉框空着像卡死
            LoaderVersion.ItemsSource = null;
            LoaderInstallBtn.IsEnabled = false;
            var item = RemoteList.SelectedItem as VersionItem;
            if (item == null) { LoaderHint.Text = ""; return; }
            LoaderHint.Text = "正在获取 " + item.Id + " 可用的加载器版本…";
            try
            {
                var type = SelectedLoaderType();
                if (type == LoaderInstaller.OptiFine)
                {
                    LoaderVersion.ItemsSource = new[] { "（选择本地 jar）" };
                    LoaderVersion.SelectedIndex = 0;
                    LoaderInstallBtn.IsEnabled = true;
                    LoaderHint.Text = "OptiFine 需要自己下载安装包，点「安装加载器」后选择 jar。";
                    return;
                }
                var list = type == LoaderInstaller.Fabric ? await LoaderInstaller.GetFabricLoadersAsync(item.Id)
                    : type == LoaderInstaller.Quilt ? await LoaderInstaller.GetQuiltLoadersAsync(item.Id)
                    : type == LoaderInstaller.NeoForge ? await LoaderInstaller.GetNeoForgeVersionsAsync(item.Id)
                    : await LoaderInstaller.GetForgeVersionsAsync(item.Id);
                LoaderVersion.ItemsSource = list;
                if (list.Count > 0) LoaderVersion.SelectedIndex = 0;
                LoaderInstallBtn.IsEnabled = list.Count > 0;
                var loaderName = LoaderType.SelectedItem as string ?? type;
                LoaderHint.Text = list.Count > 0
                    ? $"共 {list.Count} 个 {loaderName} 版本可装；不想装加载器可以直接点「安装」装原版。"
                    : $"{item.Id} 没有找到可用的 {loaderName} 版本，可以直接装原版。";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "加载加载器版本失败");
                LoaderHint.Text = "获取加载器版本失败：" + ex.Message;
            }
        }

        private async void InstallLoader_Click(object sender, RoutedEventArgs e)
        {
            var item = RemoteList.SelectedItem as VersionItem;
            if (item == null) return;
            if (!_installed.Any(v => v.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase)))
            {
                MsgBox.Info($"请先在「安装」里装好 {item.Id} 的原版，再装模组加载器。", "YCL");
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
                    id = await LoaderInstaller.InstallFabricAsync(item.Id, loaderVersion, CreateProgress(InstallProgress, InstallProgressText, DownloadLog), loaderTask.Token);
                else if (type == LoaderInstaller.Quilt)
                    id = await LoaderInstaller.InstallQuiltAsync(item.Id, loaderVersion, CreateProgress(InstallProgress, InstallProgressText, DownloadLog), loaderTask.Token);
                else if (type == LoaderInstaller.Forge)
                    id = await LoaderInstaller.InstallForgeAsync(item.Id, loaderVersion, java, CreateProgress(InstallProgress, InstallProgressText, DownloadLog), loaderTask.Token);
                else if (type == LoaderInstaller.NeoForge)
                    id = await LoaderInstaller.InstallNeoForgeAsync(item.Id, loaderVersion, java, CreateProgress(InstallProgress, InstallProgressText, DownloadLog), loaderTask.Token);
                else
                    id = await LoaderInstaller.InstallOptiFineAsync(installerJar, java, CreateProgress(InstallProgress, InstallProgressText, DownloadLog), loaderTask.Token);

                TaskCenter.Complete(loaderTask, id);
                DownloadLog.AppendText("安装完成：" + id + "\r\n");
                await RefreshInstalledAsync();
                SelectVersion(id);
            }
            catch (OperationCanceledException)
            {
                TaskCenter.Fail(loaderTask, "用户取消");
                DownloadLog.AppendText("安装已取消。\r\n");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "安装加载器失败");
                TaskCenter.Fail(loaderTask, ex.Message);
                DownloadLog.AppendText("失败：" + ex.Message + "\r\n");
                MsgBox.Error(ex.Message, "安装加载器失败");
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

        private async void ResetSearchFilters_Click(object sender, RoutedEventArgs e)
        {
            if (SearchBox != null) SearchBox.Text = "";
            if (SourcePlatform != null && SourcePlatform.Items.Count > 0) SourcePlatform.SelectedIndex = 0;
            if (GameVersionFilter != null && GameVersionFilter.Items.Count > 0) GameVersionFilter.SelectedIndex = 0;
            if (LoaderFilter != null && LoaderFilter.Items.Count > 0) LoaderFilter.SelectedIndex = 0;
            if (CategoryFilter != null && CategoryFilter.Items.Count > 0) CategoryFilter.SelectedIndex = 0;
            if (SortType != null && SortType.Items.Count > 0) SortType.SelectedIndex = 0;
            await RunSearchAsync(false);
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

        /// <summary>统一的资源检索：普通搜索、热门、筛选、翻页都走这里（双平台聚合）。</summary>
        private async Task RunSearchAsync(bool append)
        {
            var category = CurrentCategoryKey();
            if (category == "vanilla") return;

            var query = SearchBox.Text.Trim();
            var sort = query.Length == 0 ? "downloads" : SortIndexes[Math.Max(0, SortType.SelectedIndex)];
            var gameVersion = SelectedGameVersion();
            var loader = SelectedLoader();
            var facetCategory = SelectedCategoryFacet();

            var cts = new CancellationTokenSource();
            var old = Interlocked.Exchange(ref _searchCts, cts);
            old?.Cancel();

            try
            {
                if (!append)
                {
                    _offset = 0;
                    SearchStatus.Text = "加载中…";
                    ResourceListPane.Visibility = Visibility.Visible;
                    ResourceDetailPane.Visibility = Visibility.Collapsed;
                    ResourceLoading.PageLoaderInit("正在加载" + CategoryTitle(category) + "…");
                    ResourceLoading.PageLoaderRestart();
                }
                else
                {
                    LoadMoreBtn.IsEnabled = false;
                    LoadMoreBtn.Content = "加载中…";
                }

                // 热门（无关键词）一次给 50 条，搜索仍按 20 条分页
                var pageSize = query.Length == 0 ? PopularPageSize : PageSize;
                var list = await ResourceRepository.SearchAsync(category, query, pageSize, sort, gameVersion, loader,
                    facetCategory, _offset, cts.Token);
                cts.Token.ThrowIfCancellationRequested();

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
                    // 图标不预取：MyListItem 的 Logo 会在滚进视口时按需加载（ImageCache 缓存 7 天）
                }

                _offset += query.Length == 0 ? PopularPageSize : PageSize;
                _hasMore = list.Count >= (query.Length == 0 ? PopularPageSize : PageSize);
                LoadMoreBtn.Visibility = _hasMore ? Visibility.Visible : Visibility.Collapsed;

                var desc = query.Length == 0 ? $"热门 {CategoryTitle(category)}" : $"「{query}」";
                var filters = new List<string>();
                if (gameVersion != null) filters.Add(gameVersion);
                if (loader != null) filters.Add(loader);
                if (!string.IsNullOrEmpty(ResourceRepository.LastChineseTranslation))
                    desc += " · 中文搜索 " + ResourceRepository.LastChineseTranslation;
                var platformLabel = SourcePlatform.Text == "全部平台" ? "双平台" : SourcePlatform.Text;
                SearchStatus.Text = $"{desc} · {platformLabel} · 共 {_projects.Count} 个" +
                                    (filters.Count > 0 ? " · " + string.Join(" / ", filters) : "") +
                                    (string.IsNullOrEmpty(ResourceRepository.LastWarning) ? "" : " · " + ResourceRepository.LastWarning);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error(ex, "搜索失败");
                SearchStatus.Text = "搜索失败：" + ex.Message;
            }
            finally
            {
                // 仅当仍是当前搜索时才恢复按钮，避免旧请求覆盖新搜索状态（修复竞态）。
                if (ReferenceEquals(Volatile.Read(ref _searchCts), cts))
                {
                    LoadMoreBtn.IsEnabled = true;
                    LoadMoreBtn.Content = "加载更多";
                    ResourceLoading.LoaderExit();
                }
            }
        }

        private async void SourcePlatform_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            Config.Current.ResourcePlatform = SourcePlatform.SelectedIndex switch
            {
                1 => "modrinth",
                2 => "curseforge",
                _ => "all"
            };
            Config.Save();
            await RunSearchAsync(false);
        }

        private async void ProjectList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var project = ProjectList.SelectedItem as ResourceProject;
            if (project != null) await OpenProjectDetailAsync(project);
        }

        /// <summary>打开资源详情：拉全部版本，按「游戏版本 · 加载器」分组展示。</summary>
        private async Task OpenProjectDetailAsync(ResourceProject project)
        {
            _currentProject = project;
            ResTitle.Text = project.Title;
            // 详情页大图标走 MyImage：7 天缓存，加载中显示占位
            if (ResIcon != null) ResIcon.Source = project.Icon;
            ResMeta.Text = $"{project.Downloads:N0} 次下载  ·  {project.Author}  ·  {project.PlatformLabel}";
            ResDesc.Text = project.Description;
            ResHint.Text = "读取版本列表…";
            ResVersionList.ItemsSource = null;
            ResDepsPanel.Children.Clear();
            ResInstallBtn.IsEnabled = false;

            ResourceListPane.Visibility = Visibility.Collapsed;
            ResourceDetailPane.Visibility = Visibility.Visible;
            // 右页进场：标题/元信息/版本列表逐个上移淡入（MyPageRight）
            UI.PageTransition.Enter(ResourceDetailPane, 12, 18, 220);

            try
            {
                var gameVersion = SelectedGameVersion();
                _projectVersions = await ResourceRepository.GetVersionsAsync(project, gameVersion);
                var fallback = false;
                if (_projectVersions.Count == 0 && gameVersion != null)
                {
                    _projectVersions = await ResourceRepository.GetVersionsAsync(project);
                    fallback = true;
                }

                var view = new ListCollectionView(new List<ResourceVersion>(_projectVersions));
                view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ResourceVersion.GroupKey)));
                view.SortDescriptions.Add(new SortDescription(nameof(ResourceVersion.GroupKey), ListSortDirection.Ascending));
                view.SortDescriptions.Add(new SortDescription(nameof(ResourceVersion.Published), ListSortDirection.Descending));
                ResVersionList.ItemsSource = view;

                var preferred = _projectVersions.FirstOrDefault(v => string.Equals(v.VersionType, "release", StringComparison.OrdinalIgnoreCase))
                                ?? _projectVersions.FirstOrDefault();
                if (preferred != null) ResVersionList.SelectedItem = preferred;

                ResInstallBtn.IsEnabled = _projectVersions.Count > 0;
                ResInstallBtn.Content = project.ProjectType == "modpack" ? "安装整合包" : "下载";
                ResHint.Text = _projectVersions.Count == 0
                    ? "没有可下载的文件"
                    : fallback ? $"该资源没有适配 {gameVersion} 的版本，已显示全部（共 {_projectVersions.Count} 个文件）"
                    : $"共 {_projectVersions.Count} 个文件，按游戏版本分组";
            }
            catch (Exception ex)
            {
                Log.Error(ex, "读取资源版本失败");
                ResHint.Text = "读取失败：" + ex.Message;
            }
        }

        /// <summary>详情页选中某个文件：更新提示，并把「必选前置」列成可点击的标签。</summary>
        private async void ResVersionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ResDepsPanel.Children.Clear();
            var version = ResVersionList.SelectedItem as ResourceVersion;
            if (version == null) return;

            if (version.Dependencies.Count == 0)
            {
                ResHint.Text = $"{version.GroupKey} · {version.FileName}（无标注前置）";
                return;
            }

            var required = version.Dependencies.Where(d => string.Equals(d.Type, "required", StringComparison.OrdinalIgnoreCase)).ToList();
            var optional = version.Dependencies.Count - required.Count;
            ResHint.Text = $"{version.GroupKey} · {version.FileName}"
                         + (required.Count > 0 ? $" · 必选前置 {required.Count} 个" : " · 无必选前置")
                         + (optional > 0 ? $"，可选 {optional} 个" : "");

            foreach (var dep in required)
            {
                var chip = new Button
                {
                    Content = "前置：读取中…",
                    Style = (Style)FindResource("GhostButton"),
                    Padding = new Thickness(10, 3, 10, 3),
                    Margin = new Thickness(0, 0, 8, 6),
                    Tag = dep
                };
                chip.Click += ResDep_Click;
                ResDepsPanel.Children.Add(chip);

                // 名称解析放到后台，避免阻塞选择手感
                var project = await ResourceRepository.GetProjectByDependencyAsync(_currentProject?.Platform, dep);
                if (project == null)
                {
                    chip.Content = "前置：" + (string.IsNullOrEmpty(dep.ProjectId) ? "未知" : dep.ProjectId);
                    chip.IsEnabled = false;
                    continue;
                }
                chip.Content = "前置：" + project.Title;
                chip.Tag = project;
            }
        }

        /// <summary>点击前置标签：直接跳到该项目详情。</summary>
        private async void ResDep_Click(object sender, RoutedEventArgs e)
        {
            var project = (sender as Button)?.Tag as ResourceProject;
            if (project == null) return;
            await OpenProjectDetailAsync(project);
        }

        private void ResBack_Click(object sender, RoutedEventArgs e)
        {
            ResourceDetailPane.Visibility = Visibility.Collapsed;
            ResourceListPane.Visibility = Visibility.Visible;
            // 左页进场：整块轻微缩放 + 淡入（MyPageLeft）
            UI.PageTransition.LeftEnter(ResourceListPane, 180);
            ProjectList.Focus();
        }

        private async void ResInstall_Click(object sender, RoutedEventArgs e)
        {
            if (_currentProject == null) return;
            var version = ResVersionList.SelectedItem as ResourceVersion;
            if (version == null) return;

            ResInstallBtn.IsEnabled = false;
            _skipOptionalFiles = false;
            BeginProgress(ResProgress, ResProgressText, ResLog);
            var resourceTask = TaskCenter.Begin("下载 " + _currentProject.Title);
            try
            {
                if (_currentProject.ProjectType == "modpack")
                {
                    var id = await ResourceInstaller.InstallModpackAsync(_currentProject, version, CreateProgress(ResProgress, ResProgressText, ResLog), resourceTask.Token);
                    TaskCenter.Complete(resourceTask);
                    ResLog.AppendText("整合包安装完成：" + id + "\r\n");
                    await RefreshInstalledAsync();
                    SelectVersion(id);
                    ResHint.Text = "已安装为版本：" + id;
                }
                else
                {
                    var files = await ResourceInstaller.DownloadWithDependenciesAsync(_currentProject, version, CreateProgress(ResProgress, ResProgressText, ResLog, resourceTask), resourceTask.Token);
                    ResHint.Text = files.Count > 1 ? $"已下载 {files.Count} 个文件（含依赖）"
                        : files.Count == 1 ? "已下载到 " + files[0] : "下载完成，但未找到目标文件";
                }
            }
            catch (OperationCanceledException)
            {
                TaskCenter.Fail(resourceTask, "用户取消");
                ResLog.AppendText("已取消。\r\n");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "下载资源失败");
                TaskCenter.Fail(resourceTask, ex.Message);
                ResLog.AppendText("失败：" + ex.Message + "\r\n");
                MsgBox.Error(ex.Message, "下载失败");
            }
            finally
            {
                ResInstallBtn.IsEnabled = true;
                EndProgress(ResProgress, ResProgressText);
            }
        }
        /// <summary>后台预热五个资源分类的热门列表，切分类时直接命中缓存。</summary>
        /// <summary>
        /// 预热热门列表：只提前拉最常用的 Mod 分类，且等启动流程走完再开始。
        /// 之前一次拉 6 个分类 × 2 个平台，会和版本清单抢带宽，显得整个启动器都很卡。
        /// </summary>
        private void PreloadPopular()
        {
            Task.Run(async () =>
            {
                await Task.Delay(6000);
                try { await ResourceRepository.SearchAsync("mod", "", PopularPageSize, "downloads"); } catch { }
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

        /// <summary>导入日志/压缩包做崩溃分析（文档 §9.6 Import）。</summary>
        private async void CrashImport_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "日志或压缩包|*.log;*.txt;*.zip|所有文件|*.*",
                Multiselect = true,
                Title = "选择要分析的日志或压缩包"
            };
            if (dialog.ShowDialog(this) != true) return;

            CrashImportHint.Text = "分析中…";
            try
            {
                var report = await Task.Run(() => CrashAnalyzer.AnalyzeFiles(dialog.FileNames, _currentVersion));
                CrashImportHint.Text = report.Reasons.Count > 0 ? "分析完成：" + report.Reasons[0] : "分析完成";
                var text = report.Summary +
                           (string.IsNullOrEmpty(report.ReportPath) ? "" : "\n\n报告已保存到：\n" + report.ReportPath) +
                           "\n\n点「取消」打开报告目录。";
                var result = MsgBox.Show("崩溃分析结果", text, "确定", null, "取消");
                if (result == MsgBoxResult.Cancel)
                    Process.Start("explorer.exe", "\"" + Paths.Data + "crash\\\"");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "导入日志分析失败");
                CrashImportHint.Text = "分析失败：" + ex.Message;
            }
        }

        // ---------- 设置 ----------
        // ---------- 自定义主页（§5.4）与自定义事件（§3.6） ----------

        private async Task InitCustomHomeAsync()
        {
            try
            {
                if (Config.Current.CustomHomeType == CustomHome.ModeRemote &&
                    !string.IsNullOrWhiteSpace(Config.Current.CustomHomeUrl))
                {
                    if (!await CustomHome.RefreshRemoteAsync())
                        Notify.Warn("远程主页拉取失败，先用上次缓存的内容");
                }
                RefreshCustomHome(false, false);
            }
            catch (Exception ex) { Log.Error(ex, "初始化自定义主页失败"); }
        }

        /// <summary>按当前设置加载右栏主页；出错时显示错误面板并保留一份说明。</summary>
        private void RefreshCustomHome(bool animate, bool notifyError = true)
        {
            var mode = Config.Current.CustomHomeType;
            if (mode == CustomHome.ModeDefault)
            {
                CustomHomeHost.Visibility = Visibility.Collapsed;
                DefaultHome.Visibility = Visibility.Visible;
                return;
            }

            var view = CustomHome.Load(out var error);
            CustomHomeContent.Content = view;
            CustomHomeHost.Visibility = Visibility.Visible;
            DefaultHome.Visibility = Visibility.Collapsed;

            if (animate && view != null) Anim.SlideFadeIn(view, 220, 10);
            if (!string.IsNullOrEmpty(error) && notifyError)
            {
                var shortError = error.Length > 70 ? error.Substring(0, 70) + "…" : error;
                Notify.Warn("自定义主页没加载成功：" + shortError);
            }
        }

        private void SetHomeMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || _loadingSettings) return;
            var s = Config.Current;
            s.CustomHomeType = Math.Max(0, Math.Min(3, SetHomeMode.SelectedIndex));
            s.CustomHomeUrl = (SetHomeUrl?.Text ?? "").Trim();
            Config.Save();
            if (SetHomeUrlRow != null)
                SetHomeUrlRow.Visibility = s.CustomHomeType == CustomHome.ModeRemote
                    ? Visibility.Visible : Visibility.Collapsed;
            RefreshCustomHome(true, false);
        }

        private void CustomHomeReset_Click(object sender, RoutedEventArgs e)
        {
            Config.Current.CustomHomeType = CustomHome.ModeDefault;
            Config.Save();
            _loadingSettings = true;
            SetHomeMode.SelectedIndex = 0;
            _loadingSettings = false;
            SetHomeUrlRow.Visibility = Visibility.Collapsed;
            RefreshCustomHome(true, false);
            Notify.Info("已切回默认主页");
        }

        private void CustomHomeEdit_Click(object sender, RoutedEventArgs e) => CustomHome.OpenInEditor();

        private void CustomHomeTutorial_Click(object sender, RoutedEventArgs e)
        {
            if (File.Exists(CustomHome.LocalPath) &&
                !MsgBox.Confirm("已经存在 Custom.xaml，覆盖成教学示例吗？", "生成教学文件"))
                return;
            if (!CustomHome.EnsureTutorial(true))
            {
                MsgBox.Error("写入失败，请检查 YCL 目录的权限。", "生成教学文件");
                return;
            }
            Config.Current.CustomHomeType = CustomHome.ModeLocal;
            Config.Save();
            _loadingSettings = true;
            SetHomeMode.SelectedIndex = CustomHome.ModeLocal;
            _loadingSettings = false;
            SetHomeUrlRow.Visibility = Visibility.Collapsed;
            RefreshCustomHome(true, false);
            Notify.Success("已生成 Custom.xaml，并切到本地主页");
        }

        private void CustomHomeFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(Paths.Data);
                Process.Start("explorer.exe", "\"" + Paths.Data.TrimEnd('\\') + "\"");
            }
            catch (Exception ex) { Log.Error(ex, "打开自定义主页目录失败"); }
        }

        private async void CustomHomeRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (Config.Current.CustomHomeType == CustomHome.ModeRemote)
                await CustomHome.RefreshRemoteAsync();
            RefreshCustomHome(true, true);
            Notify.Info("主页已刷新");
        }

        private async void CustomHomeFetch_Click(object sender, RoutedEventArgs e)
        {
            var url = (SetHomeUrl.Text ?? "").Trim();
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                MsgBox.Warn("请填一个 http/https 地址。", "联网主页");
                return;
            }

            Config.Current.CustomHomeUrl = url;
            if (!await CustomHome.RefreshRemoteAsync())
            {
                MsgBox.Error("拉取失败，检查地址或网络后重试。", "联网主页");
                return;
            }
            Config.Current.CustomHomeType = CustomHome.ModeRemote;
            Config.Save();
            _loadingSettings = true;
            SetHomeMode.SelectedIndex = CustomHome.ModeRemote;
            _loadingSettings = false;
            SetHomeUrlRow.Visibility = Visibility.Visible;
            RefreshCustomHome(true, true);
            Notify.Success("远程主页已更新");
        }

        /// <summary>把拖进来的 .xaml 设为主页。</summary>
        private void TryImportCustomHome(string file)
        {
            try
            {
                var text = File.ReadAllText(file);
                if (!text.Contains("<"))
                {
                    MsgBox.Warn("这个文件看起来不是 XAML。", "自定义主页");
                    return;
                }
                if (!MsgBox.Confirm("把这个文件设为主页吗？\n会覆盖 YCL\\Custom.xaml。\n\n" + file, "自定义主页"))
                    return;

                Directory.CreateDirectory(Paths.Data);
                File.Copy(file, CustomHome.LocalPath, true);
                Config.Current.CustomHomeType = CustomHome.ModeLocal;
                Config.Save();
                _loadingSettings = true;
                SetHomeMode.SelectedIndex = CustomHome.ModeLocal;
                _loadingSettings = false;
                SetHomeUrlRow.Visibility = Visibility.Collapsed;
                ShowPage(PageLaunch);
                RefreshCustomHome(true, true);
                Notify.Success("已启用自定义主页");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "导入自定义主页失败");
                MsgBox.Error(ex.Message, "自定义主页");
            }
        }

        /// <summary>把 MainWindow 的能力暴露给自定义事件层。</summary>
        private sealed class CustomEventHost : ICustomEventHost
        {
            private readonly MainWindow _owner;
            public CustomEventHost(MainWindow owner) { _owner = owner; }

            private static string Key(string name) => (name ?? "").Trim().ToLowerInvariant();

            public void ShowPage(string name)
            {
                switch (Key(name))
                {
                    case "home": case "launch": case "启动页": case "主页":
                        _owner.ShowPage(_owner.PageLaunch); break;
                    case "download": case "下载": case "资源":
                        _owner.ShowPage(_owner.PageDownload); break;
                    case "settings": case "设置":
                        _owner.ShowPage(_owner.PageSettings); break;
                    case "tasks": case "任务":
                        _owner.ShowPage(_owner.PageTasks); break;
                    case "help": case "帮助":
                        _owner.NavHelp_Click(null, null); break;
                    case "saves": case "存档":
                        _owner.ShowPage(_owner.PageSaves); break;
                    case "link": case "联机":
                        _owner.ShowPage(_owner.PageLink); break;
                    case "vselect": case "版本选择":
                        _owner.ShowPage(_owner.PageVersionSelect); break;
                    case "vsetup": case "版本设置": case "mods":
                        _owner.ShowPage(_owner.PageVersionSetup);
                        _owner.LoadVersionSetup();
                        break;
                    default:
                        Notify.Warn("没有这个页面：" + (name ?? ""));
                        break;
                }
            }

            public void RefreshHome() => _owner.RefreshCustomHome(true, true);

            public void RefreshPage()
            {
                if (ReferenceEquals(_owner._currentPage, _owner.PageLaunch))
                {
                    _ = _owner.RefreshInstalledAsync();
                }
                else if (ReferenceEquals(_owner._currentPage, _owner.PageVersionSelect))
                {
                    _ = _owner.RefreshInstalledAsync();
                }
                else if (ReferenceEquals(_owner._currentPage, _owner.PageVersionSetup))
                {
                    _owner.LoadVersionSetup();
                }
                else if (ReferenceEquals(_owner._currentPage, _owner.PageSettings))
                {
                    _owner.LoadSettingsToUi();
                }
                else if (ReferenceEquals(_owner._currentPage, _owner.PageHelp))
                {
                    _owner.LoadHelp(true);
                }
                else
                {
                    Notify.Info("当前页面不需要刷新");
                    return;
                }
                Notify.Success("页面已刷新");
            }

            public void RefreshHelp()
            {
                if (!ReferenceEquals(_owner._currentPage, _owner.PageHelp)) _owner.NavHelp_Click(null, null);
                else _owner.LoadHelp(true);
            }

            public void LaunchGame()
            {
                _owner.ShowPage(_owner.PageLaunch);
                _ = _owner.DoLaunchAsync(_owner._currentVersion);
            }

            public void OpenHelp(string keyword)
            {
                _owner.NavHelp_Click(null, null);
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    _owner.HelpSearch.Text = keyword;
                    _owner.LoadHelp(true);
                }
            }

            public void ImportModpack()
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择整合包",
                    Filter = "整合包|*.zip;*.mrpack;*.rar|所有文件|*.*"
                };
                if (dialog.ShowDialog(_owner) != true) return;
                InstallModpack(dialog.FileName);
            }

            public void InstallModpack(string path)
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    Notify.Error("整合包不存在：" + (path ?? ""));
                    return;
                }
                var format = ResourceInstaller.DetectFormat(path);
                if (format == null)
                {
                    Notify.Warn("没认出这个整合包的格式");
                    return;
                }
                _ = _owner.InstallDroppedPackAsync(path, format);
            }

            public void JoinRoom(string invite)
            {
                _owner.ShowPage(_owner.PageLink);
                _owner.TabJoinRoom_Click(null, null);
                if (!string.IsNullOrWhiteSpace(invite)) _owner.LinkInvite.Text = invite;
                _owner.LinkStart_Click(null, null);
            }

            public void CheckUpdate()
            {
                MsgBox.Info("当前版本：" + Placeholders.Version + "\n\n这已经是内置的最新版本。\n如需反馈问题，可在帮助页查看诊断信息。", "检查更新");
            }
        }

        /// <summary>设置页当前分类：0 启动 / 1 个性化 / 2 其他 / 3 联机。</summary>
        private int _settingTab;
        private string _themeName = "";
        private bool _themeSwatchesBuilt;
        private bool _showAllNav;

        private void LoadSettingsToUi()
        {
            var s = Config.Current;
            _loadingSettings = true;
            LoadFolderUi();
            SetJava.Text = s.JavaPath;

            MemoryScale(out _, out var memSteps);
            SetMemorySlider.Maximum = Math.Max(1, memSteps);
            SetMemorySlider.Value = IndexFromMemory(s.MemoryMB);
            UpdateMemoryUi();

            SetMsClient.Text = s.MsClientId;
            SetServerLogin.SelectedIndex = Math.Max(0, Math.Min(1, s.ServerLogin));
            SetCfKey.Text = s.CurseForgeApiKey ?? "";
            SetSource.ItemsSource = SourceNames;
            SetSource.SelectedIndex = string.Equals(s.DownloadSource, "official", StringComparison.OrdinalIgnoreCase) ? 2
                : string.Equals(s.DownloadSource, "bmclapi", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            SetModPlatform.ItemsSource = new[] { "全部平台", "仅 Modrinth", "仅 CurseForge" };
            SetModPlatform.SelectedIndex = Math.Max(0, new[] { "all", "modrinth", "curseforge" }
                .ToList().IndexOf((s.ResourcePlatform ?? "all").ToLowerInvariant()));

            SetThreadSlider.Value = Math.Max(1, Math.Min(64, s.DownloadThreads));
            UpdateThreadUi();
            SetSpeedSlider.Value = Math.Max(0, Math.Min(42, s.SpeedLimitIndex > 0
                ? s.SpeedLimitIndex
                : IndexFromSpeed(s.MaxDownloadSpeed)));
            UpdateSpeedUi();

            SetBackground.Text = s.BackgroundPath ?? "";
            SetBgOpacity.Value = Math.Max(0, Math.Min(1, s.BackgroundOpacity));
            SetBgBlur.Value = Math.Max(0, Math.Min(40, s.BackgroundBlur));
            if (SetBgBlurText != null) SetBgBlurText.Text = Math.Max(0, Math.Min(40, s.BackgroundBlur)) + " px";
            SetBgStretch.ItemsSource = new[] { "填充裁切", "完整显示", "拉伸铺满" };
            SetBgStretch.SelectedIndex = Math.Max(0, Math.Min(2, s.BackgroundStretch));
            SetLogoType.ItemsSource = new[] { "文字 YCL", "图标 + 文字", "纯图标" };
            SetLogoType.SelectedIndex = Math.Max(0, Math.Min(2, s.LogoType));
            ApplyBackground();
            ApplyLogo();

            SetGc.ItemsSource = new[] { "默认（不指定）", "G1GC（推荐）", "ZGC" };
            SetGc.SelectedIndex = Math.Max(0, Math.Min(2, s.GcMode));
            SetIsolate.ItemsSource = new[] { "自动（有 mods 即隔离）", "关闭隔离", "强制隔离" };
            SetIsolate.SelectedIndex = Math.Max(0, Math.Min(2, s.IsolateMode));
            SetJvm.Text = s.JvmArgs ?? "";
            SetWinW.Text = s.WindowWidth.ToString();
            SetWinH.Text = s.WindowHeight.ToString();
            SetFullscreen.IsChecked = s.Fullscreen;
            SetPriority.SelectedIndex = Math.Max(0, Math.Min(2, s.ProcessPriority));
            SetOfflineSkin.IsChecked = s.OfflineSkinPack;
            SetHomeMode.SelectedIndex = Math.Max(0, Math.Min(3, s.CustomHomeType));
            SetHomeUrl.Text = s.CustomHomeUrl ?? "";
            SetHomeUrlRow.Visibility = s.CustomHomeType == CustomHome.ModeRemote ? Visibility.Visible : Visibility.Collapsed;

            // 主题：预设 + HSL 微调 + 深色
            _themeName = s.ThemeName ?? "";
            var preset = Theme.Find(string.IsNullOrEmpty(_themeName) ? Theme.Presets[0].Name : _themeName);
            SetThemeHue.Value = s.ThemeHue > 0 ? Math.Min(360, s.ThemeHue) : preset.Hue;
            SetThemeSat.Value = Math.Round((s.ThemeSat > 0 ? s.ThemeSat : preset.Sat) * 100);
            SetThemeLight.Value = Math.Round((s.ThemeLight > 0 ? s.ThemeLight : preset.Light) * 100);
            SetDarkMode.IsChecked = s.DarkMode;
            ApplyThemeNow();

            SetUpdateNotify.IsChecked = s.UpdateNotify;
            SetAnimSpeed.Value = Math.Max(50, Math.Min(200, s.AnimSpeed * 100));
            if (SetAnimSpeedText != null) SetAnimSpeedText.Text = ((int)SetAnimSpeed.Value) + "%";
            SetIdentity.Text = Placeholders.Identify;
            SetCacheHint.Text = "图片缓存 " + (ImageCache.Size() / 1024.0 / 1024.0).ToString("0.0") + " MB";

            var hidden = s.HiddenNavs ?? new List<string>();
            SetHideTasks.IsChecked = hidden.Contains("tasks");
            SetHideSaves.IsChecked = hidden.Contains("saves");
            SetHideLink.IsChecked = hidden.Contains("link");
            SetHideHelp.IsChecked = hidden.Contains("help");
            ApplyHiddenNavs();

            SetLinkMode.ItemsSource = new[] { "优先直连", "低延迟优先" };
            SetLinkMode.SelectedIndex = s.LinkLatencyFirst ? 1 : 0;
            SetLinkNodes.Text = s.LinkNodes ?? "";
            SetEtVersion.Text = s.EasyTierVersion ?? "";

            _loadingSettings = false;
        }

        // ---------------- 设置页：左栏分类 ----------------

        private void BuildThemeSwatches()
        {
            if (_themeSwatchesBuilt || ThemeSwatchHost == null) return;
            _themeSwatchesBuilt = true;
            foreach (var preset in Theme.Presets)
            {
                var stack = new StackPanel { Orientation = Orientation.Vertical, Width = 56 };
                stack.Children.Add(new Border
                {
                    Width = 28,
                    Height = 28,
                    CornerRadius = new CornerRadius(14),
                    Background = new SolidColorBrush(Theme.Hsl(preset.Hue, preset.Sat, preset.Light)),
                    BorderThickness = new Thickness(1),
                    BorderBrush = global::YCL.UI.Theme.Brush("ShBorder"),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                stack.Children.Add(new TextBlock
                {
                    Text = preset.Name,
                    FontSize = 10.5,
                    Margin = new Thickness(0, 4, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = (Brush)FindResource("Ink2")
                });
                var button = new Button
                {
                    Style = (Style)FindResource("ThemeSwatch"),
                    Uid = preset.Name,
                    Tag = "0",
                    Content = stack,
                    ToolTip = preset.Name
                };
                button.Click += ThemeSwatch_Click;
                ThemeSwatchHost.Children.Add(button);
            }
        }

        private void SetTab_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null) return;
            SetSettingTab(button == SetTabPersonalize ? 1 : button == SetTabOther ? 2 : button == SetTabLink ? 3 : 0);
        }

        private void SetSettingTab(int index)
        {
            index = Math.Max(0, Math.Min(3, index));
            _settingTab = index;
            var tabs = new[] { SetTabStart, SetTabPersonalize, SetTabOther, SetTabLink };
            var panels = new[] { SetPanelStart, SetPanelPersonalize, SetPanelOther, SetPanelLink };
            for (var i = 0; i < tabs.Length; i++)
            {
                if (tabs[i] != null) tabs[i].Tag = i == index ? "1" : "0";
                if (panels[i] != null) panels[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
            }
            if (SetScroll != null) SetScroll.ScrollToTop();

            var current = panels[index];
            if (current == null) return;
            current.Opacity = 0;
            var transform = new TranslateTransform(0, 8);
            current.RenderTransform = transform;
            Anim.Begin("settings-tab", 130, Anim.EaseOut, v =>
            {
                current.Opacity = v;
                transform.Y = 8 * (1 - v);
            }, () =>
            {
                current.Opacity = 1;
                transform.Y = 0;
            });
        }

        /// <summary>测试 CurseForge Key：分别验证基础接口与搜索接口，能搜才算完全可用。</summary>
        private async void TestCfKey_Click(object sender, RoutedEventArgs e)
        {
            var key = SetCfKey.Text.Trim();
            CfKeyStatus.Text = "测试中…";
            try
            {
                var result = await CurseForge.TestKeyAsync(key);
                CfKeyStatus.Text = result;
                if (result.StartsWith("可用"))
                {
                    ResourceRepository.ResetCurseForgeSearchBlock();
                    CfKeyStatus.Foreground = global::YCL.UI.Theme.Brush("ShSuccess");
                }
                else CfKeyStatus.Foreground = (System.Windows.Media.Brush)FindResource("Ink2");
            }
            catch (Exception ex)
            {
                CfKeyStatus.Text = "测试失败：" + ex.Message;
            }
        }

        private void ApplyBackground()
        {
            var path = Config.Current.BackgroundPath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                BackgroundImage.Source = null;
                BackgroundImage.Opacity = 0;
                BackgroundImage.Effect = null;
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
                BackgroundImage.Stretch = Config.Current.BackgroundStretch == 1 ? Stretch.Uniform
                    : Config.Current.BackgroundStretch == 2 ? Stretch.Fill : Stretch.UniformToFill;
                var blur = Math.Max(0, Math.Min(40, Config.Current.BackgroundBlur));
                BackgroundImage.Effect = blur > 0
                    ? new System.Windows.Media.Effects.BlurEffect { Radius = blur, KernelType = System.Windows.Media.Effects.KernelType.Gaussian }
                    : null;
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

        // ---------------- 内存 / 限速 / 线程：分段换算（文档 §5.2、§5.3） ----------------

        /// <summary>
        /// 内存分段：0.3~1.5G 每档 100M，1.5~8G 每档 500M，8~16G 每档 1G，16G 以上每档 2G。
        /// 档位上限按文档 §5.2 的公式（≤1.5G→(总-0.3)/0.1；≤8G→(总-1.5)/0.5+12；
        /// ≤16G→(总-8)+25；否则 (总-16)/2+33），再留 1GB 给系统。
        /// </summary>
        private static void MemoryScale(out int stepMb, out int steps)
        {
            var totalGb = TotalMemoryMb() / 1024.0;
            int raw;
            double stepsRaw;
            if (totalGb <= 1.5) { stepMb = 100; stepsRaw = (totalGb - 0.3) / 0.1; }
            else if (totalGb <= 8) { stepMb = 500; stepsRaw = (totalGb - 1.5) / 0.5 + 12; }
            else if (totalGb <= 16) { stepMb = 1000; stepsRaw = (totalGb - 8) + 25; }
            else { stepMb = 2000; stepsRaw = (totalGb - 16) / 2 + 33; }
            raw = (int)Math.Round(stepsRaw);
            var limit = (int)Math.Max(512, TotalMemoryMb() - 1024);
            while (raw > 0 && SegValue(raw) > limit) raw--;
            steps = Math.Max(1, Math.Min(160, raw));
        }

        /// <summary>档位 → MB（分段累计：0.3G 起，超过 1.5G / 8G / 16G 后步长变大）。</summary>
        private static int SegValue(int index)
        {
            index = Math.Max(0, index);
            if (index <= 12) return 300 + index * 100;
            if (index <= 25) return 1500 + (index - 12) * 500;
            if (index <= 33) return 8000 + (index - 25) * 1000;
            return 16000 + (index - 33) * 2000;
        }

        private static int MemoryFromIndex(int index)
        {
            MemoryScale(out _, out var n);
            return SegValue(Math.Max(0, Math.Min(n, index)));
        }

        private static int IndexFromMemory(int mb)
        {
            MemoryScale(out _, out var n);
            var best = 0;
            var diff = int.MaxValue;
            for (var i = 0; i <= n; i++)
            {
                var d = Math.Abs(SegValue(i) - mb);
                if (d < diff) { diff = d; best = i; }
            }
            return best;
        }

        private void SetMemorySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateMemoryUi();

        private void UpdateMemoryUi()
        {
            if (SetMemoryText == null || SetMemorySlider == null) return;
            var index = (int)Math.Round(SetMemorySlider.Value);
            var mb = MemoryFromIndex(index);
            SetMemoryText.Text = mb + " MB";
            if (SetMemHint != null)
            {
                SetMemHint.Text = string.Format("物理内存 {0:0.0} GB · 上限 {1} MB（{1:0.0} GB）· 建议给游戏 2048~4096 MB",
                    TotalMemoryMb() / 1024.0, MemoryFromIndex((int)Math.Round(SetMemorySlider.Maximum)));
            }
            if (MemSegmentBar != null && MemSegmentBar.Children.Count == 3)
            {
                var thirds = Math.Max(1, SetMemorySlider.Maximum / 3.0);
                MemSegmentBar.Children[0].Opacity = 1;
                MemSegmentBar.Children[1].Opacity = index >= thirds ? 1 : 0.35;
                MemSegmentBar.Children[2].Opacity = index >= thirds * 2 ? 1 : 0.35;
            }
        }

        /// <summary>限速档位 → MB/s：0-14 每档 0.1，15-31 每档 0.5，32-41 每档 1，42 = 不限速。</summary>
        private static double SpeedFromIndex(int index)
        {
            if (index <= 14) return (index + 1) * 0.1;
            if (index <= 31) return (index - 11) * 0.5;
            if (index <= 41) return index - 21;
            return 0;
        }

        private static int IndexFromSpeed(double mbps)
        {
            if (mbps <= 0) return 42;
            if (mbps <= 1.5 + 0.001) return Math.Max(0, (int)Math.Round(mbps / 0.1) - 1);
            if (mbps <= 10 + 0.001) return 11 + (int)Math.Round(mbps / 0.5);
            return Math.Min(41, 21 + (int)Math.Round(mbps));
        }

        private void SetSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateSpeedUi();

        private void UpdateSpeedUi()
        {
            if (SetSpeedText == null || SetSpeedSlider == null) return;
            var index = (int)Math.Round(SetSpeedSlider.Value);
            if (index >= 42) SetSpeedText.Text = "不限速";
            else SetSpeedText.Text = SpeedFromIndex(index).ToString("0.0") + " MB/s";
        }

        private void SetThreadSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateThreadUi();

        private void UpdateThreadUi()
        {
            if (SetThreadText == null || SetThreadSlider == null) return;
            var n = (int)Math.Round(SetThreadSlider.Value);
            SetThreadText.Text = n + " 线程";
            if (SetDownloadHint != null)
                SetDownloadHint.Text = n > 32
                    ? "线程数偏多：机械硬盘和网络会互相抢资源，实际速度可能反而变慢，建议 8~16。"
                    : "线程过多会拖慢机械硬盘并抢占带宽，一般 8~16 足够。";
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
                MsgBox.Warn("这个文件不是可用的 java.exe。", "YCL");
                return;
            }
            Config.Current.JavaPath = dialog.FileName;
            SetJava.Text = dialog.FileName;
            Config.Save();
            LoadJavaList(true);
        }

        // ---------- 游戏目录管理（§7.7） ----------
        private bool _folderUiBusy;

        /// <summary>刷新设置页的目录下拉与下方说明。</summary>
        private void LoadFolderUi()
        {
            _folderUiBusy = true;
            try
            {
                McFolders.EnsureInitialized();
                var list = McFolders.List.ToList();
                SetFolderBox.ItemsSource = list;
                var current = list.FirstOrDefault(p => McFolders.Same(p, Config.Current.McDir));
                SetFolderBox.SelectedItem = current;
                if (current == null && list.Count > 0) SetFolderBox.SelectedIndex = 0;
                UpdateFolderHint();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "刷新游戏目录列表失败");
            }
            finally { _folderUiBusy = false; }
        }

        private void UpdateFolderHint()
        {
            var cur = McFolders.Current;
            var count = McFolders.CountVersions(cur);
            var text = "当前：" + cur + "\n共 " + count + " 个版本";
            if (!Directory.Exists(cur)) text += "（目录不存在，启动时会自动创建）";
            else if (count == 0) text += "（还没有安装版本）";
            SetFolderHint.Text = text;
        }

        private async void SetFolderBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_folderUiBusy) return;
            if (!(SetFolderBox.SelectedItem is string target)) return;
            if (McFolders.Same(target, Config.Current.McDir)) { UpdateFolderHint(); return; }

            var busy = McFolders.BusyReason();
            if (busy != null)
            {
                MsgBox.Warn(busy, "无法切换游戏目录");
                LoadFolderUi();
                return;
            }

            McFolders.Switch(target);
            Log.Info("切换游戏目录：" + target);
            await RefreshWithLoadingAsync();
            LoadFolderUi();
            Notify.Success("已切换到 " + target);

            if (McFolders.AutoEnableIsolation(target))
            {
                SetIsolate.SelectedIndex = 2;
                Notify.Info("根目录里有散装 Mod，已自动开启版本隔离");
            }
        }

        private void FolderBrowse_Click(object sender, RoutedEventArgs e)
        {
            var busy = McFolders.BusyReason();
            if (busy != null) { MsgBox.Warn(busy, "无法添加游戏目录"); return; }
            var path = PickFolder("选择已有的 .minecraft 文件夹", McFolders.Current);
            if (path == null) return;
            if (!McFolders.Add(path, out var error)) { MsgBox.Warn(error, "无法添加游戏目录"); return; }
            LoadFolderUi();
            Notify.Success("已添加：" + McFolders.Normalize(path));
        }

        private void FolderCreate_Click(object sender, RoutedEventArgs e)
        {
            var busy = McFolders.BusyReason();
            if (busy != null) { MsgBox.Warn(busy, "无法新建游戏目录"); return; }

            var current = McFolders.Current;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) parent = Paths.Base;
            parent = PickFolder("选择新目录放在哪个文件夹下", parent);
            if (parent == null) return;

            var name = MsgBox.Input("新建游戏目录",
                "会在下面这个位置创建文件夹，并自动生成 versions 与 launcher_profiles.json：\n" + parent,
                ".minecraft");
            if (name == null) return;

            if (!McFolders.Create(parent, name.Trim(), out var path, out var error))
            {
                MsgBox.Warn(error, "新建失败");
                return;
            }
            LoadFolderUi();
            SetFolderBox.SelectedItem = McFolders.List.FirstOrDefault(p => McFolders.Same(p, path));
            Log.Info("新建游戏目录：" + path);
            Notify.Success("已新建：" + path);
        }

        private async void FolderRename_Click(object sender, RoutedEventArgs e)
        {
            var busy = McFolders.BusyReason();
            if (busy != null) { MsgBox.Warn(busy, "无法重命名游戏目录"); return; }

            var current = McFolders.Current;
            if (!Directory.Exists(current)) { MsgBox.Warn("当前目录不存在，无法重命名。", "无法重命名"); return; }
            var oldName = Path.GetFileName(current);
            var name = MsgBox.Input("重命名游戏目录", "当前路径：" + current, oldName);
            if (name == null) return;
            name = name.Trim();
            if (name == oldName) return;

            if (!McFolders.Rename(current, name, out var newPath, out var error))
            {
                MsgBox.Warn(error, "重命名失败");
                return;
            }
            await RefreshInstalledAsync();
            LoadFolderUi();
            SetFolderBox.SelectedItem = McFolders.List.FirstOrDefault(p => McFolders.Same(p, newPath));
            Log.Info($"游戏目录重命名：{current} -> {newPath}");
            Notify.Success("已重命名为 " + newPath);
        }

        private void FolderOpen_Click(object sender, RoutedEventArgs e)
        {
            var current = McFolders.Current;
            try
            {
                if (!Directory.Exists(current)) Directory.CreateDirectory(current);
                Process.Start("explorer.exe", "\"" + current + "\"");
            }
            catch (Exception ex)
            {
                MsgBox.Warn("打开目录失败：" + ex.Message, "无法打开");
            }
        }

        private async void FolderRefresh_Click(object sender, RoutedEventArgs e)
        {
            McFolders.Rescan();
            await RefreshWithLoadingAsync();
            LoadFolderUi();
            Notify.Info("已刷新，共 " + McFolders.CountVersions(McFolders.Current) + " 个版本");
        }

        private async void FolderRemove_Click(object sender, RoutedEventArgs e)
        {
            var busy = McFolders.BusyReason();
            if (busy != null) { MsgBox.Warn(busy, "无法移出列表"); return; }
            var current = McFolders.Current;
            if (McFolders.List.Count <= 1)
            {
                MsgBox.Info("列表里只剩这一个目录了，至少要保留一个。", "无法移出");
                return;
            }
            if (!MsgBox.Confirm("把下面这个目录移出列表？\n\n" + current + "\n\n只会从列表里去掉，磁盘上的文件不会删除。", "移出列表"))
                return;

            var wasCurrent = McFolders.Same(current, Config.Current.McDir);
            McFolders.Remove(current);
            LoadFolderUi();
            if (wasCurrent)
            {
                await RefreshInstalledAsync();
                Notify.Info("已移出，当前目录切换到 " + McFolders.Current);
            }
            else Notify.Info("已移出列表");
        }

        private async void FolderDelete_Click(object sender, RoutedEventArgs e)
        {
            var busy = McFolders.BusyReason();
            if (busy != null) { MsgBox.Warn(busy, "无法删除游戏目录"); return; }
            var current = McFolders.Current;
            if (!Directory.Exists(current))
            {
                MsgBox.Warn("这个目录已经不存在了，可以直接移出列表。", "无法删除");
                return;
            }

            if (!MsgBox.Confirm("即将删除整个游戏目录：\n\n" + current +
                                "\n\n里面的所有版本、存档、Mod、资源文件都会一起删除，无法撤销。", "删除游戏目录"))
                return;
            if (!MsgBox.Confirm("这是第二次确认：真的要永久删除这个目录吗？", "再次确认"))
                return;

            var word = MsgBox.Input("最后确认", "请输入 Potato（区分大小写）以继续删除：", "");
            if (word == null) return;
            if (!string.Equals(word.Trim(), "Potato", StringComparison.Ordinal))
            {
                MsgBox.Warn("输入不匹配，已取消删除。", "已取消");
                return;
            }

            if (!McFolders.Delete(current, out var error))
            {
                MsgBox.Warn(error, "删除失败");
                return;
            }
            Log.Warn("已删除游戏目录：" + current);
            await RefreshInstalledAsync();
            LoadFolderUi();
            Notify.Success("已删除：" + current);
        }

        /// <summary>系统文件夹选择框（WinForms，避免引入第三方对话框库）。</summary>
        private string PickFolder(string description, string initial)
        {
            try
            {
                using (var dialog = new System.Windows.Forms.FolderBrowserDialog())
                {
                    dialog.Description = description;
                    dialog.ShowNewFolderButton = true;
                    if (!string.IsNullOrEmpty(initial) && Directory.Exists(initial))
                        dialog.SelectedPath = initial;
                    var owner = new FolderPickerOwner(new System.Windows.Interop.WindowInteropHelper(this).Handle);
                    return dialog.ShowDialog(owner) == System.Windows.Forms.DialogResult.OK
                        ? dialog.SelectedPath
                        : null;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "打开文件夹选择框失败");
                return null;
            }
        }

        private sealed class FolderPickerOwner : System.Windows.Forms.IWin32Window
        {
            public FolderPickerOwner(IntPtr handle) { Handle = handle; }
            public IntPtr Handle { get; }
        }

        private void JavaOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (SetJavaList.SelectedItem is JavaInfo java && File.Exists(java.Path))
                Process.Start("explorer.exe", "/select,\"" + java.Path + "\"");
        }
        /// <summary>导出设置（§5.3）：账号与密钥不会写进文件。</summary>
        private void ExportSettings_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "YCL 设置|*.json",
                FileName = "YCL-设置-" + DateTime.Now.ToString("yyyyMMdd") + ".json",
                Title = "导出设置"
            };
            if (dialog.ShowDialog(this) != true) return;

            try
            {
                File.WriteAllText(dialog.FileName, Config.ExportJson(), new UTF8Encoding(false));
                SetBackupHint.Text = "已导出：" + Path.GetFileName(dialog.FileName);
                Notify.Show("设置已导出", NotifyKind.Success);
                Log.Info("已导出设置：" + dialog.FileName);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "导出设置失败");
                MsgBox.Error("导出失败：" + ex.Message, "导出设置");
            }
        }

        /// <summary>导入设置（§5.3）：覆盖后立即应用，账号与密钥保持不变。</summary>
        private void ImportSettings_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "YCL 设置|*.json",
                Title = "导入设置"
            };
            if (dialog.ShowDialog(this) != true) return;

            string text;
            try { text = File.ReadAllText(dialog.FileName); }
            catch (Exception ex)
            {
                MsgBox.Error("读取文件失败：" + ex.Message, "导入设置");
                return;
            }

            if (!MsgBox.Confirm("导入会用文件里的设置覆盖当前设置。\n\n账号与 CurseForge 密钥不受影响。继续？", "导入设置"))
                return;

            var error = Config.ImportJson(text);
            if (error != null)
            {
                MsgBox.Warn(error, "导入失败");
                return;
            }

            try
            {
                LoadSettingsToUi();
                Anim.Speed = Math.Max(0.5, Math.Min(2, Config.Current.AnimSpeed));
                UpdateTabs();
                RefreshCustomHome(true, false);
                SetBackupHint.Text = "已导入并应用：" + Path.GetFileName(dialog.FileName);
                Notify.Show("设置已导入并应用", NotifyKind.Success);
                Log.Info("已导入设置：" + dialog.FileName);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "应用导入的设置失败");
                MsgBox.Warn("设置已写入，但应用时出错：" + ex.Message + "\n重启启动器可确保全部生效。", "导入设置");
            }
        }

        private async void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var s = Config.Current;
                var oldJava = s.JavaPath;
                s.JavaPath = SetJava.Text.Trim();
                s.MemoryMB = MemoryFromIndex((int)Math.Round(SetMemorySlider.Value));
                s.MsClientId = SetMsClient.Text.Trim();
                s.ServerLogin = Math.Max(0, Math.Min(1, SetServerLogin.SelectedIndex));
                s.CurseForgeApiKey = SetCfKey.Text.Trim();
                s.DownloadSource = SetSource.SelectedIndex == 2 ? "official"
                    : SetSource.SelectedIndex == 1 ? "bmclapi" : "auto";
                s.ResourcePlatform = new[] { "all", "modrinth", "curseforge" }[Math.Max(0, Math.Min(2, SetModPlatform.SelectedIndex))];
                s.GcMode = Math.Max(0, SetGc.SelectedIndex);
                s.IsolateMode = Math.Max(0, SetIsolate.SelectedIndex);
                s.DownloadThreads = (int)Math.Round(SetThreadSlider.Value);
                s.SpeedLimitIndex = (int)Math.Round(SetSpeedSlider.Value);
                s.MaxDownloadSpeed = SpeedFromIndex(s.SpeedLimitIndex);
                s.BackgroundPath = SetBackground.Text.Trim();
                s.BackgroundOpacity = SetBgOpacity.Value;
                s.BackgroundBlur = (int)Math.Round(SetBgBlur.Value);
                s.BackgroundStretch = Math.Max(0, SetBgStretch.SelectedIndex);
                s.LogoType = Math.Max(0, SetLogoType.SelectedIndex);
                s.JvmArgs = SetJvm.Text.Trim();
                s.WindowWidth = int.TryParse(SetWinW.Text.Trim(), out var w) ? Math.Max(320, w) : 854;
                s.WindowHeight = int.TryParse(SetWinH.Text.Trim(), out var h) ? Math.Max(240, h) : 480;
                s.Fullscreen = SetFullscreen.IsChecked == true;
                s.ProcessPriority = Math.Max(0, Math.Min(2, SetPriority.SelectedIndex));
                s.OfflineSkinPack = SetOfflineSkin.IsChecked == true;
                s.CustomHomeType = Math.Max(0, Math.Min(3, SetHomeMode.SelectedIndex));
                s.CustomHomeUrl = SetHomeUrl.Text.Trim();
                s.ThemeName = _themeName;
                s.ThemeHue = SetThemeHue.Value;
                s.ThemeSat = SetThemeSat.Value / 100.0;
                s.ThemeLight = SetThemeLight.Value / 100.0;
                s.DarkMode = SetDarkMode.IsChecked == true;
                s.UpdateNotify = SetUpdateNotify.IsChecked == true;
                s.AnimSpeed = SetAnimSpeed.Value / 100.0;
                s.HiddenNavs = CollectHiddenNavs();
                s.LinkLatencyFirst = SetLinkMode.SelectedIndex == 1;
                s.LinkNodes = SetLinkNodes.Text.Trim();
                s.EasyTierVersion = SetEtVersion.Text.Trim();

                ApplyBackground();
                ApplyLogo();
                ApplyHiddenNavs();
                UpdateTabs();
                Anim.Speed = Math.Max(0.5, Math.Min(2, s.AnimSpeed));
                Config.Save();

                if (!string.Equals(oldJava, s.JavaPath, StringComparison.OrdinalIgnoreCase))
                {
                    await Task.Run(() => JavaFinder.Scan(true));
                    LoadJavaList(false);
                }
                await RefreshInstalledAsync();
                RefreshCustomHome(true, false);
                UpdateStartupSummary();
                SaveHint.Text = "已保存";
                Log.Info("设置已保存");

                // 填了 CurseForge Key 就顺手测一次，省得用户再点一次「测试 Key」。
                var cfKey = s.CurseForgeApiKey;
                if (!string.IsNullOrWhiteSpace(cfKey))
                {
                    CfKeyStatus.Text = "检测中…";
                    try
                    {
                        var result = await CurseForge.TestKeyAsync(cfKey);
                        CfKeyStatus.Text = result;
                        CfKeyStatus.Foreground = result.StartsWith("可用")
                            ? (Brush)FindResource("Success")
                            : (Brush)FindResource("Ink2");
                        if (result.StartsWith("可用")) ResourceRepository.ResetCurseForgeSearchBlock();
                    }
                    catch (Exception ex) { CfKeyStatus.Text = "检测失败：" + ex.Message; }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "保存设置失败");
            }
        }

        // ---------------- 主题 ----------------

        private void ThemeSwatch_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null) return;
            var preset = Theme.Find(button.Uid);
            _themeName = preset.Name;
            _loadingSettings = true;
            SetThemeHue.Value = preset.Hue;
            SetThemeSat.Value = Math.Round(preset.Sat * 100);
            SetThemeLight.Value = Math.Round(preset.Light * 100);
            _loadingSettings = false;
            ApplyThemeNow();

            var s = Config.Current;
            s.ThemeName = preset.Name;
            s.ThemeHue = preset.Hue;
            s.ThemeSat = preset.Sat;
            s.ThemeLight = preset.Light;
            Config.Save();
        }

        private void Theme_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loadingSettings || !_themeSwatchesBuilt) return;
            _themeName = ""; // 手动微调后视为自定义
            ApplyThemeNow();
        }

        private void SetDarkMode_Changed(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings) return;
            Config.Current.DarkMode = SetDarkMode.IsChecked == true;
            ApplyThemeNow();
            Config.Save();
        }

        private void ApplyThemeNow()
        {
            if (SetThemeHue == null) return;
            var hue = SetThemeHue.Value;
            var sat = SetThemeSat.Value / 100.0;
            var light = SetThemeLight.Value / 100.0;
            var dark = SetDarkMode.IsChecked == true;
            Theme.Refresh(hue, sat, light, dark);
            if (SetThemeHint != null)
            {
                SetThemeHint.Text = string.Format("当前：{0}　色相 {1:0}°　饱和度 {2:0}%　明度 {3:0}%{4}。修改立即生效。",
                    string.IsNullOrEmpty(_themeName) ? "自定义" : _themeName, hue, sat * 100, light * 100,
                    dark ? "　深色" : "");
            }
            RefreshSwatchSelection();
        }

        private void RefreshSwatchSelection()
        {
            if (ThemeSwatchHost == null) return;
            foreach (var child in ThemeSwatchHost.Children)
            {
                var button = child as Button;
                if (button == null) continue;
                button.Tag = string.Equals(button.Uid, _themeName, StringComparison.Ordinal) ? "1" : "0";
            }
        }

        // ---------------- 背景 / Logo ----------------

        private void SetBgBlur_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (SetBgBlurText != null) SetBgBlurText.Text = ((int)e.NewValue) + " px";
            if (_loadingSettings) return;
            Config.Current.BackgroundBlur = (int)e.NewValue;
            ApplyBackground();
        }

        private void SetBgStretch_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingSettings) return;
            Config.Current.BackgroundStretch = Math.Max(0, SetBgStretch.SelectedIndex);
            ApplyBackground();
        }

        private void SetLogoType_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingSettings) return;
            Config.Current.LogoType = Math.Max(0, SetLogoType.SelectedIndex);
            ApplyLogo();
        }

        private void ApplyLogo()
        {
            if (LogoText == null) return;
            var type = Math.Max(0, Math.Min(2, Config.Current.LogoType));
            LogoText.Inlines.Clear();
            LogoText.FontSize = type == 2 ? 21 : 18;
            if (type == 0)
            {
                LogoText.Inlines.Add(new System.Windows.Documents.Run("YCL"));
                return;
            }
            var mark = new System.Windows.Documents.Run("◆")
            {
                Foreground = (Brush)FindResource("Accent")
            };
            LogoText.Inlines.Add(mark);
            if (type == 1) LogoText.Inlines.Add(new System.Windows.Documents.Run(" YCL"));
        }

        private void SetAnimSpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (SetAnimSpeedText != null) SetAnimSpeedText.Text = ((int)e.NewValue) + "%";
            if (_loadingSettings) return;
            Anim.Speed = Math.Max(0.5, Math.Min(2, e.NewValue / 100.0));
        }

        // ---------------- 页签隐藏（文档 §5.4） ----------------

        private List<string> CollectHiddenNavs()
        {
            var list = new List<string>();
            if (SetHideTasks.IsChecked == true) list.Add("tasks");
            if (SetHideSaves.IsChecked == true) list.Add("saves");
            if (SetHideLink.IsChecked == true) list.Add("link");
            if (SetHideHelp.IsChecked == true) list.Add("help");
            return list;
        }

        private void ApplyHiddenNavs()
        {
            var hidden = Config.Current.HiddenNavs ?? new List<string>();
            var hide = !_showAllNav;
            NavTasks.Visibility = hide && hidden.Contains("tasks") ? Visibility.Collapsed : Visibility.Visible;
            NavSaves.Visibility = hide && hidden.Contains("saves") ? Visibility.Collapsed : Visibility.Visible;
            NavLink.Visibility = hide && hidden.Contains("link") ? Visibility.Collapsed : Visibility.Visible;
            NavHelp.Visibility = hide && hidden.Contains("help") ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ToggleForceNav()
        {
            _showAllNav = !_showAllNav;
            ApplyHiddenNavs();
            Notify.Info(_showAllNav ? "已临时显示全部页面，再按 F12 恢复隐藏" : "已按设置隐藏页面");
        }

        // ---------------- 各分类初始化 ----------------

        private void InitPage_Click(object sender, RoutedEventArgs e)
        {
            var names = new[] { "启动", "个性化", "其他", "联机" };
            var tips = new[]
            {
                "将把内存、Java、窗口、GC 与 JVM 参数恢复默认，不影响已安装的版本。",
                "将恢复默认主题、背景、Logo、音乐与主页设置；外部图片和音乐文件不会被删除。",
                "将恢复下载源、线程、限速、密钥与动画速度等默认值。",
                "将恢复联机延迟模式、节点与 EasyTier 版本。"
            };
            var index = Math.Max(0, Math.Min(3, _settingTab));
            if (!MsgBox.Confirm(tips[index], "初始化「" + names[index] + "」")) return;

            var s = Config.Current;
            switch (index)
            {
                case 0:
                    s.MemoryMB = 2048;
                    s.JavaPath = "";
                    s.JvmArgs = "";
                    s.GcMode = 1;
                    s.IsolateMode = 0;
                    s.WindowWidth = 854;
                    s.WindowHeight = 480;
                    s.Fullscreen = false;
                    s.ProcessPriority = 0;
                    s.OfflineSkinPack = true;
                    break;
                case 1:
                    s.BackgroundPath = "";
                    s.BackgroundOpacity = 0.18;
                    s.BackgroundBlur = 0;
                    s.BackgroundStretch = 0;
                    s.LogoType = 0;
                    s.CustomHomeType = 0;
                    s.HiddenNavs = new List<string>();
                    s.ThemeName = Theme.Presets[0].Name;
                    s.ThemeHue = 0;
                    s.ThemeSat = 0;
                    s.ThemeLight = 0;
                    s.DarkMode = false;
                    break;
                case 2:
                    s.DownloadSource = "auto";
                    s.ResourcePlatform = "all";
                    s.DownloadThreads = 8;
                    s.SpeedLimitIndex = 42;
                    s.MaxDownloadSpeed = 0;
                    s.UpdateNotify = true;
                    s.AnimSpeed = 1.0;
                    break;
                default:
                    s.LinkLatencyFirst = false;
                    s.LinkNodes = "";
                    s.EasyTierVersion = "";
                    break;
            }

            Config.Save();
            Theme.ApplyFromConfig();
            ApplyBackground();
            ApplyLogo();
            ApplyHiddenNavs();
            Anim.Speed = Math.Max(0.5, Math.Min(2, s.AnimSpeed));
            LoadSettingsToUi();
            Notify.Success("「" + names[index] + "」已恢复默认值");
        }

        // ---------------- 缓存 / 识别码 / 联机 ----------------

        private void CacheOpen_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(Paths.Data);
                Process.Start("explorer.exe", "\"" + Paths.Data.TrimEnd('\\') + "\"");
            }
            catch (Exception ex) { Log.Error(ex, "打开缓存目录失败"); }
        }

        private void CacheClear_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                ImageCache.Clear();
                SetCacheHint.Text = "图片缓存已清空";
                Notify.Success("图片缓存已清空，下次浏览资源时会重新下载图标");
            }
            catch (Exception ex) { Log.Error(ex, "清空图片缓存失败"); }
        }

        private void CopyIdentity_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(Placeholders.Identify ?? "");
                Notify.Success("识别码已复制");
            }
            catch (Exception ex) { Log.Warn("复制识别码失败：" + ex.Message); }
        }

        private void LinkStatus_Click(object sender, RoutedEventArgs e)
        {
            try { Process.Start("https://easytier.cn/"); }
            catch (Exception ex) { Log.Warn("打开节点状态页失败：" + ex.Message); }
        }

        private void LinkReset_Click(object sender, RoutedEventArgs e)
        {
            Config.Current.LinkLastInvite = "";
            Config.Save();
            Notify.Success("联机缓存已重置");
        }

        // ---------------- 右下附加按钮（§2.4） ----------------

        private void ScrollTop_Click(object sender, RoutedEventArgs e)
        {
            var scroller = FindActiveScroller();
            if (scroller == null || scroller.VerticalOffset <= 0) return;
            var from = scroller.VerticalOffset;
            Anim.Begin("scroll-top-" + scroller.GetHashCode(), 300, Anim.EaseOut,
                v => scroller.ScrollToVerticalOffset(from * (1 - v)), null);
        }

        /// <summary>当前页里最高的可滚动区域（各页布局不同，直接找最大的那个）。</summary>
        private ScrollViewer FindActiveScroller()
        {
            ScrollViewer best = null;
            foreach (var viewer in VisualChildren<ScrollViewer>(RootContent))
            {
                if (!viewer.IsVisible || viewer.ScrollableHeight <= 0) continue;
                if (best == null || viewer.ActualHeight > best.ActualHeight) best = viewer;
            }
            return best;
        }

        private static IEnumerable<T> VisualChildren<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) yield break;
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T typed) yield return typed;
                foreach (var item in VisualChildren<T>(child)) yield return item;
            }
        }

        private void RootContent_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (ScrollTopButton == null) return;
            // 只有当前页的主滚动区才影响「回到顶部」按钮，列表内部的滚动不算
            var viewer = e.OriginalSource as ScrollViewer;
            if (viewer == null || viewer != FindActiveScroller())
            {
                if (ScrollTopButton.Visibility == Visibility.Visible && FindActiveScroller() == null)
                    ScrollTopButton.Visibility = Visibility.Collapsed;
                return;
            }
            ScrollTopButton.Visibility = viewer.VerticalOffset > 120 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void EndGame_Click(object sender, RoutedEventArgs e)
        {
            if (!Launcher.AnyGameRunning)
            {
                Notify.Info("当前没有正在运行的游戏");
                return;
            }
            if (!MsgBox.Confirm("确定要结束正在运行的游戏吗？未保存的进度会丢失。", "结束游戏")) return;
            var killed = Launcher.KillAll();
            Notify.Info(killed > 0 ? "已结束 " + killed + " 个游戏进程" : "没有可结束的进程");
            UpdateLaunchButtonState();
        }

        // ---------------- 窗口贴合工作区（§2.1） ----------------

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            try
            {
                var source = PresentationSource.FromVisual(this) as HwndSource;
                source?.AddHook(WindowProc);
            }
            catch (Exception ex) { Log.Warn("安装窗口消息钩子失败：" + ex.Message); }
        }

        private static IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == 0x0024) // WM_GETMINMAXINFO
            {
                FixMaximizedBounds(hwnd, lParam);
                handled = true;
            }
            return IntPtr.Zero;
        }

        private static void FixMaximizedBounds(IntPtr hwnd, IntPtr lParam)
        {
            try
            {
                var monitor = MonitorFromWindow(hwnd, 0x00000002); // MONITOR_DEFAULTTONEAREST
                if (monitor == IntPtr.Zero) return;
                var info = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (!GetMonitorInfo(monitor, ref info)) return;

                var minMax = (MINMAXINFO)Marshal.PtrToStructure(lParam, typeof(MINMAXINFO));
                var work = info.rcWork;
                var screen = info.rcMonitor;
                minMax.ptMaxPosition.x = work.left - screen.left;
                minMax.ptMaxPosition.y = work.top - screen.top;
                minMax.ptMaxSize.x = work.right - work.left;
                minMax.ptMaxSize.y = work.bottom - work.top;
                minMax.ptMaxTrackSize.x = minMax.ptMaxSize.x;
                minMax.ptMaxTrackSize.y = minMax.ptMaxSize.y;
                Marshal.StructureToPtr(minMax, lParam, true);
            }
            catch (Exception ex) { Log.Warn("修正最大化尺寸失败：" + ex.Message); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    }
}
