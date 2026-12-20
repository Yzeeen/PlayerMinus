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
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaPlayerPlus.Uwp.Models;
using Windows.Storage;
using Windows.Storage.AccessCache;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>播放列表中的一首曲目（存标题/艺术家/时长 + 路径 + 授权令牌）。</summary>
    public sealed class PlaylistTrack
    {
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public string Path { get; set; } = "";

        /// <summary>时长（ticks）。0 表示未知（老数据没有这个字段）。</summary>
        public long DurationTicks { get; set; }

        /// <summary>
        /// 沙箱授权令牌（StorageApplicationPermissions.FutureAccessList）。
        /// UWP 内 GetFileFromPathAsync 对音乐库文件通常抛 UnauthorizedAccessException，
        /// 必须靠加入播放列表时拿到的令牌重新打开文件。
        /// </summary>
        public string? FileToken { get; set; }

        [JsonIgnore]
        public string DisplayTitle =>
            string.IsNullOrWhiteSpace(Title) ? SafeFileName(Path) : Title;

        [JsonIgnore]
        public string DisplayArtist => Artist ?? "";

        /// <summary>曲目所在文件夹名，比整条路径更适合在窄列里显示。</summary>
        [JsonIgnore]
        public string FolderName
        {
            get
            {
                try
                {
                    if (Path.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        return new Uri(Path).Host;
                    var dir = System.IO.Path.GetDirectoryName(Path);
                    return string.IsNullOrEmpty(dir) ? "" : System.IO.Path.GetFileName(dir);
                }
                catch { return ""; }
            }
        }

        [JsonIgnore]
        public string DurationText
        {
            get
            {
                var ts = TimeSpan.FromTicks(DurationTicks);
                if (ts <= TimeSpan.Zero) return "";
                return ts.TotalHours >= 1
                    ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
                    : $"{(int)ts.TotalMinutes}:{ts.Seconds:00}";
            }
        }

        private static string SafeFileName(string path)
        {
            try
            {
                var name = System.IO.Path.GetFileName(path);
                return string.IsNullOrWhiteSpace(name) ? Loc.Get("CsUnknownTrack", "未知曲目") : name;
            }
            catch { return Loc.Get("CsUnknownTrack", "未知曲目"); }
        }
    }

    /// <summary>一个自定义播放列表。</summary>
    public sealed class Playlist : INotifyPropertyChanged
    {
        /// <summary>稳定标识：播放列表可重名、可删除后重建同名，只有 Id 能唯一定位。</summary>
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        private string _name = "";
        public string Name
        {
            get => _name;
            set
            {
                if (_name == value) return;
                _name = value;
                Raise(nameof(Name));
                Raise(nameof(DisplayName));
            }
        }

        public List<PlaylistTrack> Tracks { get; set; } = new();

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Raise(string name)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        /// <summary>曲目数变化后由 PlaylistStore 统一通知，列表页副标题才不会停在旧数字上。</summary>
        public void RaiseTrackCount()
        {
            Raise(nameof(TrackCount));
            Raise(nameof(IsEmpty));
        }

        [JsonIgnore]
        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Loc.Get("CsPlUntitled", "未命名列表") : Name;

        [JsonIgnore]
        public string TrackCount => Loc.Format("CsPl35", "{0} 首", Tracks.Count);

        [JsonIgnore]
        public bool IsEmpty => Tracks.Count == 0;
    }

    /// <summary>
    /// 自定义播放列表持久化：JSON 存应用本地目录（沙箱内安全）。
    /// 写入走「临时文件 + 覆盖替换」，避免中途崩溃留下半截 JSON。
    /// 增删曲目一律走本类的 Add/Remove：只有这里才会同步登记与释放沙箱授权令牌。
    /// </summary>
    public static class PlaylistStore
    {
        private static string FilePath
            => Path.Combine(ApplicationData.Current.LocalFolder.Path, "playlists.json");

        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = false,
        };

        public static List<Playlist> Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new List<Playlist>();
                var lists = JsonSerializer.Deserialize<List<Playlist>>(File.ReadAllText(FilePath), Options)
                            ?? new List<Playlist>();
                foreach (var p in lists)
                {
                    if (string.IsNullOrEmpty(p.Id))
                        p.Id = Guid.NewGuid().ToString("N");
                    p.Tracks ??= new List<PlaylistTrack>();
                }
                return lists;
            }
            catch { return new List<Playlist>(); }
        }

        public static void Save(IEnumerable<Playlist> lists)
        {
            var tmp = FilePath + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(lists.ToList(), Options));
                if (File.Exists(FilePath))
                    File.Replace(tmp, FilePath, null);
                else
                    File.Move(tmp, FilePath);
            }
            catch
            {
                // 替换失败时回退到直接覆盖，保证至少能落盘。
                try { File.WriteAllText(FilePath, JsonSerializer.Serialize(lists.ToList(), Options)); } catch { }
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        // ---------- 曲目增删（唯一入口：负责令牌登记/释放） ----------

        public static bool Contains(Playlist pl, string path)
            => pl.Tracks.Any(t => SamePath(t.Path, path));

        /// <summary>加入曲目：已存在则不动（返回 false）。会自动登记沙箱授权令牌。</summary>
        public static bool Add(Playlist pl, MediaItem item)
        {
            if (item is null || string.IsNullOrEmpty(item.Uri)) return false;
            if (Contains(pl, item.Uri)) return false;

            string? token = null;
            if (item.File != null)
            {
                try { token = StorageApplicationPermissions.FutureAccessList.Add(item.File); } catch { }
            }

            pl.Tracks.Add(new PlaylistTrack
            {
                Title = item.Title,
                Artist = item.Artist,
                Path = item.Uri,
                DurationTicks = item.Duration.Ticks,
                FileToken = token,
            });
            pl.RaiseTrackCount();
            return true;
        }

        /// <summary>移除曲目并释放令牌（FutureAccessList 上限 1000 条，不释放会越用越紧）。</summary>
        public static bool Remove(Playlist pl, PlaylistTrack track)
        {
            if (track is null) return false;
            ReleaseToken(track);
            var ok = pl.Tracks.Remove(track);
            if (ok) pl.RaiseTrackCount();
            return ok;
        }

        public static int RemoveByPath(Playlist pl, string path)
        {
            var hits = pl.Tracks.Where(t => SamePath(t.Path, path)).ToList();
            foreach (var t in hits) ReleaseToken(t);
            var n = 0;
            foreach (var t in hits)
                if (pl.Tracks.Remove(t)) n++;
            if (n > 0) pl.RaiseTrackCount();
            return n;
        }

        /// <summary>归还沙箱授权令牌。</summary>
        public static void ReleaseToken(PlaylistTrack? t)
        {
            if (t?.FileToken is { Length: > 0 } token)
            {
                try { StorageApplicationPermissions.FutureAccessList.Remove(token); } catch { }
                t.FileToken = null;
            }
        }

        public static bool SamePath(string? a, string? b)
            => !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b)
               && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        // ---------- 备份 / 恢复 ----------

        /// <summary>备份用：把全部播放列表序列化成可读的 JSON（缩进格式，方便手工查看/编辑）。</summary>
        public static string ExportJson(IEnumerable<Playlist>? lists = null)
            => JsonSerializer.Serialize((lists ?? Load()).ToList(),
                new JsonSerializerOptions { WriteIndented = true });

        /// <summary>
        /// 恢复用：按 Id 合并导入，已存在的 Id 跳过，不覆盖现有列表。
        /// 返回 (新增数量, 跳过数量)；JSON 非法时抛异常，由调用方提示。
        /// </summary>
        public static (int Added, int Skipped) ImportJson(string json)
        {
            var incoming = JsonSerializer.Deserialize<List<Playlist>>(json, Options)
                           ?? new List<Playlist>();
            var current = Load();
            var ids = new HashSet<string>(current.Select(p => p.Id));
            int added = 0, skipped = 0;
            foreach (var p in incoming)
            {
                if (string.IsNullOrEmpty(p.Id)) p.Id = Guid.NewGuid().ToString("N");
                p.Tracks ??= new List<PlaylistTrack>();
                if (!ids.Add(p.Id)) { skipped++; continue; }
                current.Add(p);
                added++;
            }
            if (added > 0) Save(current);
            return (added, skipped);
        }
    }
}
