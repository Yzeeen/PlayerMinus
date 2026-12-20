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
using System.Text.Json;
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using Windows.Storage;
using Windows.UI.Xaml;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>单曲播放统计：播放次数与累计收听时长。</summary>
    public sealed class SongPlayStat
    {
        public string Key { get; set; } = "";
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public int Count { get; set; }
        public long TotalMs { get; set; }
        /// <summary>首次播放时间（UTC ticks，0 表示旧数据没有记录）。</summary>
        public long FirstTicks { get; set; }
        /// <summary>最近一次播放时间（UTC ticks）。</summary>
        public long LastTicks { get; set; }
    }

    /// <summary>
    /// 播放统计：按歌曲累计「播放次数」与「总时长」。
    /// 计数规则：同一首连续收听满 5 秒记一次（启动时恢复会话立刻暂停的那一下不算）。
    /// 时长按真实播放时间累计（暂停不计）。
    /// 数据写两份：包内 LocalState\playstats.json（主），以及音乐库 .playerminus\playstats.json（镜像，
    /// 卸载重装 / 换版本后仍在）。读取时两份合并取大值，保证升级后次数不会归零。
    /// </summary>
    public sealed class PlayStatsService
    {
        public static PlayStatsService Instance { get; } = new();

        private const long CountThresholdMs = 5000;

        private readonly Dictionary<string, SongPlayStat> _map = new(StringComparer.Ordinal);
        private readonly object _sync = new();
        private bool _loaded;
        private bool _dirty;

        private DispatcherTimer? _timer;
        private long _lastTick;
        private string _currentKey = "";
        private long _segmentMs;
        private bool _counted;
        private int _ticksSinceSave;

        /// <summary>统计变化（新歌入库或数值增长）时触发。</summary>
        public event Action? Changed;

        private PlayStatsService() { }

        private static string FilePath => Path.Combine(ApplicationData.Current.LocalFolder.Path, "playstats.json");

        public IReadOnlyList<SongPlayStat> All()
        {
            EnsureLoaded();
            lock (_sync) return _map.Values.ToList();
        }

        /// <summary>按身份键取单条统计，不存在返回 null。</summary>
        public SongPlayStat? TryGet(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            EnsureLoaded();
            lock (_sync) return _map.TryGetValue(key, out var stat) ? stat : null;
        }

        /// <summary>开始计时（须在 UI 线程调用一次）。</summary>
        public void StartTracking()
        {
            if (_timer != null) return;
            EnsureLoaded();
            // 关键顺序：先读镜像合并，再落盘。以前是先 Save 后读，装包后内存是空的，
            // 一 Save 就把音乐库里的备份冲成 []，保底彻底失效。
            // 另外镜像文件在系统音乐库目录里，和启动时的库扫描抢同一块盘，
            // 启动阶段先让路，等列表铺完再做（期间内存统计照常累加）。
            _ = InitializeMirrorDelayedAsync();
            _lastTick = Environment.TickCount64;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => OnTick();
            _timer.Start();
        }

        public void StopTracking()
        {
            _timer?.Stop();
            _timer = null;
            Save();
        }

        private void OnTick()
        {
            var now = Environment.TickCount64;
            var delta = now - _lastTick;
            _lastTick = now;
            // 回到前台/休眠唤醒后可能是个超大间隔，按 2 秒封顶避免虚增
            if (delta <= 0 || delta > 2000) delta = 0;

            var player = PlaybackService.Instance;
            var current = player.Current;
            if (current == null || !player.IsPlaying) return;

            var key = KeyOf(current);
            if (key.Length == 0) return;

            if (key != _currentKey)
            {
                _currentKey = key;
                _segmentMs = 0;
                _counted = false;
            }

            _segmentMs += delta;
            var stat = GetOrAdd(key, current);
            stat.TotalMs += delta;
            stat.LastTicks = DateTime.UtcNow.Ticks;
            _dirty = true;

            if (!_counted && _segmentMs >= CountThresholdMs)
            {
                stat.Count++;
                _counted = true;
                Changed?.Invoke();
            }

            if (++_ticksSinceSave >= 15)
            {
                _ticksSinceSave = 0;
                Save();
            }
        }

        /// <summary>清空全部统计。</summary>
        public void Reset()
        {
            lock (_sync) _map.Clear();
            _dirty = true;
            Save();
            Changed?.Invoke();
        }

        private SongPlayStat GetOrAdd(string key, PlaybackRequest item)
        {
            lock (_sync)
            {
                if (!_map.TryGetValue(key, out var stat))
                {
                    stat = new SongPlayStat { Key = key, FirstTicks = DateTime.UtcNow.Ticks };
                    _map[key] = stat;
                }
                // 标题/歌手可能随文件重命名变化，取最新
                stat.Title = string.IsNullOrWhiteSpace(item.Title) ? Loc.Get("CsUnknownTrack", "未知曲目") : item.Title;
                stat.Artist = item.Artist ?? "";
                return stat;
            }
        }

        /// <summary>歌曲身份：本地路径 &gt; 在线地址 &gt; 云曲目 ID &gt; 标题+歌手。</summary>
        public static string KeyOf(PlaybackRequest item)
        {
            if (!string.IsNullOrEmpty(item.LocalFile?.Path)) return "f:" + item.LocalFile.Path;
            if (item.RemoteUri != null) return "r:" + item.RemoteUri.AbsoluteUri;
            if (!string.IsNullOrEmpty(item.CloudSongId)) return $"c:{item.CloudProviderId}:{item.CloudSongId}";
            if (!string.IsNullOrWhiteSpace(item.Title)) return "t:" + item.Title + "|" + (item.Artist ?? "");
            return "";
        }

        private void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;

            // 主文件优先，镜像只补缺失/更大的值 —— 合并而不是覆盖，避免旧镜像回退数据
            MergeFrom(FilePath);
            AppLog.Log($"playstats: loaded {_map.Count}");
        }

        private void MergeFrom(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                MergeJson(File.ReadAllText(path));
            }
            catch { }
        }

        private void MergeJson(string json)
        {
            try
            {
                var list = JsonSerializer.Deserialize<List<SongPlayStat>>(json);
                if (list == null) return;
                lock (_sync)
                {
                    foreach (var item in list)
                    {
                        if (string.IsNullOrEmpty(item.Key)) continue;
                        if (!_map.TryGetValue(item.Key, out var exist))
                        {
                            _map[item.Key] = item;
                            continue;
                        }
                        // 同一条：次数/时长取较大值，时间取更早的首次与更晚的最近
                        exist.Count = Math.Max(exist.Count, item.Count);
                        exist.TotalMs = Math.Max(exist.TotalMs, item.TotalMs);
                        if (item.FirstTicks > 0 && (exist.FirstTicks == 0 || item.FirstTicks < exist.FirstTicks))
                            exist.FirstTicks = item.FirstTicks;
                        if (item.LastTicks > exist.LastTicks) exist.LastTicks = item.LastTicks;
                        if (item.LastTicks >= exist.LastTicks && !string.IsNullOrWhiteSpace(item.Title))
                        {
                            exist.Title = item.Title;
                            exist.Artist = item.Artist;
                        }
                    }
                }
            }
            catch { }
        }

        public void Save()
        {
            if (!_dirty) return;
            _dirty = false;
            try
            {
                EnsureLoaded();
                List<SongPlayStat> snapshot;
                lock (_sync) snapshot = _map.Values.ToList();
                var json = JsonSerializer.Serialize(snapshot);
                // 空数据不许覆盖已有主文件，避免一次异常读取把历史冲掉
                var existingLen = File.Exists(FilePath) ? new FileInfo(FilePath).Length : 0;
                if (snapshot.Count > 0 || existingLen == 0)
                    File.WriteAllText(FilePath, json);
                _ = SaveMirrorAsync(json);
            }
            catch (Exception ex)
            {
                AppLog.Log("playstats save failed: " + ex.Message);
            }
        }

        /// <summary>
        /// 镜像写到音乐库（KnownFolders.MusicLibrary 走系统代理，包内有 musicLibrary 能力即可读写；
        /// 直接用路径 FileWrite 在 AppContainer 里会被拒）。卸载重装后镜像仍在，是次数不归零的保险。
        /// </summary>
        private static bool _mirrorLogged;

        private const string MirrorFolderName = ".playerminus";
        private const string MirrorFileName = "playstats.json";

        private async Task InitializeMirrorAsync()
        {
            try { await LoadMirrorAsync(); } catch { }
            _dirty = true;
            Save();
        }

        /// <summary>让出启动期的磁盘竞争：等音乐列表铺完再读镜像（约 4 秒）。</summary>
        private async Task InitializeMirrorDelayedAsync()
        {
            try { await Task.Delay(4000); } catch { }
            await InitializeMirrorAsync();
        }

        private async Task SaveMirrorAsync(string json)
        {
            try
            {
                var lib = await KnownFolders.MusicLibrary.CreateFolderAsync(
                    MirrorFolderName, CreationCollisionOption.OpenIfExists);
                // OpenIfExists 在音乐库里会抛 UnauthorizedAccessException，
                // 改成「先取文件、取不到再新建」，这条路已验证可读写。
                Windows.Storage.StorageFile file;
                try
                {
                    file = await lib.GetFileAsync(MirrorFileName);
                }
                catch
                {
                    file = await lib.CreateFileAsync(MirrorFileName, CreationCollisionOption.ReplaceExisting);
                }

                // 写前先把镜像里已有的内容合并进内存，再把并集写回：
                // 这样即便本轮内存是空的，备份也不会被 0 条数据冲掉。
                string? old = null;
                try { old = await FileIO.ReadTextAsync(file); } catch { }
                if (!string.IsNullOrWhiteSpace(old)) MergeJson(old);

                List<SongPlayStat> merged;
                lock (_sync) merged = _map.Values.ToList();
                if (merged.Count == 0)
                {
                    AppLog.Log("playstats: mirror write skipped (empty)");
                    return;
                }
                var payload = JsonSerializer.Serialize(merged);
                try
                {
                    await FileIO.WriteTextAsync(file, JsonSerializer.Serialize(merged));
                }
                catch (UnauthorizedAccessException)
                {
                    // 文件被标成只读（第三方工具/同步软件会干这事）：删掉重建再写
                    try { await file.DeleteAsync(); } catch { }
                    var fresh = await lib.CreateFileAsync(MirrorFileName, CreationCollisionOption.ReplaceExisting);
                    await FileIO.WriteTextAsync(fresh, payload);
                    AppLog.Log("playstats: mirror recreated after read-only");
                }
                if (!_mirrorLogged)
                {
                    _mirrorLogged = true;
                    AppLog.Log("playstats: mirrored ok");
                }
            }
            catch (Exception ex)
            {
                AppLog.Log("playstats mirror skipped: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>启动时把镜像读进来合并（主文件优先，镜像只补大值）。</summary>
        private async Task LoadMirrorAsync()
        {
            try
            {
                var lib = await KnownFolders.MusicLibrary.GetFolderAsync(MirrorFolderName);
                var file = await lib.GetFileAsync(MirrorFileName);
                var json = await FileIO.ReadTextAsync(file);
                var before = _map.Count;
                MergeJson(json);
                AppLog.Log($"playstats: mirror merged ({before} -> {_map.Count})");
                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                AppLog.Log("playstats mirror read skipped: " + ex.GetType().Name);
            }
        }

        public Task SaveAsync() => Task.Run(Save);
    }
}
