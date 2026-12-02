using System.Threading;

namespace YCL.Minecraft
{
    /// <summary>一次启动的可选参数（对应文档 §8.2 的 Options）。</summary>
    public class LaunchOptions
    {
        /// <summary>覆盖该版本的自动进服地址。</summary>
        public string ServerIp { get; set; }
        /// <summary>非空时只导出启动脚本到该目录/文件，不启动游戏。</summary>
        public string SaveBatch { get; set; }
        /// <summary>追加到游戏参数末尾的自定义参数。</summary>
        public string ExtraGameArgs { get; set; }
        /// <summary>非中文系统离线登录时选择试玩模式（--demo）。</summary>
        public bool Demo { get; set; }
        /// <summary>取消启动。</summary>
        public CancellationToken CancelToken { get; set; }
    }
}
