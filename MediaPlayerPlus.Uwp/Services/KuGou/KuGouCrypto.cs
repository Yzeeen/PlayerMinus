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
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace MediaPlayerPlus.Uwp.Services.KuGou
{
    /// <summary>
    /// Byte-for-byte port of KuGouMusicApi's util/crypto.js + util/util.js primitives that the
    /// concept-edition (lite) endpoints need. Everything here is plain .NET so it compiles for
    /// UWP and needs no external server. 照搬 WinUI3 Services/KuGou/KuGouCrypto.cs。
    /// </summary>
    internal static class KuGouCrypto
    {
        public const string LiteAppId = "3116";
        public const string LiteClientVer = "11440";
        public const string SrcAppId = "2919";

        // Signature salts (concept edition).
        public const string AndroidSignSalt = "LnT6xpN3khm36zse0QzvmgTZ3waWdRSA";
        public const string WebSignSalt = "NVPh5oo715z5DIWAeQlhMDsWXXQV4hwt";
        public const string SignKeySalt = "185672dd44712f60bb1736df5a377e82";

        // Concept-edition RSA public key (1024-bit, PKCS1 PEM) — used for raw-RSA "pk" in login and
        // PKCS1 "p" in register_dev.
        private const string LiteRsaPem =
            "-----BEGIN PUBLIC KEY-----\n" +
            "MIGfMA0GCSqGSIb3DQEBAQUAA4GNADCBiQKBgQDECi0Np2UR87scwrvTr72L6oO01rBbbBPriSDFPxr3Z5syug0O24QyQO8bg27+0+4kBzTBTBOZ/WWU0WryL1JSXRTXLgFVxtzIY41Pe7lPOgsfTCn5kZcvKhYKJesKnnJDNr5/abvTGf+rHG3YRwsCHcQ08/q6ifSioBszvb3QiwIDAQAB\n" +
            "-----END PUBLIC KEY-----";

        private const string Charset = "1234567890ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        private static readonly Random Rng = new();

        public static string Md5Hex(string data)
        {
            var bytes = MD5.HashData(Encoding.UTF8.GetBytes(data));
            return Convert.ToHexStringLower(bytes);
        }

        public static string Sha1Hex(string data)
            => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(data)));

        /// <summary>randomString(): uppercase alphanumeric of the given length.</summary>
        public static string RandomString(int len)
        {
            var c = new char[len];
            for (int i = 0; i < len; i++) c[i] = Charset[Rng.Next(Charset.Length)];
            return new string(c);
        }

        /// <summary>cryptoAesEncrypt(data, {key, iv}): UTF8 data, AES with ASCII key/iv, CBC, PKCS7 → hex ciphertext.</summary>
        public static string AesCbcEncryptHex(string data, string key, string iv)
        {
            using var aes = Aes.Create();
            aes.KeySize = key.Length * 8;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = Encoding.UTF8.GetBytes(key);
            aes.IV = Encoding.UTF8.GetBytes(iv);
            using var enc = aes.CreateEncryptor();
            var cipher = enc.TransformFinalBlock(Encoding.UTF8.GetBytes(data), 0, Encoding.UTF8.GetByteCount(data));
            return Convert.ToHexStringLower(cipher);
        }

        /// <summary>
        /// cryptoAesEncrypt(data) [no opt]: tempKey=randomString(16).lower, aesKey=MD5(tempKey)[0:32],
        /// iv=MD5(tempKey)[16:32] → returns (hexCipher, tempKey).
        /// </summary>
        public static (string Hex, string TempKey) AesEncryptAuto(string data)
        {
            var tempKey = RandomString(16).ToLowerInvariant();
            var md5 = Md5Hex(tempKey);
            var key = md5[..32];
            var iv = md5[16..32];
            return (AesCbcEncryptHex(data, key, iv), tempKey);
        }

        /// <summary>cryptoAesDecrypt(hex, tempKey): key=MD5(tempKey)[0:32], iv=MD5(tempKey)[16:32].</summary>
        public static string AesDecryptAuto(string hex, string tempKey)
        {
            var md5 = Md5Hex(tempKey);
            return AesCbcDecryptHex(hex, md5[..32], md5[16..32]);
        }

        public static string AesCbcDecryptHex(string hex, string key, string iv)
        {
            var cipher = Convert.FromHexString(hex);
            using var aes = Aes.Create();
            aes.KeySize = key.Length * 8;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = Encoding.UTF8.GetBytes(key);
            aes.IV = Encoding.UTF8.GetBytes(iv);
            using var dec = aes.CreateDecryptor();
            var plain = dec.TransformFinalBlock(cipher, 0, cipher.Length);
            return Encoding.UTF8.GetString(plain);
        }

        private static (BigInteger N, BigInteger E, int KeyLen) LiteRsaParams()
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(LiteRsaPem);
            var p = rsa.ExportParameters(false);
            // SPKI modulus/exponent are big-endian; .NET BigInteger is little-endian two's-complement.
            var n = new BigInteger(p.Modulus.Concat(new byte[] { 0x00 }).Reverse().ToArray());
            var e = new BigInteger(p.Exponent.Concat(new byte[] { 0x00 }).Reverse().ToArray());
            return (n, e, p.Modulus.Length);
        }

        /// <summary>
        /// cryptoRSAEncrypt(data): raw RSA — utf8 bytes zero-padded to key length, then m^e mod n,
        /// hex padded to keyLength*2, UPPERCASE. Used for the login "pk" parameter.
        /// </summary>
        public static string RsaRawEncrypt(string data)
        {
            var (n, e, keyLen) = LiteRsaParams();
            var bytes = Encoding.UTF8.GetBytes(data);
            var m = new BigInteger(bytes.Concat(new byte[] { 0x00 }).Reverse().ToArray());
            var c = BigInteger.ModPow(m, e, n);
            var cBytes = c.ToByteArray(isUnsigned: true, isBigEndian: true);
            var padded = new byte[keyLen];
            Array.Copy(cBytes, 0, padded, keyLen - cBytes.Length, Math.Min(cBytes.Length, keyLen));
            return Convert.ToHexStringLower(padded).ToUpperInvariant();
        }

        /// <summary>rsaEncrypt2(): RSA PKCS1 v1.5 encrypt → hex.</summary>
        public static string RsaPkcs1Encrypt(string data)
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(LiteRsaPem);
            var enc = rsa.Encrypt(Encoding.UTF8.GetBytes(data), RSAEncryptionPadding.Pkcs1);
            return Convert.ToHexStringLower(enc);
        }

        /// <summary>
        /// playlistAesEncrypt(data)：key=randomString(6).lower，AES key=MD5(key)[0:16]、
        /// iv=MD5(key)[16:32]，输出 Base64 密文。设备注册 (/risk/v3/r_register_dev) 用它加密指纹包。
        /// </summary>
        public static (string Key, string Base64) PlaylistAesEncrypt(string json)
        {
            var key = RandomString(6).ToLowerInvariant();
            var md5 = Md5Hex(key);
            var cipher = AesCbcEncryptBytes(Encoding.UTF8.GetBytes(json), md5[..16], md5[16..32]);
            return (key, Convert.ToBase64String(cipher));
        }

        /// <summary>playlistAesDecrypt(base64, key)：注册响应用同一 key 解出 dfid。</summary>
        public static string PlaylistAesDecrypt(string base64, string key)
        {
            var md5 = Md5Hex(key);
            var cipher = Convert.FromBase64String(base64);
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = Encoding.UTF8.GetBytes(md5[..16]);
            aes.IV = Encoding.UTF8.GetBytes(md5[16..32]);
            using var dec = aes.CreateDecryptor();
            var plain = dec.TransformFinalBlock(cipher, 0, cipher.Length);
            return Encoding.UTF8.GetString(plain);
        }

        private static byte[] AesCbcEncryptBytes(byte[] data, string key, string iv)
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = Encoding.UTF8.GetBytes(key);
            aes.IV = Encoding.UTF8.GetBytes(iv);
            using var enc = aes.CreateEncryptor();
            return enc.TransformFinalBlock(data, 0, data.Length);
        }

        /// <summary>signatureAndroidParams(params, data): MD5(salt + sortedKey=value + data + salt).</summary>
        public static string SignatureAndroid(IDictionary<string, string> params_, string data)
        {
            var str = AndroidSignSalt;
            var p = string.Concat(params_.OrderBy(k => k.Key, StringComparer.Ordinal)
                .Select(k => $"{k.Key}={k.Value}"));
            return Md5Hex(str + p + data + str);
        }

        /// <summary>signatureWebParams(params, data): MD5(webSalt + sortedKey=value + data + webSalt).</summary>
        public static string SignatureWeb(IDictionary<string, string> params_, string data)
        {
            var str = WebSignSalt;
            var p = string.Concat(params_.OrderBy(k => k.Key, StringComparer.Ordinal)
                .Select(k => $"{k.Key}={k.Value}"));
            return Md5Hex(str + p + data + str);
        }

        /// <summary>signKey(hash, mid, userid, appid): MD5(hash + salt + appid + mid + userid), lite salt.</summary>
        public static string SignKey(string hash, string mid, string userid, string appid)
            => Md5Hex($"{hash}{SignKeySalt}{appid ?? LiteAppId}{mid}{(string.IsNullOrEmpty(userid) ? "0" : userid)}");

        /// <summary>signParamsKey(data): MD5(appid + salt + clientver + data), lite.</summary>
        public static string SignParamsKey(string data)
            => Md5Hex($"{LiteAppId}{AndroidSignSalt}{LiteClientVer}{data}");

        /// <summary>calculateMid(str): decimal string of MD5(str) interpreted as a base-16 integer.</summary>
        public static string CalculateMid(string str)
        {
            var hex = Md5Hex(str);
            // Prepend '0' so BigInteger.Parse(HexNumber) does not interpret the MD5's high bit as a
            // sign (node's BigInt('0x'+hex) is always non-negative).
            var big = BigInteger.Parse("0" + hex, System.Globalization.NumberStyles.HexNumber);
            return big.ToString();
        }

        /// <summary>KRC lyric decode: skip 4 header bytes, XOR with key, then zlib inflate.</summary>
        public static string? DecodeKrc(byte[] bytes)
        {
            try
            {
                byte[] key = { 64, 71, 97, 119, 94, 50, 116, 71, 81, 54, 49, 45, 206, 210, 110, 105 };
                var body = bytes.Skip(4).ToArray();
                for (int i = 0; i < body.Length; i++)
                    body[i] ^= key[i % key.Length];
                using var ms = new System.IO.MemoryStream(body);
                using var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionMode.Decompress);
                using var sr = new System.IO.StreamReader(z, Encoding.UTF8);
                return sr.ReadToEnd();
            }
            catch
            {
                return null;
            }
        }
    }
}
