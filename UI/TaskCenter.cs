using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;

namespace YCL.UI
{
    /// <summary>一个下载/安装任务（对应文档 §10.7 任务管理器）。</summary>
    public class DownloadTask : INotifyPropertyChanged
    {
        private double _progress;
        private string _status = "等待";
        private string _detail = "";
        private string _title = "";
        private string _stage = "";

        public string Id { get; set; }
        public DateTime Started { get; set; } = DateTime.Now;

        /// <summary>取消信号：下载、安装、整合包解压都会把它传进各自的 CancellationToken。</summary>
        public CancellationTokenSource Cts { get; set; }
        public CancellationToken Token => Cts?.Token ?? CancellationToken.None;

        public string Title
        {
            get => _title;
            set { _title = value; Raise(nameof(Title)); }
        }

        /// <summary>当前子步骤，例如「下载 libraries（12/87）」。</summary>
        public string Stage
        {
            get => _stage;
            set { _stage = value; Raise(nameof(Stage)); }
        }

        public double Progress
        {
            get => _progress;
            set
            {
                _progress = Math.Max(0, Math.Min(1, value));
                Raise(nameof(Progress));
                Raise(nameof(ProgressText));
            }
        }

        public string Status
        {
            get => _status;
            set
            {
                _status = value;
                Raise(nameof(Status));
                Raise(nameof(IsRunning));
                Raise(nameof(CanCancel));
                Raise(nameof(IsFailed));
                Raise(nameof(StatusGlyph));
            }
        }

        public string Detail
        {
            get => _detail;
            set { _detail = value; Raise(nameof(Detail)); }
        }

        public string ProgressText => (_progress * 100).ToString("F0") + "%";
        public string StartedText => Started.ToString("HH:mm:ss");

        public bool IsRunning => _status == "进行中" || _status == "等待" || _status == "正在取消";
        public bool CanCancel => IsRunning && Cts != null && !Cts.IsCancellationRequested;
        public bool IsFailed => _status == "失败";

        /// <summary>右侧状态图标：等待/进行中/完成/失败/取消。</summary>
        public string StatusGlyph
        {
            get
            {
                switch (_status)
                {
                    case "完成": return "✔";
                    case "失败": return "✖";
                    case "已取消":
                    case "正在取消": return "⊘";
                    default: return ProgressText;
                }
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>全局任务表：安装、下载、加载器安装都会登记到这里。</summary>
    public static class TaskCenter
    {
        public static ObservableCollection<DownloadTask> Tasks { get; } = new ObservableCollection<DownloadTask>();

        /// <summary>任务增删改时触发，供任务页刷新汇总与自动返回。</summary>
        public static event Action Changed;

        public static DownloadTask Begin(string title)
        {
            var task = new DownloadTask
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = title,
                Status = "进行中",
                Progress = 0,
                Cts = new CancellationTokenSource()
            };
            Run(() => { Tasks.Add(task); Changed?.Invoke(); });
            return task;
        }

        public static void Report(DownloadTask task, double progress, string status = null, string detail = null)
        {
            if (task == null) return;
            Run(() =>
            {
                task.Progress = progress;
                if (status != null) task.Status = status;
                if (detail != null)
                {
                    task.Stage = detail;
                    if (task.Detail != detail) task.Detail = detail;
                }
                Changed?.Invoke();
            });
        }

        public static void Complete(DownloadTask task, string detail = null)
        {
            if (task == null) return;
            Run(() =>
            {
                task.Progress = 1;
                task.Status = "完成";
                if (!string.IsNullOrEmpty(detail)) task.Detail = detail;
                task.Cts?.Dispose();
                task.Cts = null;
                Changed?.Invoke();
            });
            // §10.7：完成卡片自动销毁，避免任务列表越积越长
            ScheduleRemove(task, TimeSpan.FromSeconds(3));
        }

        public static void Fail(DownloadTask task, string message)
        {
            if (task == null) return;
            Run(() =>
            {
                // 用户点了取消 → 归为「已取消」，不算失败，也不弹错误
                if (task.Token.IsCancellationRequested)
                {
                    task.Status = "已取消";
                    task.Detail = "用户取消";
                    task.Cts?.Dispose();
                    task.Cts = null;
                    Changed?.Invoke();
                    ScheduleRemove(task, TimeSpan.FromSeconds(2));
                    return;
                }
                task.Status = "失败";
                task.Detail = message;
                task.Cts?.Dispose();
                task.Cts = null;
                Changed?.Invoke();
            });
        }

        public static void Cancel(DownloadTask task)
        {
            if (task == null) return;
            Run(() =>
            {
                if (!task.IsRunning) return;
                task.Status = "正在取消";
                try { task.Cts?.Cancel(); } catch { }
                Changed?.Invoke();
            });
        }

        /// <summary>清除已完成/已取消/失败的任务。</summary>
        public static void ClearFinished()
        {
            Run(() =>
            {
                foreach (var task in Tasks.Where(t => !t.IsRunning).ToList())
                    Tasks.Remove(task);
                Changed?.Invoke();
            });
        }

        /// <summary>进行中任务的平均进度（按任务等权），无任务时为 0。</summary>
        public static double RunningProgress
        {
            get
            {
                var running = Tasks.Where(t => t.IsRunning).ToList();
                if (running.Count == 0) return 0;
                return running.Average(t => t.Progress);
            }
        }

        public static int RunningCount => Tasks.Count(t => t.IsRunning);
        public static int FinishedCount => Tasks.Count(t => !t.IsRunning);

        private static void ScheduleRemove(DownloadTask task, TimeSpan delay)
        {
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = delay };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                Run(() =>
                {
                    if (!task.IsRunning) Tasks.Remove(task);
                    Changed?.Invoke();
                });
            };
            timer.Start();
        }

        private static void Run(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) action();
            else dispatcher.BeginInvoke(action);
        }
    }
}
