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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace MediaPlayerPlus.Uwp.Services.KuGou
{
    /// <summary>
    /// C# native reimplementation of the KuGouMusicApi concept-edition (lite) client. Talks straight
    /// to KuGou's own endpoints (gateway.kugou.com / login-user / tracker / lyrics / loginserviceretry)
    /// with the same device fingerprint + signing as the Node server, so the UWP head needs no
    /// self-hosted KuGouMusicApi. 照搬 WinUI3 Services/KuGou/KuGouGateway.cs。
    /// </summary>
    internal sealed class KuGouGateway
    {
        private const string Gateway = "https://gateway.kugou.com";
        private const string LoginUser = "https://login-user.kugou.com";
        private const string LoginHttp = "http://login.user.kugou.com";
        private const string LoginRetry = "https://loginserviceretry.kugou.com";
        private const string Tracker = "http://tracker.kugou.com";
        private const string LyricsHost = "https://lyrics.kugou.com";
        private const string RiskHost = "https://userservice.kugou.com";
        private const string UserAgent = "Android15-1070-11083-46-0-DiscoveryDRADProtocol-wifi";

        // Fixed lite T1/T2 AES keys (login_cellphone.js / login.js).
        private const string LiteT2Key = "fd14b35e3f81af3817a20ae7adae7020";
        private const string LiteT2Iv = "17a20ae7adae7020";
        private const string LiteT1Key = "5e4ef500e9597fe004bd09a46d8add98";
        private const string LiteT1Iv = "04bd09a46d8add98";
        // Password-login fixed t1/t2 blobs (login.js).
        private const string PwdT1 = "562a6f12a6e803453647d16a08f5f0c2ff7eee692cba2ab74cc4c8ab47fc467561a7c6b586ce7dc46a63613b246737c03a1dc8f8d162d8ce1d2c71893d19f1d4b797685a4c6d3d81341cbde65e488c4829a9b4d42ef2df470eb102979fa5adcdd9b4eecfea8b909ff7599abeb49867640f10c3c70fc444effca9d15db44a9a6c907731e2bb0f22cd9b3536380169995693e5f0e2424e3378097d3813186e3fe96bbe7023808a0981b4e2b6135a76faac";
        private const string PwdT2 = "31c4daf4cf480169ccea1cb7d4a209295865a9d2b788510301694db229b87807469ea0d41b4d4b9173c2151da7294aeebfc9738df154bbdf11a4e117bb5dff6a3af8ce5ce333e681c1f29a44038f27567d58992eb81283e080778ac77db1400fdf49b7cf7e26be2e5af4da7830cc3be4";
        private const string PwdT3 = "MCwwLDAsMCwwLDAsMCwwLDA=";

        public static readonly KuGouGateway Instance = new();

        private static readonly HttpClient Http = CreateHttp();

        private static HttpClient CreateHttp()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        }

        // --- device fingerprint (stable per install / process) ---
        public string Guid { get; private set; }
        public string Mid { get; private set; }
        public string Dev { get; private set; }
        public string Mac { get; private set; } = "02:00:00:00:00:00";
        public string Dfid { get; private set; }

        // --- account login state (mirrors SettingsStore) ---
        public string Token = "";
        public string UserId = "";
        public string VipType = "";

        private KuGouGateway() => SetDevice(null, null);

        /// <summary>已登记的设备指纹（/risk/v3/r_register_dev 返回的 dfid）。为空表示尚未登记。</summary>
        private string _registeredDfid = "";
        private Task<string?>? _registerTask;

        /// <summary>已登记生效的 dfid（未登记时为空）。</summary>
        public string RegisteredDfid => _registeredDfid;

        /// <summary>载入上次登记好的 dfid，避免每次启动都重新登记。</summary>
        public void SetDfid(string? dfid)
        {
            if (string.IsNullOrWhiteSpace(dfid)) return;
            _registeredDfid = dfid!.Trim();
            Dfid = _registeredDfid;
        }

        /// <summary>Replaces the device identity (guid+dev). The play endpoint (v5/url) expects a
        /// consistent device whose mid derives from the guid; use a fixed guid for stability.</summary>
        public void SetDevice(string? guid, string? dev)
        {
            var uuid = string.IsNullOrWhiteSpace(guid) ? GuidNewV4() : guid!;
            Guid = uuid;
            Mid = KuGouCrypto.CalculateMid(uuid);
            Dev = string.IsNullOrWhiteSpace(dev) ? KuGouCrypto.RandomString(10).ToUpperInvariant() : dev!;
            // 已登记 dfid 时保持它，否则临时随机（后续由 RegisterDeviceAsync 替换）。
            Dfid = string.IsNullOrWhiteSpace(_registeredDfid) ? KuGouCrypto.RandomString(24) : _registeredDfid;
        }

        private static string GuidNewV4()
        {
            var b = System.Guid.NewGuid().ToByteArray();
            return $"{Convert.ToHexString(b[..4]).ToLowerInvariant()}-{Convert.ToHexString(b[4..6]).ToLowerInvariant()}-" +
                   $"{Convert.ToHexString(b[6..8]).ToLowerInvariant()}-{Convert.ToHexString(b[8..10]).ToLowerInvariant()}-{Convert.ToHexString(b[10..]).ToLowerInvariant()}";
        }

        // ================= low-level signed request =================

        private sealed record RequestOptions(
            string Method, string BaseUrl, string Path,
            IDictionary<string, string>? ModuleParams, string JsonData,
            string EncryptType, bool EncryptKey, bool NotSign, bool ClearDefaultParams,
            IReadOnlyDictionary<string, string>? ExtraHeaders,
            bool FreshDfid);

        private async Task<(JsonElement? Body, string[] SetCookie, Dictionary<string, string>? Headers, string RawText)> SendAsync(RequestOptions o)
        {
            var cookie = new Dictionary<string, string>
            {
                ["dfid"] = o.FreshDfid && string.IsNullOrEmpty(_registeredDfid) ? KuGouCrypto.RandomString(24) : Dfid,
                ["mid"] = Mid,
                ["token"] = Token,
                ["userid"] = UserId,
            };
            if (o.FreshDfid && string.IsNullOrEmpty(_registeredDfid)) Dfid = cookie["dfid"];

            var clienttime = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var dfid = cookie["dfid"];
            var mid = cookie["mid"];
            var token = cookie["token"];
            var userid = cookie["userid"];

            var headers = new Dictionary<string, string>
            {
                ["dfid"] = dfid,
                ["clienttime"] = clienttime,
                ["mid"] = mid,
                ["kg-rc"] = "1",
                ["kg-thash"] = "5d816a0",
                ["kg-rec"] = "1",
                ["kg-rf"] = "B9EDA08A64250DEFFBCADDEE00F8F25F",
            };
            if (o.ExtraHeaders is not null)
                foreach (var (k, v) in o.ExtraHeaders) headers[k] = v;

            var defaults = new Dictionary<string, string>
            {
                ["dfid"] = dfid,
                ["mid"] = mid,
                ["uuid"] = "-",
                ["appid"] = KuGouCrypto.LiteAppId,
                ["clientver"] = KuGouCrypto.LiteClientVer,
                ["clienttime"] = clienttime,
            };
            if (!string.IsNullOrEmpty(token)) defaults["token"] = token;
            if (!string.IsNullOrEmpty(userid) && userid != "0") defaults["userid"] = userid;

            var p = o.ClearDefaultParams
                ? (o.ModuleParams is null ? new Dictionary<string, string>() : new Dictionary<string, string>(o.ModuleParams))
                : Merge(defaults, o.ModuleParams);

            // With clearDefaultParams the module may not supply clienttime; mirror Node's axios which
            // drops a clienttime header when the param is absent.
            if (p.TryGetValue("clienttime", out var ct)) headers["clienttime"] = ct;

            if (o.EncryptKey)
                p["key"] = KuGouCrypto.SignKey(p.GetValueOrDefault("hash", ""), p.GetValueOrDefault("mid", ""), p.GetValueOrDefault("userid", ""), p.GetValueOrDefault("appid", KuGouCrypto.LiteAppId));

            if (!o.NotSign && !p.ContainsKey("signature"))
            {
                var sig = o.EncryptType switch
                {
                    "web" => KuGouCrypto.SignatureWeb(p, o.JsonData),
                    _ => KuGouCrypto.SignatureAndroid(p, o.JsonData),
                };
                p["signature"] = sig;
            }

            var query = string.Join("&", p.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
            var url = o.BaseUrl.TrimEnd('/') + o.Path + (query.Length > 0 ? "?" + query : "");
            LastUrl = url;

            using var req = new HttpRequestMessage(new HttpMethod(o.Method), url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            foreach (var (k, v) in headers)
                req.Headers.TryAddWithoutValidation(k, v);
            // 登录态必须走真正的 Cookie 头：服务端只认 cookie 里的 token/kugouid，
            // 光把 token 拼进 query 时 auth_through 会一直为空（VIP 曲目因此被判「需要付费」）。
            if (!string.IsNullOrEmpty(token))
                req.Headers.TryAddWithoutValidation("Cookie",
                    $"token={token}; kugouid={userid}; userid={userid}; dfid={dfid}; mid={mid};");

            if (o.Method == "POST" && o.JsonData.Length > 0)
            {
                req.Content = new StringContent(o.JsonData, Encoding.UTF8, "application/json");
                // signature uses the exact JSON body string
            }

            var resp = await Http.SendAsync(req);
            var setCookies = (resp.Headers.TryGetValues("Set-Cookie", out var sc)
                    ? sc.Select(ParseCookieString).ToArray()
                    : Array.Empty<string>());
            // 注册接口返回的是密文字节流（responseType arraybuffer），必须先取字节再解码，
            // 直接 ReadAsStringAsync 会把非 UTF-8 内容解坏。
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            _lastBytes = bytes;
            var text = Encoding.UTF8.GetString(bytes);
            var responseHeaders = new Dictionary<string, string>();
            if (resp.Headers.TryGetValues("ssa-code", out var ssa) || resp.Headers.TryGetValues("SSA-CODE", out ssa))
                responseHeaders["ssa-code"] = ssa.FirstOrDefault() ?? "";

            JsonElement? body = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    body = doc.RootElement.Clone();
                }
                catch { body = null; }
            }
            return (body, setCookies, responseHeaders, text);
        }

        /// <summary>Last raw response text from a failed play-url resolve (diagnostics only).</summary>
        public string LastError = "";
        /// <summary>上一次响应的原始字节（设备注册接口需要读密文字节流）。</summary>
        private byte[] _lastBytes = Array.Empty<byte>();
        /// <summary>Last request URL sent (diagnostics only).</summary>
        public string LastUrl = "";
        public string LastV5Url = "";
        public string LastV5Err = "";
        public string LastV6Url = "";
        public string LastV6Err = "";

        private static Dictionary<string, string> Merge(IDictionary<string, string> a, IDictionary<string, string>? b)
        {
            var r = new Dictionary<string, string>(a);
            if (b is not null)
                foreach (var (k, v) in b) r[k] = v;
            return r;
        }

        private static string ParseCookieString(string raw)
        {
            var t = System.Text.RegularExpressions.Regex.Replace(raw, @"\s*(Domain|domain|path|expires)=[^(;|$)]+;*", "");
            return t.Replace(";HttpOnly", "");
        }

        private static string? Str(JsonElement el, string name)
            => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static string? Num(JsonElement el, string name)
        {
            if (!el.TryGetProperty(name, out var v)) return null;
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            };
        }

        // ================= search =================

        public sealed record SearchHit(string Name, string Singer, string Album, string Hash, string Cover, string Id, long Duration,
            long AlbumAudioId = 0, long AlbumId = 0, string Hash320 = "", string HashFlac = "", int Privilege = 0);

        public async Task<List<SearchHit>> SearchSongsAsync(string keyword, int page = 1, int pageSize = 30)
        {
            var module = new Dictionary<string, string>
            {
                ["keyword"] = keyword,
                ["page"] = page.ToString(),
                ["pagesize"] = pageSize.ToString(),
                ["platform"] = "AndroidFilter",
                ["iscorrection"] = "1",
                ["privilegefilter"] = "0",
                ["area_code"] = "1",
                ["dopicfull"] = "1",
                ["clientver"] = "201",
            };
            var (body, _, _, _) = await SendAsync(new RequestOptions("GET", Gateway, "/v2/search/song", module,
                "", "android", false, false, false,
                new Dictionary<string, string> { ["x-router"] = "complexsearch.kugou.com" }, false));
            if (body is null || !body.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("lists", out var lists) || lists.ValueKind != JsonValueKind.Array)
                return new List<SearchHit>();

            var result = new List<SearchHit>();
            foreach (var s in lists.EnumerateArray())
            {
                var name = Str(s, "SongName");
                var hash = Str(s, "FileHash");
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(hash)) continue;
                var cover = Str(s, "AlbumImage");
                if (string.IsNullOrWhiteSpace(cover)) cover = Str(s, "Image");
                if (!string.IsNullOrWhiteSpace(cover))
                    cover = cover.Replace("{size}", "400").Replace("http://", "https://");
                long Long(string key)
                {
                    if (!s.TryGetProperty(key, out var e)) return 0;
                    if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var l)) return l;
                    if (e.ValueKind == JsonValueKind.String) return long.TryParse(e.GetString(), out var p) ? p : 0;
                    return 0;
                }
                var hqHash = Str(s, "HQFileHash") ?? "";
                var sqHash = Str(s, "SQFileHash") ?? "";
                result.Add(new SearchHit(
                    name, Str(s, "SingerName") ?? "", Str(s, "AlbumName") ?? "", hash, cover,
                    Str(s, "ID") ?? Str(s, "SongID") ?? hash,
                    s.TryGetProperty("Duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt64() : 0,
                    Long("MixSongID"), Long("AlbumID"), hqHash, sqHash, (int)Long("Privilege")));
            }
            return result;
        }

        // ================= QR login =================

        public async Task<(string Key, string QrImg)?> QrKeyAsync()
        {
            var module = new Dictionary<string, string>
            {
                ["appid"] = KuGouCrypto.LiteAppId,
                ["type"] = "1",
                ["plat"] = "4",
                ["qrcode_txt"] = "https://h5.kugou.com/apps/loginQRCode/html/index.html?appid=" + KuGouCrypto.LiteAppId + "&",
                ["srcappid"] = KuGouCrypto.SrcAppId,
            };
            var (body, _, _, _) = await SendAsync(new RequestOptions("GET", LoginUser, "/v2/qrcode", module,
                "", "web", false, false, false, null, false));
            if (body is null || !body.Value.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Object) return null;
            var key = Str(d, "qrcode");
            var img = Str(d, "qrcode_img") ?? "";
            if (string.IsNullOrWhiteSpace(key)) return null;
            return (key, img);
        }

        /// <summary>最近一次扫码轮询的原始响应（诊断用）。</summary>
        public string LastQrRaw = "";

        public async Task<(int Status, string Token, string UserId)> QrCheckAsync(string key)
        {
            var module = new Dictionary<string, string>
            {
                ["plat"] = "4",
                ["appid"] = KuGouCrypto.LiteAppId,
                ["srcappid"] = KuGouCrypto.SrcAppId,
                ["qrcode"] = key,
                ["dev"] = Dev,
            };
            var (body, _, _, raw) = await SendAsync(new RequestOptions("GET", LoginUser, "/v2/get_userinfo_qrcode", module,
                "", "web", false, false, false, null, false));
            LastQrRaw = raw.Length <= 900 ? raw : raw[..900];
            if (body is null || !body.Value.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Object)
                return (0, "", "");
            var status = d.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Number ? st.GetInt32() : 0;
            if (status != 4) return (status, "", "");

            var token = Str(d, "token") ?? "";
            // 酷狗不同接口把账号 ID 放在 userid / user_id / userinfo.userid，且可能是数字而非字符串，逐个兜底。
            var uid = Num(d, "userid") ?? Num(d, "user_id") ?? "";
            if (string.IsNullOrWhiteSpace(uid) && d.TryGetProperty("userinfo", out var ui) && ui.ValueKind == JsonValueKind.Object)
                uid = Num(ui, "userid") ?? Num(ui, "user_id") ?? "";
            if (string.IsNullOrWhiteSpace(uid) && d.TryGetProperty("user_info", out var ui2) && ui2.ValueKind == JsonValueKind.Object)
                uid = Num(ui2, "userid") ?? Num(ui2, "user_id") ?? "";
            return (status, token, uid);
        }

        // ================= SMS login =================

        public async Task<(bool Ok, string Msg)> SendSmsAsync(string mobile)
        {
            var json = "{\"businessid\":5,\"mobile\":\"" + EscapeJson(mobile) + "\",\"plat\":3}";
            var (body, _, _, _) = await SendAsync(new RequestOptions("POST", LoginHttp, "/v7/send_mobile_code", null,
                json, "android", false, false, false, null, false));
            return BodyStatus(body) == 1 ? (true, Loc.Get("CsSvc.SmsSent", "验证码已发送")) : (false, ReadErr(body));
        }

        public async Task<(bool Ok, string Token, string UserId, string Msg)> SmsLoginAsync(string mobile, string code)
        {
            var dateTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var plain = "{\"mobile\":\"" + EscapeJson(mobile) + "\",\"code\":\"" + EscapeJson(code) + "\"}";
            var (encHex, encKey) = KuGouCrypto.AesEncryptAuto(plain);
            var mobileMasked = mobile.Length >= 11 ? mobile[..2] + "*****" + mobile[10] : mobile;
            var t2 = KuGouCrypto.AesCbcEncryptHex($"{Guid}|0f607264fc6318a92b9e13c65db7cd3c|{Mac}|{Dev}|{dateTime}", LiteT2Key, LiteT2Iv);
            var t1 = KuGouCrypto.AesCbcEncryptHex($"|{dateTime}", LiteT1Key, LiteT1Iv);
            var key = KuGouCrypto.SignParamsKey(dateTime.ToString());
            var pk = KuGouCrypto.RsaRawEncrypt("{\"clienttime_ms\":" + dateTime + ",\"key\":\"" + encKey + "\"}");

            var json = "{\"plat\":1,\"support_multi\":1,\"t1\":\"" + t1 + "\",\"t2\":\"" + t2 + "\",\"clienttime_ms\":" + dateTime
                + ",\"mobile\":\"" + EscapeJson(mobileMasked) + "\",\"key\":\"" + key + "\",\"pk\":\"" + pk + "\",\"params\":\"" + encHex
                + "\",\"dfid\":\"" + Dfid + "\",\"dev\":\"" + Dev + "\",\"gitversion\":\"5f0b7c4\"}";

            var extra = new Dictionary<string, string>
            {
                ["support-calm"] = "1",
                ["User-Agent"] = "Android16-1070-11440-130-0-LOGIN-wifi",
            };
            var (body, setCookies, _, _) = await SendAsync(new RequestOptions("POST", LoginRetry, "/v7/login_by_verifycode", null,
                json, "android", false, false, false, extra, false));
            return ResolveSecu(body, encKey, Loc.Get("CsSvc.KgSmsLoginOk", "短信登录成功 userid={0}"));
        }

        // ================= password login =================

        public async Task<(bool Ok, string Token, string UserId, string Msg)> PwdLoginAsync(string username, string password)
        {
            var dateNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var plain = "{\"pwd\":\"" + EscapeJson(password) + "\",\"code\":\"\",\"clienttime_ms\":" + dateNow + "}";
            var (encHex, encKey) = KuGouCrypto.AesEncryptAuto(plain);
            var pk = KuGouCrypto.RsaRawEncrypt("{\"clienttime_ms\":" + dateNow + ",\"key\":\"" + encKey + "\"}");

            var json = "{\"plat\":1,\"support_multi\":1,\"clienttime_ms\":" + dateNow
                + ",\"t1\":\"" + PwdT1 + "\",\"t2\":\"" + PwdT2 + "\",\"t3\":\"" + PwdT3 + "\",\"dev\":\"" + Dev + "\",\"username\":\"" + EscapeJson(username)
                + "\",\"params\":\"" + encHex + "\",\"pk\":\"" + pk + "\"}";

            var extra = new Dictionary<string, string> { ["x-router"] = "login.user.kugou.com" };
            var (body, _, _, _) = await SendAsync(new RequestOptions("POST", Gateway, "/v9/login_by_pwd", null,
                json, "android", false, false, false, extra, false));
            return ResolveSecu(body, encKey, Loc.Get("CsSvc.KgPwdLoginOk", "密码登录成功 userid={0}"));
        }

        private (bool Ok, string Token, string UserId, string Msg) ResolveSecu(JsonElement? body, string encKey, string label)
        {
            if (body is null) return (false, "", "", Loc.Get("CsSvc.NetErr", "网络错误"));
            if (BodyStatus(body) == 1)
            {
                if (body.Value.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("secu_params", out var sp) && sp.ValueKind == JsonValueKind.String)
                {
                    try
                    {
                        var dec = KuGouCrypto.AesDecryptAuto(sp.GetString()!, encKey);
                        using var doc = JsonDocument.Parse(dec);
                        var d = doc.RootElement;
                        var token = Str(d, "token") ?? "";
                        var userid = Str(d, "userid") ?? "0";
                        if (!string.IsNullOrWhiteSpace(token))
                            return (true, token, userid, string.Format(label, userid));
                    }
                    catch { }
                    return (false, "", "", Loc.Get("CsSvc.KgTokenParseFail", "登录 token 解析失败"));
                }
                return (false, "", "", ReadErr(body) ?? Loc.Get("CsSvc.KgLoginFail", "登录失败"));
            }
            return (false, "", "", ReadErr(body) ?? Loc.Get("CsSvc.KgLoginFail", "登录失败"));
        }

        // ================= device registration (risk control) =================

        /// <summary>上一次设备注册接口的原始响应（诊断用）。</summary>
        public string LastRegisterErr = "";

        /// <summary>
        /// 调用 /risk/v3/r_register_dev 登记本机设备指纹，拿到 dfid。酷狗对 v5/url 做风控，
        /// 未登记设备直接返回 20028「本次请求需要验证」，表现为所有歌曲都无法播放。
        /// 协议照搬 KuGouMusicApi module/register_dev.js：指纹 JSON 用 playlistAesEncrypt 加密后
        /// 作为请求体，key/uid/token 用 lite RSA PKCS1 加密后作为 query 参数 p。
        /// </summary>
        public async Task<string?> RegisterDeviceAsync()
        {
            var fp = BuildFingerprintJson();
            var (aesKey, body) = KuGouCrypto.PlaylistAesEncrypt(fp);
            var uid = long.TryParse(UserId, out var u) ? u : 0;
            var p = KuGouCrypto.RsaPkcs1Encrypt(
                "{\"aes\":\"" + aesKey + "\",\"uid\":" + uid + ",\"token\":\"" + EscapeJson(Token ?? "") + "\"}");

            var (_, _, _, text) = await SendAsync(new RequestOptions("POST", RiskHost, "/risk/v3/r_register_dev",
                new Dictionary<string, string> { ["part"] = "1", ["platid"] = "1", ["p"] = p },
                body, "android", false, false, false, null, false));

            var raw = _lastBytes;
            var dfid = DecodeDfid(raw, text, aesKey);
            if (string.IsNullOrWhiteSpace(dfid))
            {
                LastRegisterErr = Truncate(text, 400);
                return null;
            }
            _registeredDfid = dfid!;
            Dfid = _registeredDfid;
            LastRegisterErr = "";
            return dfid;
        }

        /// <summary>确保本机已登记 dfid（并发去重），返回是否可用。</summary>
        private async Task<bool> EnsureRegisteredAsync()
        {
            if (!string.IsNullOrEmpty(_registeredDfid)) return true;
            _registerTask ??= RegisterDeviceAsync();
            var dfid = await _registerTask;
            _registerTask = null; // 失败时允许下次重试
            return !string.IsNullOrWhiteSpace(dfid);
        }

        /// <summary>注册响应是「原始密文字节」；Node 侧 res.body.toString('base64') 再解密。
        /// 这里依次尝试：字节转 Base64 → 明文 JSON，任一解出 dfid 即成功。</summary>
        private static string? DecodeDfid(byte[] raw, string text, string aesKey)
        {
            if (raw.Length > 0)
            {
                try
                {
                    var dec = KuGouCrypto.PlaylistAesDecrypt(Convert.ToBase64String(raw), aesKey);
                    var d = PickDfid(dec);
                    if (!string.IsNullOrWhiteSpace(d)) return d;
                }
                catch { }
            }
            var plain = PickDfid(text);
            return string.IsNullOrWhiteSpace(plain) ? null : plain;
        }

        private static string? PickDfid(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                var target = r.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : r;
                var dfid = Str(target, "dfid");
                return string.IsNullOrWhiteSpace(dfid) ? null : dfid;
            }
            catch { return null; }
        }

        private string BuildFingerprintJson()
        {
            var imei = System.Guid.NewGuid().ToString("N");
            var uuid = string.IsNullOrWhiteSpace(Guid) ? imei : Guid;
            return "{"
                + "\"availableRamSize\":4983533568,"
                + "\"availableRomSize\":48114719,"
                + "\"availableSDSize\":48114717,"
                + "\"basebandVer\":\"\","
                + "\"batteryLevel\":100,"
                + "\"batteryStatus\":3,"
                + "\"brand\":\"Redmi\","
                + "\"buildSerial\":\"unknown\","
                + "\"device\":\"marble\","
                + "\"imei\":\"" + EscapeJson(imei) + "\","
                + "\"imsi\":\"\","
                + "\"manufacturer\":\"Xiaomi\","
                + "\"uuid\":\"" + EscapeJson(uuid) + "\","
                + "\"accelerometer\":false,\"accelerometerValue\":\"\","
                + "\"gravity\":false,\"gravityValue\":\"\","
                + "\"gyroscope\":false,\"gyroscopeValue\":\"\","
                + "\"light\":false,\"lightValue\":\"\","
                + "\"magnetic\":false,\"magneticValue\":\"\","
                + "\"orientation\":false,\"orientationValue\":\"\","
                + "\"pressure\":false,\"pressureValue\":\"\","
                + "\"step_counter\":false,\"step_counterValue\":\"\","
                + "\"temperature\":false,\"temperatureValue\":\"\""
                + "}";
        }

        // ================= play url =================

        public async Task<string?> ResolvePlayUrlAsync(string hash, long albumId, long albumAudioId, int quality)
        {
            hash = hash.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(hash)) return null;

            // 1) classic v5/url (needs login cookie for VIP).
            var v5 = await V5UrlAsync(hash, albumId, albumAudioId, quality);
            if (!string.IsNullOrWhiteSpace(v5)) return v5;

            // 1b) 风控未通过（20028）时先登记设备指纹，再重试一次 v5/url。
            if (await EnsureRegisteredAsync())
            {
                var retry = await V5UrlAsync(hash, albumId, albumAudioId, quality);
                if (!string.IsNullOrWhiteSpace(retry)) return retry;
            }

            // 2) fallback v6/priv_url when logged in.
            if (!string.IsNullOrWhiteSpace(Token))
            {
                var v6 = await V6PrivUrlAsync(hash, albumAudioId, quality);
                if (!string.IsNullOrWhiteSpace(v6)) return v6;
            }
            return null;
        }

        private async Task<string?> V5UrlAsync(string hash, long albumId, long albumAudioId, int quality)
        {
            var module = new Dictionary<string, string>
            {
                ["album_id"] = albumId.ToString(),
                ["area_code"] = "1",
                ["hash"] = hash,
                ["ssa_flag"] = "is_fromtrack",
                ["version"] = "11430",
                ["page_id"] = "967177915",
                ["quality"] = quality.ToString(),
                ["album_audio_id"] = albumAudioId.ToString(),
                ["behavior"] = "play",
                ["pid"] = "411",
                ["cmd"] = "26",
                ["pidversion"] = "3001",
                ["IsFreePart"] = "0",
                ["ppage_id"] = "356753938,823673182,967485191",
                ["cdnBackup"] = "1",
                ["module"] = "",
                ["clientver"] = "11430",
            };
            // node's song_url.js sets notSign:true but request.js checks options.notSignature — they
            // don't match, so v5/url DOES carry an android signature (over params incl. the key).
            var (body, _, _, raw) = await SendAsync(new RequestOptions("GET", Gateway, "/v5/url", module,
                "", "android", true, false, false,
                new Dictionary<string, string> { ["x-router"] = "trackercdn.kugou.com" }, true));
            LastV5Url = LastUrl;
            var url = ExtractPlayUrl(body);
            if (url is null) { LastError = Truncate(raw, 400); LastV5Err = LastError; }
            return url;
        }

        private async Task<string?> V6PrivUrlAsync(string hash, long albumAudioId, int quality)
        {
            var clienttimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var trackerKey = KuGouCrypto.SignKey(hash, Mid, UserId, KuGouCrypto.LiteAppId);
            var token = Token;
            var userid = long.TryParse(UserId, out var ui) ? ui : 0;

            var resource = "{\"album_audio_id\":" + albumAudioId + ",\"collect_list_id\":\"3\",\"collect_time\":" + clienttimeMs
                + ",\"hash\":\"" + hash + "\",\"id\":0,\"page_id\":1,\"type\":\"audio\"}";
            var trackerParam = "{\"all_m\":1,\"auth\":\"\",\"is_free_part\":0,\"key\":\"" + trackerKey + "\",\"module_id\":0,\"need_climax\":1,\"need_xcdn\":1,\"open_time\":\"\",\"pid\":\"411\",\"pidversion\":\"3001\",\"priv_vip_type\":\"6\",\"viptoken\":\"\"}";
            var json = "{\"area_code\":\"1\",\"behavior\":\"play\",\"qualities\":[\"128\",\"320\",\"flac\",\"high\",\"multitrack\",\"viper_atmos\",\"viper_tape\",\"viper_clear\",\"super\"]"
                + ",\"resource\":" + resource
                + ",\"token\":\"" + token + "\""
                + ",\"tracker_param\":" + trackerParam
                + ",\"userid\":\"" + userid + "\",\"vip\":0}";

            var (body, _, _, raw) = await SendAsync(new RequestOptions("POST", Tracker, "/v6/priv_url", null,
                json, "android", false, false, false, null, false));
            LastV6Url = LastUrl;
            var url = ExtractPlayUrl(body);
            if (url is null) { LastError = Truncate(raw, 400); LastV6Err = LastError; }
            return url;
        }

        private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

        private static string? ExtractPlayUrl(JsonElement? body)
        {
            if (body is null) return null;
            var r = body.Value;
            if (r.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(err.GetString()))
                return null;
            if (r.TryGetProperty("data", out var data))
            {
                if (data.ValueKind == JsonValueKind.Array)
                    foreach (var e in data.EnumerateArray()) { var u = ReadUrl(e); if (IsUrl(u)) return u; }
                else if (data.ValueKind == JsonValueKind.Object)
                {
                    var u = ReadUrl(data);
                    if (IsUrl(u)) return u;
                    if (data.TryGetProperty("url_list", out var ul) && ul.ValueKind == JsonValueKind.Array)
                        foreach (var e in ul.EnumerateArray()) { var s = e.ValueKind == JsonValueKind.String ? e.GetString() : ReadUrl(e); if (IsUrl(s)) return s; }
                }
            }
            if (r.TryGetProperty("url", out var urlProp))
            {
                if (urlProp.ValueKind == JsonValueKind.Array)
                    foreach (var e in urlProp.EnumerateArray()) { var s = e.ValueKind == JsonValueKind.String ? e.GetString() : ReadUrl(e); if (IsUrl(s)) return s; }
                else if (urlProp.ValueKind == JsonValueKind.String && IsUrl(urlProp.GetString()))
                    return urlProp.GetString();
            }
            if (r.TryGetProperty("backupUrl", out var bu) && bu.ValueKind == JsonValueKind.Array)
                foreach (var e in bu.EnumerateArray()) { if (e.ValueKind == JsonValueKind.String && IsUrl(e.GetString())) return e.GetString(); }
            return null;
        }

        private static string? ReadUrl(JsonElement e)
            => e.ValueKind == JsonValueKind.String ? e.GetString() : Str(e, "url");

        private static bool IsUrl(string? s) => !string.IsNullOrWhiteSpace(s) && s.StartsWith("http", StringComparison.OrdinalIgnoreCase);

        // ================= lyrics =================

        public sealed record LyricResult(string Id, string AccessKey);

        public async Task<LyricResult?> SearchLyricAsync(string keyword, string hash, long duration)
        {
            var module = new Dictionary<string, string>
            {
                ["album_audio_id"] = "0",
                ["appid"] = KuGouCrypto.LiteAppId,
                ["clientver"] = KuGouCrypto.LiteClientVer,
                ["duration"] = duration.ToString(),
                ["hash"] = hash ?? "",
                ["keyword"] = keyword,
                ["lrctxt"] = "1",
                ["man"] = "no",
            };
            // node's search_lyric.js sets notSign:true, but request.js checks options.notSignature —
            // mismatch, so lyric search DOES carry an android signature (over the clear-default params).
            var (body, _, _, _) = await SendAsync(new RequestOptions("GET", LyricsHost, "/v1/search", module,
                "", "android", false, false, true, null, false));
            if (body is null || !body.Value.TryGetProperty("candidates", out var cands) || cands.ValueKind != JsonValueKind.Array) return null;
            foreach (var c in cands.EnumerateArray())
            {
                var id = Str(c, "id");
                var ak = Str(c, "accesskey");
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(ak)) return new LyricResult(id, ak);
            }
            return null;
        }

        /// <summary>Downloads LRC (fmt=lrc → base64 UTF-8 text) or KRC and returns raw lyric text.</summary>
        public async Task<string?> DownloadLyricAsync(string id, string accessKey, bool lrc = true)
        {
            var module = new Dictionary<string, string>
            {
                ["ver"] = "1",
                ["client"] = "android",
                ["id"] = id,
                ["accesskey"] = accessKey,
                ["fmt"] = lrc ? "lrc" : "krc",
                ["charset"] = "utf8",
            };
            var (body, _, _, _) = await SendAsync(new RequestOptions("GET", LyricsHost, "/download", module,
                "", "android", false, false, false, null, false));
            if (body is null || !body.Value.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                return null;
            var b64 = content.GetString();
            if (string.IsNullOrWhiteSpace(b64)) return null;
            try
            {
                if (lrc) return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                return KuGouCrypto.DecodeKrc(Convert.FromBase64String(b64));
            }
            catch { return null; }
        }

        // ================= helpers =================

        private static int BodyStatus(JsonElement? body)
        {
            if (body is null) return 0;
            return body.Value.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Number ? st.GetInt32() : 0;
        }

        private static string ReadErr(JsonElement? body)
        {
            if (body is null) return Loc.Get("CsSvc.NetErr", "网络错误");
            var r = body.Value;
            foreach (var k in new[] { "error", "err_msg", "message", "err_code" })
                if (r.TryGetProperty(k, out var e) && e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                    return e.GetString()!;
            return Loc.Get("CsSvc.ReqFail", "请求失败");
        }

        private static string EscapeJson(string s)
            => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
    }
}
