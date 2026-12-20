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
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using MediaPlayerPlus.Uwp.Services.Lyrics;
using Windows.Storage;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 读取音频文件内嵌歌词（ID3 标签中的 USLT / SYLT）。
    /// USLT 无同步歌词（静态显示）；SYLT 带时间戳（滚动同步）。
    /// </summary>
    public static class EmbeddedLyricsProvider
    {
        public static async Task<IReadOnlyList<LrcLine>?> GetLyricsAsync(StorageFile file)
        {
            try
            {
                // UWP 沙箱：用已授权 StorageFile 的流读取，不走任意路径。
                using var stream = await file.OpenStreamForReadAsync();
                var (plain, timed) = Id3Parser.ReadLyrics(stream);

                // 优先同步歌词（SYLT）
                if (timed is { Count: > 0 })
                    return timed;

                // USLT 常携带 LRC 格式（带 [mm:ss]）文本；有则解析为滚动歌词，无时间标签才按静态处理
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    var parsed = LrcParser.Parse(plain);
                    if (parsed.Count > 0)
                        return parsed;
                    return new List<LrcLine> { new(TimeSpan.Zero, plain.Trim()) };
                }

                return null;
            }
            catch
            {
                return null;
            }
        }
    }
}
