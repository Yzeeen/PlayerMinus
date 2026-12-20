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
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using MediaPlayerPlus.Uwp.Services.Lyrics;
using Windows.Storage;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>歌词落到哪里了：歌曲同目录 .lrc / 应用本地缓存。</summary>
    public enum LyricsSaveKind
    {
        LrcFile,
        Cache,
    }

    /// <summary>歌词写盘完成通知（歌词页据此弹出「已保存」提示）。</summary>
    public sealed class LyricsSavedEventArgs : EventArgs
    {
        public LyricsSaveKind Kind { get; init; }
        public string Title { get; init; } = "";
        /// <summary>写 .lrc 成功时为文件名（如 歌名.lrc）。</summary>
        public string? FileName { get; init; }
    }

    /// <summary>
    /// 歌词服务：优先读与音频文件同名的 .lrc 文件，其次读音频文件内嵌歌词（ID3 USLT/SYLT），
    /// 云歌曲再回退在线歌词；开启「云歌词优先」时先取在线歌词。
    /// </summary>
    public static class LyricsService
    {
        /// <summary>歌词写完（含后台自动抓取）后触发；可能在后台线程，订阅者需自行切回 UI 线程。</summary>
        public static event EventHandler<LyricsSavedEventArgs>? LyricsSaved;

        private static void RaiseSaved(LyricsSavedEventArgs args)
        {
            try { LyricsSaved?.Invoke(null, args); } catch { }
        }

        /// <summary>取当前歌曲歌词：先在线（云歌词优先时）→ 同名 .lrc → 内嵌 → 在线 → 空列表。</summary>
        public static async Task<IReadOnlyList<LrcLine>> GetLyricsAsync(PlaybackRequest item)
        {
            IReadOnlyList<LrcLine>? cloud = null;
            if (item.CloudSongId is not null && SettingsStore.LyricsPreferCloud)
            {
                cloud = await TryCloudLyricsAsync(item);
                if (cloud is { Count: > 0 }) return cloud;
            }

            if (item is { IsLocal: true, LocalFile: not null })
            {
                // 1. 同名 .lrc 文件。UWP 沙箱内 GetFileFromPathAsync 对库文件通常被拒，
                //    改为从音频文件所在文件夹里按名字取（随音频一起被授权）。
                try
                {
                    var folder = await item.LocalFile.GetParentAsync();
                    if (folder != null)
                    {
                        var lrcName = Path.GetFileNameWithoutExtension(item.LocalFile.Name) + ".lrc";
                        if (await folder.TryGetItemAsync(lrcName) is StorageFile f)
                        {
                            var text = await FileIO.ReadTextAsync(f);
                            var lines = LrcParser.Parse(text);
                            if (lines.Count > 0) return lines;
                        }
                    }
                }
                catch { }

                // 2. 音频文件内嵌歌词（USLT/SYLT）
                var embedded = await EmbeddedLyricsProvider.GetLyricsAsync(item.LocalFile);
                if (embedded is { Count: > 0 }) return embedded;

                // 3. 之前在线拉取过的歌词（本地缓存）
                var cached = await LyricsCache.TryGetAsync(LyricsCache.KeyFor(item));
                if (cached is { Count: > 0 }) return cached;
            }

            // 在线歌曲（云音乐）：按来源 provider 拉取在线歌词
            if (item is { CloudSongId: not null })
            {
                if (cloud is null) cloud = await TryCloudLyricsAsync(item);
                if (cloud is { Count: > 0 }) return cloud;
            }
            return Array.Empty<LrcLine>();
        }

        /// <summary>按曲目来源拉取在线歌词，失败/无结果返回 null。</summary>
        private static async Task<IReadOnlyList<LrcLine>?> TryCloudLyricsAsync(PlaybackRequest item)
        {
            var provider = ResolveProvider(item.CloudProviderId);
            if (provider is null) return null;
            try
            {
                // 先读本地缓存，命中就不联网
                var cached = await LyricsCache.TryGetAsync(LyricsCache.KeyFor(item));
                if (cached is { Count: > 0 }) return cached;

                var song = new CloudSong
                {
                    ProviderId = item.CloudProviderId ?? "",
                    CloudSongId = item.CloudSongId,
                    Title = item.Title,
                    Duration = 0,
                };
                var lrc = await provider.GetLyricsAsync(song);
                if (string.IsNullOrWhiteSpace(lrc)) return null;
                var lines = LrcParser.Parse(lrc);
                if (lines.Count == 0) return null;
                var merged = await WithTranslationAsync(provider, song, lines);
                await PersistAsync(item, merged);
                return merged;
            }
            catch { return null; }
        }

        /// <summary>抓到的歌词先写回歌曲同目录的 .lrc；写不了（无权限/已有文件）再落本地缓存。</summary>
        private static async Task PersistAsync(PlaybackRequest item, IReadOnlyList<LrcLine> lines)
        {
            var result = await LyricsFileWriter.TryWriteAsync(item.LocalFile, lines);
            if (result.Status == LyricsWriteStatus.Written)
            {
                RaiseSaved(new LyricsSavedEventArgs
                {
                    Kind = LyricsSaveKind.LrcFile,
                    Title = item.Title,
                    FileName = result.FileName,
                });
                return;
            }

            await LyricsCache.SaveAsync(LyricsCache.KeyFor(item), lines);
            RaiseSaved(new LyricsSavedEventArgs
            {
                Kind = LyricsSaveKind.Cache,
                Title = item.Title,
            });
        }

        /// <summary>补充翻译歌词（如网易云 tlyric），失败时原样返回。</summary>
        private static async Task<IReadOnlyList<LrcLine>> WithTranslationAsync(
            ICloudMusicService provider, CloudSong song, IReadOnlyList<LrcLine> lines)
        {
            try
            {
                var translation = await provider.GetTranslatedLyricsAsync(song);
                return MergeTranslations(lines, translation);
            }
            catch { return lines; }
        }

        /// <summary>把译文按时间戳（±100ms）并入原文行，供歌词页以小字展示。</summary>
        private static IReadOnlyList<LrcLine> MergeTranslations(IReadOnlyList<LrcLine> lines, string? translationLrc)
        {
            if (string.IsNullOrWhiteSpace(translationLrc)) return lines;
            var translations = LrcParser.Parse(translationLrc);
            if (translations.Count == 0) return lines;

            var map = new Dictionary<long, string>();
            foreach (var t in translations)
            {
                if (string.IsNullOrWhiteSpace(t.Text)) continue;
                map[(long)Math.Round(t.Time.TotalMilliseconds / 100.0)] = t.Text.Trim();
            }
            if (map.Count == 0) return lines;

            var merged = new List<LrcLine>(lines.Count);
            foreach (var line in lines)
            {
                if (!string.IsNullOrWhiteSpace(line.Translation))
                {
                    merged.Add(line);
                    continue;
                }

                var key = (long)Math.Round(line.Time.TotalMilliseconds / 100.0);
                string? text = null;
                if (map.TryGetValue(key, out var exact)) text = exact;
                else if (map.TryGetValue(key - 1, out var before)) text = before;
                else if (map.TryGetValue(key + 1, out var after)) text = after;

                if (text is not null && !string.Equals(text, line.Text, StringComparison.OrdinalIgnoreCase))
                    merged.Add(line with { Translation = text });
                else
                    merged.Add(line);
            }
            return merged;
        }

        /// <summary>
        /// 手动拉取在线歌词：云歌曲用自身来源；本地歌曲按设置里的来源，用「歌名 歌手」搜索并逐条取歌词。
        /// 失败/无结果返回 null。
        /// </summary>
        public static async Task<IReadOnlyList<LrcLine>?> GetOnlineLyricsAsync(PlaybackRequest item)
        {
            if (item.CloudSongId is not null)
                return await TryCloudLyricsAsync(item);

            var svc = PreferredProvider();
            if (svc is null) return null;
            var keyword = string.IsNullOrWhiteSpace(item.Artist)
                ? item.Title
                : $"{item.Title} {item.Artist}";
            if (string.IsNullOrWhiteSpace(keyword)) return null;
            try
            {
                var cacheKey = LyricsCache.KeyFor(item);
                var cached = await LyricsCache.TryGetAsync(cacheKey);
                if (cached is { Count: > 0 }) return cached;

                var songs = await svc.SearchAsync(keyword);
                foreach (var s in songs.Take(5))
                {
                    var lrc = await svc.GetLyricsAsync(s);
                    if (string.IsNullOrWhiteSpace(lrc)) continue;
                    var lines = LrcParser.Parse(lrc);
                    if (lines.Count == 0) continue;

                    var merged = await WithTranslationAsync(svc, s, lines);
                    await PersistAsync(item, merged);
                    return merged;
                }
            }
            catch { }
            return null;
        }

        /// <summary>设置指定的在线来源：0 自动（默认酷狗）/ 1 酷狗 / 2 网易云。</summary>
        private static ICloudMusicService? PreferredProvider() => SettingsStore.LyricsSource switch
        {
            2 => new NeteaseCloudMusicService(),
            _ => new KuGouCloudMusicService(),
        };

        private static ICloudMusicService? ResolveProvider(string? id) => id switch
        {
            KuGouCloudMusicService.ProviderId => new KuGouCloudMusicService(),
            NeteaseCloudMusicService.ProviderId => new NeteaseCloudMusicService(),
            _ => null,
        };
    }
}
