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
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using Windows.UI.Xaml.Media.Imaging;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 统一的封面读取入口（音乐页 / 歌词页 / 播放条 / 系统媒体面板共用）。
    /// 分层策略，前一层失败才走下一层：
    /// 1. 头部 1 MB 解析内嵌封面（MP3 ID3v2 APIC、FLAC PICTURE、MP4 covr）——绝大多数文件在这里就命中；
    /// 2. 尾部 8 MB 扫图片签名（ID3v2 追加在文件尾、MP4 moov 在尾、超大文件）；
    /// 3. 整文件（≤96 MB）先按容器解析、再全文扫图片签名——容器不认识/标签布局怪异也能捞出图；
    /// 4. 系统缩略图（Windows 自己解码，兜住 WMA/APE 等没写解析器的格式）。
    /// 同一路径解析失败会记进 Misses，避免每个列表项反复重扫大文件。
    /// </summary>
    public static class CoverService
    {
        private const long HeadLimit = 1L * 1024 * 1024;
        private const long TailLimit = 8L * 1024 * 1024;
        private const long FullLimit = 96L * 1024 * 1024;

        private static readonly ConcurrentDictionary<string, byte> Misses = new();

        /// <summary>取封面字节（内部已做有效性校验）。</summary>
        public static async Task<byte[]?> ReadCoverBytesAsync(StorageFile? file)
        {
            if (file is null)
                return null;
            var key = file.Path ?? "";
            if (key.Length > 0 && Misses.ContainsKey(key))
                return null;

            var art = await TryReadAsync(file);
            if (art is not null)
                return art;
            if (key.Length > 0)
                Misses.TryAdd(key, 0);
            return null;
        }

        /// <summary>
        /// 取封面并解码成 BitmapImage；decodeWidth &gt; 0 时按该宽度下采样解码。
        /// preferEmbedded = true 时先读内嵌封面（歌词页/播放条/刚改过封面的场合），
        /// false 时先问系统缩略图（列表批量预取，省 I/O）。
        /// </summary>
        public static async Task<BitmapImage?> LoadBitmapAsync(StorageFile? file, int decodeWidth = 0, bool preferEmbedded = true)
        {
            if (file is null)
                return null;

            // 快速路径：列表批量预取时先问系统要缩略图，但只认"真封面"（ThumbnailType.Image）。
            // 系统给 Icon（通用文件图标）不算命中，否则内嵌封面永远轮不到（有封面却显示不出来的元凶）。
            Windows.Storage.FileProperties.StorageItemThumbnail? iconFallback = null;
            if (!preferEmbedded)
            {
                var thumb = await GetThumbInternalAsync(file);
                if (thumb is not null)
                {
                    if (thumb.Type != Windows.Storage.FileProperties.ThumbnailType.Icon)
                    {
                        var img = await DecodeThumbnailAsync(thumb, decodeWidth);
                        if (img is not null)
                            return img;
                    }
                    else
                    {
                        iconFallback = thumb; // 先留着：内嵌也读不到时，仍然显示这张图标，别留空白
                    }
                }
            }

            var bytes = await ReadCoverBytesAsync(file);
            if (bytes is not null)
            {
                var img = await DecodeAsync(bytes, decodeWidth, file.Path);
                if (img is not null)
                    return img;
            }

            // 回退到系统缩略图：preferEmbedded 时这里通常是真封面；
            // 列表路径下这里基本只剩"通用图标"，作为兜底显示（不覆盖已有图标 → 不留白）
            if (iconFallback is not null)
            {
                var img = await DecodeThumbnailAsync(iconFallback, decodeWidth);
                if (img is not null)
                    return img;
            }
            else
            {
                var thumb2 = await GetThumbInternalAsync(file);
                if (thumb2 is not null)
                {
                    var img = await DecodeThumbnailAsync(thumb2, decodeWidth);
                    if (img is not null)
                        return img;
                }
            }
            return null;
        }

        /// <summary>封面被写盘 / 文件被改名后调用，清掉相应缓存。</summary>
        public static void Forget(StorageFile? file)
        {
            var key = file?.Path ?? "";
            if (key.Length > 0)
                Misses.TryRemove(key, out _);
        }

        public static void ForgetAll() => Misses.Clear();

        /// <summary>
        /// 拿系统缩略图（不判断是不是真封面，由调用方按 <see cref="ThumbnailType"/> 决定用途）。
        /// 坑：有些文件（m4a 的 covr、ffmpeg 写的 ID3v2.4、FLAC PICTURE）系统属性处理器抽不出封面，
        /// 但仍会返回一张 ThumbnailType.Icon 的通用文件图标（180×180 BMP，约 129 KB）。
        /// 这张图不能当真封面（否则内嵌封面永远轮不到），但也不能直接扔掉（否则原本有图标的位置会变空白）。
        /// </summary>
        private static async Task<StorageItemThumbnail?> GetThumbInternalAsync(StorageFile file)
        {
            try
            {
                var thumb = await file.GetThumbnailAsync(
                    ThumbnailMode.MusicView, 180, ThumbnailOptions.ResizeThumbnail);
                if (thumb is null)
                    return null;
                if (thumb.Size == 0)
                {
                    thumb.Dispose();
                    return null;
                }
                return thumb;
            }
            catch { return null; }
        }

        private static async Task<BitmapImage?> DecodeThumbnailAsync(StorageItemThumbnail thumb, int decodeWidth)
        {
            try
            {
                var img = new BitmapImage();
                if (decodeWidth > 0)
                    img.DecodePixelWidth = decodeWidth;
                await img.SetSourceAsync(thumb);
                return img.PixelWidth > 0 && img.PixelHeight > 0 ? img : null;
            }
            catch { return null; }
            finally { thumb.Dispose(); }
        }

        private static async Task<byte[]?> TryReadAsync(StorageFile file)
        {
            long size;
            try { size = (long)(await file.GetBasicPropertiesAsync()).Size; }
            catch { size = 0; }

            var why = new System.Text.StringBuilder();

            // 0) 头部 1 MB 先读一次（后面几层都要它）。
            // 注意：文件正在被播放器占用时 GetBasicPropertiesAsync 会直接抛（size=0），
            // 这时仍然按 1 MB 硬读一次——半读也能解析头部标签，不能因为拿不到大小就放弃。
            byte[] head = Array.Empty<byte>();
            try
            {
                head = await ReadRangeAsync(file, 0, size > 0 ? Math.Min(HeadLimit, size) : HeadLimit);
                var art = Accept(EmbeddedArt.Extract(head));
                if (art is not null) return art;
                why.Append("head=null ");
            }
            catch (Exception ex) { why.Append($"head<{ex.GetType().Name}> "); }

            if (size <= 0)
            {
                // 大小未知：头部这一截已经尽力了，尾部/整文件没法定位，直接记一笔
                NoteMiss(file.Path, why + "size=0（拿不到文件大小；通常是被占用或无权限，已按 1 MB 硬读一次）");
                return null;
            }

            // 1) ID3 巨型标签：标签长度超过 1 MB（带整轨歌词 + 大图）时，按标签长度直读那一段
            try
            {
                var art = await TryId3TagRangeAsync(file, size, head);
                if (art is not null) return art;
                why.Append("id3range=null ");
            }
            catch (Exception ex) { why.Append($"id3range<{ex.GetType().Name}> "); }

            // 2) 尾部扫图片签名（标签追加在尾部 / moov 在尾部）
            if (size > HeadLimit)
            {
                try
                {
                    var start = Math.Max(0, size - TailLimit);
                    var tail = await ReadRangeAsync(file, start, size - start);
                    var art = Accept(EmbeddedArt.ScanForImage(tail));
                    if (art is not null) return art;
                    why.Append("tail=null ");
                }
                catch (Exception ex) { why.Append($"tail<{ex.GetType().Name}> "); }
            }

            // 3) 整文件：先按容器解析，再退回签名扫描
            if (size <= FullLimit)
            {
                try
                {
                    var all = await ReadRangeAsync(file, 0, size);
                    var art = Accept(EmbeddedArt.Extract(all));
                    if (art is not null) return art;
                    art = Accept(EmbeddedArt.ScanForImage(all));
                    if (art is not null) return art;
                    why.Append("full=null ");
                }
                catch (Exception ex) { why.Append($"full<{ex.GetType().Name}> "); }
            }
            else
            {
                why.Append($"full=skip({size}B>96MB) ");
            }

            NoteMiss(file.Path, why.ToString());
            return null;
        }

        /// <summary>
        /// ID3v2 标签长度超过头部窗口时，按标签自报的长度把整段标签读出来再解析。
        /// </summary>
        private static async Task<byte[]?> TryId3TagRangeAsync(StorageFile file, long size, byte[] head)
        {
            if (head.Length < 10 || head[0] != 'I' || head[1] != 'D' || head[2] != '3')
                return null;
            long tagLen = ((long)(head[6] & 0x7F) << 21)
                        | ((long)(head[7] & 0x7F) << 14)
                        | ((long)(head[8] & 0x7F) << 7)
                        | (long)(head[9] & 0x7F);
            long total = 10 + tagLen + 10; // 头 + 正文 + 可能的 footer
            if (tagLen <= HeadLimit - 10 || total > size || total > 64L * 1024 * 1024)
                return null;

            var span = await ReadRangeAsync(file, 0, Math.Min(total, size));
            return Accept(EmbeddedArt.Extract(span));
        }

        /// <summary>封面彻底读不出来时留一行记录（LocalFolder\cover-misses.log），方便回报问题时定位。</summary>
        private static void NoteMiss(string? path, string detail)
        {
            try
            {
                var dir = Windows.Storage.ApplicationData.Current.LocalFolder.Path;
                var log = System.IO.Path.Combine(dir, "cover-misses.log");
                var fi = new System.IO.FileInfo(log);
                if (fi.Exists && fi.Length > 256 * 1024) fi.Delete();
                System.IO.File.AppendAllText(log,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{path}\t{detail}{Environment.NewLine}");
            }
            catch { }
        }

        private static byte[]? Accept(byte[]? art)
            => art is { Length: > 0 } && EmbeddedArt.IsValidImage(art) ? art : null;

        private static async Task<byte[]> ReadRangeAsync(StorageFile file, long offset, long length)
        {
            if (length <= 0) return Array.Empty<byte>();
            using var s = await file.OpenStreamForReadAsync();
            s.Seek(offset, System.IO.SeekOrigin.Begin);
            var buf = new byte[(int)Math.Min(length, int.MaxValue)];
            int read = 0;
            while (read < buf.Length)
            {
                int n = await s.ReadAsync(buf, read, buf.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < buf.Length)
                Array.Resize(ref buf, read);
            return buf;
        }

        /// <summary>
        /// 把封面字节解码成 BitmapImage。
        /// 关键坑：DataWriter 用完必须 DetachStream()，否则 Dispose 会连带关闭底层流，
        /// SetSourceAsync 拿到的是已关闭的流 → 抛异常 → 被吞成 null（表现就是"有封面却显示不出来"）。
        /// 内存流失败再落临时文件用文件流解码（走系统解码器路径，最稳）。
        /// </summary>
        private static async Task<BitmapImage?> DecodeAsync(byte[] data, int decodeWidth, string? pathForLog = null)
        {
            string memWhy = "";
            try
            {
                var ras = new InMemoryRandomAccessStream();
                var dw = new DataWriter(ras.GetOutputStreamAt(0));
                try
                {
                    dw.WriteBytes(data);
                    await dw.StoreAsync();
                    await dw.FlushAsync();
                    dw.DetachStream(); // 交出流所有权，别让 Dispose 关掉它
                }
                finally { dw.Dispose(); }

                ras.Seek(0);
                var img = new BitmapImage();
                if (decodeWidth > 0)
                    img.DecodePixelWidth = decodeWidth;
                await img.SetSourceAsync(ras);
                if (img.PixelWidth > 0 && img.PixelHeight > 0)
                    return img;
                memWhy = $"decode empty ({img.PixelWidth}x{img.PixelHeight})";
            }
            catch (Exception ex)
            {
                memWhy = $"{ex.GetType().Name}: {ex.Message}";
            }

            // 兜底：写到临时文件再用文件流解码
            string fileWhy = "";
            try
            {
                var folder = await Windows.Storage.ApplicationData.Current.TemporaryFolder.CreateFolderAsync(
                    "cover-cache", Windows.Storage.CreationCollisionOption.OpenIfExists);
                var name = $"c{Fnv(data):X16}.img";
                var f = await folder.CreateFileAsync(name, Windows.Storage.CreationCollisionOption.ReplaceExisting);
                await Windows.Storage.FileIO.WriteBytesAsync(f, data);
                using var s = await f.OpenReadAsync();
                var img2 = new BitmapImage();
                if (decodeWidth > 0)
                    img2.DecodePixelWidth = decodeWidth;
                await img2.SetSourceAsync(s);
                if (img2.PixelWidth > 0 && img2.PixelHeight > 0)
                    return img2;
                fileWhy = $"decode empty ({img2.PixelWidth}x{img2.PixelHeight})";
            }
            catch (Exception ex)
            {
                fileWhy = $"{ex.GetType().Name}: {ex.Message}";
            }

            NoteMiss(pathForLog, $"decode mem<{memWhy}> file<{fileWhy}>");
            return null;
        }

        private static ulong Fnv(byte[] data)
        {
            ulong h = 14695981039346656037UL;
            int step = Math.Max(1, data.Length / 4096);
            for (int i = 0; i < data.Length; i += step)
                h = (h ^ data[i]) * 1099511628211UL;
            h ^= (ulong)data.Length;
            return h;
        }
    }
}
