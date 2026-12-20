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
using System.Text;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 内嵌封面解析（照搬 WinUI3 EmbeddedArt）：从本地音频文件字节解析内嵌图片（jpeg/png）。
    /// 覆盖 mp3(ID3v2.2/2.3/2.4 APIC/PIC) 与 flac(PICTURE)。mp4 在 UWP 由系统缩略图回退接管。
    /// </summary>
    public static class EmbeddedArt
    {
        public static byte[]? Extract(byte[] file)
        {
            if (file is null || file.Length < 4)
                return null;

            bool isId3 = file[0] == 'I' && file[1] == 'D' && file[2] == '3';
            bool isFlac = file[0] == 'f' && file[1] == 'L' && file[2] == 'a' && file[3] == 'C';
            bool isMp4 = file.Length >= 8 && file[4] == 'f' && file[5] == 't' && file[6] == 'y' && file[7] == 'p';
            if (!isId3 && !isFlac && !isMp4)
                return null;

            // mp4/m4a 封面读取：移植 WinUI3 Mp4TagWriter.ReadCover 只读部分（ParseAtoms/FindCovr/data box）
            if (isMp4)
                return ExtractMp4Cover(file, file.Length);
            if (isFlac)
                return ExtractFlacPicture(file, file.Length);

            return ExtractId3Apic(file, file.Length);
        }

        public static bool IsValidImage(byte[] b)
        {
            if (b is null || b.Length < 8)
                return false;
            bool jpeg = b[0] == 0xFF && b[1] == 0xD8;
            bool png = b[0] == 0x89 && b[1] == (byte)'P' && b[2] == (byte)'N' && b[3] == (byte)'G';
            bool bmp = b[0] == (byte)'B' && b[1] == (byte)'M';
            bool gif = b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'8';
            return jpeg || png || bmp || gif;
        }

        private static byte[]? ExtractId3Apic(byte[] b, int n)
        {
            if (n < 10)
                return null;
            byte major = b[3];
            byte flags = b[5];
            int tagLen = Synchsafe(b, 6, 4);
            int tagEnd = Math.Min(10 + tagLen, n);

            int off = 10;
            if ((flags & 0x40) != 0)
            {
                // 扩展头：v2.2 为压缩标志，不支持；v2.3 大小不含自身 4 字节；v2.4 synchsafe 含自身
                if (major == 2)
                    return null;
                if (major == 3)
                {
                    if (off + 4 > tagEnd) return null;
                    off += 4 + Be(b, off, 4);
                }
                else
                {
                    if (off + 4 > tagEnd) return null;
                    off += Math.Max(6, Synchsafe(b, off, 4));
                }
            }

            byte[]? firstImage = null;
            byte[]? frontImage = null;

            while (off + 6 <= tagEnd)
            {
                if (major == 2) // ID3v2.2
                {
                    var id2 = Encoding.ASCII.GetString(b, off, 3);
                    int size = (b[off + 3] << 16) | (b[off + 4] << 8) | b[off + 5];
                    if (size <= 0)
                        break;
                    if (id2 == "PIC")
                    {
                        var img = ParsePic2(b, off + 6, size, n, out var type2);
                        if (img is not null)
                        {
                            firstImage ??= img;
                            if (type2 == 3) frontImage ??= img;
                            if (frontImage is not null) return frontImage;
                        }
                    }
                    int frameEnd = off + 6 + size;
                    if (frameEnd > tagEnd)
                        break;
                    off = frameEnd;
                }
                else // ID3v2.3 / ID3v2.4
                {
                    if (off + 10 > tagEnd)
                        break;
                    var id = Encoding.ASCII.GetString(b, off, 4);
                    int size = major == 4 ? Synchsafe(b, off + 4, 4) : Be(b, off + 4, 4);
                    if (size <= 0)
                        break;

                    if (id == "APIC")
                    {
                        byte frameFlags = b[off + 9];
                        // v2.3 压缩/加密帧、v2.4 压缩/加密帧：跳过
                        bool unsupported = major == 3
                            ? (frameFlags & 0xC0) != 0
                            : (frameFlags & 0x0C) != 0;
                        if (!unsupported)
                        {
                            byte[] frameBytes = b;
                            int frameStart = off + 10;
                            int frameLen = size;
                            if (major == 4 && (frameFlags & 0x02) != 0)
                            {
                                // 帧级去同步化：重建帧数据后再解析
                                frameBytes = Deunsynchronize(b, frameStart, size, tagEnd);
                                frameStart = 0;
                                frameLen = frameBytes.Length;
                            }

                            var img = ParseApic(frameBytes, frameStart, frameLen, frameBytes.Length, out var type);
                            if (img is not null)
                            {
                                firstImage ??= img;
                                if (type == 3) frontImage ??= img;
                                if (frontImage is not null) return frontImage;
                            }
                        }
                    }

                    int frameEnd = off + 10 + size;
                    if (frameEnd > tagEnd)
                        break;
                    off = frameEnd;
                }
            }
            return frontImage ?? firstImage;
        }

        private static byte[]? ParsePic2(byte[] b, int start, int len, int n, out int picType)
        {
            picType = -1;
            int limit = Math.Min(start + len, n);
            if (len < 6 || limit < start + 1)
                return null;
            int p = start;
            int enc = b[p++];
            p += 3; // image format
            if (p >= limit)
                return null;
            picType = b[p];
            p++; // picture type
            int descEnd = IndexOfTerminator(b, p, limit, enc);
            if (descEnd < 0)
                return null;
            p = descEnd;
            if (p >= limit)
                return null;

            int imgEnd = FindImageEnd(b, p, limit);
            return imgEnd > p ? b[p..imgEnd] : null;
        }

        private static byte[]? ParseApic(byte[] b, int start, int len, int n, out int picType)
        {
            picType = -1;
            int end = start + len;
            int limit = Math.Min(end, n);
            if (len < 4 || limit <= start)
                return null;
            int p = start;
            int enc = b[p++];
            int mimeEnd = IndexOf(b, p, 0x00, limit);
            if (mimeEnd < 0)
                return null;
            p = mimeEnd + 1;
            if (p + 1 >= limit)
                return null;
            picType = b[p];
            p++; // picture type
            int descEnd = IndexOfTerminator(b, p, limit, enc);
            if (descEnd < 0)
                return null;
            p = descEnd;
            if (p >= limit)
                return null;

            int imgEnd = FindImageEnd(b, p, limit);
            if (imgEnd > p)
                return b[p..imgEnd];
            // 图像数据不完整（未读到结束标记）时宁可不返回，避免半张/花屏
            return null;
        }

        private static int FindImageEnd(byte[] b, int start, int limit)
        {
            if (start + 1 < limit && b[start] == 0xFF && b[start + 1] == 0xD8)
            {
                for (int i = start + 2; i + 1 < limit; i++)
                    if (b[i] == 0xFF && b[i + 1] == 0xD9)
                        return i + 2;
                return -1;
            }
            if (start + 3 < limit && b[start] == 0x89 && b[start + 1] == 0x50
                && b[start + 2] == 0x4E && b[start + 3] == 0x47)
            {
                for (int i = start + 4; i + 7 < limit; i++)
                    if (b[i] == 'I' && b[i + 1] == 'E' && b[i + 2] == 'N' && b[i + 3] == 'D')
                        return i + 8;
                return -1;
            }
            if (start + 5 < limit && b[start] == 'B' && b[start + 1] == 'M')
            {
                // BMP 头里的文件大小（小端），完整才接受
                int size = b[start + 2] | (b[start + 3] << 8) | (b[start + 4] << 16) | (b[start + 5] << 24);
                return size >= 14 && start + size <= limit ? start + size : -1;
            }
            if (start + 5 < limit && b[start] == 'G' && b[start + 1] == 'I'
                && b[start + 2] == 'F' && b[start + 3] == '8')
            {
                // GIF 以 0x3B 结尾
                for (int i = limit - 1; i > start; i--)
                    if (b[i] == 0x3B)
                        return i + 1;
                return -1;
            }
            return -1;
        }

        /// <summary>ID3v2.4 帧级去同步化：去掉 0xFF 后插入的 0x00。</summary>
        private static byte[] Deunsynchronize(byte[] b, int start, int len, int limit)
        {
            int end = Math.Min(start + len, limit);
            if (end <= start)
                return Array.Empty<byte>();

            var buf = new byte[end - start];
            int o = 0;
            for (int i = start; i < end; i++)
            {
                buf[o++] = b[i];
                if (b[i] == 0xFF && i + 1 < end && b[i + 1] == 0x00)
                    i++; // 跳过插入的 0x00
            }
            if (o < buf.Length) Array.Resize(ref buf, o);
            return buf;
        }

        private static byte[]? ExtractFlacPicture(byte[] b, int n)
        {
            byte[]? firstImage = null;
            byte[]? frontImage = null;
            int off = 4;
            while (off + 4 <= n)
            {
                int type = b[off] & 0x7F;
                int length = (b[off + 1] << 16) | (b[off + 2] << 8) | b[off + 3];
                int bodyStart = off + 4;
                int bodyEnd = bodyStart + length;
                if (bodyEnd > n)
                    break;
                if (type == 6)
                {
                    int picType = bodyStart + 4 <= bodyEnd ? Be(b, bodyStart, 4) : -1;
                    var data = ParseFlacPictureBody(b, bodyStart, length);
                    if (data is not null)
                    {
                        firstImage ??= data;
                        if (picType == 3) frontImage ??= data;
                        if (frontImage is not null) return frontImage;
                    }
                }
                if ((b[off] & 0x80) != 0)
                    break;
                off = bodyEnd;
            }
            return frontImage ?? firstImage;
        }

        private static byte[]? ParseFlacPictureBody(byte[] b, int start, int len)
        {
            int p = start;
            int end = start + len;
            if (p + 4 > end)
                return null;
            p += 4; // picture type
            int mimeLen = Be(b, p, 4); p += 4;
            if (p + mimeLen > end) return null;
            p += mimeLen;
            int descLen = Be(b, p, 4); p += 4;
            if (p + descLen > end) return null;
            p += descLen;
            p += 16;
            int dataLen = Be(b, p, 4); p += 4;
            if (p + dataLen > end) return null;
            return b[p..(p + dataLen)];
        }

        private static int IndexOf(byte[] b, int start, byte value, int limit)
        {
            for (int i = start; i < limit; i++)
                if (b[i] == value)
                    return i;
            return -1;
        }

        private static int IndexOfTerminator(byte[] b, int start, int limit, int enc)
        {
            int w = (enc == 1 || enc == 2) ? 2 : 1;
            for (int i = start; i + w <= limit; i += w)
            {
                bool zero = true;
                for (int k = 0; k < w; k++)
                    if (b[i + k] != 0) { zero = false; break; }
                if (zero)
                    return i + w;
            }
            return -1;
        }

        private static int Synchsafe(byte[] b, int off, int cnt)
        {
            int v = 0;
            for (int i = 0; i < cnt; i++)
                v = (v << 7) | (b[off + i] & 0x7F);
            return v;
        }

        private static int Be(byte[] b, int off, int cnt)
        {
            int v = 0;
            for (int i = 0; i < cnt; i++)
                v = (v << 8) | (b[off + i] & 0xFF);
            return v;
        }

        // ---------------- mp4 / m4a cover (移植 WinUI3 Mp4TagWriter.ReadCover 只读部分) ----------------

        private sealed class Mp4Atom
        {
            public string Type = "";
            public byte[]? Payload;
            public List<Mp4Atom>? Children;
        }

        private static byte[]? ExtractMp4Cover(byte[] b, int n)
        {
            var top = ParseAtoms(b, 0, n);
            if (top is null) return null;
            var covr = FindCovr(top);
            if (covr is null) return null;

            // 'covr'/'data' are not parsed as containers by the generic walker, so they arrive either
            // as a container (when built by the writer) or as a leaf whose payload holds the child boxes
            // (when reading an external file). Handle both by locating the 'data' box either way.
            var dataBoxes = covr.Children ?? ParseAtoms(covr.Payload ?? Array.Empty<byte>(), 0, covr.Payload?.Length ?? 0) ?? new List<Mp4Atom>();
            foreach (var data in dataBoxes)
            {
                if (data.Type != "data" || data.Payload is null || data.Payload.Length < 8)
                    continue;
                // Two real-world 'data' layouts: standard FullBox (ver/flags 4b, then type, locale,
                // image) and the plain layout Netease files use (type, locale, image, no ver/flags).
                int type = Be32(data.Payload, 4); // fullbox: type after the 4-byte version/flags
                if (type == 13 || type == 14)
                    return data.Payload.Length >= 12 ? Slice(data.Payload, 12, data.Payload.Length) : null;
                type = Be32(data.Payload, 0);     // plain: type at the very start
                if (type == 13 || type == 14)
                    return data.Payload.Length >= 8 ? Slice(data.Payload, 8, data.Payload.Length) : null;
            }
            return null;
        }

        private static Mp4Atom? FindCovr(List<Mp4Atom> top)
        {
            var moov = top.Find(a => a.Type == "moov" && a.Children is not null);
            if (moov is null) return null;
            var udta = moov.Children!.Find(a => a.Type == "udta" && a.Children is not null);
            if (udta is null) return null;
            var meta = udta.Children!.Find(a => a.Type == "meta" && a.Children is not null);
            if (meta is null) return null;
            var ilst = meta.Children!.Find(a => a.Type == "ilst" && a.Children is not null);
            if (ilst is null) return null;
            return ilst.Children!.Find(a => a.Type == "covr");
        }

        private static List<Mp4Atom>? ParseAtoms(byte[] b, int start, int end)
        {
            var list = new List<Mp4Atom>();
            int off = start;
            while (off + 8 <= end)
            {
                long size = Be32(b, off);
                var type = Mp4Ascii(b, off + 4, 4);
                int hdr = 8;
                if (size == 1)
                {
                    size = Be64(b, off + 8);
                    hdr = 16;
                }
                else if (size == 0)
                {
                    size = end - off;
                }
                if (size < hdr) break;
                long bodyStart = off + hdr;
                long bodyEnd = bodyStart + (size - hdr);
                if (bodyEnd > end) bodyEnd = end;

                bool isContainer = type == "moov" || type == "udta" || type == "meta" || type == "ilst" || type == "covr";
                if (isContainer)
                {
                    // 'meta' 是 FullBox：body 前 4 字节是 version/flags，子 box 从 +4 开始。
                    // 不跳过这 4 字节会把 hdlr 的长度字段当 box 长度，导致 ilst 永远找不到（m4a 读不到封面就死在这）。
                    int childStart = (int)bodyStart + (type == "meta" ? 4 : 0);
                    if (childStart > bodyEnd) childStart = (int)bodyEnd;
                    var inner = ParseAtoms(b, childStart, (int)bodyEnd);
                    if (inner is not null)
                        list.Add(new Mp4Atom { Type = type, Children = inner });
                    else
                        list.Add(new Mp4Atom { Type = type, Payload = Slice(b, (int)bodyStart, (int)bodyEnd) });
                }
                else
                {
                    list.Add(new Mp4Atom { Type = type, Payload = Slice(b, (int)bodyStart, (int)bodyEnd) });
                }
                off = (int)bodyEnd;
            }
            return list;
        }

        private static byte[] Slice(byte[] b, int start, int end)
        {
            if (start >= end) return Array.Empty<byte>();
            var r = new byte[end - start];
            Array.Copy(b, start, r, 0, r.Length);
            return r;
        }

        private static int Be32(byte[] b, int off)
            => (b[off] << 24) | (b[off + 1] << 16) | (b[off + 2] << 8) | b[off + 3];

        private static long Be64(byte[] b, int off)
            => ((long)Be32(b, off) << 32) | ((long)Be32(b, off + 4) & 0xFFFFFFFFL);

        private static string Mp4Ascii(byte[] b, int off, int len)
        {
            var sb = new StringBuilder(len);
            for (int i = 0; i < len; i++)
                sb.Append((char)b[off + i]);
            return sb.ToString();
        }

        // ---------------- 容器无关兜底 ----------------

        /// <summary>
        /// 不认容器，直接扫图片签名（JPEG/PNG/BMP），取最大的、尺寸可信的那张。
        /// 用于：标签布局怪异、ID3v2 追加在文件尾、WMA/APE 等没写解析器的格式、
        /// 整个标签做了去同步化的文件（会再拿"去掉 0xFF00 填充"的副本扫一遍）。
        /// </summary>
        public static byte[]? ScanForImage(byte[] b)
        {
            if (b is null || b.Length < 2048)
                return null;

            var direct = TryScan(b);
            if (direct is not null)
                return direct;

            // 去同步化（0xFF 后插入的 0x00）会把 JPEG/PNG 签名打断，去填充后再扫一次
            if (HasUnsynchronisation(b))
            {
                var clean = RemoveUnsynchronisation(b);
                return TryScan(clean);
            }
            return null;
        }

        private static byte[]? TryScan(byte[] b)
        {
            byte[]? best = null;
            int bestLen = 0;

            void Consider(int start, int end)
            {
                if (end <= start || end - start < 2048 || end > b.Length)
                    return;
                var slice = new byte[end - start];
                Array.Copy(b, start, slice, 0, slice.Length);
                if (!IsValidImage(slice))
                    return;
                TagMux.TryGetImageSize(slice, out var w, out var h);
                // 尺寸读不出来或离谱，基本是误命中（音频帧里的偶然字节组合）
                if (w < 8 || h < 8 || w > 12000 || h > 12000)
                    return;
                if (slice.Length > bestLen)
                {
                    bestLen = slice.Length;
                    best = slice;
                }
            }

            // JPEG：FF D8 FF ... FF D9
            for (var i = 0; i + 3 < b.Length; i++)
            {
                if (b[i] != 0xFF || b[i + 1] != 0xD8 || b[i + 2] != 0xFF)
                    continue;
                var end = FindJpegEnd(b, i);
                if (end > i)
                {
                    Consider(i, end);
                    i = end - 1;
                }
            }

            // PNG：89 50 4E 47 ... IEND + CRC
            for (var i = 0; i + 8 < b.Length; i++)
            {
                if (b[i] != 0x89 || b[i + 1] != 0x50 || b[i + 2] != 0x4E || b[i + 3] != 0x47)
                    continue;
                var end = FindPngEnd(b, i);
                if (end > i)
                {
                    Consider(i, end);
                    i = end - 1;
                }
            }

            // BMP："BM" + 文件长度
            if (b.Length > 64 && b[0] == (byte)'B' && b[1] == (byte)'M')
            {
                var len = Be32(b, 2);
                if (len > 0 && len <= b.Length)
                    Consider(0, len);
            }

            return best;
        }

        private static int FindJpegEnd(byte[] b, int start)
        {
            for (var i = start + 3; i + 1 < b.Length; i++)
                if (b[i] == 0xFF && b[i + 1] == 0xD9)
                    return i + 2;
            return -1;
        }

        private static int FindPngEnd(byte[] b, int start)
        {
            for (var i = start + 4; i + 7 < b.Length; i++)
            {
                if (b[i] == (byte)'I' && b[i + 1] == (byte)'E' && b[i + 2] == (byte)'N' && b[i + 3] == (byte)'D'
                    && b[i + 4] == 0xAE && b[i + 5] == 0x42 && b[i + 6] == 0x60 && b[i + 7] == 0x82)
                    return i + 8;
            }
            return -1;
        }

        private static bool HasUnsynchronisation(byte[] b)
        {
            var hits = 0;
            for (var i = 0; i + 1 < b.Length && hits < 8; i++)
                if (b[i] == 0xFF && b[i + 1] == 0x00)
                    hits++;
            return hits >= 8;
        }

        private static byte[] RemoveUnsynchronisation(byte[] b)
        {
            var outBuf = new byte[b.Length];
            var w = 0;
            for (var i = 0; i < b.Length; i++)
            {
                outBuf[w++] = b[i];
                if (b[i] == 0xFF && i + 1 < b.Length && b[i + 1] == 0x00)
                    i++; // 丢掉填充的 0x00
            }
            if (w == b.Length)
                return b;
            var result = new byte[w];
            Array.Copy(outBuf, result, w);
            return result;
        }
    }
}
