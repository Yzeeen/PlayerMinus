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
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 界面外观：按设置切换亚克力/透明表面刷子。
    /// 卡片与播放栏统一引用 CardBackgroundFillColorDefaultBrush，替换该资源即可整体变化。
    /// </summary>
    public static class AppearanceService
    {
        /// <summary>外观相关设置变化（低性能采样间隔等），Shell 据此重建背景与定时器。</summary>
        public static event Action? Changed;

        private static SolidColorBrush? _backdropSolid;
        private static SolidColorBrush? _surfaceSolid;
        private static bool _solidIsLight;
        private static string? _lastApplyKey;

        public static void Apply()
        {
            var res = Application.Current?.Resources;
            if (res is null) return;

            var acrylic = SettingsStore.AcrylicEnabled;
            var light = IsLightSurface();

            // 启动时 App.OnLaunched 与 Shell.OnLoaded 会各调一次；参数没变就复用现有刷子，
            // 免得为了同一套颜色再建一遍 AcrylicBrush 并触发整窗重排。
            var key = $"{acrylic}|{light}|{SettingsStore.AcrylicDarkTintOpacity}|{SettingsStore.AcrylicLightTintOpacity}|{SettingsStore.AcrylicDarkLuminosity}|{SettingsStore.AcrylicLightLuminosity}";
            if (key == _lastApplyKey && res.ContainsKey("AppBackdropBrush"))
            {
                ApplyCardBackground(acrylic, light);
                return;
            }
            _lastApplyKey = key;

            res["AppBackdropBrush"] = CreateBackdrop();

            // 卡片始终使用高透明蒙层（90% 透明），跟随开关只为保持一致性
            res["CardBackgroundFillColorDefaultBrush"] = acrylic
                ? new SolidColorBrush(Color.FromArgb(0x1A, 0x10, 0x10, 0x10))
                : GetSolidSurface(light);

            // 卡片内的图标徽章：亚克力时用半透明亮块，纯色时回到实心底
            res["ControlFillColorSecondaryBrush"] = acrylic
                ? new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF))
                : new SolidColorBrush(light
                    ? Color.FromArgb(255, 0xED, 0xED, 0xED)
                    : Color.FromArgb(255, 0x2B, 0x2B, 0x2B));

            res["NavigationViewContentBackground"] = new SolidColorBrush(Colors.Transparent);
            res["NavigationViewContentGridBorderBrush"] = new SolidColorBrush(Colors.Transparent);

            ApplyCardBackground(acrylic, light);
        }

        /// <summary>卡片底色：亚克力时完全透明（不额外加色），纯色时深色 2% 白 / 浅色 5% 黑。</summary>
        private static void ApplyCardBackground(bool acrylic, bool light)
        {
            var color = acrylic
                ? Color.FromArgb(0, 0, 0, 0)
                : light ? Color.FromArgb(0x0C, 0, 0, 0) : Color.FromArgb(0x05, 0xFF, 0xFF, 0xFF);

            if (Application.Current?.Resources is not { } res) return;
            // 用可变刷子而非替换对象，颜色改动即时传到所有已绑定的卡片
            if (res.TryGetValue("MediaCardBackgroundBrush", out var existing) && existing is SolidColorBrush brush)
                brush.Color = color;
            else
                res["MediaCardBackgroundBrush"] = new SolidColorBrush(color);
        }

        /// <summary>窗口根背景刷子（亚克力或纯色），Shell 与 NavView 共用。</summary>
        public static Brush CreateBackdrop()
        {
            if (SettingsStore.AcrylicEnabled)
                return CreateAcrylicNow();
            // 纯色底按当前主题取白/深灰；缓存按明暗失效，避免切主题后仍沿用旧颜色
            return GetSolidBackdrop(IsLightSurface());
        }

        /// <summary>
        /// 视频动态背景上的亚克力色罩：UWP 无法对视频做实时模糊，
        /// 这里用同一套亚克力色（明暗随配色）按蒙层不透明度铺一层，视觉上等效于「亚克力覆盖」。
        /// </summary>
        public static Brush CreateBackdropWash()
        {
            var light = IsLightActive();
            var tint = light ? Color.FromArgb(255, 0xF2, 0xF2, 0xF2) : Color.FromArgb(255, 0x1B, 0x1B, 0x1B);
            var opacity = light ? SettingsStore.AcrylicLightTintOpacity : SettingsStore.AcrylicDarkTintOpacity;
            var alpha = (byte)Math.Clamp((int)Math.Round(opacity * 255), 6, 252);
            return new SolidColorBrush(Color.FromArgb(alpha, tint.R, tint.G, tint.B));
        }

        /// <summary>是否开着视频动态背景（频谱不算：频谱只占底部，浮动表面不该被它穿透）。</summary>
        public static bool HasVideoBackdrop =>
            SettingsStore.VideoBackdropEnabled && !string.IsNullOrEmpty(SettingsStore.VideoBackdropToken);

        /// <summary>是否开着动态背景（视频壁纸或频谱）；开着时根背景与亚克力要放行。</summary>
        public static bool HasDynamicBackground =>
            SettingsStore.SpectrumEnabled || HasVideoBackdrop;

        /// <summary>
        /// 浮动表面（吸顶词头）：视频动态背景时恒为全透明，让视频原样透出（设置不参与）；
        /// 其余场景透明度跟随「亚克力不透明度」设置，而不是写死实色。
        /// 词头下方不会渲染任何歌曲行（列表已按词头高度裁剪），所以半透明也安全。
        /// </summary>
        public static Brush CreateFloatingSurface()
        {
            if (HasVideoBackdrop)
                return new SolidColorBrush(Colors.Transparent);
            return CreateBackdropWash();
        }

        /// <summary>全页遮罩（字母选择器等模态层）：固定半透明压暗，不跟随外观设置。</summary>
        public static Brush CreateScrim()
            => new SolidColorBrush(IsLightActive()
                ? Color.FromArgb(0x8C, 0xF2, 0xF2, 0xF2)
                : Color.FromArgb(0x8C, 0x18, 0x18, 0x18));

        /// <summary>无亚克力时的页面纯色底（浅色纯白 / 深色 #181818），供歌词页等独立表面复用。</summary>
        public static SolidColorBrush CreateSolidSurface() => GetSolidBackdrop(IsLightSurface());

        private static SolidColorBrush GetSolidBackdrop(bool light)
        {
            if (_backdropSolid is null || _solidIsLight != light)
            {
                _solidIsLight = light;
                _backdropSolid = new SolidColorBrush(light
                    ? Color.FromArgb(255, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(255, 0x18, 0x18, 0x18));
            }
            return _backdropSolid;
        }

        /// <summary>纯色模式下的卡片底色：浅色白 / 深色 #272727。</summary>
        private static SolidColorBrush GetSolidSurface(bool light)
        {
            if (_surfaceSolid is null || _surfaceSolid.Color.R != (light ? 0xFF : 0x27))
            {
                _surfaceSolid = new SolidColorBrush(light
                    ? Color.FromArgb(255, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(255, 0x27, 0x27, 0x27));
            }
            return _surfaceSolid;
        }

        /// <summary>覆盖式抽屉的背景：直接对窗口后方采样，忽略下层内容。</summary>
        public static Brush CreatePaneAcrylic() => CreateBackdrop();

        /// <summary>当前生效的是否为浅色配色（亚克力配色 > 应用主题 > 系统背景亮度）。</summary>
        public static bool IsLightActive()
        {
            switch (SettingsStore.AcrylicThemeMode)
            {
                case 2: return true;
                case 1: return false;
            }
            return IsLightSurface();
        }

        /// <summary>纯色（无亚克力）表面的明暗：只看应用主题 / 系统，亚克力配色此时不生效。</summary>
        public static bool IsLightSurface() => SettingsStore.AppThemeMode switch
        {
            2 => true,
            1 => false,
            _ => IsSystemLight(),
        };

        private static bool IsSystemLight()
        {
            try
            {
                var bg = new Windows.UI.ViewManagement.UISettings()
                    .GetColorValue(Windows.UI.ViewManagement.UIColorType.Background);
                return bg.R > 128;
            }
            catch { return false; }
        }

        /// <summary>应用主题对应的元素主题。</summary>
        public static ElementTheme GetAppTheme() => SettingsStore.AppThemeMode switch
        {
            1 => ElementTheme.Dark,
            2 => ElementTheme.Light,
            _ => ElementTheme.Default,
        };

        /// <summary>把应用主题应用到窗口根元素，整棵子树（含弹层与内容页）随之切换。</summary>
        public static void ApplyAppTheme()
        {
            if (Window.Current?.Content is FrameworkElement root)
                root.RequestedTheme = GetAppTheme();
        }

        private static AcrylicBrush CreateAcrylicNow() =>
            IsLightActive()
                ? CreateAcrylic(Color.FromArgb(255, 0xF2, 0xF2, 0xF2),
                    SettingsStore.AcrylicLightTintOpacity, SettingsStore.AcrylicLightLuminosity)
                : CreateAcrylic(Color.FromArgb(255, 0x1B, 0x1B, 0x1B),
                    SettingsStore.AcrylicDarkTintOpacity, SettingsStore.AcrylicDarkLuminosity);

        /// <summary>歌词页独立亚克力刷子：与主界面共用同一套主题与参数设置。</summary>
        public static AcrylicBrush CreateLyricsAcrylic() => CreateAcrylicNow();

        public static void NotifyChanged() => Changed?.Invoke();

        private static AcrylicBrush CreateAcrylic(Color tint, double tintOpacity, double luminosityOpacity)
        {
            var brush = new AcrylicBrush
            {
                BackgroundSource = AcrylicBackgroundSource.HostBackdrop,
                TintColor = tint,
                TintOpacity = tintOpacity,
                FallbackColor = tint,
            };
            // TintLuminosityOpacity 仅 1903+ 支持，旧版本设置会抛异常
            if (Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent(
                    "Windows.UI.Xaml.Media.AcrylicBrush", "TintLuminosityOpacity"))
            {
                brush.TintLuminosityOpacity = luminosityOpacity;
            }
            return brush;
        }
    }
}
