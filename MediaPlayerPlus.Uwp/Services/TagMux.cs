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

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 纯 BCL 的音轨标签/封面写入器，不依赖 WinRT，方便单独回归测试。
    /// - MP3：ID3v2.3，**合并进既有 ID3v2.2/2.3/2.4 标签**（网易云/酷狗的 MP3 大多自带标签，
    ///   直接前置会出现双标签，直接跳过则永远没有封面）；
    /// - FLAC：PICTURE(6) 元数据块，可插、可换。
    /// </summary>
    public static class TagMux
    {
        /// <summary>MP3：写入标题/歌手/专辑/风格 + 封面（替换同名帧后整段重写标签）。</summary>
        public static byte[] Mp3(byte[] audio, string title, string artist, string album, string genre, byte[]? cover)
            => RewriteId3(
                audio,
                id => id is "TIT2" or "TPE1" or "TALB" or "TCON" or "APIC",
                BuildFrames(title, artist, album, genre, cover));

        /// <summary>MP3：只换封面，其它帧（标题/歌手/专辑/编号等）原样保留。</summary>
        public static byte[] Mp3Cover(byte[] audio, byte[]? cover)
            => RewriteId3(audio, id => id is "APIC", BuildApic(cover));

        /// <summary>
        /// "添加封面"入口：按文件头判断容器，MP3/FLAC 直接写回新字节；其它格式返回 null（调用方提示不支持）。
        /// </summary>
        public static byte[]? AddCover(byte[] audio, byte[]? cover)
        {
            if (cover is not { Length: > 0 } || audio.Length < 8)
                return null;

            var isMp3 = (audio[0] == 'I' && audio[1] == 'D' && audio[2] == '3')
                        || (audio[0] == 0xFF && (audio[1] & 0xE0) == 0xE0); // 无标签的裸帧同步
            if (isMp3)
                return Mp3Cover(audio, cover);

            if (audio[0] == 'f' && audio[1] == 'L' && audio[2] == 'a' && audio[3] == 'C')
                return FlacReplacePicture(audio, cover);

            return null;
        }

        /// <summary>FLAC：在 STREAMINFO 之后插入 PICTURE(6) 块；已有正面封面则原样返回。</summary>
        public static byte[] FlacPicture(byte[] flac, byte[]? cover)
        {
            if (cover is not { Length: > 0 } || flac.Length < 8)
                return flac;
            if (!IsFlac(flac))
                return flac;

            var p = 4;
            while (p + 4 <= flac.Length)
            {
                var isLast = (flac[p] & 0x80) != 0;
                var type = flac[p] & 0x7F;
                var len = (flac[p + 1] << 16) | (flac[p + 2] << 8) | flac[p + 3];
                if (len < 0 || p + 4 + len > flac.Length)
                    return flac;
                if (type == 6 && len >= 4 && BigEndian(flac, p + 4, 4) == 3)
                    return flac; // 已有正面封面
                if (isLast)
                    break;
                p += 4 + len;
            }

            var first = flac[4];
            if ((first & 0x7F) != 0)
                return flac; // 首个元数据块必须是 STREAMINFO
            var streamInfoLen = (flac[5] << 16) | (flac[6] << 8) | flac[7];
            var insertAt = 8 + streamInfoLen;
            if (insertAt > flac.Length)
                return flac;

            var picture = BuildPicturePayload(cover);
            if (picture.Length > 0xFFFFFF)
                return flac; // FLAC 块长上限 16MB
            var block = new byte[4 + picture.Length];
            block[0] = (byte)((first & 0x80) != 0 ? 0x86 : 0x06); // 原 STREAMINFO 是末块则新块接力
            block[1] = (byte)((picture.Length >> 16) & 0xFF);
            block[2] = (byte)((picture.Length >> 8) & 0xFF);
            block[3] = (byte)(picture.Length & 0xFF);
            Array.Copy(picture, 0, block, 4, picture.Length);

            var output = new byte[flac.Length + block.Length];
            Array.Copy(flac, 0, output, 0, 4);
            output[4] = (byte)(first & 0x7F); // 清掉 STREAMINFO 的末块标记
            Array.Copy(flac, 5, output, 5, insertAt - 5);
            Array.Copy(block, 0, output, insertAt, block.Length);
            Array.Copy(flac, insertAt, output, insertAt + block.Length, flac.Length - insertAt);
            return output;
        }

        /// <summary>FLAC：替换封面——丢掉所有 PICTURE(6) 块，重新插一张（块顺序与末块标记重排）。</summary>
        public static byte[] FlacReplacePicture(byte[] flac, byte[]? cover)
        {
            if (cover is not { Length: > 0 } || flac.Length < 8 || !IsFlac(flac))
                return flac;
            var picture = BuildPicturePayload(cover);
            if (picture.Length > 0xFFFFFF)
                return flac;

            // 拆元数据块（STREAMINFO 之后的部分），丢掉 PICTURE
            var blocks = new List<(byte Type, byte[] Data)>();
            byte[]? streamInfo = null;
            var p = 4;
            var guard = 0;
            while (p + 4 <= flac.Length && guard++ < 4096)
            {
                var isLast = (flac[p] & 0x80) != 0;
                var type = flac[p] & 0x7F;
                var len = (flac[p + 1] << 16) | (flac[p + 2] << 8) | flac[p + 3];
                if (len < 0 || p + 4 + len > flac.Length)
                    return flac;
                var data = new byte[len];
                Array.Copy(flac, p + 4, data, 0, len);
                if (type == 0 && streamInfo is null)
                    streamInfo = data;
                else if (type != 6)
                    blocks.Add(((byte)type, data));
                p += 4 + len;
                if (isLast)
                    break;
            }
            if (streamInfo is null)
                return flac;

            var audioStart = p; // 音频帧起点
            var outBuf = new MemoryStream(flac.Length + picture.Length + 64);
            outBuf.Write(new byte[] { (byte)'f', (byte)'L', (byte)'a', (byte)'C' }, 0, 4);
            WriteBlockHeader(outBuf, 0, streamInfo.Length, isLast: false);
            outBuf.Write(streamInfo, 0, streamInfo.Length);
            WriteBlockHeader(outBuf, 6, picture.Length, isLast: blocks.Count == 0);
            outBuf.Write(picture, 0, picture.Length);
            for (var i = 0; i < blocks.Count; i++)
            {
                WriteBlockHeader(outBuf, blocks[i].Type, blocks[i].Data.Length, isLast: i == blocks.Count - 1);
                outBuf.Write(blocks[i].Data, 0, blocks[i].Data.Length);
            }
            if (audioStart < flac.Length)
                outBuf.Write(flac, audioStart, flac.Length - audioStart);
            return outBuf.ToArray();
        }

        private static bool IsFlac(byte[] b)
            => b.Length > 4 && b[0] == 'f' && b[1] == 'L' && b[2] == 'a' && b[3] == 'C';

        private static void WriteBlockHeader(Stream s, int type, int length, bool isLast)
        {
            s.WriteByte((byte)((isLast ? 0x80 : 0) | (type & 0x7F)));
            s.WriteByte((byte)((length >> 16) & 0xFF));
            s.WriteByte((byte)((length >> 8) & 0xFF));
            s.WriteByte((byte)(length & 0xFF));
        }

        /// <summary>FLAC PICTURE 块内容：类型 / MIME / 说明 / 宽高深色数 / 数据。</summary>
        private static byte[] BuildPicturePayload(byte[] cover)
        {
            var mime = SniffMime(cover);
            TryGetImageSize(cover, out var width, out var height);
            var img = new MemoryStream();
            WriteBe32(img, 3); // 图片类型：正面封面
            WriteBe32(img, mime.Length);
            var mimeBytes = Encoding.Latin1.GetBytes(mime);
            img.Write(mimeBytes, 0, mimeBytes.Length);
            WriteBe32(img, 0); // 空描述
            WriteBe32(img, width); WriteBe32(img, height);
            WriteBe32(img, 24); WriteBe32(img, 0);
            WriteBe32(img, cover.Length);
            img.Write(cover, 0, cover.Length);
            return img.ToArray();
        }

        // ---------------- ID3 ----------------

        /// <summary>
        /// 重写 MP3 的 ID3v2.3 标签：dropFrameId 命中的帧丢弃，其余帧（含 v2.4 的）重编码成 v2.3 后保留，
        /// 再接 newFrames 与 512 字节填充。没有既有标签时直接前置。
        /// </summary>
        private static byte[] RewriteId3(byte[] audio, Func<string, bool> dropFrameId, byte[] newFrames)
        {
            int tagLen = 0;           // 既有标签总长（含头/填充/footer），0 表示无
            bool replaceOnly = false; // v2.2：只替换既有标签体，不搬运任何帧
            bool hasExtHeader = false;
            int ver = 0;

            if (audio.Length >= 10 && audio[0] == 'I' && audio[1] == 'D' && audio[2] == '3')
            {
                ver = audio[3];
                var flags = audio[5];
                if (ver is 2 or 3 or 4 && (flags & 0x80) == 0) // 去同步化标签不迁就，整体重写
                {
                    var bodyLen = ReadSyncSafe(audio, 6);
                    tagLen = 10 + bodyLen + (((flags & 0x10) != 0) ? 10 : 0);
                    if (tagLen > audio.Length || bodyLen < 0)
                        tagLen = 0;
                    else if (ver >= 3)
                        hasExtHeader = (flags & 0x40) != 0;
                    else
                        replaceOnly = true;
                }
            }

            var body = new List<byte>();
            if (tagLen > 0 && !replaceOnly)
            {
                var bodyEnd = 10 + ReadSyncSafe(audio, 6);
                var p = 10;
                if (hasExtHeader)
                {
                    if (ver == 3)
                        p += 4 + BigEndian(audio, p, 4);   // v2.3：扩展头大小不含自身
                    else if (p + 4 <= bodyEnd)
                        p += ReadSyncSafe(audio, p);       // v2.4：大小含自身
                }

                while (p + 10 <= bodyEnd)
                {
                    if (audio[p] == 0)
                        break;
                    var id = Encoding.Latin1.GetString(audio, p, 4);
                    if (!IsFrameId(id))
                        break;
                    var size = ver is >= 4
                        ? ReadSyncSafe(audio, p + 4)
                        : (audio[p + 4] << 24) | (audio[p + 5] << 16) | (audio[p + 6] << 8) | audio[p + 7];
                    if (size < 0 || p + 10 + size > bodyEnd)
                        break;
                    var frameFlags = (audio[p + 8] << 8) | audio[p + 9];
                    var payload = new byte[size];
                    Array.Copy(audio, p + 10, payload, 0, size);
                    p += 10 + size;

                    if (frameFlags != 0)
                        continue; // 压缩/加密/分组帧语义无法保证，不搬
                    if (dropFrameId(id))
                        continue;
                    body.AddRange(EncodeFrame(id, payload));
                }
            }

            body.AddRange(newFrames);
            var tag = WrapTag(body.ToArray());
            if (tagLen <= 0)
                return tag.Concat(audio).ToArray();

            var rest = new byte[audio.Length - tagLen];
            Array.Copy(audio, tagLen, rest, 0, rest.Length);
            return tag.Concat(rest).ToArray();
        }

        private static byte[] BuildFrames(string title, string artist, string album, string genre, byte[]? cover)
        {
            var frames = new List<byte>();

            void AddText(string id, string? text)
            {
                if (string.IsNullOrWhiteSpace(text))
                    return;
                var payload = new byte[] { 3 }              // 编码：UTF-8
                    .Concat(Encoding.UTF8.GetBytes(text))   // 文本
                    .Append((byte)0)                        // 结束符
                    .ToArray();
                frames.AddRange(EncodeFrame(id, payload));
            }

            AddText("TIT2", title);
            AddText("TPE1", artist);
            AddText("TALB", album);
            AddText("TCON", genre);
            frames.AddRange(BuildApic(cover));
            return frames.ToArray();
        }

        private static byte[] BuildApic(byte[]? cover)
        {
            if (cover is not { Length: > 0 })
                return Array.Empty<byte>();
            var pic = new List<byte> { 3 };                            // 编码：UTF-8
            pic.AddRange(Encoding.Latin1.GetBytes(SniffMime(cover))); pic.Add(0);
            pic.Add(3);                                                // 图片类型：正面封面
            pic.Add(0);                                                // 空描述
            pic.AddRange(cover);
            return EncodeFrame("APIC", pic.ToArray());
        }

        private static byte[] WrapTag(byte[] body)
        {
            var size = SyncSafe(body.Length);
            var hdr = new byte[]
            {
                (byte)'I', (byte)'D', (byte)'3', 0x03, 0x00, 0x00,
                size[0], size[1], size[2], size[3]
            };
            return hdr.Concat(body).Concat(new byte[512]).ToArray();
        }

        private static byte[] EncodeFrame(string id, byte[] payload)
        {
            var size = BitConverter.GetBytes(payload.Length);
            if (BitConverter.IsLittleEndian)
                Array.Reverse(size);
            return Encoding.Latin1.GetBytes(id).Concat(size).Concat(new byte[] { 0, 0 }).Concat(payload).ToArray();
        }

        private static byte[] SyncSafe(int n) => new byte[]
        {
            (byte)((n >> 21) & 0x7F), (byte)((n >> 14) & 0x7F), (byte)((n >> 7) & 0x7F), (byte)(n & 0x7F)
        };

        private static int ReadSyncSafe(byte[] b, int offset) =>
            ((b[offset] & 0x7F) << 21) | ((b[offset + 1] & 0x7F) << 14)
            | ((b[offset + 2] & 0x7F) << 7) | (b[offset + 3] & 0x7F);

        private static int BigEndian(byte[] b, int offset, int width)
        {
            var v = 0;
            for (var i = 0; i < width; i++)
                v = (v << 8) | b[offset + i];
            return v;
        }

        private static bool IsFrameId(string id)
        {
            if (id.Length != 4)
                return false;
            foreach (var c in id)
            {
                if (!((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')))
                    return false;
            }
            return true;
        }

        /// <summary>猜图片像素尺寸（PNG 读 IHDR；JPEG 扫 SOF），失败给 0。</summary>
        public static void TryGetImageSize(byte[] b, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (b.Length > 24 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
            {
                width = BigEndian(b, 16, 4);
                height = BigEndian(b, 20, 4);
                return;
            }
            if (b.Length > 4 && b[0] == 0xFF && b[1] == 0xD8)
            {
                var p = 2;
                while (p + 4 <= b.Length)
                {
                    if (b[p] != 0xFF)
                    {
                        p++;
                        continue;
                    }
                    var marker = b[p + 1];
                    if (marker == 0xFF)
                    {
                        p++;
                        continue;
                    }
                    if (marker <= 0x01 || (marker >= 0xD0 && marker <= 0xD9))
                    {
                        p += 2;
                        continue;
                    }
                    var segLen = BigEndian(b, p + 2, 2);
                    if (segLen < 2)
                        return;
                    if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
                    {
                        if (p + 9 <= b.Length)
                        {
                            height = BigEndian(b, p + 5, 2);
                            width = BigEndian(b, p + 7, 2);
                        }
                        return;
                    }
                    p += 2 + segLen;
                }
            }
        }

        /// <summary>按文件头猜图片 MIME。</summary>
        public static string SniffMime(byte[] b)
        {
            if (b.Length > 3 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
                return "image/png";
            if (b.Length > 11 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8')
                return "image/gif";
            if (b.Length > 11 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'
                && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P')
                return "image/webp";
            return "image/jpeg";
        }

        private static void WriteBe32(Stream s, int v)
        {
            s.WriteByte((byte)((v >> 24) & 0xFF));
            s.WriteByte((byte)((v >> 16) & 0xFF));
            s.WriteByte((byte)((v >> 8) & 0xFF));
            s.WriteByte((byte)(v & 0xFF));
        }
    }
}

