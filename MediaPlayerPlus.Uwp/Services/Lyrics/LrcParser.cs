// PlayerMinus
// Copyright (C) 2026 Yzeeen
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using MediaPlayerPlus.Uwp.Models;

namespace MediaPlayerPlus.Uwp.Services.Lyrics
{
    /// <summary>
    /// 解析 LRC 歌词文本为带时间戳的行。支持每行多个时间标签（[00:12.50][00:15.00]text）
    /// 与可选的 [offset:±ms] 调整。元数据标签（[ar:…]、[ti:…]）被忽略。
    /// 相同时间戳的"原文 + 译文"相邻行合并为一条带 Translation 的 LrcLine。
    /// </summary>
    public static class LrcParser
    {
        private static readonly Regex TimeTag = new(
            @"\[(\d{1,2}):(\d{1,2})(?:[.:](\d{1,3}))?\]",
            RegexOptions.Compiled);

        private static readonly Regex OffsetTag = new(
            @"\[offset:([+-]?\d+)\]",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static IReadOnlyList<LrcLine> Parse(string? text)
        {
            var lines = new List<LrcLine>();
            if (string.IsNullOrWhiteSpace(text))
                return lines;

            int offsetMs = 0;
            var offset = OffsetTag.Match(text);
            if (offset.Success && int.TryParse(offset.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var off))
                offsetMs = off;

            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                var matches = TimeTag.Matches(line);
                if (matches.Count == 0)
                    continue;

                var lyric = TimeTag.Replace(line, "").Trim();
                foreach (Match tag in matches)
                {
                    int mm = int.Parse(tag.Groups[1].Value, CultureInfo.InvariantCulture);
                    int ss = int.Parse(tag.Groups[2].Value, CultureInfo.InvariantCulture);
                    int ms = 0;
                    if (tag.Groups[3].Success)
                    {
                        var s = tag.Groups[3].Value;
                        var frac = double.Parse(s, CultureInfo.InvariantCulture);
                        ms = (int)Math.Round(frac * Math.Pow(10, 3 - Math.Min(s.Length, 3)));
                    }
                    var time = TimeSpan.FromMinutes(mm) + TimeSpan.FromSeconds(ss) + TimeSpan.FromMilliseconds(ms + offsetMs);
                    if (time < TimeSpan.Zero) time = TimeSpan.Zero;
                    lines.Add(new LrcLine(time, lyric));
                }
            }

            var sorted = lines.OrderBy(l => l.Time).ToList();

            // 相同时间戳的相邻对 → 合并为 原文 + Translation
            var merged = new List<LrcLine>(sorted.Count);
            for (int i = 0; i < sorted.Count; i++)
            {
                var cur = sorted[i];
                if (i + 1 < sorted.Count
                    && sorted[i + 1].Time == cur.Time
                    && string.IsNullOrEmpty(cur.Translation)
                    && !string.IsNullOrWhiteSpace(sorted[i + 1].Text))
                {
                    merged.Add(cur with { Translation = sorted[i + 1].Text.Trim() });
                    i++;
                }
                else
                {
                    merged.Add(cur);
                }
            }
            return merged;
        }
    }
}
