using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>
    /// 游戏进程监视：日志五级进度 + 窗口轮询 + 崩溃关键字（文档 §9）。
    /// 不阻塞 UI，状态通过事件回传。
    /// </summary>
    public sealed class GameWatcher : IDisposable
    {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder text, int maxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        private static readonly string[] WindowClasses =
        {
            "GLFW30", "SDL_app", "LWJGL", "SunAwtFrame"
        };

        private static readonly string[] StageNames =
        {
            "等待游戏输出", "正在设置用户", "正在加载 LWJGL", "正在初始化音频",
            "正在加载纹理", "游戏窗口已出现"
        };

        /// <summary>崩溃特征（PCL ModWatcher.vb:214-236）。</summary>
        private static readonly string[] CrashKeywords =
        {
            "Crash report saved to", "Could not save crash report to",
            "This crash report has been saved to:",
            "/ERROR]: Unable to launch",
            "An exception was thrown, the game will display an error screen and halt."
        };

        /// <summary>
        /// 正常关闭信号（PCL ModWatcher.vb:216-218）。
        /// 这两个原来被列在崩溃关键字里，会把玩家正常退出误报成崩溃。
        /// </summary>
        private static readonly string[] NormalCloseKeywords =
        {
            "Someone is closing me!", "Restarting Minecraft with command"
        };

        private readonly Process _process;
        private readonly DateTime? _releaseTime;
        private readonly object _logLock = new object();
        private readonly List<string> _logLines = new List<string>();
        private readonly TaskCompletionSource<bool> _windowReady =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private int _stage = -1;
        private bool _windowFound;
        private bool _crashReported;
        private bool _normalClose;
        private bool _killed;
        private bool _disposed;

        public event Action<string> StatusChanged;
        public event Action<string> Crashed;
        public string WindowTitle { get; private set; } = "";
        public int Stage => _stage;
        public string StageText => _stage >= 0 && _stage < StageNames.Length ? StageNames[_stage] : "等待游戏输出";
        /// <summary>游戏是否自己正常关闭（不是崩溃）。</summary>
        public bool NormalClose => _normalClose;
        public bool HasExited
        {
            get { try { return _process.HasExited; } catch { return true; } }
        }

        public GameWatcher(Process process, DateTime? releaseTime = null)
        {
            _process = process ?? throw new ArgumentNullException(nameof(process));
            _releaseTime = releaseTime;
            _last = this;
        }

        private static GameWatcher _last;

        /// <summary>
        /// 最近一次启动捕获到的游戏输出（PCL ModCrash.vb:76-82 的 LatestLog / RawOutput.log）。
        /// 崩溃分析时把它当作一份 Minecraft 日志纳入，避免「日志还没落盘就退出」时分析不到原因。
        /// </summary>
        public static IList<string> LastOutput
        {
            get
            {
                var watcher = _last;
                if (watcher == null) return null;
                lock (watcher._logLock) return new List<string>(watcher._logLines);
            }
        }

        public void Start()
        {
            Log.Written += OnLogWritten;
            _ = Task.Run(WatchLoopAsync);
        }

        private void OnLogWritten(string line)
        {
            if (string.IsNullOrEmpty(line) || line.IndexOf("[MC]", StringComparison.Ordinal) < 0) return;
            lock (_logLock)
            {
                _logLines.Add(line);
                if (_logLines.Count > 500) _logLines.RemoveRange(0, _logLines.Count - 500);
            }
        }

        private async Task WatchLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested && !HasExited)
                {
                    UpdateStage();
                    CheckCrash();

                    if (!_windowFound)
                    {
                        var window = FindGameWindow();
                        if (window != IntPtr.Zero)
                        {
                            _windowFound = true;
                            SetStage(5);
                            _windowReady.TrySetResult(true);
                        }
                    }

                    try { await Task.Delay(300, _cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }

                if (!_windowFound) _windowReady.TrySetResult(false);
                // 进程退出后再跑一轮：崩溃日志往往在退出前最后一刻才写出
                UpdateStage();
                CheckCrash();
                CheckExitCode();
            }
            catch (Exception ex) { Log.Warn("游戏监视异常：" + ex.Message); }
            finally
            {
                // 循环结束后自行释放，避免外部 Exited 回调抢先 Dispose 导致漏掉退出码判定
                Dispose();
            }
        }

        /// <summary>
        /// PCL ModWatcher.vb:160-179：窗口出现前就退出、或运行中退出码非 0，都视为崩溃。
        /// PCL 额外要求 ReleaseTime.Year &gt;= 2012（更早的版本退出码本来就不可靠）。
        /// </summary>
        private void CheckExitCode()
        {
            // 启动器主动结束的游戏不算崩溃（PCL ModWatcher.vb:381-389）
            if (_crashReported || _normalClose || _killed) return;
            int exitCode;
            try { exitCode = _process.ExitCode; }
            catch { return; }

            if (!_windowFound)
            {
                ReportCrash("游戏在窗口出现前就退出了（退出码 " + exitCode + "）");
                return;
            }
            if (exitCode == 0) return;
            if (_releaseTime.HasValue && _releaseTime.Value.Year < 2012) return;
            ReportCrash("游戏退出码异常：" + exitCode);
        }

        private void ReportCrash(string reason)
        {
            if (_crashReported) return;
            _crashReported = true;
            Crashed?.Invoke(reason);
        }

        private void UpdateStage()
        {
            // PCL ModWatcher.vb:199-211
            var stage = 0;
            if (HasLine("Setting user:")) stage = 1;
            if (HasLine("lwjgl version")) stage = 2;
            if (HasLine("OpenAL initialized") || HasLine("Starting up SoundSystem")) stage = 3;
            // PCL：材质图集行在不同版本格式不一，用三个关键字同时出现判定，另有 Found animation info 兜底
            if (HasAtlasLine() || HasLine("Found animation info")) stage = 4;
            if (stage > _stage) SetStage(stage);
        }

        /// <summary>PCL ModWatcher.vb:208：Created + textures + -atlas 三者同行出现。</summary>
        private bool HasAtlasLine()
        {
            lock (_logLock)
                return _logLines.Any(l =>
                    l.IndexOf("Created", StringComparison.Ordinal) >= 0 &&
                    l.IndexOf("textures", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    l.IndexOf("-atlas", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private void SetStage(int stage)
        {
            if (stage <= _stage) return;
            _stage = stage;
            StatusChanged?.Invoke(StageText);
        }

        private void CheckCrash()
        {
            if (_crashReported || _normalClose) return;
            // PCL ModWatcher.vb:216-218：这两句是玩家正常退出/重开，不是崩溃
            if (NormalCloseKeywords.Any(HasLine))
            {
                _normalClose = true;
                Log.Info("[监视] 识别为正常关闭的日志");
                return;
            }
            foreach (var keyword in CrashKeywords)
            {
                if (!HasLine(keyword)) continue;
                ReportCrash(keyword);
                return;
            }
        }

        /// <summary>
        /// PCL ModWatcher.vb:215：整段判断都跳过 [CHAT] 行，否则玩家聊天内容
        /// （比如打出一句 "Crash report saved to"）会误触发崩溃上报。
        /// </summary>
        private bool HasLine(string keyword)
        {
            lock (_logLock)
                return _logLines.Any(l =>
                    l.IndexOf("[CHAT]", StringComparison.Ordinal) < 0 &&
                    l.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private IntPtr FindGameWindow()
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((hWnd, _) =>
            {
                if (found != IntPtr.Zero) return true;

                var cls = new StringBuilder(512);
                GetClassName(hWnd, cls, cls.Capacity);
                var className = cls.ToString();
                if (!WindowClasses.Any(c => string.Equals(c, className, StringComparison.OrdinalIgnoreCase)))
                    return true;

                // PCL ModWatcher.vb:322-323：SDL 会先建隐藏窗口，初始化完才显示（#9073），
                // 所以只有 SDL_app 才要求可见，其余类名的窗口可能在显示前就被用到
                if (string.Equals(className, "SDL_app", StringComparison.OrdinalIgnoreCase) &&
                    !IsWindowVisible(hWnd))
                    return true;

                var title = new StringBuilder(512);
                GetWindowText(hWnd, title, title.Capacity);
                var text = title.ToString();
                // PCL ModWatcher.vb:330-331：Mod 可以改标题，所以不校验是否 Minecraft 打头；
                // 但要反选 SDL 占位窗口、PopupMessageWindow、GLFW message window、Hidden Utility Window
                if (string.IsNullOrWhiteSpace(text) ||
                    string.Equals(text, "SDL_app", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(text, "PopupMessageWindow", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("GLFW", StringComparison.OrdinalIgnoreCase) ||
                    text.EndsWith("Hidden Utility Window", StringComparison.OrdinalIgnoreCase))
                    return true;

                GetWindowThreadProcessId(hWnd, out var pid);
                if (pid != (uint)_process.Id) return true;

                // PCL ModWatcher.vb:279：FML / Quilt Loader 窗口是 Mod Loader 的加载窗口，不是游戏主窗口，
                // 但它出现说明游戏已经起来了，所以照样把阶段推到「窗口已出现」
                WindowTitle = text;
                found = hWnd;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>等待窗口出现；返回 false 表示进程退出或超时。</summary>
        public async Task<bool> WaitForWindowAsync(TimeSpan timeout, CancellationToken ct = default)
        {
            var timeoutTask = Task.Delay(timeout, ct);
            var completed = await Task.WhenAny(_windowReady.Task, timeoutTask).ConfigureAwait(false);
            if (completed != _windowReady.Task)
            {
                _windowReady.TrySetResult(false);
                return false;
            }
            return await _windowReady.Task.ConfigureAwait(false);
        }

        /// <summary>由启动器主动结束游戏（PCL ModWatcher.vb:381-389 置 Canceled，不算崩溃）。</summary>
        public void Kill()
        {
            _killed = true;
            try { if (!HasExited) _process.Kill(); }
            catch (Exception ex) { Log.Warn("结束游戏进程失败：" + ex.Message); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Log.Written -= OnLogWritten;
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            _windowReady.TrySetResult(false);
            try { _cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }
}
