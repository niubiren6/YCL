using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using YCL.Core;

namespace YCL.Minecraft
{
    /// <summary>
    /// 中文搜索：照搬 PCL 的 WikiEntries 思路。
    /// PCL 内置了 MC 百科的「中文译名 ↔ Modrinth/CurseForge slug」数据（Resource\WikiEntries.txt），
    /// 搜中文时先在词库里找最热门的匹配项，再用它的英文 slug 去 Modrinth 搜，所以能搜到中文。
    /// </summary>
    public static class WikiSearch
    {
        private sealed class Entry
        {
            public string Slug;
            public string Chinese;
            public int Popularity;
        }

        private static List<Entry> _entries;
        private static readonly object Lock = new object();

        /// <summary>base86 字母表（与 PCL MathUtils.ConvertRadix 一致）。</summary>
        private const string RadixDigits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz/+=!?@#$%^&*()[]{}<>;:',";

        public static bool ContainsChinese(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (var ch in text)
                if (ch >= '\u4e00' && ch <= '\u9fbb') return true;
            return false;
        }

        /// <summary>按 slug 反查中文名（列表显示「中文名 | 英文名」用）。</summary>
        public static string ChineseNameOf(string slug)
        {
            if (string.IsNullOrWhiteSpace(slug)) return null;
            var key = slug.Trim();
            foreach (var entry in All())
            {
                if (string.IsNullOrEmpty(entry.Chinese)) continue;
                if (!string.Equals(entry.Slug, key, StringComparison.OrdinalIgnoreCase)) continue;
                var name = entry.Chinese;
                var bracket = name.IndexOf(" (", StringComparison.Ordinal);
                if (bracket > 0) name = name.Substring(0, bracket);
                return name.Trim();
            }
            return null;
        }

        /// <summary>中文关键词 → 英文搜索词 + slug。找不到返回 false。</summary>
        public static bool TryTranslate(string query, out string slug, out string englishWords, out string matchedChinese)
        {
            slug = null;
            englishWords = null;
            matchedChinese = null;

            var keyword = (query ?? "").Trim();
            if (keyword.Length == 0) return false;

            Entry best = null;
            var bestScore = long.MinValue;
            foreach (var entry in All())
            {
                if (string.IsNullOrEmpty(entry.Chinese)) continue;

                var name = entry.Chinese;
                var bracket = name.IndexOf(" (", StringComparison.Ordinal);
                if (bracket > 0) name = name.Substring(0, bracket);
                name = name.Trim();
                if (name.Length == 0) continue;

                // 双向包含：搜「钠」能命中「钠」，搜「钠优化」也能命中「钠」
                if (name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                    keyword.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) continue;

                var score = (long)entry.Popularity * 10 + (name.Length == keyword.Length ? 1_000_000 : 0);
                if (score <= bestScore) continue;
                bestScore = score;
                best = entry;
            }

            if (best == null) return false;
            slug = best.Slug;
            englishWords = best.Slug.Replace('-', ' ').Replace('_', ' ').Trim();
            matchedChinese = best.Chinese;
            return true;
        }

        private static List<Entry> All()
        {
            if (_entries != null) return _entries;
            lock (Lock)
            {
                if (_entries != null) return _entries;
                _entries = Load();
                Log.Info($"中文搜索词库：{_entries.Count} 条");
                return _entries;
            }
        }

        private static List<Entry> Load()
        {
            var result = new List<Entry>();
            try
            {
                using (var stream = Core.Assets.Open("WikiEntries.txt"))
                {
                    if (stream == null)
                    {
                        Log.Warn("找不到内置词库 WikiEntries.txt，中文搜索不可用");
                        return result;
                    }
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        var lines = reader.ReadToEnd().Replace("\r\n", "\n").Split('\n').ToList();
                        while (lines.Count > 0 && lines[lines.Count - 1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
                        if (lines.Count == 0) return result;

                        // 最后一行是浏览量：每 3 个 base86 字符一个数
                        var popularityLine = lines[lines.Count - 1];
                        lines.RemoveAt(lines.Count - 1);
                        var popularities = new Queue<int>();
                        for (var i = 0; i + 3 <= popularityLine.Length; i += 3)
                            popularities.Enqueue((int)Base86(popularityLine.Substring(i, 3)));

                        foreach (var line in lines)
                        {
                            if (string.IsNullOrEmpty(line)) continue;
                            if (popularities.Count == 0) break;
                            var popularity = popularities.Dequeue();

                            // 同一行里不同 Mod 用 '¨' 分隔
                            foreach (var item in line.Split('¨'))
                            {
                                var fields = item.Split('|');
                                var slugField = fields[0];
                                string slug;
                                if (slugField.StartsWith("@", StringComparison.Ordinal))
                                    slug = slugField.Replace("@", "");
                                else if (slugField.EndsWith("@", StringComparison.Ordinal))
                                    slug = slugField.TrimEnd('@');
                                else if (slugField.Contains("@"))
                                    slug = slugField.Split('@')[1];
                                else
                                    slug = slugField;

                                if (string.IsNullOrWhiteSpace(slug)) continue;

                                var chinese = fields.Length >= 2 ? fields[fields.Length - 1] : null;
                                if (!string.IsNullOrEmpty(chinese))
                                    chinese = chinese.Replace("*", "").Trim();

                                result.Add(new Entry { Slug = slug.Trim(), Chinese = chinese, Popularity = popularity });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("解析中文搜索词库失败：" + ex.Message);
            }
            return result;
        }

        private static long Base86(string text)
        {
            long value = 0;
            foreach (var ch in text)
            {
                var digit = RadixDigits.IndexOf(ch);
                if (digit < 0) return value;
                value = value * 86 + digit;
            }
            return value;
        }
    }
}
