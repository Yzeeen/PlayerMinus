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

using System.ComponentModel;
using MediaPlayerPlus.Uwp.Services;
using Windows.Storage;

namespace MediaPlayerPlus.Uwp.Models
{
    /// <summary>
    /// 单个媒体条目（本地音乐库或在线歌曲）。持有 StorageFile 便于沙箱内播放；
    /// 在线歌曲将来由 ICloudMusicService 解析后填入 Uri。
    /// </summary>
    public sealed class MediaItem : INotifyPropertyChanged
    {
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        public System.TimeSpan Duration { get; set; }
        /// <summary>文件大小（字节），用于"按大小排序"；在线歌曲为 0。</summary>
        public long FileSize { get; set; }
        /// <summary>文件修改时间（本地时间），用于"按时间排序"。</summary>
        public System.DateTime DateModified { get; set; }
        /// <summary>本地文件路径（StorageFile.Path）；在线时填可播放 URL。</summary>
        public string Uri { get; set; } = "";
        /// <summary>本地 StorageFile（本地播放用它，沙箱内安全）。</summary>
        public StorageFile? File { get; set; }
        /// <summary>专辑封面 Uri（本地或在线），空则无封面。</summary>
        public string AlbumArtUri { get; set; } = "";
        private Windows.UI.Xaml.Media.Imaging.BitmapImage? _albumArt;
        /// <summary>已解码的封面图（本地从缩略图读取，在线从 URL 解码）；空则用占位符。</summary>
        public Windows.UI.Xaml.Media.Imaging.BitmapImage? AlbumArt
        {
            get => _albumArt;
            set { _albumArt = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AlbumArt))); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>true 表示来自在线音乐服务（将来）。</summary>
        public bool IsCloud => Uri.StartsWith("http", System.StringComparison.OrdinalIgnoreCase);

        public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? Loc.Get("CsUnknownTrack", "未知曲目") : Title;
        public string Subtitle => string.IsNullOrWhiteSpace(Artist) ? Album : Artist;

        public string DurationText
        {
            get
            {
                if (Duration <= System.TimeSpan.Zero) return "";
                if (Duration.TotalHours >= 1)
                    return $"{(int)Duration.TotalHours}:{Duration.Minutes:00}:{Duration.Seconds:00}";
                return $"{(int)Duration.TotalMinutes}:{Duration.Seconds:00}";
            }
        }
    }
}
