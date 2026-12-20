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
using System.Text.Json;
using Windows.Storage;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 应用级设置持久化（LocalSettings）。
    /// </summary>
    public static class SettingsStore
    {
        private static ApplicationDataContainer Local => ApplicationData.Current.LocalSettings;

        // ---- 播放行为（对齐 WinUI3 播放行为卡） ----
        /// <summary>自动下一首：关闭后一首播完即暂停（单曲循环除外）。</summary>
        public static bool AutoAdvance
        {
            get => Local.Values.TryGetValue("AutoAdvance", out var v) && v is bool b ? b : true;
            set => Local.Values["AutoAdvance"] = value;
        }

        /// <summary>启动时恢复上次播放的歌曲与进度（暂停状态）。</summary>
        public static bool RestoreLastSession
        {
            get => Local.Values.TryGetValue("RestoreLastSession", out var v) && v is bool b ? b : true;
            set => Local.Values["RestoreLastSession"] = value;
        }

        /// <summary>上次播放会话快照（JSON，见 <see cref="SessionSnapshot"/>）。</summary>
        public static string LastSession
        {
            get => Local.Values.TryGetValue("LastSession", out var v) && v is string s ? s : "";
            set => Local.Values["LastSession"] = value;
        }

        /// <summary>上次会话使用的文件访问令牌（用于替换时归还旧令牌）。</summary>
        public static string SessionFileToken
        {
            get => Local.Values.TryGetValue("SessionFileToken", out var v) && v is string s ? s : "";
            set => Local.Values["SessionFileToken"] = value;
        }

        /// <summary>会话快照 DTO（保存整个播放队列 + 当前索引 + 进度）。</summary>
        public sealed class SessionSnapshot
        {
            /// <summary>上次的播放队列（顺序即队列顺序，随机模式保存的是洗好的顺序）。</summary>
            public System.Collections.Generic.List<SessionItem> Queue { get; set; } = new();

            /// <summary>上次正在播的曲目在队列中的索引。</summary>
            public int Index { get; set; }

            public long PositionMs { get; set; }

            // ---- 旧版（单曲快照）字段，仅用于读取历史数据 ----
            public string? Title { get; set; }
            public string? Artist { get; set; }
            public string? CoverUri { get; set; }
            public string? CloudProviderId { get; set; }
            public string? CloudSongId { get; set; }
            public string? RemoteUri { get; set; }
            public string? FileToken { get; set; }
        }

        /// <summary>会话快照里的一首曲目：只存能重建播放请求的最小信息。</summary>
        public sealed class SessionItem
        {
            public string Title { get; set; } = "";
            public string? Artist { get; set; }
            public string? CoverUri { get; set; }
            public string? Path { get; set; }
            public string? RemoteUri { get; set; }
            public string? CloudProviderId { get; set; }
            public string? CloudSongId { get; set; }
        }

        public static SessionSnapshot? LoadSession()
        {
            var raw = LastSession;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            try { return JsonSerializer.Deserialize<SessionSnapshot>(raw); }
            catch { return null; }
        }

        public static void SaveSession(SessionSnapshot snapshot)
        {
            try { LastSession = JsonSerializer.Serialize(snapshot); }
            catch { }
        }

        public static void ClearSession()
        {
            Local.Values.Remove("LastSession");
            Local.Values.Remove("SessionFileToken");
        }

        /// <summary>默认播放模式（PlaybackMode 枚举值）；启动时应用到播放引擎。</summary>
        public static int DefaultPlaybackMode
        {
            get => Local.Values.TryGetValue("DefaultPlaybackMode", out var v) && v is int i ? i : 0;
            set => Local.Values["DefaultPlaybackMode"] = value;
        }

        /// <summary>音乐页视图模式（对齐 WinUI3：0列表/1详细信息/2小图标/3中图标/4大图标/5平铺/6内容）。</summary>
        public static int MusicViewMode
        {
            get => Local.Values.TryGetValue("MusicViewMode", out var v) && v is int i ? i : 0;
            set => Local.Values["MusicViewMode"] = value;
        }

        /// <summary>音乐页分组/排序模式（0无/1按专辑/2按艺术家/3 A-Z/4 时间/5 大小）。</summary>
        public static int MusicGroupMode
        {
            get => Local.Values.TryGetValue("MusicGroupMode", out var v) && v is int i ? i : 0;
            set => Local.Values["MusicGroupMode"] = value;
        }

        /// <summary>音乐页是否倒序排列（分组下拉框左侧按钮）。</summary>
        public static bool MusicSortDescending
        {
            get => Local.Values.TryGetValue("MusicSortDescending", out var v) && v is bool b ? b : false;
            set => Local.Values["MusicSortDescending"] = value;
        }

        /// <summary>侧边栏宽度（像素），可拖动调整，默认 200。</summary>
        public static double SidebarWidth
        {
            get => Local.Values.TryGetValue("SidebarWidth", out var v) && v is double d ? d : 200d;
            set => Local.Values["SidebarWidth"] = value;
        }

        // ---- 歌词设置（对齐 WinUI3 SettingsPage 歌词设置卡） ----
        /// <summary>在线歌词来源：0 自动（按曲目来源，本地默认酷狗）/ 1 酷狗 / 2 网易云。</summary>
        public static int LyricsSource
        {
            get => Local.Values.TryGetValue("LyricsSource", out var v) && v is int i ? i : 0;
            set => Local.Values["LyricsSource"] = value;
        }

        /// <summary>是否显示翻译（附加歌词子行）。</summary>
        public static bool LyricsShowTranslation
        {
            get => Local.Values.TryGetValue("LyricsShowTranslation", out var v) && v is bool b ? b : true;
            set => Local.Values["LyricsShowTranslation"] = value;
        }

        /// <summary>云歌词优先：有 CloudSongId 的曲目先取在线歌词，失败再回退本地/内嵌。</summary>
        public static bool LyricsPreferCloud
        {
            get => Local.Values.TryGetValue("LyricsPreferCloud", out var v) && v is bool b ? b : false;
            set => Local.Values["LyricsPreferCloud"] = value;
        }

        /// <summary>歌词基础字号（DIP）。</summary>
        public static int LyricsFontSize
        {
            get => Local.Values.TryGetValue("LyricsFontSize", out var v) && v is int i ? i : 17;
            set => Local.Values["LyricsFontSize"] = value;
        }

        /// <summary>歌词行距（每行下方额外间距 DIP）。</summary>
        public static int LyricsLineSpacing
        {
            get => Local.Values.TryGetValue("LyricsLineSpacing", out var v) && v is int i ? i : 10;
            set => Local.Values["LyricsLineSpacing"] = value;
        }

        /// <summary>歌词页顶部是否显示封面。</summary>
        public static bool LyricsShowCover
        {
            get => Local.Values.TryGetValue("LyricsShowCover", out var v) && v is bool b ? b : false;
            set => Local.Values["LyricsShowCover"] = value;
        }

        /// <summary>歌词封面尺寸（方块边长 DIP）。</summary>
        public static int LyricsCoverSize
        {
            get => Local.Values.TryGetValue("LyricsCoverSize", out var v) && v is int i ? i : 160;
            set => Local.Values["LyricsCoverSize"] = value;
        }

        /// <summary>歌词页背景：0 纯色 / 1 封面毛玻璃 / 2 封面主题渐变（取封面主题色铺对角渐变）。</summary>
        public static int LyricsBackground
        {
            get => Local.Values.TryGetValue("LyricsBackground", out var v) && v is int i ? i : 0;
            set => Local.Values["LyricsBackground"] = value;
        }

        /// <summary>界面亚克力（窗口背景、卡片、播放栏、标题栏）总开关，默认开启。</summary>
        public static bool AcrylicEnabled
        {
            get => Local.Values.TryGetValue("AcrylicEnabled", out var v) && v is bool b ? b : true;
            set => Local.Values["AcrylicEnabled"] = value;
        }

        /// <summary>歌词页是否单独使用亚克力背景，默认开启（关闭时走原有封面毛玻璃/纯色逻辑）。</summary>
        public static bool LyricsAcrylicEnabled
        {
            get => Local.Values.TryGetValue("LyricsAcrylicEnabled", out var v) && v is bool b ? b : true;
            set => Local.Values["LyricsAcrylicEnabled"] = value;
        }

        /// <summary>音频频谱背景：是否启用（独立于视频动态背景，可同时开启）。</summary>
        public static bool SpectrumEnabled
        {
            get => Local.Values.TryGetValue("SpectrumEnabled", out var v) && v is bool b && b;
            set => Local.Values["SpectrumEnabled"] = value;
        }

        /// <summary>云音乐音质：0 自动 / 1 标准 / 2 高品质 / 3 无损。</summary>
        public static int CloudQuality
        {
            get => Local.Values.TryGetValue("CloudQuality", out var v) && v is int i ? i : 0;
            set => Local.Values["CloudQuality"] = value;
        }

        /// <summary>频谱样式：0 竖条 / 1 细柱 / 2 镜像。</summary>
        public static int SpectrumStyle
        {
            get => Local.Values.TryGetValue("SpectrumStyle", out var v) && v is int i ? i : 0;
            set => Local.Values["SpectrumStyle"] = value;
        }

        /// <summary>频谱自定义颜色（#RRGGBB）；空串表示跟随系统强调色。</summary>
        public static string SpectrumColor
        {
            get => Local.Values.TryGetValue("SpectrumColor", out var v) && v is string s ? s : "";
            set => Local.Values["SpectrumColor"] = value ?? "";
        }

        /// <summary>频谱最大高度占窗口高度的百分比。</summary>
        public static double SpectrumHeight
        {
            get => Local.Values.TryGetValue("SpectrumHeight", out var v) && v is double d ? d : 32;
            set => Local.Values["SpectrumHeight"] = value;
        }

        /// <summary>视频动态背景：是否启用（需先选中一个视频文件）。</summary>
        public static bool VideoBackdropEnabled
        {
            get => Local.Values.TryGetValue("VideoBackdropEnabled", out var v) && v is bool b && b;
            set => Local.Values["VideoBackdropEnabled"] = value;
        }

        /// <summary>视频动态背景：FutureAccessList 令牌（包外文件需长期访问权限）。</summary>
        public static string VideoBackdropToken
        {
            get => Local.Values.TryGetValue("VideoBackdropToken", out var v) && v is string s ? s : "";
            set => Local.Values["VideoBackdropToken"] = value;
        }

        /// <summary>视频动态背景：所选文件名（仅用于设置页回显）。</summary>
        public static string VideoBackdropName
        {
            get => Local.Values.TryGetValue("VideoBackdropName", out var v) && v is string s ? s : "";
            set => Local.Values["VideoBackdropName"] = value;
        }

        /// <summary>视频动态背景的不透明度百分比（5–100）。</summary>
        public static double VideoBackdropOpacity
        {
            get => Local.Values.TryGetValue("VideoBackdropOpacity", out var v) && v is double d ? d : 40;
            set => Local.Values["VideoBackdropOpacity"] = value;
        }
        /// <summary>开始菜单磁贴是否显示正在播放的曲目（封面 + 歌名/歌手），默认开启。</summary>
        public static bool TileNowPlayingEnabled
        {
            get => Local.Values.TryGetValue("TileNowPlayingEnabled", out var v) && v is bool b ? b : true;
            set => Local.Values["TileNowPlayingEnabled"] = value;
        }

        /// <summary>
        /// 界面语言：空字符串表示跟随系统，否则为 BCP-47 语言标签（zh-CN / en-US / fr-FR / de-DE / ja-JP）。
        /// UWP 的资源语言在进程启动时解析，故切换后需重启应用生效。
        /// </summary>
        public static string Language
        {
            get => Local.Values.TryGetValue("Language", out var v) && v is string s ? s : "";
            set => Local.Values["Language"] = value;
        }

        /// <summary>应用主题：0 跟随系统 / 1 深色 / 2 浅色。</summary>
        public static int AppThemeMode
        {
            get => Local.Values.TryGetValue("AppThemeMode", out var v) && v is int i ? i : 0;
            set => Local.Values["AppThemeMode"] = value;
        }

        /// <summary>亚克力配色：0 跟随系统 / 1 深色 / 2 浅色。</summary>
        public static int AcrylicThemeMode
        {
            get => Local.Values.TryGetValue("AcrylicThemeMode", out var v) && v is int i ? i : 0;
            set => Local.Values["AcrylicThemeMode"] = value;
        }

        /// <summary>深色配色的蒙层不透明度（0–1）。</summary>
        public static double AcrylicDarkTintOpacity
        {
            get => Local.Values.TryGetValue("AcrylicDarkTintOpacity", out var v) && v is double d ? d : 0.30;
            set => Local.Values["AcrylicDarkTintOpacity"] = value;
        }

        /// <summary>深色配色的亮度层不透明度（0–1）。</summary>
        public static double AcrylicDarkLuminosity
        {
            get => Local.Values.TryGetValue("AcrylicDarkLuminosity", out var v) && v is double d ? d : 0.55;
            set => Local.Values["AcrylicDarkLuminosity"] = value;
        }

        /// <summary>浅色配色的蒙层不透明度（0–1）。</summary>
        public static double AcrylicLightTintOpacity
        {
            get => Local.Values.TryGetValue("AcrylicLightTintOpacity", out var v) && v is double d ? d : 0.30;
            set => Local.Values["AcrylicLightTintOpacity"] = value;
        }

        /// <summary>浅色配色的亮度层不透明度（0–1）。</summary>
        public static double AcrylicLightLuminosity
        {
            get => Local.Values.TryGetValue("AcrylicLightLuminosity", out var v) && v is double d ? d : 0.70;
            set => Local.Values["AcrylicLightLuminosity"] = value;
        }

        // ---- 云音乐（照搬 WinUI3：酷狗概念版 C# 直连 + 网易云） ----
        /// <summary>默认云服务商 id（kugou / netease）。</summary>
        public static string DefaultCloudProvider
        {
            get => Local.Values.TryGetValue("DefaultCloudProvider", out var v) && v is string s && !string.IsNullOrWhiteSpace(s) ? s : "kugou";
            set => Local.Values["DefaultCloudProvider"] = value;
        }

        // ---- 云搜索记录（切页返回自动重搜 + 历史列表，两个独立开关） ----
        /// <summary>切回云音乐页时，自动重搜上次的关键词。</summary>
        public static bool CloudSearchAutoRestore
        {
            get => Local.Values.TryGetValue("CloudSearchAutoRestore", out var v) && v is bool b ? b : true;
            set => Local.Values["CloudSearchAutoRestore"] = value;
        }

        /// <summary>记录搜索关键词历史（搜索栏下方那排胶囊靠它）。</summary>
        public static bool CloudSearchRecordHistory
        {
            get => Local.Values.TryGetValue("CloudSearchRecordHistory", out var v) && v is bool b ? b : true;
            set => Local.Values["CloudSearchRecordHistory"] = value;
        }

        /// <summary>两个开关全关时，连"上次关键词"也不留（不落任何搜索痕迹）。</summary>
        private static bool CloudSearchAnyEnabled => CloudSearchAutoRestore || CloudSearchRecordHistory;

        /// <summary>上次搜索的关键词（切走再回来时自动重搜它）。</summary>
        public static string LastCloudSearch
        {
            get => Local.Values.TryGetValue("LastCloudSearch", out var v) && v is string s ? s : "";
            set => Local.Values["LastCloudSearch"] = value;
        }

        /// <summary>上次搜索使用的服务商 id，用于回到云音乐页时对齐下拉框。</summary>
        public static string LastCloudSearchProvider
        {
            get => Local.Values.TryGetValue("LastCloudSearchProvider", out var v) && v is string s ? s : "";
            set => Local.Values["LastCloudSearchProvider"] = value;
        }

        private const int MaxCloudSearchHistory = 10;

        /// <summary>搜索关键词历史（新的在前，最多 10 条）；关掉"记录历史"时为空。</summary>
        public static System.Collections.Generic.List<string> GetCloudSearchHistory()
        {
            var list = new System.Collections.Generic.List<string>();
            if (!CloudSearchRecordHistory)
                return list;
            var raw = Local.Values.TryGetValue("CloudSearchHistory", out var v) && v is string s ? s : "";
            if (string.IsNullOrWhiteSpace(raw))
                return list;
            foreach (var line in raw.Split('\n'))
            {
                var kw = line.Trim();
                if (kw.Length > 0 && !list.Contains(kw))
                    list.Add(kw);
            }
            return list;
        }

        private static void SaveCloudSearchHistory(System.Collections.Generic.IEnumerable<string> items)
        {
            var sb = new System.Text.StringBuilder();
            int count = 0;
            foreach (var kw in items)
            {
                if (string.IsNullOrWhiteSpace(kw)) continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(kw.Trim());
                if (++count >= MaxCloudSearchHistory) break;
            }
            Local.Values["CloudSearchHistory"] = sb.ToString();
        }

        /// <summary>
        /// 记录一次云搜索。两个开关独立生效：
        /// - 自动重搜：只写"上次关键词"，不写历史列表；
        /// - 记录历史：写历史列表（同时也会写"上次关键词"，两件都开时共用一次写入）；
        /// - 两个都关：什么也不落。
        /// </summary>
        public static void RecordCloudSearch(string keyword, string providerId)
        {
            var kw = (keyword ?? "").Trim();
            if (kw.Length == 0 || !CloudSearchAnyEnabled)
                return;

            LastCloudSearch = kw;
            LastCloudSearchProvider = providerId ?? "";

            if (!CloudSearchRecordHistory)
                return;

            var list = GetCloudSearchHistory();
            list.RemoveAll(x => string.Equals(x, kw, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, kw);
            SaveCloudSearchHistory(list);
        }

        /// <summary>清空搜索记录（含"上次搜索"，之后不再自动重搜）。</summary>
        public static void ClearCloudSearchHistory()
        {
            Local.Values.Remove("CloudSearchHistory");
            Local.Values.Remove("LastCloudSearch");
            Local.Values.Remove("LastCloudSearchProvider");
        }

        /// <summary>酷狗概念版登录 token（QR/账号登录成功后的 cookie）。</summary>
        public static string KuGouToken
        {
            get => Local.Values.TryGetValue("KuGouToken", out var v) && v is string s ? s : "";
            set => Local.Values["KuGouToken"] = value;
        }

        public static string KuGouUserId
        {
            get => Local.Values.TryGetValue("KuGouUserId", out var v) && v is string s ? s : "";
            set => Local.Values["KuGouUserId"] = value;
        }

        /// <summary>酷狗稳定设备标识（C# 直连，登录/播放绑定一致设备）。</summary>
        public static string KuGouDeviceGuid
        {
            get => Local.Values.TryGetValue("KuGouDeviceGuid", out var v) && v is string s ? s : "";
            set => Local.Values["KuGouDeviceGuid"] = value;
        }

        public static string KuGouDeviceDev
        {
            get => Local.Values.TryGetValue("KuGouDeviceDev", out var v) && v is string s ? s : "";
            set => Local.Values["KuGouDeviceDev"] = value;
        }

        /// <summary>酷狗风控设备指纹 dfid（由 /risk/v3/r_register_dev 登记后写入）。
        /// 缺它时 v5/url 会返回 20028「本次请求需要验证」，表现为歌曲无法播放。</summary>
        public static string KuGouDfid
        {
            get => Local.Values.TryGetValue("KuGouDfid", out var v) && v is string s ? s : "";
            set => Local.Values["KuGouDfid"] = value;
        }

        /// <summary>网易云登录 cookie（MUSIC_U 等），用于解析已授权/VIP 播放 URL。</summary>
        /// <summary>歌词页右侧评论栏是否展开（默认收起）。</summary>
        public static bool LyricsCommentsOpen
        {
            get => Local.Values.TryGetValue("LyricsCommentsOpen", out var v) && v is bool b && b;
            set => Local.Values["LyricsCommentsOpen"] = value;
        }

        public static string NeteaseCookie
        {
            get => Local.Values.TryGetValue("NeteaseCookie", out var v) && v is string s ? s : "";
            set => Local.Values["NeteaseCookie"] = value;
        }

        public static string NeteaseUserId
        {
            get => Local.Values.TryGetValue("NeteaseUserId", out var v) && v is string s ? s : "";
            set => Local.Values["NeteaseUserId"] = value;
        }

        public static string NeteaseNickname
        {
            get => Local.Values.TryGetValue("NeteaseNickname", out var v) && v is string s ? s : "";
            set => Local.Values["NeteaseNickname"] = value;
        }

        /// <summary>自定义扫描目录的 FutureAccessList 令牌，每行一个（行首同时存显示名，以 \u001f 分隔）。</summary>
        public static string CustomScanFolderTokens
        {
            get => Local.Values.TryGetValue("CustomScanFolderTokens", out var v) && v is string s ? s : "";
            set => Local.Values["CustomScanFolderTokens"] = value;
        }

        /// <summary>解析自定义扫描目录为 (显示名, 令牌) 列表。</summary>
        public static System.Collections.Generic.List<(string Name, string Token)> GetScanFolders()
        {
            var list = new System.Collections.Generic.List<(string, string)>();
            var raw = CustomScanFolderTokens;
            if (string.IsNullOrWhiteSpace(raw)) return list;
            foreach (var line in raw.Split('\n'))
            {
                var parts = line.Split('\u001f');
                if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    list.Add((parts[0], parts[1]));
            }
            return list;
        }

        public static void SetScanFolders(System.Collections.Generic.IEnumerable<(string Name, string Token)> folders)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var (name, token) in folders)
            {
                if (string.IsNullOrWhiteSpace(token)) continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(name).Append('\u001f').Append(token);
            }
            CustomScanFolderTokens = sb.ToString();
        }

        // ---------------- 设置页卡片折叠状态（按卡片键持久化） ----------------

        public static bool GetSectionExpanded(string key)
            => Local.Values["settings.section." + key] is bool b && b;

        public static void SetSectionExpanded(string key, bool expanded)
            => Local.Values["settings.section." + key] = expanded;

        // ---------------- 均衡器 ----------------

        /// <summary>均衡器总开关：开启后本地音频走 AudioGraph + EqualizerEffectDefinition。</summary>
        public static bool EqualizerEnabled
        {
            get => Local.Values.TryGetValue("EqualizerEnabled", out var v) && v is bool b && b;
            set => Local.Values["EqualizerEnabled"] = value;
        }

        /// <summary>10 段增益（dB），逗号分隔；空表示全 0。</summary>
        public static string EqualizerGains
        {
            get => Local.Values.TryGetValue("EqualizerGains", out var v) && v is string s ? s : "";
            set => Local.Values["EqualizerGains"] = value;
        }

        /// <summary>当前选中的预设索引（0 = 自定义/平坦起点）。</summary>
        public static int EqualizerPreset
        {
            get => Local.Values.TryGetValue("EqualizerPreset", out var v) && v is int i ? i : 0;
            set => Local.Values["EqualizerPreset"] = value;
        }

        // ---------------- 高级效果（混响） ----------------

        public static bool ReverbEnabled
        {
            get => Local.Values.TryGetValue("ReverbEnabled", out var v) && v is bool b && b;
            set => Local.Values["ReverbEnabled"] = value;
        }

        /// <summary>房间大小 0–100。</summary>
        public static int ReverbRoom
        {
            get => Local.Values.TryGetValue("ReverbRoom", out var v) && v is int i ? Math.Clamp(i, 0, 100) : 45;
            set => Local.Values["ReverbRoom"] = Math.Clamp(value, 0, 100);
        }

        /// <summary>混响湿声比例 0–100。</summary>
        public static int ReverbWet
        {
            get => Local.Values.TryGetValue("ReverbWet", out var v) && v is int i ? Math.Clamp(i, 0, 100) : 25;
            set => Local.Values["ReverbWet"] = Math.Clamp(value, 0, 100);
        }
    }
}
