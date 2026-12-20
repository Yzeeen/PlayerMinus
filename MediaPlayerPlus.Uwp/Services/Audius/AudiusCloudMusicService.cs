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
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// Audius 来源（国外去中心化音乐平台，公开 API，无需注册、无需 client_id）。
    /// 元数据走 https://api.audius.co/v1/*；播放走 /v1/tracks/{id}/stream（302 到 CDN 的 mp3），
    /// LibVLC 跟随重定向即可流式播放，播放链路与网易云/酷狗完全一致。
    /// </summary>
    public sealed class AudiusCloudMusicService : ICloudMusicService
    {
        public const string ProviderId = "audius";
        private const string DiscoveryUrl = "https://api.audius.co";
        private const string AppName = "PlayerMinus";

        public string Name => "Audius";
        public static string InstanceName => "Audius";

        private static readonly HttpClient Http = CreateHttp();
        private static string? _host;

        private static HttpClient CreateHttp()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "PlayerMinus/1.0 (UWP)");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            return client;
        }

        private static async Task<string> BaseAsync()
        {
            if (!string.IsNullOrEmpty(_host)) return _host!;
            try
            {
                var json = await Http.GetStringAsync(DiscoveryUrl).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        var host = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(host)) { _host = host!.TrimEnd('/'); break; }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Log("audius discovery failed: " + ex.GetType().Name);
            }
            _host ??= DiscoveryUrl;
            return _host!;
        }

        public async Task<IReadOnlyList<CloudSong>> SearchAsync(string keyword)
        {
            if (string.IsNullOrWhiteSpace(keyword))
                return Array.Empty<CloudSong>();
            var baseUrl = await BaseAsync().ConfigureAwait(false);
            return await QueryAsync($"{baseUrl}/v1/tracks/search?query={Uri.EscapeDataString(keyword.Trim())}&limit=40&app_name={AppName}")
                .ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<CloudSong>> GetRecommendedAsync(int limit = 30)
        {
            var baseUrl = await BaseAsync().ConfigureAwait(false);
            return await QueryAsync($"{baseUrl}/v1/tracks/trending?limit={Math.Clamp(limit, 1, 100)}&app_name={AppName}")
                .ConfigureAwait(false);
        }

        private static async Task<IReadOnlyList<CloudSong>> QueryAsync(string url)
        {
            var list = new List<CloudSong>();
            try
            {
                var json = await Http.GetStringAsync(url).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    return list;

                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var id = Str(item, "id");
                    var title = Str(item, "title");
                    if (id.Length == 0 || title.Length == 0) continue;

                    var artist = "";
                    if (item.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
                        artist = Str(user, "name");
                    if (artist.Length == 0)
                        artist = Str(item, "owner_handle");

                    var cover = "";
                    if (item.TryGetProperty("artwork", out var art) && art.ValueKind == JsonValueKind.Object)
                        cover = Str(art, "480x480");

                    list.Add(new CloudSong
                    {
                        Id = id,
                        CloudSongId = id,
                        ProviderId = ProviderId,
                        Title = title,
                        Artist = artist,
                        Album = Str(item, "genre"),
                        Duration = Long(item, "duration"),
                        CoverUri = SafeUri(cover),
                    });
                }

                AppLog.Log($"audius: {list.Count} tracks");
            }
            catch (Exception ex)
            {
                AppLog.Log("audius query failed: " + ex.GetType().Name);
            }
            return list;
        }

        /// <summary>流地址本身就是解析结果，LibVLC 会自动跟随 302。</summary>
        public async Task<Uri?> ResolvePlaybackUriAsync(CloudSong song)
        {
            if (song is null || string.IsNullOrEmpty(song.CloudSongId)) return null;
            var baseUrl = await BaseAsync().ConfigureAwait(false);
            return SafeUri($"{baseUrl}/v1/tracks/{Uri.EscapeDataString(song.CloudSongId)}/stream?app_name={AppName}");
        }

        /// <summary>Audius 不提供歌词。</summary>
        public Task<string?> GetLyricsAsync(CloudSong song) => Task.FromResult<string?>(null);

        private static string Str(JsonElement el, string key)
            => el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        private static long Long(JsonElement el, string key)
            => el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

        private static Uri? SafeUri(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try { return RemoteImageService.Normalize(new Uri(text)); }
            catch { return null; }
        }
    }
}
