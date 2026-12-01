using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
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

        public string Id { get; set; }
        public DateTime Started { get; set; } = DateTime.Now;

        public string Title
        {
            get => _title;
            set { _title = value; Raise(nameof(Title)); }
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
            set { _status = value; Raise(nameof(Status)); }
        }

        public string Detail
        {
            get => _detail;
            set { _detail = value; Raise(nameof(Detail)); }
        }

        public string ProgressText => (_progress * 100).ToString("F0") + "%";
        public string StartedText => Started.ToString("HH:mm:ss");
        public bool IsRunning => Status == "进行中" || Status == "等待";

        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>全局任务表：安装、下载、加载器安装都会登记到这里。</summary>
    public static class TaskCenter
    {
        public static ObservableCollection<DownloadTask> Tasks { get; } = new ObservableCollection<DownloadTask>();

        public static DownloadTask Begin(string title)
        {
            var task = new DownloadTask
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = title,
                Status = "进行中",
                Progress = 0
            };
            Run(() => Tasks.Add(task));
            return task;
        }

        public static void Report(DownloadTask task, double progress, string status = null, string detail = null)
        {
            if (task == null) return;
            Run(() =>
            {
                task.Progress = progress;
                if (status != null) task.Status = status;
                if (detail != null) task.Detail = detail;
            });
        }

        public static void Complete(DownloadTask task, string detail = null)
        {
            if (task == null) return;
            Run(() =>
            {
                task.Progress = 1;
                task.Status = "完成";
                if (detail != null) task.Detail = detail;
            });
        }

        public static void Fail(DownloadTask task, string message)
        {
            if (task == null) return;
            Run(() =>
            {
                task.Status = "失败";
                task.Detail = message;
            });
        }

        public static void Cancel(DownloadTask task)
        {
            if (task == null) return;
            Run(() => task.Status = "已取消");
        }

        /// <summary>清除已完成/已取消/失败的任务。</summary>
        public static void ClearFinished()
        {
            Run(() =>
            {
                foreach (var task in Tasks.Where(t => !t.IsRunning).ToList())
                    Tasks.Remove(task);
            });
        }

        private static void Run(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) action();
            else dispatcher.BeginInvoke(action);
        }
    }
}
