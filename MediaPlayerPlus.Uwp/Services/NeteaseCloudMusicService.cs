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
using System.Text.Json;
using System.Threading.Tasks;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 网易云音乐来源：客户端内 weapi 直连 music.163.com（不再经过第三方部署实例）。
    /// 签名/加密见 <see cref="NeteaseWebApi"/>；Cookie 由 CookieContainer 维护，登录后回写 SettingsStore。
    /// 搜索/热门无需登录；播放 URL 走 /weapi/song/enhance/player/url/v1；登录后解锁已授权/VIP 曲目。
    /// 二维码图片本身仍交给公开实例渲染（仅渲染，不参与任何音乐请求），扫码/确认/取 cookie 全部直连。
    /// </summary>
    public sealed class NeteaseCloudMusicService : ICloudMusicService, ICloudSocialService
    {
        public const string ProviderId = "netease";

        /// <summary>仅用于把 unikey 渲染成二维码 data URL；音乐请求一律走 music.163.com。</summary>
        private const string QrRenderBase = "https://msapi.awup.cn";

        public string Name => Loc.Get("CsProviderNetease", "网易云");
        public static string InstanceName => Loc.Get("CsProviderNetease", "网易云");

        public static bool IsLoggedIn => !string.IsNullOrWhiteSpace(SettingsStore.NeteaseCookie);

        // ---------------- 账号登录（二维码 / 短信 / 密码） ----------------

        public static async Task<(string key, string qrDataUrl)?> BeginQrLoginAsync()
        {
            var root = await NeteaseWebApi.PostAsync("/weapi/login/qrcode/unikey", new Dictionary<string, object?>
            {
                ["type"] = "1",
            }).ConfigureAwait(false);
            if (root is null)
                return null;
            var key = GetString(root.Value, "unikey");
            if (string.IsNullOrWhiteSpace(key))
                return null;

            var render = await NeteaseWebApi.GetJsonAsync(
                $"{QrRenderBase}/login/qr/create?key={Uri.EscapeDataString(key)}&qrimg=true&timestamp={NowMs()}")
                .ConfigureAwait(false);
            var img = "";
            if (render is not null && render.Value.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object)
                img = GetString(d, "qrimg") ?? "";
            return (key, img);
        }

        public static async Task<(bool done, string userId, string nickname, string status)> PollQrLoginAsync(string key)
        {
            var root = await NeteaseWebApi.PostAsync("/weapi/login/qrcode/client/login", new Dictionary<string, object?>
            {
                ["key"] = key,
                ["type"] = "1",
            }).ConfigureAwait(false);
            if (root is null)
                return (false, "", "", Loc.Get("CsSvc.NetErr", "网络错误"));

            var r = root.Value;
            var code = r.TryGetProperty("code", out var cp) && cp.ValueKind == JsonValueKind.Number ? cp.GetInt32() : 0;
            if (code == 803)
            {
                NeteaseWebApi.ExportCookies();
                var (uid, nick) = await ReadProfileAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(uid))
                    return (false, "", "", Loc.Get("CsSvc.NoLoginInfo", "未取到登录信息，请重试"));
                return (true, uid, nick, Loc.Get("CsSvc.LoginOk", "登录成功"));
            }

            return code switch
            {
                800 => (false, "", "", Loc.Get("CsSvc.QrExpired", "二维码已失效，请刷新")),
                801 => (false, "", "", Loc.Get("CsSvc.WaitScan", "等待扫码…")),
                802 => (false, "", "", Loc.Get("CsSvc.ScanConfirm", "已扫码，请在手机上确认")),
                _ => (false, "", "", Loc.Get("CsSvc.WaitScan", "等待扫码…")),
            };
        }

        public static void Logout()
        {
            SettingsStore.NeteaseCookie = "";
            SettingsStore.NeteaseUserId = "";
            SettingsStore.NeteaseNickname = "";
        }

        /// <summary>发送短信验证码（手机号 + 验证码登录）。</summary>
        public static async Task<(bool ok, string message)> SendSmsCodeAsync(string mobile)
        {
            var root = await NeteaseWebApi.PostAsync("/weapi/sms/captcha/sent", new Dictionary<string, object?>
            {
                ["cellphone"] = mobile,
                ["ctcode"] = "86",
            }).ConfigureAwait(false);
            if (root is null)
                return (false, Loc.Get("CsSvc.SmsSendFail", "网络错误，验证码发送失败"));
            if (root.Value.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.GetInt32() == 200)
                return (true, Loc.Get("CsSvc.SmsSent", "验证码已发送"));
            return (false, ReadError(root.Value) ?? Loc.Get("CsSvc.SendFail", "发送失败"));
        }

        /// <summary>手机号 + 短信验证码登录。</summary>
        public static async Task<(bool ok, string message)> LoginBySmsAsync(string mobile, string code)
            => await FinishLoginAsync(await NeteaseWebApi.PostAsync("/weapi/login/cellphone", new Dictionary<string, object?>
            {
                ["phone"] = mobile,
                ["countrycode"] = "86",
                ["captcha"] = code,
            }).ConfigureAwait(false), Loc.Get("CsSvc.NeSmsLogin", "手机号验证码登录")).ConfigureAwait(false);

        /// <summary>账号 + 密码登录（手机号或邮箱，密码走 MD5）。</summary>
        public static async Task<(bool ok, string message)> LoginByPasswordAsync(string account, string password)
            => await FinishLoginAsync(await NeteaseWebApi.PostAsync("/weapi/login", new Dictionary<string, object?>
            {
                ["username"] = account,
                ["password"] = Md5Hex(password),
                ["countrycode"] = "86",
            }).ConfigureAwait(false), Loc.Get("CsSvc.NePwdLogin", "账号登录")).ConfigureAwait(false);

        private static async Task<(bool ok, string message)> FinishLoginAsync(JsonElement? root, string label)
        {
            if (root is null)
                return (false, Loc.Get("CsSvc.NetErr", "网络错误"));
            var r = root.Value;
            var code = r.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
            if (code != 200)
                return (false, ReadError(r) ?? Loc.Format("CsSvc.LoginFailCode", "登录失败（code={0}）", code));

            NeteaseWebApi.ExportCookies();
            var (uid, nick) = await ReadProfileAsync().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(uid) && !IsLoggedIn)
                return (false, Loc.Get("CsSvc.NoCookie", "未取到登录 cookie，请重试"));
            return (true, string.IsNullOrWhiteSpace(nick) ? Loc.Format("CsSvc.LoginOkUid", "{0} 成功 userid={1}", label, uid) : Loc.Format("CsSvc.LoginOkNick", "{0} 成功：{1}", label, nick));
        }

        /// <summary>登录后拉一次账号信息，落 userId / nickname。</summary>
        private static async Task<(string uid, string nick)> ReadProfileAsync()
        {
            var root = await NeteaseWebApi.PostAsync("/weapi/w/nuser/account/get", new Dictionary<string, object?>())
                .ConfigureAwait(false);
            var uid = "";
            var nick = "";
            if (root is not null && root.Value.TryGetProperty("profile", out var prof)
                && prof.ValueKind == JsonValueKind.Object)
            {
                uid = GetLongString(prof, "userId");
                nick = GetString(prof, "nickname") ?? "";
            }
            if (!string.IsNullOrWhiteSpace(uid))
                SettingsStore.NeteaseUserId = uid;
            if (!string.IsNullOrWhiteSpace(nick))
                SettingsStore.NeteaseNickname = nick;
            return (uid, nick);
        }

        private static string? ReadError(JsonElement r)
        {
            foreach (var k in new[] { "message", "msg", "error", "err_msg" })
            {
                if (r.TryGetProperty(k, out var e) && e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                    return e.GetString();
            }
            return null;
        }

        private static string GetLongString(JsonElement el, string name)
        {
            if (el.TryGetProperty(name, out var p))
            {
                if (p.ValueKind == JsonValueKind.Number)
                    return p.GetInt64().ToString();
                if (p.ValueKind == JsonValueKind.String)
                    return p.GetString() ?? "";
            }
            return "";
        }

        private static string Md5Hex(string s)
        {
            var bytes = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(s));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // ---------------- 搜索 / 热门 ----------------

        public async Task<IReadOnlyList<CloudSong>> SearchAsync(string keyword)
        {
            if (string.IsNullOrWhiteSpace(keyword))
                return Array.Empty<CloudSong>();

            var k = keyword.Trim();
            var songs = await QuerySongsAsync("/weapi/cloudsearch/get/web", new Dictionary<string, object?>
            {
                ["s"] = k,
                ["type"] = "1",
                ["limit"] = "30",
                ["offset"] = "0",
                ["total"] = "true",
            }).ConfigureAwait(false);

            // cloudsearch 偶发空结果：退回旧版 search 接口（字段结构不同，映射层兼容两套）
            if (songs.Count == 0)
                songs = await QuerySongsAsync("/weapi/search/get", new Dictionary<string, object?>
                {
                    ["s"] = k,
                    ["type"] = "1",
                    ["limit"] = "30",
                    ["offset"] = "0",
                    ["total"] = "true",
                }).ConfigureAwait(false);

            // 搜索结果里偶发缺 al.picUrl：用歌曲详情接口补齐真正的专辑封面
            await FillMissingCoversAsync(songs).ConfigureAwait(false);
            return songs;
        }

        private static Uri? SafeUri(string text)
        {
            try { return RemoteImageService.Normalize(new Uri(text)); }
            catch { return null; }
        }

        /// <summary>对搜索结果中缺封面的曲目，批量调 /weapi/v3/song/detail 取 al.picUrl。</summary>
        private static async Task FillMissingCoversAsync(IReadOnlyList<CloudSong> songs)
        {
            var missing = new List<CloudSong>();
            foreach (var s in songs) if (s.CoverUri is null) missing.Add(s);
            if (songs.Count > 0)
                AppLog.Log($"netease search: {songs.Count} songs, {missing.Count} without cover");
            if (missing.Count == 0) return;

            try
            {
                var ids = string.Join(",", missing.ConvertAll(s => s.CloudSongId));
                var c = "[" + string.Join(",", missing.ConvertAll(s => "{\"id\":" + s.CloudSongId + "}")) + "]";

                var map = new Dictionary<string, string>();
                var root = await NeteaseWebApi.PostAsync("/weapi/v3/song/detail", new Dictionary<string, object?>
                {
                    ["c"] = c,
                    ["ids"] = "[" + ids + "]",
                }).ConfigureAwait(false);
                if (root is not null)
                    CollectCovers(root.Value, map);

                // weapi 通道异常时退回公开 api 通道（只读，无需登录）
                if (map.Count == 0)
                {
                    var json = await NeteaseWebApi
                        .GetJsonAsync("https://music.163.com/api/v3/song/detail?c=" + Uri.EscapeDataString(c))
                        .ConfigureAwait(false);
                    if (json is not null)
                        CollectCovers(json.Value, map);
                }

                var filled = 0;
                foreach (var s in missing)
                {
                    if (!map.TryGetValue(s.CloudSongId, out var pic)) continue;
                    var uri = SafeUri(pic);
                    if (uri is null) continue;
                    s.CoverUri = uri;
                    filled++;
                }
                AppLog.Log($"netease song/detail: filled {filled}/{missing.Count} covers");
            }
            catch (Exception ex)
            {
                AppLog.Log($"netease song/detail failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void CollectCovers(JsonElement root, Dictionary<string, string> map)
        {
            if (!root.TryGetProperty("songs", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return;
            foreach (var s in arr.EnumerateArray())
            {
                string? idText = null;
                if (s.TryGetProperty("id", out var idNode) && idNode.ValueKind == JsonValueKind.Number)
                    idText = idNode.GetInt64().ToString();
                if (idText is null) continue;

                string? pic = null;
                if (s.TryGetProperty("al", out var al) && al.ValueKind == JsonValueKind.Object)
                    pic = GetString(al, "picUrl");
                if (string.IsNullOrWhiteSpace(pic) && s.TryGetProperty("album", out var alb) && alb.ValueKind == JsonValueKind.Object)
                    pic = GetString(alb, "picUrl");
                if (!string.IsNullOrWhiteSpace(pic)) map[idText] = pic;
            }
        }

        private static async Task<List<CloudSong>> QuerySongsAsync(string path, Dictionary<string, object?> payload)
        {
            var list = new List<CloudSong>();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var root = await NeteaseWebApi.PostAsync(path, payload).ConfigureAwait(false);
                if (root is null)
                {
                    await Task.Delay(200).ConfigureAwait(false);
                    continue;
                }
                if (root.Value.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                    && result.TryGetProperty("songs", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in arr.EnumerateArray())
                    {
                        var item = SongToCloudSong(s);
                        if (item is not null)
                            list.Add(item);
                    }
                }
                if (list.Count > 0)
                    break;
                await Task.Delay(200).ConfigureAwait(false);
            }
            return list;
        }

        public async Task<IReadOnlyList<CloudSong>> GetRecommendedAsync(int limit = 30)
        {
            // 热歌榜（playlist 3778678）无需登录；返回 playlist.tracks
            var root = await NeteaseWebApi.PostAsync("/weapi/v3/playlist/detail", new Dictionary<string, object?>
            {
                ["id"] = "3778678",
                ["n"] = "1000",
                ["s"] = "0",
            }).ConfigureAwait(false);
            if (root is null)
                return Array.Empty<CloudSong>();
            if (!root.Value.TryGetProperty("playlist", out var pl) || pl.ValueKind != JsonValueKind.Object)
                return Array.Empty<CloudSong>();
            if (!pl.TryGetProperty("tracks", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return Array.Empty<CloudSong>();

            var songs = new List<CloudSong>();
            foreach (var s in arr.EnumerateArray())
            {
                var item = SongToCloudSong(s);
                if (item is not null)
                {
                    songs.Add(item);
                    if (songs.Count >= limit)
                        break;
                }
            }
            return songs;
        }

        // ---------------- 云收藏（我喜欢的音乐） ----------------

        /// <summary>取「我喜欢的音乐」歌单 ID（specialType == 5）。未登录返回空。</summary>
        public static async Task<string> GetLikedPlaylistIdAsync()
        {
            if (!IsLoggedIn) return "";
            var uid = SettingsStore.NeteaseUserId;
            if (string.IsNullOrWhiteSpace(uid)) return "";

            var root = await NeteaseWebApi.PostAsync("/weapi/user/playlist", new Dictionary<string, object?>
            {
                ["uid"] = uid,
                ["limit"] = "1000",
                ["offset"] = "0",
                ["includeVideo"] = "true",
            }).ConfigureAwait(false);
            if (root is null || !root.Value.TryGetProperty("playlist", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return "";

            foreach (var pl in arr.EnumerateArray())
            {
                var special = pl.TryGetProperty("specialType", out var sp) && sp.ValueKind == JsonValueKind.Number ? sp.GetInt32() : 0;
                if (special == 5)
                    return GetString(pl, "id") ?? "";
            }
            return "";
        }

        /// <summary>收藏歌单里的曲目（按收藏顺序）。</summary>
        public static async Task<IReadOnlyList<CloudSong>> GetLikedSongsAsync()
        {
            var list = new List<CloudSong>();
            var id = await GetLikedPlaylistIdAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(id)) return list;

            var root = await NeteaseWebApi.PostAsync("/weapi/v3/playlist/detail", new Dictionary<string, object?>
            {
                ["id"] = id,
                ["n"] = "1000",
                ["s"] = "0",
            }).ConfigureAwait(false);
            if (root is null || !root.Value.TryGetProperty("playlist", out var pl) || pl.ValueKind != JsonValueKind.Object)
                return list;
            if (!pl.TryGetProperty("tracks", out var tracks) || tracks.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var s in tracks.EnumerateArray())
            {
                var item = SongToCloudSong(s);
                if (item is not null) list.Add(item);
            }
            AppLog.Log($"netease liked songs: {list.Count}");
            return list;
        }

        /// <summary>已收藏曲目 ID 集合（用于点赞按钮的初始状态）。</summary>
        public static async Task<HashSet<string>> GetLikedSongIdsAsync()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            var id = await GetLikedPlaylistIdAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(id)) return set;

            var root = await NeteaseWebApi.PostAsync("/weapi/v3/playlist/detail", new Dictionary<string, object?>
            {
                ["id"] = id,
                ["n"] = "1000",
                ["s"] = "0",
            }).ConfigureAwait(false);
            if (root is null || !root.Value.TryGetProperty("playlist", out var pl) || pl.ValueKind != JsonValueKind.Object)
                return set;
            if (!pl.TryGetProperty("trackIds", out var ids) || ids.ValueKind != JsonValueKind.Array)
                return set;

            foreach (var item in ids.EnumerateArray())
            {
                var sid = GetString(item, "id");
                if (!string.IsNullOrEmpty(sid)) set.Add(sid!);
            }
            return set;
        }
        // ---------------- 播放地址 ----------------

        public async Task<Uri?> ResolvePlaybackUriAsync(CloudSong song)
        {
            if (!long.TryParse(song.CloudSongId, out var songId))
                return null;

            NeteaseWebApi.SeedFromSettings();
            var levels = SettingsStore.CloudQuality switch
            {
                1 => new[] { "standard" },
                2 => new[] { "exhigh", "higher", "standard" },
                3 => new[] { "lossless", "exhigh", "higher", "standard" },
                _ => new[] { "lossless", "exhigh", "higher", "standard" },
            };
            foreach (var level in levels)
            {
                var root = await NeteaseWebApi.PostAsync("/weapi/song/enhance/player/url/v1", new Dictionary<string, object?>
                {
                    ["ids"] = $"[{songId}]",
                    ["level"] = level,
                    ["encodeType"] = level == "lossless" ? "flac" : "aac",
                }).ConfigureAwait(false);
                if (root is null)
                    continue;
                if (root.Value.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var d in data.EnumerateArray())
                    {
                        var s = GetString(d, "url");
                        if (IsPlayableUrl(s))
                            return new Uri(s!);
                    }
                }
            }
            return null;
        }

        // ---------------- 点赞 / 评论（社交） ----------------

        /// <summary>点赞走 /weapi/radio/like（alg=itembased），必须带登录 cookie。</summary>
        public async Task<SocialResult> SetSongLikeAsync(CloudSong song, bool like)
        {
            if (!IsLoggedIn)
                return SocialResult.LoginRequired(Loc.Get("CsSocNeedLogin", "需要登录后操作"));
            if (!long.TryParse(song.CloudSongId, out var id))
                return SocialResult.Fail(Loc.Get("CsSocBadId", "曲目信息异常"));

            var root = await NeteaseWebApi.PostAsync("/weapi/radio/like", new Dictionary<string, object?>
            {
                ["alg"] = "itembased",
                ["trackId"] = id.ToString(),
                ["like"] = like ? "true" : "false",
                ["time"] = "3",
            }).ConfigureAwait(false);
            if (root is null)
                return SocialResult.Fail(Loc.Get("CsSvc.NetErr", "网络错误"));

            var code = root.Value.TryGetProperty("code", out var cp) && cp.ValueKind == JsonValueKind.Number ? cp.GetInt32() : 0;
            return code == 200
                ? SocialResult.Success(like ? Loc.Get("CsSocLiked", "已点赞") : Loc.Get("CsSocUnliked", "已取消点赞"))
                : SocialResult.Fail(Loc.Get("CsSocLikeFail", "操作失败（可能未登录或曲目受版权限制）"));
        }

        /// <summary>评论列表走公开 GET，未登录也能读。</summary>
        public async Task<IReadOnlyList<SongComment>?> GetCommentsAsync(CloudSong song, int offset = 0, int limit = 20)
        {
            if (!long.TryParse(song.CloudSongId, out var id))
                return Array.Empty<SongComment>();

            var url = $"{NeteaseWebApi.Origin}/api/v1/resource/comments/R_SO_4_{id}"
                    + $"?limit={Math.Clamp(limit, 1, 100)}&offset={Math.Max(0, offset)}";
            var root = await NeteaseWebApi.GetJsonAsync(url).ConfigureAwait(false);
            if (root is null)
                return null;

            var list = new List<SongComment>();
            if (!root.Value.TryGetProperty("comments", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in arr.EnumerateArray())
                list.Add(ReadComment(item));
            AppLog.Log($"netease comments: {list.Count} (offset={offset})");
            return list;
        }

        private static SongComment ReadComment(JsonElement item)
        {
            var user = "";
            if (item.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object)
                user = GetString(u, "nickname") ?? "";

            DateTime? time = null;
            if (item.TryGetProperty("time", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var ms) && ms > 0)
            {
                try { time = DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime; } catch { }
            }

            var liked = 0;
            if (item.TryGetProperty("likedCount", out var lc) && lc.ValueKind == JsonValueKind.Number)
                liked = lc.TryGetInt32(out var n) ? n : 0;

            return new SongComment
            {
                Id = GetString(item, "commentId") ?? "",
                User = user,
                Content = GetString(item, "content") ?? "",
                LikedCount = liked,
                Time = time,
            };
        }

        public async Task<SocialResult> PostCommentAsync(CloudSong song, string content)
        {
            if (!IsLoggedIn)
                return SocialResult.LoginRequired(Loc.Get("CsSocNeedLogin", "需要登录后操作"));
            if (string.IsNullOrWhiteSpace(content))
                return SocialResult.Fail(Loc.Get("CsSocEmpty", "评论内容为空"));
            if (!long.TryParse(song.CloudSongId, out var id))
                return SocialResult.Fail(Loc.Get("CsSocBadId", "曲目信息异常"));

            var root = await NeteaseWebApi.PostAsync("/weapi/resource/comments/add", new Dictionary<string, object?>
            {
                ["threadId"] = "R_SO_4_" + id,
                ["content"] = content.Trim(),
            }).ConfigureAwait(false);
            if (root is null)
                return SocialResult.Fail(Loc.Get("CsSvc.NetErr", "网络错误"));

            var code = root.Value.TryGetProperty("code", out var cp) && cp.ValueKind == JsonValueKind.Number ? cp.GetInt32() : 0;
            return code == 200
                ? SocialResult.Success(Loc.Get("CsSocPosted", "评论已发布"))
                : SocialResult.Fail(Loc.Get("CsSocPostFail", "发布失败（可能未登录或被限流）"));
        }

        // ---------------- 歌词 ----------------

        public async Task<string?> GetLyricsAsync(CloudSong song)
        {
            var root = await LyricRootAsync(song).ConfigureAwait(false);
            if (root is null)
                return null;
            return ReadLyricField(root.Value, "lrc");
        }

        public async Task<string?> GetTranslatedLyricsAsync(CloudSong song)
        {
            var root = await LyricRootAsync(song).ConfigureAwait(false);
            if (root is null)
                return null;
            return ReadLyricField(root.Value, "tlyric");
        }

        private static async Task<JsonElement?> LyricRootAsync(CloudSong song)
        {
            if (!long.TryParse(song.CloudSongId, out var songId))
                return null;
            return await NeteaseWebApi.PostAsync("/weapi/song/lyric", new Dictionary<string, object?>
            {
                ["id"] = songId.ToString(),
                ["lv"] = "-1",
                ["kv"] = "-1",
                ["tv"] = "-1",
            }).ConfigureAwait(false);
        }

        private static string? ReadLyricField(JsonElement root, string field)
        {
            if (root.TryGetProperty(field, out var node) && node.ValueKind == JsonValueKind.Object
                && node.TryGetProperty("lyric", out var lp) && lp.ValueKind == JsonValueKind.String)
            {
                var t = lp.GetString();
                if (!string.IsNullOrWhiteSpace(t))
                    return t;
            }
            return null;
        }

        private static bool IsPlayableUrl(string? s)
        {
            if (string.IsNullOrWhiteSpace(s))
                return false;
            // 无版权/不可播时接口给的是占位 0.mp3
            var trimmed = s.Trim();
            return !trimmed.EndsWith("/0.mp3", StringComparison.OrdinalIgnoreCase)
                   && !trimmed.EndsWith("0.mp3?vuutv=", StringComparison.OrdinalIgnoreCase);
        }

        // ---------------- 映射 ----------------

        private static CloudSong? SongToCloudSong(JsonElement s)
        {
            var idText = GetLongString(s, "id");
            if (string.IsNullOrWhiteSpace(idText))
                return null;
            long id = long.TryParse(idText, out var parsed) ? parsed : 0L;
            string name = GetString(s, "name") ?? "";

            // 新接口用 ar / al / dt；旧接口用 artists / album / duration
            string artist = "";
            if (s.TryGetProperty("ar", out var ar) && ar.ValueKind == JsonValueKind.Array)
                artist = FirstName(ar);
            else if (s.TryGetProperty("artists", out var ar2) && ar2.ValueKind == JsonValueKind.Array)
                artist = FirstName(ar2);

            string album = "";
            string? pic = null;
            if (s.TryGetProperty("al", out var al) && al.ValueKind == JsonValueKind.Object)
            {
                album = GetString(al, "name") ?? "";
                pic = GetString(al, "picUrl");
            }
            else if (s.TryGetProperty("album", out var al2) && al2.ValueKind == JsonValueKind.Object)
            {
                album = GetString(al2, "name") ?? "";
                pic = GetString(al2, "picUrl");
            }
            // 注意：不要用 album.artist.img1v1Url 兜底——那是歌手头像占位图，
            // 会让「缺封面」判定失效（CoverUri 非空 → 不再去详情接口取真正的专辑封面）。
            // 搜索结果 al.picUrl 为空时保持 null，交给 FillMissingCoversAsync 补 al.picUrl。

            long durMs = 0;
            if (s.TryGetProperty("dt", out var dt) && dt.ValueKind == JsonValueKind.Number)
                durMs = dt.GetInt64();
            else if (s.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number)
                durMs = du.GetInt64();

            return new CloudSong
            {
                Id = ProviderId + ":" + id,
                Title = string.IsNullOrWhiteSpace(name) ? Loc.Get("CsSvc.UnknownSong", "未知歌曲") : name,
                Artist = artist,
                Album = album,
                CoverUri = string.IsNullOrWhiteSpace(pic) ? null : SafeUri(pic),
                ProviderId = ProviderId,
                CloudSongId = id.ToString(),
                Duration = Math.Max(0, durMs / 1000),
            };
        }

        private static string FirstName(JsonElement arr)
        {
            foreach (var a in arr.EnumerateArray())
            {
                var n = GetString(a, "name");
                if (!string.IsNullOrWhiteSpace(n))
                    return n;
            }
            return "";
        }

        private static string? GetString(JsonElement el, string key)
            => el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString() : null;
    }
}
