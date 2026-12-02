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
            "GLFW30", "SDL_app", "LWCJGL", "SunAwtFrame"
        };

        private static readonly string[] StageNames =
        {
            "等待游戏输出", "正在设置用户", "正在加载 LWJGL", "正在初始化音频",
            "正在加载纹理", "游戏窗口已出现"
        };

        private static readonly string[] CrashKeywords =
        {
            "Crash report saved to", "Could not save crash report to", "Unable to launch",
            "Someone is closing me!", "Restarting Minecraft with command"
        };

        private readonly Process _process;
        private readonly object _logLock = new object();
        private readonly List<string> _logLines = new List<string>();
        private readonly TaskCompletionSource<bool> _windowReady =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private int _stage = -1;
        private bool _crashReported;
        private bool _disposed;

        public event Action<string> StatusChanged;
        public event Action<string> Crashed;
        public string WindowTitle { get; private set; } = "";
        public int Stage => _stage;
        public string StageText => _stage >= 0 && _stage < StageNames.Length ? StageNames[_stage] : "等待游戏输出";
        public bool HasExited
        {
            get { try { return _process.HasExited; } catch { return true; } }
        }

        public GameWatcher(Process process)
        {
            _process = process ?? throw new ArgumentNullException(nameof(process));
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

                    var window = FindGameWindow();
                    if (window != IntPtr.Zero)
                    {
                        SetStage(5);
                        _windowReady.TrySetResult(true);
                        return;
                    }

                    await Task.Delay(300, _cts.Token).ConfigureAwait(false);
                }

                if (_stage < 5) _windowReady.TrySetResult(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Warn("游戏监视异常：" + ex.Message); }
        }

        private void UpdateStage()
        {
            var stage = 0;
            if (HasLine("Setting user:")) stage = 1;
            if (HasLine("lwjgl version")) stage = 2;
            if (HasLine("OpenAL initialized") || HasLine("Starting up SoundSystem")) stage = 3;
            if (HasLine("textures-atlas")) stage = 4;
            if (stage > _stage) SetStage(stage);
        }

        private void SetStage(int stage)
        {
            if (stage <= _stage) return;
            _stage = stage;
            StatusChanged?.Invoke(StageText);
        }

        private void CheckCrash()
        {
            if (_crashReported) return;
            foreach (var keyword in CrashKeywords)
            {
                if (!HasLine(keyword)) continue;
                _crashReported = true;
                Crashed?.Invoke(keyword);
                return;
            }
        }

        private bool HasLine(string keyword)
        {
            lock (_logLock)
                return _logLines.Any(l => l.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private IntPtr FindGameWindow()
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                GetWindowThreadProcessId(hWnd, out var pid);
                if (pid != (uint)_process.Id) return true;

                var cls = new StringBuilder(128);
                GetClassName(hWnd, cls, cls.Capacity);
                if (!WindowClasses.Any(c => string.Equals(c, cls.ToString(), StringComparison.OrdinalIgnoreCase)))
                    return true;

                var title = new StringBuilder(256);
                GetWindowText(hWnd, title, title.Capacity);
                var text = title.ToString();
                if (string.IsNullOrWhiteSpace(text) ||
                    text.IndexOf("FML", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    text.IndexOf("Quilt", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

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

        public void Kill()
        {
            try { if (!HasExited) _process.Kill(); }
            catch (Exception ex) { Log.Warn("结束游戏进程失败：" + ex.Message); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Log.Written -= OnLogWritten;
            _cts.Cancel();
            _windowReady.TrySetResult(false);
            _cts.Dispose();
        }
    }
}
