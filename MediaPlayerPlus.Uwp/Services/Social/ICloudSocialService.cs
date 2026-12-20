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

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 云音乐的社交能力（点赞 / 评论）。与播放能力分开，只有支持的服务商才实现；
    /// UI 侧用 `svc is ICloudSocialService` 判断是否显示入口。
    /// </summary>
    public interface ICloudSocialService
    {
        /// <summary>点赞 / 取消点赞一首歌。</summary>
        Task<SocialResult> SetSongLikeAsync(CloudSong song, bool like);

        /// <summary>拉取评论（按时间倒序）。失败返回 null，空列表表示没有评论。</summary>
        Task<IReadOnlyList<SongComment>?> GetCommentsAsync(CloudSong song, int offset = 0, int limit = 20);

        /// <summary>发表评论。</summary>
        Task<SocialResult> PostCommentAsync(CloudSong song, string content);
    }

    /// <summary>社交操作结果：ok / 需要登录 / 失败原因。</summary>
    public readonly record struct SocialResult(bool Ok, bool NeedLogin, string Message)
    {
        public static SocialResult Success(string message = "") => new(true, false, message);
        public static SocialResult LoginRequired(string message) => new(false, true, message);
        public static SocialResult Fail(string message) => new(false, false, message);
    }

    /// <summary>一条评论。</summary>
    public sealed class SongComment
    {
        public string Id { get; set; } = "";
        public string User { get; set; } = "";
        public string Content { get; set; } = "";
        public int LikedCount { get; set; }
        public DateTime? Time { get; set; }

        /// <summary>列表副标题：时间 · 赞数。</summary>
        public string Subtitle
        {
            get
            {
                var time = Time?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "";
                return LikedCount > 0 ? $"{time} · ♥ {LikedCount}" : time;
            }
        }
    }
}
