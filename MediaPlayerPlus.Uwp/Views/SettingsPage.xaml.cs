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
using MediaPlayerPlus.Uwp.Services;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;

namespace MediaPlayerPlus.Uwp.Views
{
    /// <summary>开源许可条目：名称 / 版本 / 许可协议 / 主页 / 用途说明。</summary>
    public sealed class LicenseEntry
    {
        public string Name { get; init; } = "";
        public string Version { get; init; } = "";
        public string License { get; init; } = "";
        public string Url { get; init; } = "";
        public string Note { get; init; } = "";
    }

    /// <summary>
    /// 设置页——对齐 WinUI3 SettingsPage：播放行为 / 歌词（含云歌词优先）/ 媒体库（含自定义目录）/
    /// 云账号（扫码 + 短信 + 密码登录）/ 诊断 / 关于 / 开源许可。
    /// 语言选择、系统托盘、全局热键、封面写回标签在 UWP 下不可用（见关于卡说明）。
    /// </summary>
    public sealed partial class SettingsPage : Page
    {
        /// <summary>页面初始化完成前，避免回填 ToggleSwitch 时弹出重启提示。</summary>
        private bool _ready;

        public SettingsPage()
        {
            this.InitializeComponent();
            Loaded += OnLoaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            try
            {
                var ver = Package.Current.Id.Version;
                VersionText.Text = $"PlayerMinus  {ver.Major}.{ver.Minor}.{ver.Build}.{ver.Revision}";
            }
            catch { VersionText.Text = "PlayerMinus"; }

            PlatformSubtitle.Text = Loc.Get("CsStg54", "Windows · UWP 原生播放");

            InitLanguageCombo();

            // 播放行为
            SelectIntTag(ModeCombo, SettingsStore.DefaultPlaybackMode);
            RestoreSwitch.IsOn = SettingsStore.RestoreLastSession;
            AutoAdvanceSwitch.IsOn = SettingsStore.AutoAdvance;

            // 音乐库（按索引回填，避免 Tag 解析差异导致回显丢失）
            ViewModeCombo.SelectedIndex = Math.Clamp(SettingsStore.MusicViewMode, 0, ViewModeCombo.Items.Count - 1);
            GroupModeCombo.SelectedIndex = Math.Clamp(SettingsStore.MusicGroupMode, 0, GroupModeCombo.Items.Count - 1);

            // 歌词
            SelectIntTag(SourceBox, SettingsStore.LyricsSource);
            CloudLyricsSwitch.IsOn = SettingsStore.LyricsPreferCloud;
            TranslationSwitch.IsOn = SettingsStore.LyricsShowTranslation;
            SelectIntTag(FontSizeBox, SettingsStore.LyricsFontSize);
            SelectIntTag(LineSpacingBox, SettingsStore.LyricsLineSpacing);
            LyricsCoverSwitch.IsOn = SettingsStore.LyricsShowCover;
            SelectIntTag(CoverSizeBox, SettingsStore.LyricsCoverSize);
            // 文档背景设置
            SelectIntTag(BackgroundBox, SettingsStore.LyricsBackground);
            // 外观
            AcrylicSwitch.IsOn = SettingsStore.AcrylicEnabled;
            LyricsAcrylicSwitch.IsOn = SettingsStore.LyricsAcrylicEnabled;
            VideoBackdropSwitch.IsOn = SettingsStore.VideoBackdropEnabled;
            SpectrumSwitch.IsOn = SettingsStore.SpectrumEnabled;
            SelectIntTag(SpectrumStyleBox, SettingsStore.SpectrumStyle);
            // 先设 Maximum 再设 Minimum，XAML 里反过来会在解析期抛异常
            SpectrumHeightSlider.Maximum = 60;
            SpectrumHeightSlider.Minimum = 8;
            SpectrumHeightSlider.Value = Math.Clamp(SettingsStore.SpectrumHeight, 8, 60);
            SpectrumHeightText.Text = Loc.Format("CsStgVb3", "当前 {0:0}%", SpectrumHeightSlider.Value);
            RefreshSpectrumColorSwatch();
            VideoBackdropOpacitySlider.Value = Math.Clamp(SettingsStore.VideoBackdropOpacity, 0, 100);
            VideoBackdropOpacityText.Text = Loc.Format("CsStgVb3", "当前 {0:0}%", SettingsStore.VideoBackdropOpacity);
            VideoBackdropFileText.Text = string.IsNullOrEmpty(SettingsStore.VideoBackdropName)
                ? Loc.Get("CsStgVb4", "未选择视频")
                : SettingsStore.VideoBackdropName;
            SelectIntTag(AcrylicThemeBox, SettingsStore.AcrylicThemeMode);
            SelectIntTag(AppThemeBox, SettingsStore.AppThemeMode);
            RefreshAcrylicEditors();

            // 磁贴
            TileNowPlayingSwitch.IsOn = SettingsStore.TileNowPlayingEnabled;

            // 云 Provider
            SelectCloudProvider(SettingsStore.DefaultCloudProvider);
            CloudSearchAutoRestoreSwitch.IsOn = SettingsStore.CloudSearchAutoRestore;
            CloudSearchRecordHistorySwitch.IsOn = SettingsStore.CloudSearchRecordHistory;
            SelectIntTag(CloudQualityBox, SettingsStore.CloudQuality);

            RefreshFolderList();
            UpdateAccountStates();
            LicenseList.ItemsSource = BuildLicenseList();
            ApplySectionStates();
            _ready = true;
            AppLog.Log($"settings page: loaded, {SectionKeys.Length} cards");

            // 设置页下拉同样应用滑出动画（不依赖外部导航时序）
            DropDownMotion.ApplyTo(this);
        }

