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
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 网易云客户端内直连（weapi）：本地完成 AES 双层 + RSA 签名，直接 POST https://music.163.com/weapi/*，
    /// 不再依赖任何第三方部署实例。Cookie 用 CookieContainer 维护，登录后回写 SettingsStore.NeteaseCookie。
    /// 常量为 NeteaseCloudMusicApi（Binaryify）的公开实现：presetKey / iv / RSA 模数与指数。
    /// </summary>
    public static class NeteaseWebApi
    {
        public const string Origin = "https://music.163.com";

        private const string PresetKey = "0CoJUm6Qyw8W8jud";
        private const string Iv = "0102030405060708";
        private const string RsaModulus =
            "00e0b509f6259df8642dbc35662901477df22677ec152b5ff68ace615bb7b725152b3ab17a876aea8a5aa76d2e417629ec" +
            "4ee341f56135fccf695280104e0312ecbda92557c93870114af6c9d05c4f7f0c3685b7a46bee255932575cce10b424d8" +
            "13cfe4875d3e82047b97ddef52741d546b8e289dc6935b3ece0462db0a22b8e7";
        private const string RsaExponent = "010001";
        private const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36";

        private static readonly CookieContainer Cookies = new CookieContainer();
        private static readonly HttpClient Http = CreateHttp();
        private static readonly object CookieLock = new object();

        private static HttpClient CreateHttp()
        {
            var handler = new HttpClientHandler
            {
                CookieContainer = Cookies,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                UseCookies = true,
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", Origin + "/");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", Origin);
            return client;
        }

        /// <summary>把 SettingsStore 里保存的 cookie 串灌进容器（进程内只灌一次即可）。</summary>
        public static void SeedFromSettings()
        {
            lock (CookieLock)
            {
                var raw = SettingsStore.NeteaseCookie;
                if (string.IsNullOrWhiteSpace(raw))
                    return;
                foreach (var pair in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq <= 0)
                        continue;
                    var name = pair[..eq].Trim();
                    var value = pair[(eq + 1)..].Trim();
                    if (name.Length == 0)
                        continue;
                    try { Cookies.Add(new Uri(Origin), new Cookie(name, value) { Domain = ".music.163.com", Path = "/" }); }
                    catch { /* 非法 cookie 名忽略 */ }
                }
            }
        }

        /// <summary>登录后用容器里的 cookie 覆盖 SettingsStore.NeteaseCookie。</summary>
        public static string ExportCookies()
        {
            lock (CookieLock)
            {
                var list = Cookies.GetCookies(new Uri(Origin));
                var sb = new StringBuilder();
                foreach (Cookie c in list)
                {
                    if (string.IsNullOrEmpty(c.Name) || string.IsNullOrEmpty(c.Value))
                        continue;
                    if (sb.Length > 0)
                        sb.Append("; ");
                    sb.Append(c.Name).Append('=').Append(c.Value);
                }
                var text = sb.ToString();
                if (!string.IsNullOrEmpty(text))
                    SettingsStore.NeteaseCookie = text;
                return text;
            }
        }

        public static string CsrfToken()
        {
            lock (CookieLock)
            {
                var c = Cookies.GetCookies(new Uri(Origin))["__csrf"];
                return c?.Value ?? "";
            }
        }

        /// <summary>weapi POST：payload 会被序列化后双层 AES，再 RSA 加密随机密钥。</summary>
        public static async Task<JsonElement?> PostAsync(string path, Dictionary<string, object?> payload)
        {
            try
            {
                SeedFromSettings();
                if (!payload.ContainsKey("csrf_token"))
                    payload["csrf_token"] = CsrfToken();

                var json = JsonSerializer.Serialize(payload);
                var secretKey = RandomKey(16);
                var paramsCipher = AesBase64(
                    Encoding.UTF8.GetBytes(AesBase64(Encoding.UTF8.GetBytes(json), PresetKey)),
                    secretKey);
                var encSecKey = RsaEncrypt(Reverse(secretKey));

                var body = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["params"] = paramsCipher,
                    ["encSecKey"] = encSecKey,
                });

                using var req = new HttpRequestMessage(HttpMethod.Post, Origin + path) { Content = body };
                req.Headers.TryAddWithoutValidation("Referer", Origin + "/");
                using var resp = await Http.SendAsync(req).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return null;
                var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(text);
                return doc.RootElement.Clone();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>GET 兜底（少数组件用 GET 更稳，如二维码渲染）。</summary>
        public static async Task<JsonElement?> GetJsonAsync(string absoluteUrl)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, absoluteUrl);
                req.Headers.TryAddWithoutValidation("Referer", Origin + "/");
                using var resp = await Http.SendAsync(req).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return null;
                var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(text);
                return doc.RootElement.Clone();
            }
            catch
            {
                return null;
            }
        }

        // ---------------- 加密原语 ----------------

        private static string RandomKey(int len)
        {
            const string pool = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            var buf = new char[len];
            for (int i = 0; i < len; i++)
                buf[i] = pool[RandomNumberGenerator.GetInt32(pool.Length)];
            return new string(buf);
        }

        private static string Reverse(string s)
        {
            var chars = s.ToCharArray();
            Array.Reverse(chars);
            return new string(chars);
        }

        private static string AesBase64(byte[] data, string key)
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = Encoding.UTF8.GetBytes(key);
            aes.IV = Encoding.UTF8.GetBytes(Iv);
            using var encryptor = aes.CreateEncryptor();
            var cipher = encryptor.TransformFinalBlock(data, 0, data.Length);
            return Convert.ToBase64String(cipher);
        }

        /// <summary>RSA 裸模幂（NeteaseCloudMusicApi 的 rsaEncrypt：文本字节 → modPow → 定长 256 hex 小写）。</summary>
        private static string RsaEncrypt(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var input = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
            var modulus = BigInteger.Parse("0" + RsaModulus, System.Globalization.NumberStyles.HexNumber);
            var exponent = BigInteger.Parse("0" + RsaExponent, System.Globalization.NumberStyles.HexNumber);
            var output = BigInteger.ModPow(input, exponent, modulus);
            var outBytes = output.ToByteArray(isUnsigned: true, isBigEndian: true);

            var pad = new byte[Math.Max(0, 128 - outBytes.Length)];
            var full = new byte[pad.Length + outBytes.Length];
            Buffer.BlockCopy(outBytes, 0, full, pad.Length, outBytes.Length);
            return Convert.ToHexString(full).ToLowerInvariant();
        }
    }
}
