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
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using Windows.Storage;

namespace MediaPlayerPlus.Uwp.Services.Lyrics
{
    /// <summary>
    /// 在线歌词本地缓存（UWP 沙箱无法可靠地写回歌曲标签，改为按歌曲唯一标识缓存到 LocalFolder）。
    /// 缓存内容为合并翻译后的歌词行，下次同一首歌直接命中，无需联网。
    /// </summary>
    public static class LyricsCache
    {
        private sealed class CacheLine
        {
            public long T { get; set; }
            public string Text { get; set; } = "";
            public string? Tr { get; set; }
        }

        private sealed class CacheFile
        {
            public List<CacheLine> Lines { get; set; } = new();
            public DateTime SavedAt { get; set; }
        }

        private static string CacheDir =>
            Path.Combine(ApplicationData.Current.LocalFolder.Path, "lyrics");

        /// <summary>歌曲唯一标识：本地用文件路径，云歌曲用 provider + 歌曲 ID，远程用 URL。</summary>
        public static string KeyFor(PlaybackRequest item)
        {
            if (!string.IsNullOrEmpty(item.LocalFile?.Path))
                return "file:" + item.LocalFile.Path;
            if (!string.IsNullOrEmpty(item.CloudSongId))
                return $"cloud:{item.CloudProviderId ?? ""}:{item.CloudSongId}";
            if (item.RemoteUri is not null)
                return "remote:" + item.RemoteUri;
            return "title:" + item.Title + "|" + item.Artist;
        }

        private static string FileFor(string key)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
            var name = Convert.ToHexString(hash).Substring(0, 32).ToLowerInvariant();
            return Path.Combine(CacheDir, name + ".json");
        }

        public static async Task<IReadOnlyList<LrcLine>?> TryGetAsync(string key)
        {
            try
            {
                var path = FileFor(key);
                if (!File.Exists(path)) return null;

                var json = await File.ReadAllTextAsync(path);
                var file = JsonSerializer.Deserialize<CacheFile>(json);
                if (file?.Lines is null || file.Lines.Count == 0) return null;

                var lines = file.Lines
                    .Select(l => new LrcLine(TimeSpan.FromMilliseconds(l.T), l.Text, l.Tr))
                    .ToList();
                return lines;
            }
            catch { return null; }
        }

        public static async Task SaveAsync(string key, IReadOnlyList<LrcLine> lines)
        {
            if (lines.Count == 0) return;
            try
            {
                Directory.CreateDirectory(CacheDir);
                var file = new CacheFile
                {
                    SavedAt = DateTime.Now,
                    Lines = lines.Select(l => new CacheLine
                    {
                        T = (long)l.Time.TotalMilliseconds,
                        Text = l.Text,
                        Tr = l.Translation,
                    }).ToList(),
                };
                await File.WriteAllTextAsync(FileFor(key), JsonSerializer.Serialize(file));
            }
            catch { }
        }
    }
}