        // ---------------- 界面语言 ----------------

        /// <summary>语言选项：空标签 = 跟随系统。名称按各自语言书写，避免"看不懂自己在选什么"。</summary>
        private static readonly (string Tag, string Label)[] LanguageOptions =
        {
            ("", Loc.Get("CsStg108", "跟随系统 / System")),
            ("zh-CN", Loc.Get("CsStg109", "简体中文")),
            ("en-US", "English"),
            ("fr-FR", "Français"),
            ("de-DE", "Deutsch"),
            ("ja-JP", Loc.Get("CsStg113", "日本語")),
        };

        private void InitLanguageCombo()
        {
            LanguageCombo.Items.Clear();
            foreach (var option in LanguageOptions)
                LanguageCombo.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Tag });

            var index = Array.FindIndex(LanguageOptions, o => o.Tag == SettingsStore.Language);
            LanguageCombo.SelectedIndex = index < 0 ? 0 : index;
        }

        private async void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
        {
            // OnLoaded 里初始化选项也会触发本事件，_ready 之前一律不写盘
            if (!_ready) return;

            var tag = (LanguageCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            var changed = SettingsStore.Language != tag;
            SettingsStore.Language = tag;

            // 界面语言在进程启动时解析，换语言必须重启才生效 —— 改了才提示
            if (!changed || _langDialogOpen) return;

            _langDialogOpen = true;
            try
            {
                var dialog = new ContentDialog
                {
                    Title = Loc.Get("CsSt100", "需要重启"),
                    Content = Loc.Get("CsSt101", "界面语言在应用启动时加载，重启后才会切换。"),
                    PrimaryButtonText = Loc.Get("CsSt102", "立即重启"),
                    CloseButtonText = Loc.Get("CsSt103", "稍后"),
                    DefaultButton = ContentDialogButton.Primary,
                };

                if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                {
                    try
                    {
                        await Windows.ApplicationModel.Core.CoreApplication.RequestRestartAsync("");
                    }
                    catch (Exception ex)
                    {
                        AppLog.Log("restart request failed: " + ex.Message);
                    }
                }
            }
            finally
            {
                _langDialogOpen = false;
            }
        }

        private bool _langDialogOpen;

        /// <summary>浅色 / 深色外观标签（用于亚克力卡片的状态文本）。</summary>
        private static string ToneOf(bool light) => light
            ? Loc.Get("CsTone.Light", "浅色")
            : Loc.Get("CsTone.Dark", "深色");

        /// <summary>实际使用的组件：4 个随包运行时程序集 + 2 个构建期 NuGet 包，未引入其它第三方库。</summary>
        private static List<LicenseEntry> BuildLicenseList() => new()
        {
            new LicenseEntry
            {
                Name = ".NET Runtime",
                Version = "net10.0",
                License = "MIT",
                Url = "https://github.com/dotnet/runtime",
                Note = Loc.Get("CsStg174", "托管运行时，提供 C# 语言、基础类库与线程/异步调度。"),
            },
            new LicenseEntry
            {
                Name = "CsWinRT (WinRT.Runtime)",
                Version = "2.2.0.48161",
                License = "MIT",
                Url = "https://github.com/microsoft/CsWinRT",
                Note = Loc.Get("CsStg182", "C# 调用 WinRT API 的互操作投影层（随包 WinRT.Runtime.dll）。"),
            },
            new LicenseEntry
            {
                Name = "Microsoft.Windows.SDK.NET",
                Version = "10.0.26100.55",
                License = "MIT",
                Url = "https://github.com/microsoft/CsWinRT",
                Note = Loc.Get("CsStg190", "Windows SDK 的 .NET 投影，由 CsWinRT 自动生成（Microsoft.Windows.SDK.NET.dll）。"),
            },
            new LicenseEntry
            {
                Name = "Microsoft.Windows.UI.Xaml",
                Version = "10.0.26100.55",
                License = Loc.Get("CsStg196", "Microsoft（随 Windows SDK 分发）"),
                Url = "https://learn.microsoft.com/windows/uwp/",
                Note = Loc.Get("CsStg198", "UWP XAML 的托管投影，用于页面与控件（Microsoft.Windows.UI.Xaml.dll）。"),
            },
            new LicenseEntry
            {
                Name = "Microsoft.Windows.SDK.BuildTools",
                Version = "10.0.26100.4654",
                License = "MIT",
                Url = "https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools",
                Note = Loc.Get("CsStg206", "构建期 Windows SDK 工具（MakeAppx、SignTool 等），不打包进应用。"),
            },
            new LicenseEntry
            {
                Name = "Microsoft.Windows.SDK.BuildTools.MSIX",
                Version = "1.7.20250806.1",
                License = "MIT",
                Url = "https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools.MSIX",
                Note = Loc.Get("CsStg214", "构建期 MSIX 打包工具链，不打包进应用。"),
            },
        };

        // ---------------- 选择器辅助 ----------------

        private static void SelectIntTag(ComboBox box, int value)
        {
            foreach (var item in box.Items)
                if (item is ComboBoxItem ci && ci.Tag is string s && int.TryParse(s, out var v) && v == value)
                { box.SelectedItem = ci; return; }
            if (box.Items.Count > 0) box.SelectedIndex = 0;
        }

        private void SelectCloudProvider(string id)
        {
            foreach (var item in CloudProviderBox.Items)
                if (item is ComboBoxItem ci && ci.Tag is string tag && tag == id)
                { CloudProviderBox.SelectedItem = ci; return; }
            if (CloudProviderBox.Items.Count > 0) CloudProviderBox.SelectedIndex = 0;
        }

        // ---------------- 播放行为 ----------------

        private void OnModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag
                && int.TryParse(tag, out var mode))
            {
                SettingsStore.DefaultPlaybackMode = mode;
                PlaybackService.Instance.SetMode((PlaybackMode)mode);
            }
        }

        private void OnRestoreToggled(object sender, RoutedEventArgs e)
            => SettingsStore.RestoreLastSession = RestoreSwitch.IsOn;

        private void OnAutoAdvanceToggled(object sender, RoutedEventArgs e)
            => SettingsStore.AutoAdvance = AutoAdvanceSwitch.IsOn;

        // ---------------- 歌词设置 ----------------

        private void OnSourceChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SourceBox.SelectedIndex >= 0)
                SettingsStore.LyricsSource = SourceBox.SelectedIndex;
        }

        private void OnCloudLyricsToggled(object sender, RoutedEventArgs e)
            => SettingsStore.LyricsPreferCloud = CloudLyricsSwitch.IsOn;

        private void OnAcrylicToggled(object sender, RoutedEventArgs e)
        {
            SettingsStore.AcrylicEnabled = AcrylicSwitch.IsOn;
            AppearanceService.Apply();
            AppearanceService.NotifyChanged();

            // 已加载的界面资源不会随字典替换自动刷新，需重启才能完整生效
            if (_ready) _ = ShowRestartTipAsync();
        }

        private async Task ShowRestartTipAsync()
        {
            try
            {
                var dialog = new ContentDialog
                {
                    Title = Loc.Get("CsStg281", "需要重启应用"),
                    Content = Loc.Get("CsStg282", "亚克力外观已保存。已加载的卡片、播放栏与标题栏需要重启应用才会全部刷新。"),
                    CloseButtonText = Loc.Get("CsStg283", "明白"),
                    DefaultButton = ContentDialogButton.Close,
                };
                await dialog.ShowAsync();
            }
            catch { }
        }

        private void OnLyricsAcrylicToggled(object sender, RoutedEventArgs e)
            => SettingsStore.LyricsAcrylicEnabled = LyricsAcrylicSwitch.IsOn;

        // ---------------- 视频动态背景 ----------------

        private async void OnPickBackdropVideoClick(object sender, RoutedEventArgs e)
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                ViewMode = Windows.Storage.Pickers.PickerViewMode.Thumbnail,
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.VideosLibrary,
            };
            foreach (var ext in new[] { ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv" })
                picker.FileTypeFilter.Add(ext);

            try
            {
                WinRT.Interop.InitializeWithWindow.Initialize(
                    picker, WinRT.Interop.WindowNative.GetWindowHandle(Window.Current));
            }
            catch (Exception ex)
            {
                AppLog.Log("backdrop picker init failed: " + ex.Message);
            }

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            // 记进 FutureAccessList，下次启动仍能读到包外文件
            var token = Windows.Storage.AccessCache.StorageApplicationPermissions.FutureAccessList.Add(file);
            SettingsStore.VideoBackdropToken = token;
            SettingsStore.VideoBackdropName = file.Name;
            VideoBackdropFileText.Text = file.Name;

            if (!SettingsStore.VideoBackdropEnabled)
            {
                SettingsStore.VideoBackdropEnabled = true;
                VideoBackdropSwitch.IsOn = true;
            }
            AppearanceService.NotifyChanged();
        }

        private void OnVideoBackdropToggled(object sender, RoutedEventArgs e)
        {
            if (!_ready) return;
            if (VideoBackdropSwitch.IsOn && string.IsNullOrEmpty(SettingsStore.VideoBackdropToken))
            {
                // 没有素材时不允许开着，直接回弹并提示选文件
                VideoBackdropSwitch.IsOn = false;
                _ = ShowSimpleTipAsync(Loc.Get("CsStgVb5", "请先选择一个视频文件"));
                return;
            }
            SettingsStore.VideoBackdropEnabled = VideoBackdropSwitch.IsOn;
            AppearanceService.NotifyChanged();
        }

        private void OnSpectrumToggled(object sender, RoutedEventArgs e)
        {
            SettingsStore.SpectrumEnabled = SpectrumSwitch.IsOn;
            AppearanceService.NotifyChanged();
        }

        private void OnCloudQualityChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_ready) return;
            if (CloudQualityBox.SelectedItem is ComboBoxItem ci && ci.Tag is string s && int.TryParse(s, out var v))
                SettingsStore.CloudQuality = v;
        }

        private void OnSpectrumStyleChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_ready) return;
            if (SpectrumStyleBox.SelectedItem is ComboBoxItem ci && ci.Tag is string s && int.TryParse(s, out var v))
                SettingsStore.SpectrumStyle = v;
            AppearanceService.NotifyChanged();
        }

        private void OnSpectrumHeightChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            SpectrumHeightText.Text = Loc.Format("CsStgVb3", "当前 {0:0}%", e.NewValue);
            if (!_ready) return;
            SettingsStore.SpectrumHeight = e.NewValue;
            AppearanceService.NotifyChanged();
        }

        private async void OnSpectrumColorClick(object sender, RoutedEventArgs e)
        {
            var picker = new ColorPicker
            {
                IsAlphaEnabled = false,
                IsColorChannelTextInputVisible = true,
                IsHexInputVisible = true,
                Color = ParseSpectrumColor(),
                MinWidth = 320,
            };
            var reset = new Button
            {
                Content = Loc.Get("SpectrumColorAccent", "跟随强调色"),
                Margin = new Thickness(0, 8, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            var panel = new StackPanel();
            panel.Children.Add(picker);
            panel.Children.Add(reset);
            var flyout = new Flyout { Content = panel };
            reset.Click += (_, _) =>
            {
                SettingsStore.SpectrumColor = "";
                RefreshSpectrumColorSwatch();
                AppearanceService.NotifyChanged();
                flyout.Hide();
            };
            picker.ColorChanged += (_, args) =>
            {
                SettingsStore.SpectrumColor = ToHex(args.NewColor);
                RefreshSpectrumColorSwatch();
                AppearanceService.NotifyChanged();
            };
            await ShowFlyoutAsync(flyout, SpectrumColorButton);
        }

        private async Task ShowFlyoutAsync(Flyout flyout, FrameworkElement anchor)
        {
            try { flyout.ShowAt(anchor); }
            catch { }
            await Task.CompletedTask;
        }

        private static string ToHex(Windows.UI.Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

        private Windows.UI.Color ParseSpectrumColor()
        {
            var s = SettingsStore.SpectrumColor?.Trim().TrimStart('#') ?? "";
            if (s.Length == 6)
            {
                try
                {
                    return Windows.UI.Color.FromArgb(255,
                        Convert.ToByte(s.Substring(0, 2), 16),
                        Convert.ToByte(s.Substring(2, 2), 16),
                        Convert.ToByte(s.Substring(4, 2), 16));
                }
                catch { }
            }
            return (Windows.UI.Color)Application.Current.Resources["SystemAccentColor"];
        }

        private void RefreshSpectrumColorSwatch()
        {
            SpectrumColorSwatch.Background = new SolidColorBrush(ParseSpectrumColor());
        }

        private void OnVideoBackdropOpacityChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            VideoBackdropOpacityText.Text = Loc.Format("CsStgVb3", "当前 {0:0}%", e.NewValue);
            if (!_ready) return;
            SettingsStore.VideoBackdropOpacity = e.NewValue;
            AppearanceService.NotifyChanged();
        }

        private async Task ShowSimpleTipAsync(string message)
        {
            try
            {
                var dialog = new ContentDialog
                {
                    Content = message,
                    CloseButtonText = Loc.Get("CsStg283", "明白"),
                    DefaultButton = ContentDialogButton.Close,
                };
                await dialog.ShowAsync();
            }
            catch { }
        }

        // ---------------- 开始菜单磁贴 ----------------

        private void OnTileNowPlayingToggled(object sender, RoutedEventArgs e)
        {
            SettingsStore.TileNowPlayingEnabled = TileNowPlayingSwitch.IsOn;
            if (_ready) _ = LiveTileService.Instance.RefreshAsync();
        }

        private async void OnTileRefreshClick(object sender, RoutedEventArgs e)
        {
            await LiveTileService.Instance.RefreshAsync();
        }

        // ---------------- 卡片折叠 ----------------

        private static readonly string[] SectionKeys =
        {
            "Play", "Lyrics", "Library", "Cloud", "Diag", "Appearance", "Tile", "Language", "About", "License"
        };

        /// <summary>按保存的状态还原各卡片（默认折叠）。</summary>
        private void ApplySectionStates()
        {
            foreach (var key in SectionKeys)
            {
                if (FindName("Body" + key) is not FrameworkElement body) continue;
                var expanded = SettingsStore.GetSectionExpanded(key);
                body.Height = double.NaN;
                body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
                if (FindName("Chev" + key) is FontIcon icon && icon.RenderTransform is RotateTransform rt)
                    rt.Angle = expanded ? 180 : 0;
            }
        }

        private void OnSectionHeaderClick(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not string key) return;
            if (FindName("Body" + key) is not ScrollViewer body) return;

            var expand = body.Visibility != Visibility.Visible;
            SettingsStore.SetSectionExpanded(key, expand);
            AnimateSection(body, expand);
            AnimateChevron(FindName("Chev" + key) as FontIcon, expand);
        }

        /// <summary>高度动画：展开缓出、收起缓入，另配一层淡入淡出，避免生硬跳变。</summary>
        private static void AnimateSection(ScrollViewer body, bool expand)
        {
            const int ms = 260;
            double from;
            double to;

            if (expand)
            {
                body.Height = double.NaN;
                body.Visibility = Visibility.Visible;
                body.UpdateLayout();
                from = 0;
                to = body.ActualHeight;
                body.Height = 0;
            }
            else
            {
                from = body.ActualHeight;
                to = 0;
            }

            var height = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                // Height 是布局属性，不开这个开关动画会被直接丢弃（表现为瞬间跳变）
                EnableDependentAnimation = true,
                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(height, body);
            Storyboard.SetTargetProperty(height, "Height");

            var sb = new Storyboard();
            sb.Children.Add(height);
            sb.Completed += (_, _) =>
            {
                body.Height = double.NaN;
                if (!expand) body.Visibility = Visibility.Collapsed;
            };
            sb.Begin();
        }

        private static void AnimateChevron(FontIcon icon, bool expand)
        {
            if (icon?.RenderTransform is not RotateTransform rt) return;
            var anim = new DoubleAnimation
            {
                To = expand ? 180 : 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(260)),
                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(anim, rt);
            Storyboard.SetTargetProperty(anim, "Angle");
            var sb = new Storyboard();
            sb.Children.Add(anim);
            sb.Begin();
        }

        // ---------------- 亚克力配色参数（深浅两套独立保存） ----------------

        /// <summary>回填滑块时避免触发写值与重建刷子。</summary>
        private bool _syncingAcrylic;

        private void OnAppThemeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (AppThemeBox.SelectedItem is not ComboBoxItem ci || ci.Tag is not string tag) return;
            if (!int.TryParse(tag, out var mode)) return;
            SettingsStore.AppThemeMode = mode;
            if (!_ready) return;

            AppearanceService.ApplyAppTheme();
            AppearanceService.Apply();
            AppearanceService.NotifyChanged();
            RefreshAcrylicEditors();
        }

        private void OnAcrylicThemeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (AcrylicThemeBox.SelectedItem is not ComboBoxItem ci || ci.Tag is not string tag) return;
            if (!int.TryParse(tag, out var mode)) return;
            SettingsStore.AcrylicThemeMode = mode;
            if (!_ready) return;

            AppearanceService.Apply();
            AppearanceService.NotifyChanged();
            RefreshAcrylicEditors();
        }

        private void OnAcrylicOpacityChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            var light = AppearanceService.IsLightActive();
            AcrylicOpacityText.Text = Loc.Format("CsStg356", "当前 {0:0}% · {1}", e.NewValue, ToneOf(light));
            if (!_ready || _syncingAcrylic) return;

            var value = Math.Clamp(e.NewValue / 100.0, 0, 1);
            if (light) SettingsStore.AcrylicLightTintOpacity = value;
            else SettingsStore.AcrylicDarkTintOpacity = value;
            AppearanceService.Apply();
            AppearanceService.NotifyChanged();
        }

        private void OnAcrylicLuminosityChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            var light = AppearanceService.IsLightActive();
            AcrylicLuminosityText.Text = Loc.Format("CsStg356", "当前 {0:0}% · {1}", e.NewValue, ToneOf(light));
            if (!_ready || _syncingAcrylic) return;

            var value = Math.Clamp(e.NewValue / 100.0, 0, 1);
            if (light) SettingsStore.AcrylicLightLuminosity = value;
            else SettingsStore.AcrylicDarkLuminosity = value;
            AppearanceService.Apply();
            AppearanceService.NotifyChanged();
        }

        /// <summary>按当前生效主题回填两个滑块与数值说明。</summary>
        private void RefreshAcrylicEditors()
        {
            _syncingAcrylic = true;
            var light = AppearanceService.IsLightActive();
            var opacity = light ? SettingsStore.AcrylicLightTintOpacity : SettingsStore.AcrylicDarkTintOpacity;
            var luminosity = light ? SettingsStore.AcrylicLightLuminosity : SettingsStore.AcrylicDarkLuminosity;

            AcrylicOpacitySlider.Value = opacity * 100;
            AcrylicLuminositySlider.Value = luminosity * 100;
            AcrylicOpacityText.Text = Loc.Format("CsStg389", "当前 {0:0}% · {1}", opacity * 100, ToneOf(light));
            AcrylicLuminosityText.Text = Loc.Format("CsStg390", "当前 {0:0}% · {1}", luminosity * 100, ToneOf(light));
            _syncingAcrylic = false;
        }

        private void OnTranslationToggled(object sender, RoutedEventArgs e)
            => SettingsStore.LyricsShowTranslation = TranslationSwitch.IsOn;

        private void OnFontSizeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (FontSizeBox.SelectedItem is ComboBoxItem ci && ci.Tag is string s && int.TryParse(s, out var v))
                SettingsStore.LyricsFontSize = v;
        }

        private void OnLineSpacingChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LineSpacingBox.SelectedItem is ComboBoxItem ci && ci.Tag is string s && int.TryParse(s, out var v))
                SettingsStore.LyricsLineSpacing = v;
        }

        private void OnLyricsCoverToggled(object sender, RoutedEventArgs e)
            => SettingsStore.LyricsShowCover = LyricsCoverSwitch.IsOn;

        private void OnCoverSizeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CoverSizeBox.SelectedItem is ComboBoxItem ci && ci.Tag is string s && int.TryParse(s, out var v))
                SettingsStore.LyricsCoverSize = v;
        }

        private void OnBackgroundChanged(object sender, SelectionChangedEventArgs e)
        {
            if (BackgroundBox.SelectedItem is ComboBoxItem ci && ci.Tag is string s && int.TryParse(s, out var v))
                SettingsStore.LyricsBackground = v;
        }

        // ---------------- 音乐库 ----------------

        private void OnViewModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ViewModeCombo.SelectedIndex >= 0)
                SettingsStore.MusicViewMode = ViewModeCombo.SelectedIndex;
        }

        private void OnGroupModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (GroupModeCombo.SelectedIndex >= 0)
                SettingsStore.MusicGroupMode = GroupModeCombo.SelectedIndex;
        }

        private async void OnRescanClick(object sender, RoutedEventArgs e)
        {
            ScanResultText.Text = Loc.Get("CsStg440", "正在扫描…");
            int music = 0, videos = 0;
            try
            {
                // 手动重扫必须作废缓存强制重扫，否则 5 分钟 TTL 内拿到的还是旧列表
                music = (await MusicLibraryService.RefreshAsync()).Count;
                videos = (await VideoLibraryService.GetVideosAsync()).Count;
            }
            catch
            {
                ScanResultText.Text = Loc.Get("CsStg449", "扫描失败");
                return;
            }
            ScanResultText.Text = Loc.Format("CsStg452", "扫描完成：音乐 {0} 首、视频 {1} 个", music, videos);
        }

        private async void OnAddFolderClick(object sender, RoutedEventArgs e)
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            picker.FileTypeFilter.Add("*");
            StorageFolder? folder;
            try { folder = await picker.PickSingleFolderAsync(); }
            catch { folder = null; }
            if (folder is null) return;

            var token = StorageApplicationPermissions.FutureAccessList.Add(folder);
            var list = SettingsStore.GetScanFolders();
            list.Add((folder.DisplayName, token));
            SettingsStore.SetScanFolders(list);
            RefreshFolderList();
        }

        private void OnRemoveFolderClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not string name) return;
            var list = SettingsStore.GetScanFolders();
            var kept = new List<(string Name, string Token)>();
            foreach (var f in list)
            {
                if (f.Name == name)
                {
                    try { StorageApplicationPermissions.FutureAccessList.Remove(f.Token); } catch { }
                }
                else kept.Add(f);
            }
            SettingsStore.SetScanFolders(kept);
            RefreshFolderList();
        }

        private void RefreshFolderList()
            => FolderList.ItemsSource = SettingsStore.GetScanFolders().Select(f => f.Name).ToList();

        // ---------------- 云服务商 ----------------

        private void OnCloudProviderChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CloudProviderBox.SelectedItem is ComboBoxItem item && item.Tag is string tag
                && (tag == "kugou" || tag == "netease" || tag == "audius"))
                SettingsStore.DefaultCloudProvider = tag;
        }

        private void OnCloudSearchAutoRestoreToggled(object sender, RoutedEventArgs e)
        {
            SettingsStore.CloudSearchAutoRestore = CloudSearchAutoRestoreSwitch.IsOn;
        }

        private void OnCloudSearchRecordHistoryToggled(object sender, RoutedEventArgs e)
        {
            SettingsStore.CloudSearchRecordHistory = CloudSearchRecordHistorySwitch.IsOn;
        }

        private void OnClearSearchHistoryClick(object sender, RoutedEventArgs e)
        {
            SettingsStore.ClearCloudSearchHistory();
        }

        // ---------------- 账号状态 ----------------

        private void UpdateAccountStates()
        {
            KuGouStatus.Text = KuGouCloudMusicService.IsLoggedIn
                ? Loc.Format("CsStg537", "已登录（userid={0}）", SettingsStore.KuGouUserId)
                : Loc.Get("CsStg538", "未登录。登录后可播放已授权 / VIP 曲目。");
            KuGouLogoutBtn.IsEnabled = KuGouCloudMusicService.IsLoggedIn;
            KuGouLoginBtn.Content = KuGouCloudMusicService.IsLoggedIn ? Loc.Get("CsStg540", "重新扫码") : Loc.Get("CsStg540", "扫码登录");

            NeteaseStatus.Text = NeteaseCloudMusicService.IsLoggedIn
                ? (string.IsNullOrWhiteSpace(SettingsStore.NeteaseNickname)
                    ? Loc.Format("CsStg544", "已登录（userid={0}）", SettingsStore.NeteaseUserId)
                    : Loc.Format("CsStg545", "已登录：{0}", SettingsStore.NeteaseNickname))
                : Loc.Get("CsStg546", "未登录。登录后可播放已授权 / VIP 曲目。");
            NeteaseLogoutBtn.IsEnabled = NeteaseCloudMusicService.IsLoggedIn;
            NeteaseLoginBtn.Content = NeteaseCloudMusicService.IsLoggedIn ? Loc.Get("CsStg548", "重新扫码") : Loc.Get("CsStg548", "扫码登录");
        }

        private void SetStatus(bool kugou, string text)
        {
            if (kugou) KuGouStatus.Text = text;
            else NeteaseStatus.Text = text;
        }

        // ---------------- 扫码登录 ----------------

        private async void OnKuGouLoginClick(object sender, RoutedEventArgs e) => await ShowQrLoginAsync(true);
        private async void OnNeteaseLoginClick(object sender, RoutedEventArgs e) => await ShowQrLoginAsync(false);

        private async Task ShowQrLoginAsync(bool kugou)
        {
            var title = kugou ? Loc.Get("CsStg564", "酷狗") : Loc.Get("CsProviderNetease", "网易云");
            var ring = kugou ? KuGouRing : NeteaseRing;
            ring.IsActive = true;

            (string key, string qrData)? begin;
            try
            {
                begin = kugou
                    ? await KuGouCloudMusicService.BeginQrLoginAsync()
                    : await NeteaseCloudMusicService.BeginQrLoginAsync();
            }
            catch { begin = null; }

            if (begin is null)
            {
                ring.IsActive = false;
                SetStatus(kugou, Loc.Get("CsStg580", "获取二维码失败，请检查网络"));
                return;
            }

            var (key, qrData) = begin.Value;
            var image = await DecodeQrAsync(qrData);

            var statusTb = new TextBlock { Text = Loc.Get("CsStg587", "请用手机扫码登录"), TextWrapping = TextWrapping.Wrap };
            var stack = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
            if (image != null)
                stack.Children.Add(new Image { Source = image, Width = 200, Height = 200, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform });
            stack.Children.Add(statusTb);

            var dialog = new ContentDialog
            {
                Title = Loc.Format("CsStg595", "{0} 扫码登录", title),
                Content = stack,
                CloseButtonText = Loc.Get("CsStg597", "关闭"),
            };

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += async (_, _) =>
            {
                try
                {
                    if (kugou)
                    {
                        var r = await KuGouCloudMusicService.PollQrLoginAsync(key);
                        statusTb.Text = r.done ? Loc.Format("CsStg608", "登录成功（{0}）", r.userId) : r.status;
                        if (r.done) timer.Stop();
                    }
                    else
                    {
                        var r = await NeteaseCloudMusicService.PollQrLoginAsync(key);
                        statusTb.Text = r.done
                            ? (string.IsNullOrWhiteSpace(r.nickname) ? Loc.Get("CsSvc.LoginOk", "登录成功") : Loc.Format("CsStg615", "登录成功：{0}", r.nickname))
                            : r.status;
                        if (r.done) timer.Stop();
                    }
                }
                catch { statusTb.Text = Loc.Get("CsStg620", "网络错误，请稍后重试"); }
            };

            timer.Start();
            try { await dialog.ShowAsync(); } catch { }
            timer.Stop();
            ring.IsActive = false;
            UpdateAccountStates();
        }

        /// <summary>把接口返回的 base64 PNG 转成可显示的图片；失败返回 null。</summary>
        private static async Task<BitmapImage?> DecodeQrAsync(string? dataUrl)
        {
            if (string.IsNullOrWhiteSpace(dataUrl)) return null;
            try
            {
                var b64 = dataUrl!;
                var idx = b64.IndexOf(',');
                if (idx >= 0) b64 = b64[(idx + 1)..];
                var bytes = Convert.FromBase64String(b64);
                var ras = new InMemoryRandomAccessStream();
                using (var dw = new DataWriter(ras.GetOutputStreamAt(0)))
                {
                    dw.WriteBytes(bytes);
                    await dw.StoreAsync();
                }
                ras.Seek(0);
                var bmp = new BitmapImage();
                await bmp.SetSourceAsync(ras);
                return bmp;
            }
            catch { return null; }
        }

        private void OnKuGouLogoutClick(object sender, RoutedEventArgs e)
        {
            KuGouCloudMusicService.Logout();
            UpdateAccountStates();
        }

        private void OnNeteaseLogoutClick(object sender, RoutedEventArgs e)
        {
            NeteaseCloudMusicService.Logout();
            UpdateAccountStates();
        }

        // ---------------- 短信 / 密码登录 ----------------

        private async void OnKuGouSendCodeClick(object sender, RoutedEventArgs e)
        {
            var mobile = (KuGouPhone.Text ?? "").Trim();
            if (mobile.Length < 6) { KuGouStatus.Text = Loc.Get("CsStg671", "请输入正确的手机号"); return; }
            KuGouSendCodeBtn.IsEnabled = false;
            KuGouStatus.Text = Loc.Get("CsStg673", "正在发送验证码…");
            var (_, msg) = await KuGouCloudMusicService.SendSmsCodeAsync(mobile);
            KuGouSendCodeBtn.IsEnabled = true;
            KuGouStatus.Text = msg;
        }

        private async void OnKuGouSmsLoginClick(object sender, RoutedEventArgs e)
        {
            var mobile = (KuGouPhone.Text ?? "").Trim();
            var code = (KuGouSmsCode.Text ?? "").Trim();
            if (mobile.Length < 6 || code.Length == 0) { KuGouStatus.Text = Loc.Get("CsStg.NeedCode", "请填写手机号与验证码"); return; }
            KuGouSmsLoginBtn.IsEnabled = false;
            KuGouRing.IsActive = true;
            KuGouStatus.Text = Loc.Get("CsStg686", "正在登录…");
            var (_, msg) = await KuGouCloudMusicService.LoginBySmsAsync(mobile, code);
            KuGouRing.IsActive = false;
            KuGouSmsLoginBtn.IsEnabled = true;
            KuGouStatus.Text = msg;
            UpdateAccountStates();
        }

        private async void OnKuGouPwdLoginClick(object sender, RoutedEventArgs e)
        {
            var user = (KuGouUsername.Text ?? "").Trim();
            var pwd = KuGouPassword.Password;
            if (user.Length == 0 || pwd.Length == 0) { KuGouStatus.Text = Loc.Get("CsStg.NeedPwd", "请填写账号与密码"); return; }
            KuGouPwdLoginBtn.IsEnabled = false;
            KuGouRing.IsActive = true;
            KuGouStatus.Text = Loc.Get("CsStg701", "正在登录…");
            var (_, msg) = await KuGouCloudMusicService.LoginByPasswordAsync(user, pwd);
            KuGouRing.IsActive = false;
            KuGouPwdLoginBtn.IsEnabled = true;
            KuGouStatus.Text = msg;
            UpdateAccountStates();
        }

        private async void OnNeteaseSendCodeClick(object sender, RoutedEventArgs e)
        {
            var mobile = (NeteasePhone.Text ?? "").Trim();
            if (mobile.Length < 6) { NeteaseStatus.Text = Loc.Get("CsStg712", "请输入正确的手机号"); return; }
            NeteaseSendCodeBtn.IsEnabled = false;
            NeteaseStatus.Text = Loc.Get("CsStg714", "正在发送验证码…");
            var (_, msg) = await NeteaseCloudMusicService.SendSmsCodeAsync(mobile);
            NeteaseSendCodeBtn.IsEnabled = true;
            NeteaseStatus.Text = msg;
        }

        private async void OnNeteaseSmsLoginClick(object sender, RoutedEventArgs e)
        {
            var mobile = (NeteasePhone.Text ?? "").Trim();
            var code = (NeteaseSmsCode.Text ?? "").Trim();
            if (mobile.Length < 6 || code.Length == 0) { NeteaseStatus.Text = Loc.Get("CsStg.NeedCode", "请填写手机号与验证码"); return; }
            NeteaseSmsLoginBtn.IsEnabled = false;
            NeteaseRing.IsActive = true;
            NeteaseStatus.Text = Loc.Get("CsStg727", "正在登录…");
            var (_, msg) = await NeteaseCloudMusicService.LoginBySmsAsync(mobile, code);
            NeteaseRing.IsActive = false;
            NeteaseSmsLoginBtn.IsEnabled = true;
            NeteaseStatus.Text = msg;
            UpdateAccountStates();
        }

        private async void OnNeteasePwdLoginClick(object sender, RoutedEventArgs e)
        {
            var user = (NeteaseUsername.Text ?? "").Trim();
            var pwd = NeteasePassword.Password;
            if (user.Length == 0 || pwd.Length == 0) { NeteaseStatus.Text = Loc.Get("CsStg.NeedPwd", "请填写账号与密码"); return; }
            NeteasePwdLoginBtn.IsEnabled = false;
            NeteaseRing.IsActive = true;
            NeteaseStatus.Text = Loc.Get("CsStg742", "正在登录…");
            var (_, msg) = await NeteaseCloudMusicService.LoginByPasswordAsync(user, pwd);
            NeteaseRing.IsActive = false;
            NeteasePwdLoginBtn.IsEnabled = true;
            NeteaseStatus.Text = msg;
            UpdateAccountStates();
        }

        // ---------------- 诊断 ----------------

        private async void OnDiagnosticsClick(object sender, RoutedEventArgs e)
        {
            var lines = AppLog.GetRecentLines();
            var text = lines.Count == 0 ? Loc.Get("CsStg.NoLog", "暂无日志。") : string.Join(Environment.NewLine, lines);

            var viewer = new ScrollViewer
            {
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            };

            var copy = new Button { Content = Loc.Get("CsStg764", "复制全部") };
            copy.Click += (_, _) =>
            {
                try
                {
                    var pkg = new DataPackage();
                    pkg.SetText(text);
                    Clipboard.SetContent(pkg);
                    copy.Content = Loc.Get("CsStg772", "已复制");
                }
                catch { }
            };

            var dialog = new ContentDialog
            {
                Title = Loc.Format("CsStg779", "最近日志（{0} 条）", lines.Count),
                Content = new StackPanel { Spacing = 8, Children = { viewer, copy } },
                PrimaryButtonText = Loc.Get("CsStg781", "关闭"),
            };
            try { await dialog.ShowAsync(); } catch { }
        }
    }
}