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
using Windows.Storage;

namespace MediaPlayerPlus.Uwp.Models
{
    /// <summary>
    /// 统一播放请求：本地文件 或 在线 URL。
    /// 这是"本地 + 在线"播放的地基——将来的云音乐服务只负责把搜索结果解析成可播放 URL，
    /// 播放核心只认 PlaybackRequest，从而本地与在线共用同一条播放链路。
    /// </summary>
    public sealed class PlaybackRequest
    {
        public string Title { get; set; } = "";
        public string? Artist { get; set; }
        public string? CoverUri { get; set; }

        /// <summary>云歌曲来源（kugou / netease），用于在线歌词拉取。</summary>
        public string? CloudProviderId { get; set; }
        /// <summary>云歌曲 ID（酷狗 hash / 网易 id），用于在线歌词拉取。</summary>
        public string? CloudSongId { get; set; }

        /// <summary>本地文件（UWP 沙箱内安全：来自 FileOpenPicker / 应用可访问范围）。</summary>
        public StorageFile? LocalFile { get; set; }

        /// <summary>在线 URL（http/https，LibVLC 原生流式播放）——为在线播放预留。</summary>
        public Uri? RemoteUri { get; set; }

        public bool IsRemote => RemoteUri != null;
        public bool IsLocal => LocalFile != null;

        public static PlaybackRequest FromLocalFile(StorageFile file, string title) =>
            new PlaybackRequest { LocalFile = file, Title = title };

        public static PlaybackRequest FromRemote(Uri uri, string title) =>
            new PlaybackRequest { RemoteUri = uri, Title = title };
    }
}
