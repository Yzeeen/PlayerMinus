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
using System.Text;
using MediaPlayerPlus.Uwp.Models;

namespace MediaPlayerPlus.Uwp.Services.Lyrics
{
    /// <summary>
    /// 最小 ID3v2 读取器，从音频标签提取歌词：USLT（无同步的纯文本歌词）和
    /// SYLT（带时间戳的同步歌词）。纯逻辑，仅依赖 Stream，可直接复用于任意文件来源。
    /// </summary>
    internal static class Id3Parser
    {
        public static (string? plain, IReadOnlyList<LrcLine>? timed) ReadLyrics(Stream stream)
        {
            var head = new byte[10];
            if (!ReadExact(stream, head, 0, 10))
                return (null, null);
            if (head[0] != (byte)'I' || head[1] != (byte)'D' || head[2] != (byte)'3')
                return (null, null);

            bool isV4 = head[3] >= 4;
            int tagSize = SyncSafe(head, 6);
            if (tagSize <= 0 || tagSize > 8 * 1024 * 1024)
                return (null, null);

            var tag = new byte[tagSize];
            if (!ReadExact(stream, tag, 0, tagSize))
                return (null, null);

            string? plain = null;
            var timed = new List<LrcLine>();
            int pos = 0;

            while (pos + 10 <= tagSize)
            {
                var id = Encoding.ASCII.GetString(tag, pos, 4);
                if (id[0] == '\0')
                    break;

                long frameSize = isV4 ? SyncSafe(tag, pos + 4) : BigEndian(tag, pos + 4);
                if (frameSize < 0)
                    break;

                int body = pos + 10;
                int end = body + (int)frameSize;
                if (end > tagSize)
                    break;

                if (id == "USLT" && frameSize >= 5)
                    plain = ReadUslt(tag, body, (int)frameSize);
                else if (id == "SYLT" && frameSize >= 6)
                    ReadSylt(tag, body, (int)frameSize, timed);

                pos = end;
            }

            return (plain, timed.Count > 0 ? timed : null);
        }

        private static string ReadUslt(byte[] tag, int start, int len)
        {
            int enc = tag[start];
            int end = start + len;
            int i = start + 4; // encoding(1) + language(3)
            int descEnd = FindTerminator(tag, i, end, enc);
            i = descEnd < 0 ? end : descEnd + (IsUtf16(enc) ? 2 : 1);
            if (i >= end) return "";
            var text = new byte[end - i];
            Array.Copy(tag, i, text, 0, text.Length);
            return Decode(enc, text)?.Trim() ?? "";
        }

        private static void ReadSylt(byte[] tag, int start, int len, List<LrcLine> outLines)
        {
            int enc = tag[start];
            int tsFormat = tag[start + 4]; // 1 = MPEG frames, 2 = milliseconds
            int end = start + len;

            // SYLT layout: encoding(1) + language(3) + timestamp format(1) + content type(1)
            // + descriptor (null-terminated) + repeated [text (null-terminated), time(4)].
            int i = start + 6;
            int descEnd = FindTerminator(tag, i, end, enc);
            i = descEnd < 0 ? end : descEnd + (IsUtf16(enc) ? 2 : 1);

            while (i + 4 <= end)
            {
                int textEnd = FindTerminator(tag, i, end, enc);
                if (textEnd < 0)
                    break;

                var tLen = textEnd - i;
                var textBytes = new byte[Math.Max(0, tLen)];
                Array.Copy(tag, i, textBytes, 0, tLen);
                var text = Decode(enc, textBytes)?.Trim();

                i = textEnd + (IsUtf16(enc) ? 2 : 1);
                if (i + 4 > end)
                    break;

                long time = BigEndian(tag, i);
                i += 4;
                if (tsFormat != 2)
                    time = (long)(time / 38.0 * 1000.0); // approximate MPEG frames → ms

                if (!string.IsNullOrEmpty(text))
                    outLines.Add(new LrcLine(TimeSpan.FromMilliseconds(Math.Max(0, time)), text!));
            }
        }

        private static string? Decode(int enc, byte[] bytes)
            => enc switch
            {
                0 => Encoding.Latin1.GetString(bytes),
                3 => Encoding.UTF8.GetString(bytes),
                1 => Encoding.Unicode.GetString(bytes),
                2 => Encoding.BigEndianUnicode.GetString(bytes),
                _ => Encoding.UTF8.GetString(bytes),
            };

        private static bool IsUtf16(int enc) => enc == 1 || enc == 2;

        private static int FindTerminator(byte[] tag, int start, int end, int enc)
        {
            if (IsUtf16(enc))
            {
                for (int i = start; i + 1 < end; i += 2)
                    if (tag[i] == 0 && tag[i + 1] == 0)
                        return i;
                return -1;
            }
            for (int i = start; i < end; i++)
                if (tag[i] == 0)
                    return i;
            return -1;
        }

        private static bool ReadExact(Stream s, byte[] buf, int offset, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = s.Read(buf, offset + read, count - read);
                if (n <= 0) return false;
                read += n;
            }
            return true;
        }

        private static int SyncSafe(byte[] b, int offset)
        {
            if (offset + 4 > b.Length) return -1;
            return ((b[offset] & 0x7f) << 21) | ((b[offset + 1] & 0x7f) << 14)
                 | ((b[offset + 2] & 0x7f) << 7) | (b[offset + 3] & 0x7f);
        }

        private static long BigEndian(byte[] b, int offset)
        {
            if (offset + 4 > b.Length) return -1;
            return ((long)b[offset] << 24) | ((long)b[offset + 1] << 16)
                 | ((long)b[offset + 2] << 8) | b[offset + 3];
        }
    }
}
