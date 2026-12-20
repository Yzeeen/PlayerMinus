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
using System.IO;
using System.Text;
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using Windows.Storage;

namespace MediaPlayerPlus.Uwp.Services.Lyrics
{
    /// <summary>歌词写盘结果：写入成功 / 已存在同名文件 / 失败（无权限等）。</summary>
    public enum LyricsWriteStatus
    {
        Written,
        AlreadyExists,
        Failed,
    }

    /// <summary>写盘结果与写出的文件名（用于提示用户保存到哪里）。</summary>
    public sealed class LyricsWriteResult
    {
        public LyricsWriteStatus Status { get; init; }
        public string? FileName { get; init; }

        public static readonly LyricsWriteResult FailedResult = new() { Status = LyricsWriteStatus.Failed };
        public static readonly LyricsWriteResult ExistsResult = new() { Status = LyricsWriteStatus.AlreadyExists };
    }

    /// <summary>
    /// 把在线抓取到的歌词写回歌曲同目录的同名 .lrc（原文与翻译各占一行、共用同一时间戳）。
    /// 若同名 .lrc 已存在或目录不可写则放弃，交由本地缓存兜底。
    /// </summary>
    public static class LyricsFileWriter
    {
        public static async Task<LyricsWriteResult> TryWriteAsync(StorageFile? audio, IReadOnlyList<LrcLine> lines)
        {
            if (audio is null || lines.Count == 0) return LyricsWriteResult.FailedResult;

            try
            {
                var folder = await audio.GetParentAsync();
                if (folder is null) return LyricsWriteResult.FailedResult;

                var name = Path.GetFileNameWithoutExtension(audio.Name) + ".lrc";
                // 已有同名歌词不覆盖（可能是用户自己维护的）
                if (await folder.TryGetItemAsync(name) is StorageFile) return LyricsWriteResult.ExistsResult;

                var file = await folder.CreateFileAsync(name, CreationCollisionOption.FailIfExists);
                await FileIO.WriteTextAsync(file, Compose(lines));
                return new LyricsWriteResult { Status = LyricsWriteStatus.Written, FileName = name };
            }
            catch
            {
                return LyricsWriteResult.FailedResult;
            }
        }

        private static string Compose(IReadOnlyList<LrcLine> lines)
        {
            var sb = new StringBuilder();
            foreach (var line in lines)
            {
                var stamp = $"[{(int)line.Time.TotalMinutes:00}:{line.Time.Seconds:00}.{line.Time.Milliseconds:000}]";
                sb.Append(stamp).AppendLine(line.Text);
                if (!string.IsNullOrWhiteSpace(line.Translation))
                    sb.Append(stamp).AppendLine(line.Translation);
            }
            return sb.ToString();
        }
    }
}
