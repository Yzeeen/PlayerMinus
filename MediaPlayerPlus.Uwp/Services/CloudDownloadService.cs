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
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Storage;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 把云歌曲下载成本地文件：解析播放地址 → 下载音频 → 补 ID3/PICTURE 标签（标题/歌手/专辑 + 内嵌封面）
    /// → 存到音乐库「云下载」子目录（音乐库写入被拒时退回应用本地目录，扫描时同样会收录）。
    /// 下载完成后由音乐库页重新扫描即可播放。
    /// </summary>
    public static class CloudDownloadService
    {
        private const string SubFolderName = "云下载";

        private static readonly HttpClient Http = CreateHttp();

        private static HttpClient CreateHttp()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        }

        /// <summary>下载一首云歌曲；成功返回落地文件路径，失败（无版权/网络/写盘）返回 null。</summary>
        public static async Task<string?> DownloadAsync(ICloudMusicService service, CloudSong song)
        {
            if (service is null || song is null)
                return null;

            Uri? url;
            try { url = await service.ResolvePlaybackUriAsync(song); }
            catch { return null; }
            if (url is null)
                return null;

            byte[] bytes;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using var resp = await Http.SendAsync(req);
                if (!resp.IsSuccessStatusCode)
                    return null;
                bytes = await resp.Content.ReadAsByteArrayAsync();
            }
            catch
            {
                return null;
            }
            if (bytes.Length == 0)
                return null;

            // 按音频真实格式决定扩展名：FLAC/OGG 自带容器头，不能再前置 ID3（否则解码器会认错）。
            var ext = DetectExtension(bytes);
            byte[] final = bytes;
            if (ext is ".mp3" or ".flac")
            {
                try
                {
                    var cover = await FetchCoverAsync(song).ConfigureAwait(false);
                    // 网易云/酷狗返回的 MP3 多数本来就带 ID3v2：必须合并进既有标签再补 APIC，
                    // 老实现因为"已有标签"整段跳过，封面永远写不进去。
                    final = ext == ".flac"
                        ? TagMux.FlacPicture(bytes, cover)
                        : TagMux.Mp3(bytes, song.Title, song.Artist, song.Album, "云下载", cover);
                }
                catch
                {
                    // 标签失败不致命，写原始音频即可
                }
            }

            var fileName = SafeFileName(song) + ext;

            // 首选写入系统音乐库（与本地音乐同一条播放链路）。
            try
            {
                var library = KnownFolders.MusicLibrary;
                var sub = await library.CreateFolderAsync(SubFolderName, CreationCollisionOption.OpenIfExists);
                var file = await sub.CreateFileAsync(fileName, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBytesAsync(file, final);
                return file.Path;
            }
            catch
            {
                // 沙箱/清单未授予音乐库写权限时退回应用本地目录
            }

            try
            {
                var local = await ApplicationData.Current.LocalFolder.CreateFolderAsync(SubFolderName, CreationCollisionOption.OpenIfExists);
                var file = await local.CreateFileAsync(fileName, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBytesAsync(file, final);
                return file.Path;
            }
            catch
            {
                return null;
            }
        }

        private static string DetectExtension(byte[] bytes)
        {
            if (bytes.Length > 4)
            {
                if (bytes[0] == 'f' && bytes[1] == 'L' && bytes[2] == 'a' && bytes[3] == 'C')
                    return ".flac";
                if (bytes[0] == 'O' && bytes[1] == 'g' && bytes[2] == 'g' && bytes[3] == 'S')
                    return ".ogg";
            }
            return ".mp3";
        }

        /// <summary>下载封面（尽力而为，失败返回 null）。</summary>
        private static async Task<byte[]?> FetchCoverAsync(CloudSong song)
        {
            if (song.CoverUri is null)
                return null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, song.CoverUri);
                using var resp = await Http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return null;
                var data = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                return data.Length is > 0 and < 8_000_000 ? data : null;
            }
            catch
            {
                return null;
            }
        }

        private static string SafeFileName(CloudSong song)
        {
            var baseName = (song.Title + " - " + song.Artist).Trim().TrimEnd('.', ' ');
            if (string.IsNullOrWhiteSpace(baseName))
                baseName = "unknown";
            foreach (var c in new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' })
                baseName = baseName.Replace(c, '_');
            return baseName.Length > 120 ? baseName[..120] : baseName;
        }
    }
}
