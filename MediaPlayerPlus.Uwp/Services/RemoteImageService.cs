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
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Storage.Streams;
using Windows.UI.Xaml.Media.Imaging;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 云端封面加载器：下载走 HttpClient（带浏览器 UA / Referer），解码必须回 UI 线程做。
    /// BitmapImage 有线程亲和性，后台线程创建/SetSource 会抛
    /// COMException 0x8001010E「marshalled for a different thread」，故拆分两步。
    /// </summary>
    public static class RemoteImageService
    {
        private static readonly HttpClient Http = Create();

        private static HttpClient Create()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
            return client;
        }

        /// <summary>把 http 明文地址升级为 https，顺带去掉空白。</summary>
        public static Uri Normalize(Uri uri)
        {
            var text = uri.OriginalString.Trim();
            if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                text = "https://" + text.Substring("http://".Length);
            return new Uri(text);
        }

        /// <summary>下载图片字节（可在任意线程调用）；失败返回 null（已写日志）。</summary>
        public static async Task<byte[]?> DownloadAsync(Uri uri)
        {
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");

                using var resp = await Http.SendAsync(req).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    AppLog.Log($"cloud cover HTTP {(int)resp.StatusCode}: {uri}");
                    return null;
                }

                var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes.Length < 16)
                {
                    AppLog.Log($"cloud cover too small ({bytes.Length}B): {uri}");
                    return null;
                }
                return bytes;
            }
            catch (Exception ex)
            {
                AppLog.Log($"cloud cover failed: {uri} :: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        /// <summary>把字节解码成 BitmapImage。**必须在 UI 线程调用**。</summary>
        public static async Task<BitmapImage?> DecodeAsync(byte[] bytes, int decodeWidth = 0)
        {
            try
            {
                var ras = new InMemoryRandomAccessStream();
                await ras.WriteAsync(bytes.AsBuffer());
                ras.Seek(0);

                var bmp = new BitmapImage { DecodePixelType = DecodePixelType.Logical };
                if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
                await bmp.SetSourceAsync(ras);
                ras.Dispose();
                return bmp;
            }
            catch (Exception ex)
            {
                AppLog.Log($"cloud cover decode failed :: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }
    }
}
