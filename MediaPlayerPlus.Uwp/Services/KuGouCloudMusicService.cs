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
using System.Linq;
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Services.KuGou;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 酷狗概念版云音乐作为可播放来源。照搬 WinUI3 KuGouCloudMusicService，但用 C# 直连
    /// （KuGouGateway）——UWP 端不依赖自托管 Node 服务器。
    /// 流程：search → /v2/search/song；QR 登录 → key + poll；play url → /v5/url（VIP 需登录）→ /v6/priv_url。
    /// </summary>
    public sealed class KuGouCloudMusicService : ICloudMusicService, ICloudSocialService
    {
        private static string _lastAuthSig = "";
        public const string ProviderId = "kugou";
        public string Name => Loc.Get("CsProviderKuGou", "酷狗");
        public static string InstanceName => Loc.Get("CsProviderKuGou", "酷狗");

        public static bool IsLoggedIn => !string.IsNullOrWhiteSpace(SettingsStore.KuGouToken);

        // ---------------- QR login ----------------

        public static async Task<(string key, string qrDataUrl)?> BeginQrLoginAsync()
        {
            SyncLogin();
            var r = await KuGouGateway.Instance.QrKeyAsync();
            if (r is null) return null;
            return (r.Value.Key, r.Value.QrImg);
        }

        public static async Task<(bool done, string token, string userId, string status)> PollQrLoginAsync(string key)
        {
            SyncLogin();
            var (st, token, userId) = await KuGouGateway.Instance.QrCheckAsync(key);
            if (st == 4)
                AppLog.Log($"kugou: qr done userid={(string.IsNullOrWhiteSpace(userId) ? "-" : userId)} raw={KuGouGateway.Instance.LastQrRaw}");
            if (st == 4 && !string.IsNullOrWhiteSpace(token))
            {
                SettingsStore.KuGouToken = token;
                SettingsStore.KuGouUserId = userId;
                return (true, token, userId, Loc.Get("CsSvc.LoginOk", "登录成功"));
            }
            return st switch
            {
                0 => (false, "", "", Loc.Get("CsSvc.QrExpired", "二维码已失效，请刷新")),
                2 => (false, "", "", Loc.Get("CsSvc.ScanConfirm", "已扫码，请在手机上确认")),
                3 => (false, "", "", Loc.Get("CsSvc.ScanSuccess", "扫码成功，正在登录")),
                _ => (false, "", "", Loc.Get("CsSvc.WaitScan", "等待扫码…")),
            };
        }

        public static void Logout()
        {
            SettingsStore.KuGouToken = "";
            SettingsStore.KuGouUserId = "";
        }

        // ---------------- SMS / password login（照搬 WinUI3 账号卡） ----------------

        public static async Task<(bool ok, string message)> SendSmsCodeAsync(string mobile)
        {
            SyncLogin();
            try { return await KuGouGateway.Instance.SendSmsAsync(mobile); }
            catch { return (false, Loc.Get("CsSvc.SmsSendFail", "网络错误，验证码发送失败")); }
        }

        public static async Task<(bool ok, string message)> LoginBySmsAsync(string mobile, string code)
        {
            SyncLogin();
            try
            {
                var (ok, token, userId, msg) = await KuGouGateway.Instance.SmsLoginAsync(mobile, code);
                if (ok && !string.IsNullOrWhiteSpace(token))
                {
                    SettingsStore.KuGouToken = token;
                    SettingsStore.KuGouUserId = userId;
                }
                return (ok, msg);
            }
            catch { return (false, Loc.Get("CsSvc.NetErr", "网络错误")); }
        }

        public static async Task<(bool ok, string message)> LoginByPasswordAsync(string username, string password)
        {
            SyncLogin();
            try
            {
                var (ok, token, userId, msg) = await KuGouGateway.Instance.PwdLoginAsync(username, password);
                if (ok && !string.IsNullOrWhiteSpace(token))
                {
                    SettingsStore.KuGouToken = token;
                    SettingsStore.KuGouUserId = userId;
                }
                return (ok, msg);
            }
            catch { return (false, Loc.Get("CsSvc.NetErr", "网络错误")); }
        }

        // ---------------- search / recommended ----------------

        public async Task<IReadOnlyList<CloudSong>> SearchAsync(string keyword)
        {
            SyncLogin();
            if (string.IsNullOrWhiteSpace(keyword))
                return Array.Empty<CloudSong>();
            var hits = await KuGouGateway.Instance.SearchSongsAsync(keyword.Trim(), 1, 30);
            var result = new List<CloudSong>(hits.Count);
            foreach (var h in hits)
                result.Add(new CloudSong
                {
                    Id = ProviderId + ":" + h.Id,
                    Title = h.Name,
                    Artist = h.Singer,
                    Album = h.Album,
                    CoverUri = string.IsNullOrWhiteSpace(h.Cover) ? null : new Uri(h.Cover),
                    ProviderId = ProviderId,
                    CloudSongId = h.Hash,
                    Duration = Math.Max(0, h.Duration),
                    AlbumAudioId = h.AlbumAudioId,
                    AlbumId = h.AlbumId,
                    Hash320 = h.Hash320,
                    HashFlac = h.HashFlac,
                    Privilege = h.Privilege,
                });
            return result;
        }

        public Task<IReadOnlyList<CloudSong>> GetRecommendedAsync(int limit = 30)
            => SearchAsync("热门歌曲");

        // ---------------- play url ----------------

        public async Task<Uri?> ResolvePlaybackUriAsync(CloudSong song)
        {
            var hash128 = song.CloudSongId?.Trim();
            if (string.IsNullOrWhiteSpace(hash128))
                return null;
            hash128 = hash128.ToUpperInvariant();

            SyncLogin();

            // 每个音质都有独立 hash：拿 128k 的 hash 去请求 320/无损，服务端只会回版权受限。
            var ladder = new List<(string Hash, int Quality)>();
            void Add(string? h, int q)
            {
                if (string.IsNullOrWhiteSpace(h)) return;
                var hh = h!.Trim().ToUpperInvariant();
                if (ladder.Any(x => x.Hash == hh)) return;
                ladder.Add((hh, q));
            }

            var pref = SettingsStore.CloudQuality;
            if (pref >= 3) Add(song.HashFlac, 999);
            if (pref == 1) { Add(hash128, 128); }
            else if (pref == 2) { Add(song.Hash320, 320); Add(hash128, 128); }
            else if (pref >= 3) { Add(song.Hash320, 320); Add(hash128, 128); }
            else
            {
                // 自动：能用无损就用无损，否则逐级下降
                Add(song.HashFlac, 999);
                Add(song.Hash320, 320);
                Add(hash128, 128);
            }
            if (ladder.Count == 0) Add(hash128, 128);

            foreach (var (hash, quality) in ladder)
            {
                var play = await KuGouGateway.Instance.ResolvePlayUrlAsync(hash, song.AlbumId, song.AlbumAudioId, quality);
                if (!string.IsNullOrWhiteSpace(play))
                {
                    // 登记到的新 dfid 持久化，下次启动直接复用。
                    var dfid = KuGouGateway.Instance.RegisteredDfid;
                    if (!string.IsNullOrWhiteSpace(dfid) && dfid != SettingsStore.KuGouDfid)
                        SettingsStore.KuGouDfid = dfid;
                    return new Uri(play);
                }
            }

            AppLog.Log($"kugou: play fail hash={hash128} aaid={song.AlbumAudioId} priv={song.Privilege} err={KuGouGateway.Instance.LastV5Err}");
            return null;
        }

        public async Task<string?> GetLyricsAsync(CloudSong song)
        {
            var hash = song.CloudSongId?.Trim();
            if (string.IsNullOrWhiteSpace(hash))
                return null;
            SyncLogin();
            var meta = await KuGouGateway.Instance.SearchLyricAsync(song.Title ?? "", hash, song.Duration);
            if (meta is null)
                return null;
            return await KuGouGateway.Instance.DownloadLyricAsync(meta.Id, meta.AccessKey, true);
        }

        // ---------------- 点赞 / 评论（占位） ----------------

        // 酷狗的点赞与评论接口（mcomment.kugou.com）需要按登录态拼 dfid/mid/token
        // 并走另一套签名规则，当前签名方案尚未验证通过，先按「不支持」上报，
        // 由 UI 侧灰掉入口，避免给出一个必定失败的按钮。
        public Task<SocialResult> SetSongLikeAsync(CloudSong song, bool like)
            => Task.FromResult(SocialResult.Fail(Loc.Get("CsSocKgUnsupported", "酷狗暂不支持点赞")));

        public Task<IReadOnlyList<SongComment>?> GetCommentsAsync(CloudSong song, int offset = 0, int limit = 20)
            => Task.FromResult<IReadOnlyList<SongComment>?>(null);

        public Task<SocialResult> PostCommentAsync(CloudSong song, string content)
            => Task.FromResult(SocialResult.Fail(Loc.Get("CsSocKgUnsupported2", "酷狗暂不支持评论")));

        private static void SyncLogin()
        {
            var g = KuGouGateway.Instance;
            // KuGou binds logins/play to a consistent device; persist one guid+dev and reuse it.
            if (string.IsNullOrWhiteSpace(SettingsStore.KuGouDeviceGuid))
            {
                SettingsStore.KuGouDeviceGuid = Guid.NewGuid().ToString();
                SettingsStore.KuGouDeviceDev = KuGouCrypto.RandomString(10).ToUpperInvariant();
            }
            g.SetDevice(SettingsStore.KuGouDeviceGuid, SettingsStore.KuGouDeviceDev);
            // 载入已登记的 dfid（否则 v5/url 会因风控返回 20028 无法播放）。
            g.SetDfid(SettingsStore.KuGouDfid);
            g.Token = SettingsStore.KuGouToken ?? "";
            g.UserId = SettingsStore.KuGouUserId ?? "";
            g.VipType = "";
            // 只在登录信息变化时记一条，避免每秒轮询把日志刷满。
            var authSig = $"{(string.IsNullOrEmpty(g.UserId) ? "-" : g.UserId)}|{(string.IsNullOrEmpty(g.Dfid) ? "-" : g.Dfid)}";
            if (authSig != _lastAuthSig)
            {
                _lastAuthSig = authSig;
                AppLog.Log($"kugou: auth userid={g.UserId} dfid={(string.IsNullOrEmpty(g.Dfid) ? "-" : g.Dfid)} mid={g.Mid}");
            }
        }
    }
}
