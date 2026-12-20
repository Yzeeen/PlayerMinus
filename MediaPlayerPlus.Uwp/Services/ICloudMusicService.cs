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
using Windows.UI.Xaml.Media.Imaging;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 云音乐服务契约——在线播放的地基。
    /// 将来的网易云 / 酷狗等实现只需实现本接口，把"搜索结果 → 可播放 URL"交给播放核心
    /// （PlaybackService 已经能直接播 PlaybackRequest.FromRemote(url)），
    /// 播放链路无需再改。
    /// </summary>
    public interface ICloudMusicService
    {
        string Name { get; }

        /// <summary>按关键词搜索歌曲，返回候选（含标题/歌手/封面）。</summary>
        Task<IReadOnlyList<CloudSong>> SearchAsync(string keyword);

        /// <summary>返回服务商推荐/热门列表。</summary>
        Task<IReadOnlyList<CloudSong>> GetRecommendedAsync(int limit = 30);

        /// <summary>解析一首歌的真实可播放 URL（LibVLC 可直接流式播放）；失败/无版权返回 null。</summary>
        Task<Uri?> ResolvePlaybackUriAsync(CloudSong song);

        /// <summary>拉取一首歌的歌词（返回 LRC 文本，供 LrcParser 解析）；失败/无歌词返回 null。</summary>
        Task<string?> GetLyricsAsync(CloudSong song);

        /// <summary>额外拉取翻译歌词（如网易云 tlyric），没有则返回 null；默认无翻译。</summary>
        Task<string?> GetTranslatedLyricsAsync(CloudSong song) => Task.FromResult<string?>(null);
    }

    /// <summary>云音乐搜索结果的一项（轻量 DTO）。</summary>
    public sealed class CloudSong : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        public Uri? CoverUri { get; set; }

        /// <summary>云服务商标识（kugou / netease）。</summary>
        public string ProviderId { get; set; } = "";

        /// <summary>该服务商的真实歌曲 ID / hash（用于解析播放 URL）。</summary>
        public string CloudSongId { get; set; } = "";

        /// <summary>时长（秒）。</summary>
        public long Duration { get; set; }

        /// <summary>酷狗：album_audio_id（MixSongID），付费/VIP 曲目解析播放地址必需。</summary>
        public long AlbumAudioId { get; set; }

        /// <summary>酷狗：album_id。</summary>
        public long AlbumId { get; set; }

        /// <summary>酷狗：320k 音质的独立 hash（免费 128k 的 hash 不能拿来请求高音质）。</summary>
        public string Hash320 { get; set; } = "";

        /// <summary>酷狗：无损（flac）音质的独立 hash。</summary>
        public string HashFlac { get; set; } = "";

        /// <summary>酷狗：版权/付费等级，10 表示付费或 VIP 资源。</summary>
        public int Privilege { get; set; }

        /// <summary>封面位图（由云音乐页填充，供列表模板绑定；异步加载完成后会通知 UI）。</summary>
        public BitmapImage? CoverImage
        {
            get => _coverImage;
            set
            {
                if (_coverImage == value) return;
                _coverImage = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CoverImage)));
            }
        }
        private BitmapImage? _coverImage;

        /// <summary>列表副标题（歌手 · 专辑 · 时长）。</summary>
        public string Subtitle =>
            string.IsNullOrWhiteSpace(Artist)
                ? Album
                : string.IsNullOrWhiteSpace(Album) ? Artist : $"{Artist} · {Album}";
    }
}
