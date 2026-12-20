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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using Windows.ApplicationModel;
using Windows.Storage;
using Windows.Storage.Search;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 系统音乐库扫描。UWP 沙箱内不能直接 System.IO 任意路径，必须走
    /// KnownFolders.MusicLibrary（需 manifest 声明 musicLibrary 能力）。
    /// CommonFileQuery.OrderByName 会递归子目录（按文件名排序）。
    ///
    /// 性能约定（启动速度相关）：
    ///  - 会话内缓存结果，切回音乐页不再重复扫描（默认 5 分钟 TTL）；
    ///  - 元数据落到 library-meta.tsv（路径+大小+修改时间做校验），
    ///    再启动时只比 BasicProperties，命中就不读 MusicProperties——这是二次启动最大的一笔省。
    ///  - 元数据读取并发受限（最多 8 路），避免逐首串行 await 把启动拖成几秒；
    ///  - 调用方应在首帧之后才触发首次扫描（延迟加载，见 MusicPage.OnLoaded）。
    /// </summary>
    public static class MusicLibraryService
    {
        private static readonly string[] Supported = { ".mp3", ".flac", ".wav", ".m4a", ".ogg", ".aac", ".opus" };

        /// <summary>元数据读取的最大并发数：太高会抢 IO，太低又退化成串行。</summary>
        private const int MetadataConcurrency = 16;

        private const string MetaFileName = "library-meta.tsv";

        private static List<MediaItem>? _cache;
        private static DateTime _cacheAt;
        private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
        private static Task<IReadOnlyList<MediaItem>>? _inflight;

        // ---------- 跨启动的元数据缓存 ----------

        private sealed class Meta
        {
            public long Size;
            public long Mtime;
            public string Title = "";
            public string Artist = "";
            public string Album = "";
            public long DurationTicks;
        }

        private static readonly object MetaLock = new();
        private static Dictionary<string, Meta>? _meta;
        private static Task? _metaLoad;

        /// <summary>会话内已有结果（可直接秒开，不必再等扫描）。</summary>
        public static IReadOnlyList<MediaItem>? TryGetCached()
            => _cache is not null && DateTime.Now - _cacheAt < CacheTtl ? _cache : null;

        /// <summary>清掉缓存（用户手动刷新 / 目录变更后调用）。</summary>
        public static void Invalidate()
        {
            _cache = null;
            _cacheAt = DateTime.MinValue;
        }

        /// <summary>列出系统音乐库（Music 文件夹，含子目录）下的音频。</summary>
        public static Task<IReadOnlyList<MediaItem>> GetMusicAsync(bool force = false)
        {
            var cached = TryGetCached();
            if (!force && cached is not null) return Task.FromResult(cached);
            // 并发调用合并成一次扫描，避免多个页面同时触发
            if (_inflight is not null) return _inflight;

            var task = ScanAsync();
            // 扫描可能同步跑完（元数据已加载且查询命中缓存），此时 finally 已把 _inflight 清空，不能再用完成的任务覆盖
            if (!task.IsCompleted) _inflight = task;
            return task;
        }

        /// <summary>手动刷新：作废旧缓存并强制重扫（不复用 TTL 缓存）。</summary>
        public static Task<IReadOnlyList<MediaItem>> RefreshAsync()
        {
            Invalidate();
            return GetMusicAsync(force: true);
        }

        private static async Task<IReadOnlyList<MediaItem>> ScanAsync()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var list = new List<MediaItem>();
            var stat = new ScanStat();
            try
            {
                try
                {
                    await EnsureMetaAsync().ConfigureAwait(false);

                    // 三个来源并行：原来串行 await，慢的时候是三次 IO 相加。
                    var tasks = new List<Task<List<MediaItem>>>
                    {
                        SafeCollect(KnownFolders.MusicLibrary, stat, "music library"),
                        SafeLocalDownloads(stat),
                    };
                    // 用户自定义扫描目录（FolderPicker 授权后以 FutureAccessList 令牌持久化）。
                    foreach (var (name, token) in SettingsStore.GetScanFolders())
                        tasks.Add(SafeCustom(name, token, stat));

                    foreach (var part in await Task.WhenAll(tasks).ConfigureAwait(false))
                        list.AddRange(part);
                }
                catch (Exception ex) { Log($"scan FAILED: {ex.Message}"); }

                list.Sort((a, b) => string.CompareOrdinal(a.DisplayTitle, b.DisplayTitle));
                Log($"scan OK: {list.Count} tracks, meta hit={stat.Hit} miss={stat.Miss} in {sw.ElapsedMilliseconds} ms");

                _cache = list;
                _cacheAt = DateTime.Now;

                if (stat.Miss > 0) _ = SaveMetaAsync();
                _ = SaveSnapshotAsync(list);
                return list;
            }
            finally
            {
                _inflight = null;
            }
        }

        private static async Task<List<MediaItem>> SafeCollect(StorageFolder folder, ScanStat stat, string tag)
        {
            try { return await CollectFolderAsync(folder, stat).ConfigureAwait(false); }
            catch (Exception ex) { Log($"{tag} FAILED: {ex.Message}"); }
            return new List<MediaItem>();
        }

        /// <summary>云下载在音乐库写权限被拒时会落到应用本地目录，这里一并收录，保证下载的歌一定能播。</summary>
        private static async Task<List<MediaItem>> SafeLocalDownloads(ScanStat stat)
        {
            try
            {
                if (await ApplicationData.Current.LocalFolder.TryGetItemAsync("云下载") is StorageFolder local)
                    return await CollectFolderAsync(local, stat).ConfigureAwait(false);
            }
            catch (Exception ex) { Log($"local downloads FAILED: {ex.Message}"); }
            return new List<MediaItem>();
        }

        private static async Task<List<MediaItem>> SafeCustom(string name, string token, ScanStat stat)
        {
            try
            {
                var folder = await Windows.Storage.AccessCache.StorageApplicationPermissions
                    .FutureAccessList.GetFolderAsync(token);
                if (folder is not null)
                    return await CollectFolderAsync(folder, stat).ConfigureAwait(false);
            }
            catch (Exception ex) { Log($"custom folder '{name}' FAILED: {ex.Message}"); }
            return new List<MediaItem>();
        }

        private sealed class ScanStat
        {
            public int Hit;
            public int Miss;
        }

        /// <summary>一个目录内：先拿文件列表，再以受限并发读元数据（原来逐首串行是启动慢的主因之一）。</summary>
        private static async Task<List<MediaItem>> CollectFolderAsync(StorageFolder folder, ScanStat stat)
        {
            // 必须用 OrderByName：它才会递归子目录；DefaultQuery 只扫顶层目录，会导致子文件夹里的歌整批漏录。
            // 属性预取让 GetBasicPropertiesAsync 走缓存而不是逐首查盘。
            var options = new QueryOptions(CommonFileQuery.OrderByName, Supported);
            try { options.SetPropertyPrefetch(Windows.Storage.FileProperties.PropertyPrefetchOptions.BasicProperties, null); }
            catch { }

            var query = folder.CreateFileQueryWithOptions(options);
            var files = await query.GetFilesAsync();

            var gate = new SemaphoreSlim(MetadataConcurrency, MetadataConcurrency);
            var items = new List<MediaItem>(files.Count);
            var sync = new object();

            await Task.WhenAll(files.Select(async f =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var item = await BuildItemAsync(f, stat).ConfigureAwait(false);
                    if (item is null) return;
                    lock (sync) items.Add(item);
                }
                catch { }
                finally { gate.Release(); }
            }));

            return items;
        }

        private static async Task<MediaItem?> BuildItemAsync(StorageFile file, ScanStat stat)
        {
            var item = new MediaItem { Title = file.DisplayName, Uri = file.Path, File = file };

            long size = 0;
            long mtime = 0;
            try
            {
                var basic = await file.GetBasicPropertiesAsync().AsTask().ConfigureAwait(false);
                size = (long)basic.Size;
                item.FileSize = size;
                item.DateModified = basic.DateModified.LocalDateTime;
                mtime = basic.DateModified.UtcTicks;
            }
            catch { }

            // 命中跨启动缓存：跳过最贵的 MusicProperties 读取（每首一次 COM 调用 + 容器解析）
            if (size > 0 && TryGetMeta(file.Path, size, mtime, out var meta))
            {
                Interlocked.Increment(ref stat.Hit);
                item.Title = string.IsNullOrWhiteSpace(meta.Title) ? file.DisplayName : meta.Title;
                item.Artist = meta.Artist;
                item.Album = meta.Album;
                item.Duration = TimeSpan.FromTicks(meta.DurationTicks);
                return item;
            }

            Interlocked.Increment(ref stat.Miss);
            var fresh = new Meta { Size = size, Mtime = mtime, Title = item.Title };
            try
            {
                var props = await file.Properties.GetMusicPropertiesAsync().AsTask().ConfigureAwait(false);
                item.Title = string.IsNullOrWhiteSpace(props.Title) ? file.DisplayName : props.Title;
                item.Artist = props.Artist ?? "";
                item.Album = props.Album ?? "";
                item.Duration = props.Duration;

                fresh.Title = item.Title;
                fresh.Artist = item.Artist;
                fresh.Album = item.Album;
                fresh.DurationTicks = item.Duration.Ticks;
            }
            catch { }

            if (size > 0) RememberMeta(file.Path, fresh);
            // 元数据读取失败仍保留条目，时长/艺术家缺省。
            return item;
        }

        // ---------- library-meta.tsv 读写 ----------

        private static async Task EnsureMetaAsync()
        {
            if (_meta is not null) return;
            _metaLoad ??= LoadMetaAsync();
            await _metaLoad.ConfigureAwait(false);
        }

        private static async Task LoadMetaAsync()
        {
            var map = new Dictionary<string, Meta>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (await ApplicationData.Current.LocalFolder.TryGetItemAsync(MetaFileName)
                        is StorageFile file)
                {
                    var text = await FileIO.ReadTextAsync(file).AsTask().ConfigureAwait(false);
                    foreach (var line in text.Split('\n'))
                    {
                        var s = line.TrimEnd('\r');
                        if (s.Length == 0) continue;
                        var p = s.Split('\t');
                        if (p.Length < 7) continue;
                        if (!long.TryParse(p[1], out var size) || !long.TryParse(p[2], out var mt)) continue;
                        long.TryParse(p[6], out var ticks);
                        map[p[0]] = new Meta
                        {
                            Size = size,
                            Mtime = mt,
                            Title = Unescape(p[3]),
                            Artist = Unescape(p[4]),
                            Album = Unescape(p[5]),
                            DurationTicks = ticks,
                        };
                    }
                }
            }
            catch (Exception ex) { Log($"meta load failed: {ex.Message}"); }

            lock (MetaLock) _meta = map;
        }

        private static bool TryGetMeta(string path, long size, long mtime, out Meta meta)
        {
            meta = null!;
            lock (MetaLock)
            {
                if (_meta is null) return false;
                if (!_meta.TryGetValue(path, out var m)) return false;
                if (m.Size != size || m.Mtime != mtime) return false;
                meta = m;
                return true;
            }
        }

        private static void RememberMeta(string path, Meta meta)
        {
            lock (MetaLock)
            {
                _meta ??= new Dictionary<string, Meta>(StringComparer.OrdinalIgnoreCase);
                _meta[path] = meta;
            }
        }

        private static async Task SaveMetaAsync()
        {
            try
            {
                var sb = new StringBuilder();
                lock (MetaLock)
                {
                    if (_meta is null) return;
                    foreach (var kv in _meta)
                    {
                        var m = kv.Value;
                        sb.Append(kv.Key).Append('\t')
                          .Append(m.Size).Append('\t')
                          .Append(m.Mtime).Append('\t')
                          .Append(Escape(m.Title)).Append('\t')
                          .Append(Escape(m.Artist)).Append('\t')
                          .Append(Escape(m.Album)).Append('\t')
                          .Append(m.DurationTicks).Append('\n');
                    }
                }

                var file = await ApplicationData.Current.LocalFolder
                    .CreateFileAsync(MetaFileName, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteTextAsync(file, sb.ToString()).AsTask().ConfigureAwait(false);
            }
            catch (Exception ex) { Log($"meta save failed: {ex.Message}"); }
        }

        // ---------- library-snapshot.tsv：上次扫描出来的歌曲清单 ----------
        //
        // 目录枚举 + 98 次 stat 在冷盘上要 2~3 秒，这段时间列表是空的。
        // 把上次的清单连同顺序存下来，冷启动先用它把列表铺满（StorageFile 随后补），
        // 扫描回来再原地校正，观感上就是"秒开"。

        private const string SnapshotFileName = "library-snapshot.tsv";

        /// <summary>快照里的一行：只有展示需要的信息，不含 StorageFile。</summary>
        public sealed class SnapshotEntry
        {
            public string Path = "";
            public string Title = "";
            public string Artist = "";
            public string Album = "";
            public long DurationTicks;
        }

        private static IReadOnlyList<SnapshotEntry>? _snapshot;

        /// <summary>读上次的清单（同步小文件，调用方应放到后台线程）。</summary>
        public static IReadOnlyList<SnapshotEntry> LoadSnapshot()
        {
            if (_snapshot is not null) return _snapshot;

            var list = new List<SnapshotEntry>();
            try
            {
                var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, SnapshotFileName);
                if (File.Exists(path))
                {
                    foreach (var line in File.ReadAllLines(path))
                    {
                        var p = line.Split('\t');
                        if (p.Length < 5 || p[0].Length == 0) continue;
                        long.TryParse(p[4], out var ticks);
                        list.Add(new SnapshotEntry
                        {
                            Path = p[0],
                            Title = Unescape(p[1]),
                            Artist = Unescape(p[2]),
                            Album = Unescape(p[3]),
                            DurationTicks = ticks,
                        });
                    }
                }
            }
            catch (Exception ex) { Log($"snapshot load failed: {ex.Message}"); }

            _snapshot = list;
            return list;
        }

        private static async Task SaveSnapshotAsync(IReadOnlyList<MediaItem> items)
        {
            try
            {
                var sb = new StringBuilder();
                foreach (var m in items)
                {
                    if (m.IsCloud || string.IsNullOrEmpty(m.Uri)) continue;
                    sb.Append(m.Uri).Append('\t')
                      .Append(Escape(m.Title)).Append('\t')
                      .Append(Escape(m.Artist)).Append('\t')
                      .Append(Escape(m.Album)).Append('\t')
                      .Append(m.Duration.Ticks).Append('\n');
                }

                var file = await ApplicationData.Current.LocalFolder
                    .CreateFileAsync(SnapshotFileName, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteTextAsync(file, sb.ToString()).AsTask().ConfigureAwait(false);
                _snapshot = null;
            }
            catch (Exception ex) { Log($"snapshot save failed: {ex.Message}"); }
        }

        private static string Escape(string s) => s
            .Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "");

        private static string Unescape(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    i++;
                    sb.Append(s[i] switch { 't' => '\t', 'n' => '\n', _ => s[i] });
                }
                else sb.Append(s[i]);
            }
            return sb.ToString();
        }

        private static void Log(string msg)
        {
            try
            {
                var dir = ApplicationData.Current.LocalFolder.Path;
                File.AppendAllText(Path.Combine(dir, "scan.log"),
                    $"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
