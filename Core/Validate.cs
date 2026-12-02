using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace YCL.Core
{
    /// <summary>
    /// 输入校验（对应文档 §10.8 ModValidate.Validate）。
    /// 统一返回 null 表示通过，否则返回中文原因，界面直接显示即可。
    /// </summary>
    public static class Validate
    {
        private static readonly HashSet<string> ReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        /// <summary>Win32 非法文件名字符（另加启动器约定禁用的 ! 与 ;）。</summary>
        private static readonly char[] InvalidNameChars = { '\\', '/', ':', '*', '?', '"', '<', '>', '|', '!', ';' };

        /// <summary>8.3 短文件名格式，如 PROGRA~1。</summary>
        private static readonly Regex ShortNamePattern = new Regex(@"^[^.]{1,6}~\d(\.[^.]{0,3})?$", RegexOptions.Compiled);

        public static string FolderName(string name, string label = "名称", int maxLength = 80)
        {
            if (string.IsNullOrWhiteSpace(name)) return label + "不能为空。";
            var value = name.Trim();
            if (value != name) return label + "首尾不能有空格。";
            if (value == "." || value == "..") return label + "不能是 . 或 ..。";
            if (value.Length > maxLength) return $"{label}太长（最多 {maxLength} 个字符，当前 {value.Length} 个）。";
            if (value.IndexOfAny(InvalidNameChars) >= 0)
                return label + "不能包含 \\ / : * ? \" < > | ! ; 这些字符。";
            if (value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return label + "包含非法字符。";
            if (value.EndsWith(".", StringComparison.Ordinal) || value.EndsWith(" ", StringComparison.Ordinal))
                return label + "不能以点或空格结尾。";
            if (ReservedNames.Contains(value))
                return label + "不能使用系统保留名（CON、PRN、AUX、NUL、COM1-9、LPT1-9）。";
            if (value.Contains("  ")) return label + "不能包含连续空格。";
            return null;
        }

        public static string FileName(string name, string label = "文件名")
        {
            if (string.IsNullOrWhiteSpace(name)) return label + "不能为空。";
            var value = name.Trim();
            if (value.IndexOfAny(InvalidNameChars) >= 0)
                return label + "不能包含 \\ / : * ? \" < > | ! ; 这些字符。";
            if (value.EndsWith(".", StringComparison.Ordinal)) return label + "不能以点结尾。";
            var stem = Path.GetFileNameWithoutExtension(value);
            if (ReservedNames.Contains(stem)) return label + "不能使用系统保留名。";
            if (value.Length > 160) return label + "太长（最多 160 个字符）。";
            return null;
        }

        /// <summary>完整路径校验：非法字符、保留设备名、父目录是否存在。</summary>
        public static string FullPath(string path, string label = "路径", bool requireParent = true)
        {
            if (string.IsNullOrWhiteSpace(path)) return label + "不能为空。";
            if (path.IndexOfAny(InvalidNameChars) >= 0)
                return label + "不能包含 \\ / : * ? \" < > | ! ; 这些字符（盘符冒号除外）。";
            try
            {
                var full = Path.GetFullPath(path);
                var parent = Path.GetDirectoryName(full);
                if (requireParent && (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)))
                    return label + "所在的文件夹不存在：" + parent;
                if (ReservedNames.Contains(Path.GetFileName(full))) return label + "不能使用系统保留名。";
            }
            catch (Exception ex)
            {
                return label + "不合法：" + ex.Message;
            }
            return null;
        }

        public static string Url(string url, string label = "下载地址")
        {
            if (string.IsNullOrWhiteSpace(url)) return label + "不能为空。";
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
                return label + "不是有效的网址。";
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                return label + "只支持 http / https 地址。";
            return null;
        }

        public static string Integer(string text, int min, int max, string label = "数值")
        {
            if (!int.TryParse((text ?? "").Trim(), out var value))
                return label + "必须是整数。";
            if (value < min || value > max)
                return $"{label}需要在 {min} 到 {max} 之间（当前 {value}）。";
            return null;
        }

        /// <summary>是否为 NTFS 8.3 短名（这类名字可能被系统解析成别的文件）。</summary>
        public static bool IsShortName(string name) => !string.IsNullOrEmpty(name) && ShortNamePattern.IsMatch(name);

        /// <summary>同名冲突检查，返回冲突项或 null。</summary>
        public static string Duplicate(IEnumerable<string> existing, string candidate, string label = "名称")
        {
            foreach (var item in existing)
                if (string.Equals(item, candidate, StringComparison.OrdinalIgnoreCase))
                    return label + "已存在：" + candidate;
            return null;
        }

        /// <summary>校验失败时抛出统一异常，供不改返回值的调用方使用。</summary>
        public static void EnsureFolderName(string name, string label = "名称", int maxLength = 80)
        {
            var error = FolderName(name, label, maxLength);
            if (error != null) throw new Exception(error);
        }
    }
}
