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
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using MediaPlayerPlus.Uwp.Services;
using MediaPlayerPlus.Uwp.Services.Lyrics;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;

namespace MediaPlayerPlus.Uwp.Views
{
    /// <summary>
    /// 歌词页——照搬 WinUI3 LyricsPage 外观与核心逻辑（分辨率自适应滚动、封面配置、翻译开关、行距字号）。
    /// UWP 差异：事件用 StateChanged/PositionMs；封面用内嵌封面(EmbeddedArt)+系统缩略图回退；
    /// 背景 mode 2（封面主题渐变）由 ColorPaletteService 从封面采样主题色后铺对角渐变；「获取在线歌词」按设置来源真实拉取。
    /// </summary>
    public sealed partial class LyricsPage : Page
    {
        private const double DefaultRowHeight = 44;
        private const int HeadBytes = 512 * 1024;

        private readonly DispatcherTimer _tick = new();
        private readonly List<Grid> _rows = new();
        private readonly List<TextBlock> _rowBlocks = new();

        private IReadOnlyList<LrcLine> _lines = Array.Empty<LrcLine>();
        private int _currentIndex = -1;
        private string? _loadedPath;
        private string? _loadedKey;
        private bool _staticMode;

        private readonly Grid _topSpacer = new() { Height = DefaultRowHeight };
        private readonly Grid _bottomSpacer = new() { Height = DefaultRowHeight };

        // 分辨率自适应：基础字体/行随歌词视口高度成比例缩放
        private double _lastViewportH;
        private const double ScaleRefH = 700;
        private const double ScaleMin = 0.9, ScaleMax = 1.6;

        // 封面缓存：同一封面 Uri 只解码一次，避免反复重解码导致页面重绘
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, BitmapImage?> CoverCache = new();

        public LyricsPage()
        {
            this.InitializeComponent();
            _tick.Interval = TimeSpan.FromMilliseconds(300);
            _tick.Tick += (_, _) => OnTick();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            LyricsScroll.SizeChanged += (_, _) => OnScrollViewportChanged();
            ToolTipService.SetToolTip(CommentToggleButton, Loc.Get("LyCommentTip", "评论"));
            ToolTipService.SetToolTip(LikeButton, Loc.Get("LyLikeTip", "点赞"));
        }

        private void OnScrollViewportChanged()
        {
            UpdateSpacers();
            var h = LyricsScroll.ViewportHeight;
            if (h > 0 && Math.Abs(h - _lastViewportH) > 40 && _lines.Count > 0 && !_staticMode)
            {
                _lastViewportH = h;
                _currentIndex = -1;
                BuildRows();
                UpdateSpacers();
                UpdateHighlight(-1);
            }
        }

        private double ViewScale
        {
            get
            {
                var h = LyricsScroll.ViewportHeight;
                return Math.Clamp((h > 0 ? h : ScaleRefH) / ScaleRefH, ScaleMin, ScaleMax);
            }
        }

        private double BaseFont => Math.Clamp(SettingsStore.LyricsFontSize * ViewScale, 12, 44);
        private double SubFont => Math.Max(10, BaseFont - 4);
        private static int LineSpacing => Math.Clamp(SettingsStore.LyricsLineSpacing, 0, 60);

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _tick.Start();
            PlaybackService.Instance.StateChanged += OnStateChanged;
            AppearanceService.Changed += OnAppearanceChanged;
            LyricsService.LyricsSaved += OnLyricsSaved;
            _coreWindow = Window.Current?.CoreWindow;
            if (_coreWindow is not null)
                _coreWindow.VisibilityChanged += OnCoreVisibilityChanged;
            ApplyAppearance();
            _commentsOpen = SettingsStore.LyricsCommentsOpen;
            ApplyCommentsPane(animate: false);
            if (_commentsOpen) _ = LoadCommentsAsync(force: true);
            _ = ReloadAsync();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            PlaybackService.Instance.StateChanged -= OnStateChanged;
            AppearanceService.Changed -= OnAppearanceChanged;
            LyricsService.LyricsSaved -= OnLyricsSaved;
            if (_coreWindow is not null)
                _coreWindow.VisibilityChanged -= OnCoreVisibilityChanged;
            _coreWindow = null;
            _tick.Stop();
            _toastTimer?.Stop();
        }

        // ---------------- 歌词保存提示 ----------------

        private Windows.UI.Xaml.DispatcherTimer? _toastTimer;
        private int _toastElapsedMs;

        /// <summary>歌词写入完成后提示保存位置（事件可能来自后台线程，需回到 UI 线程）。</summary>
        private void OnLyricsSaved(object? sender, LyricsSavedEventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                var text = e.Kind == LyricsSaveKind.LrcFile
                    ? Loc.Format("CsLy122", "歌词已保存到歌曲目录：{0}", e.FileName)
                    : Loc.Format("CsLy123", "未能写入歌曲目录，歌词已缓存到本地（{0}）", e.Title);
                ShowToast(text);
            });
        }

        private void ShowToast(string text)
        {
            ToastText.Text = text;
            ToastBar.Opacity = 1;
            ToastBar.Visibility = Visibility.Visible;

            _toastElapsedMs = 0;
            if (_toastTimer is null)
            {
                _toastTimer = new Windows.UI.Xaml.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(40),
                };
                _toastTimer.Tick += OnToastTick;
            }
            _toastTimer.Start();
        }

        /// <summary>显示约 2.6 秒后淡出（40ms 步进手动补间，避免 Storyboard 目标属性问题）。</summary>
        private void OnToastTick(object? sender, object e)
        {
            _toastElapsedMs += 40;
            if (_toastElapsedMs < 2600) return;

            var progress = (_toastElapsedMs - 2600) / 400.0;
            if (progress >= 1)
            {
                _toastTimer?.Stop();
                ToastBar.Visibility = Visibility.Collapsed;
                ToastBar.Opacity = 0;
                return;
            }
            ToastBar.Opacity = 1 - progress;
        }

        private Windows.UI.Core.CoreWindow? _coreWindow;

        /// <summary>从后台回到前台时补一次检查（后台切歌时事件可能被挂起错过）。</summary>
        private void OnCoreVisibilityChanged(Windows.UI.Core.CoreWindow sender, Windows.UI.Core.VisibilityChangedEventArgs args)
        {
            if (!args.Visible) return;
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => _ = ReloadAsync());
        }

        /// <summary>设置页修改亚克力参数时立即刷新歌词页背景。</summary>
        private void OnAppearanceChanged() => ApplyBackground();

        private void OnStateChanged(object? sender, (PlaybackRequest Request, bool IsPlaying) e)
        {
            // 事件可能来自媒体线程：必须回 UI 线程再访问 XAML，否则更新会被吞掉（出现仍是上一首歌词）
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                ApplyAppearance();
                _ = ReloadAsync();
                if (_commentsOpen) _ = LoadCommentsAsync(force: true);
            });
        }

        /// <summary>应用歌词页外观：封面显示/尺寸、背景模式。</summary>
        private void ApplyAppearance()
        {
            var showCover = SettingsStore.LyricsShowCover;
            CoverTile.Visibility = showCover ? Visibility.Visible : Visibility.Collapsed;
            if (showCover)
            {
                var size = Math.Clamp(SettingsStore.LyricsCoverSize, 80, 400);
                CoverTile.Width = size;
                CoverTile.Height = size;
                CoverImage.Width = size;
                CoverImage.Height = size;
            }
            ApplyBackground();
        }

        /// <summary>背景：0 纯色 / 1 封面毛玻璃 / 2 封面主题渐变（从封面取主题色的对角渐变）。可单独切换亚克力。</summary>
        private void ApplyBackground()
        {
            // 动态视频背景开启时，歌词页一律透明：视频与亚克力色罩由 Shell 统一垫在下面
            if ((SettingsStore.VideoBackdropEnabled && !string.IsNullOrEmpty(SettingsStore.VideoBackdropToken)) || SettingsStore.SpectrumEnabled)
            {
                if (BackdropImage.Source is not null) BackdropImage.Source = null;
                if (BackdropImage.Opacity != 0) BackdropImage.Opacity = 0;
                BackdropShade.Visibility = Visibility.Collapsed;
                if (RootGrid.Background is not null) RootGrid.Background = null;
                return;
            }

            // 歌词页独立的亚克力开关优先
            if (SettingsStore.LyricsAcrylicEnabled)
            {
                if (BackdropImage.Source is not null) BackdropImage.Source = null;
                if (BackdropImage.Opacity != 0) BackdropImage.Opacity = 0;
                BackdropShade.Visibility = Visibility.Collapsed;
                // 每次都重建刷子：让深浅配色与两个不透明度滑块即时生效
                RootGrid.Background = AppearanceService.CreateLyricsAcrylic();
                return;
            }

            int mode = SettingsStore.LyricsBackground;
            var cover = CoverImage.Source as BitmapImage;

            if (mode == 1 && cover is not null)
            {
                if (!ReferenceEquals(BackdropImage.Source, cover) || BackdropImage.Opacity != 0.45)
                {
                    BackdropImage.Source = cover;
                    BackdropImage.Opacity = 0.45;
                    BackdropShade.Visibility = Visibility.Visible;
                }
                if (RootGrid.Background is not null)
                    RootGrid.Background = null;
                return;
            }

            // 封面主题渐变：采样是异步的，先把上一模式的封面底图撤掉，避免渐变出来前露出一帧毛玻璃
            if (mode == 2)
            {
                if (BackdropImage.Source is not null) BackdropImage.Source = null;
                if (BackdropImage.Opacity != 0) BackdropImage.Opacity = 0;
                BackdropShade.Visibility = Visibility.Collapsed;
                ApplyCoverGradient();
                return;
            }

            // 纯色回退
            if (BackdropImage.Source is not null)
                BackdropImage.Source = null;
            if (BackdropImage.Opacity != 0)
                BackdropImage.Opacity = 0;
            BackdropShade.Visibility = Visibility.Collapsed;
            // 关闭歌词页亚克力时使用本地纯色底，避免透出界面亚克力
            RootGrid.Background = AppearanceService.CreateSolidSurface();
        }

        // ---------------- 封面主题渐变（背景 mode 2） ----------------

        private int _gradientToken;
        private string? _gradientKey;
        private bool _gradientLight;

        /// <summary>封面主题渐变：取当前歌曲封面的主题色，铺一层对角渐变；同一首歌/同一配色不重复采样。</summary>
        private void ApplyCoverGradient()
        {
            var item = PlaybackService.Instance.Current;
            var light = AppearanceService.IsLightSurface();
            var key = item is null ? "" : LyricsCache.KeyFor(item);

            if (key == _gradientKey && light == _gradientLight && RootGrid.Background is ImageBrush)
                return;   // 已有正确的渐变，别在每次状态刷新时重算

            _gradientKey = key;
            _gradientLight = light;
            var token = ++_gradientToken;
            _ = BuildCoverGradientAsync(item, light, token);
        }

        private async Task BuildCoverGradientAsync(PlaybackRequest? item, bool light, int token)
        {
            Color[]? cells = null;
            try
            {
                if (item?.LocalFile is not null)
                    cells = await ColorPaletteService.GetCellColorsAsync(item.LocalFile);
                else if (!string.IsNullOrWhiteSpace(item?.CoverUri)
                         && Uri.TryCreate(item.CoverUri, UriKind.Absolute, out var uri))
                    cells = await ColorPaletteService.GetCellColorsAsync(uri);
            }
            catch { }

            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                // 期间换了歌/切了模式：丢弃这次结果
                if (token != _gradientToken || SettingsStore.LyricsBackground != 2) return;

                if (BackdropImage.Source is not null) BackdropImage.Source = null;
                if (BackdropImage.Opacity != 0) BackdropImage.Opacity = 0;
                BackdropShade.Visibility = Visibility.Collapsed;

                RootGrid.Background = cells is null
                    ? AppearanceService.CreateSolidSurface()
                    : BuildMeshBrush(cells, light);
            });
        }

        private const int MeshSize = 192;

        /// <summary>
        /// 10×10 区域主色 → 整页网格渐变：先把色块表双线性插值放大成位图（色块之间自然过渡），
        /// 再做两遍轻模糊抹掉插值的折线感，最后用 ImageBrush 铺满。每个色块都先朝主题底色混合，
        /// 保证正文对比度。
        /// </summary>
        private static Brush BuildMeshBrush(Color[] cells, bool light)
        {
            const int grid = ColorPaletteService.GridSize;
            var target = light ? Colors.White : Color.FromArgb(255, 0x16, 0x16, 0x16);
            var blend = light ? 0.50 : 0.55;

            var pts = new Color[cells.Length];
            for (var i = 0; i < cells.Length && i < pts.Length; i++)
                pts[i] = Mix(target, NormalizeForSurface(cells[i], light), blend);

            var size = MeshSize;
            var buf = new byte[size * size * 4];

            for (var y = 0; y < size; y++)
            {
                var gy = (y + 0.5) / size * grid - 0.5;
                var y0 = (int)Math.Floor(gy);
                var fy = gy - y0;

                for (var x = 0; x < size; x++)
                {
                    var gx = (x + 0.5) / size * grid - 0.5;
                    var x0 = (int)Math.Floor(gx);
                    var fx = gx - x0;

                    var c = Bilinear(pts, x0, y0, fx, fy);
                    var i = (y * size + x) * 4;
                    buf[i] = c.B;
                    buf[i + 1] = c.G;
                    buf[i + 2] = c.R;
                    buf[i + 3] = 255;
                }
            }

            Blur(buf, size, passes: 2);

            var wb = new Windows.UI.Xaml.Media.Imaging.WriteableBitmap(size, size);
            using (var s = wb.PixelBuffer.AsStream())
                s.Write(buf, 0, buf.Length);
            wb.Invalidate();

            return new ImageBrush { ImageSource = wb, Stretch = Stretch.UniformToFill };
        }

        private static Color Bilinear(Color[] pts, int x0, int y0, double fx, double fy)
        {
            const int grid = ColorPaletteService.GridSize;
            Color At(int cx, int cy)
            {
                cx = Math.Clamp(cx, 0, grid - 1);
                cy = Math.Clamp(cy, 0, grid - 1);
                return pts[cy * grid + cx];
            }

            var c00 = At(x0, y0);
            var c10 = At(x0 + 1, y0);
            var c01 = At(x0, y0 + 1);
            var c11 = At(x0 + 1, y0 + 1);

            byte Ch(double a, double b, double c, double d)
            {
                var top = a * (1 - fx) + b * fx;
                var bottom = c * (1 - fx) + d * fx;
                return (byte)Math.Clamp(Math.Round(top * (1 - fy) + bottom * fy), 0, 255);
            }

            return Color.FromArgb(255,
                Ch(c00.R, c10.R, c01.R, c11.R),
                Ch(c00.G, c10.G, c01.G, c11.G),
                Ch(c00.B, c10.B, c01.B, c11.B));
        }

        /// <summary>可分离盒式模糊（横向 + 纵向各一遍算一次 pass），半径小，用来软化色块边界。</summary>
        private static void Blur(byte[] buf, int size, int passes)
        {
            var tmp = new byte[buf.Length];
            for (var p = 0; p < passes; p++)
            {
                BoxPass(buf, tmp, size, horizontal: true);
                BoxPass(tmp, buf, size, horizontal: false);
            }
        }

        private static void BoxPass(byte[] src, byte[] dst, int size, bool horizontal)
        {
            const int r = 3;
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    int sr = 0, sg = 0, sb = 0, n = 0;
                    for (var k = -r; k <= r; k++)
                    {
                        var yy = horizontal ? y : Math.Clamp(y + k, 0, size - 1);
                        var xx = horizontal ? Math.Clamp(x + k, 0, size - 1) : x;
                        var i = (yy * size + xx) * 4;
                        sr += src[i + 2];
                        sg += src[i + 1];
                        sb += src[i];
                        n++;
                    }

                    var o = (y * size + x) * 4;
                    dst[o] = (byte)(sb / n);
                    dst[o + 1] = (byte)(sg / n);
                    dst[o + 2] = (byte)(sr / n);
                    dst[o + 3] = 255;
                }
            }
        }

        /// <summary>把封面色压/提到安全亮度区间，避免白色封面导致深色主题文字看不清、黑色封面变成死黑。</summary>
        private static Color NormalizeForSurface(Color c, bool light)
        {
            var lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
            if (!light)
            {
                if (lum <= 0.40 || lum <= 0.0001) return c;
                var k = 0.40 / lum;
                return Color.FromArgb(255,
                    (byte)Math.Min(255, c.R * k),
                    (byte)Math.Min(255, c.G * k),
                    (byte)Math.Min(255, c.B * k));
            }

            if (lum >= 0.66 || lum >= 0.9999) return c;
            var t = (0.66 - lum) / (1 - lum);
            return Mix(c, Colors.White, t);
        }

        private static Color Mix(Color a, Color b, double t)
        {
            t = Math.Clamp(t, 0, 1);
            return Color.FromArgb(255,
                (byte)Math.Round(a.R * (1 - t) + b.R * t),
                (byte)Math.Round(a.G * (1 - t) + b.G * t),
                (byte)Math.Round(a.B * (1 - t) + b.B * t));
        }

        private async Task ReloadAsync(bool force = false)
        {
            var item = PlaybackService.Instance.Current;
            if (item is null)
            {
                _loadedKey = null;
                ShowEmpty(Loc.Get("CsLy247", "暂无播放歌曲"), Loc.Get("CsLy247", "去音乐库点一首歌开始"));
                return;
            }

            TitleText.Text = item.Title;
            ArtistText.Text = item.Artist ?? "";

            // 只有换歌（或手动刷新）时才重新加载歌词与封面，避免播放状态变化反复请求
            var key = LyricsCache.KeyFor(item);
            if (!force && key == _loadedKey) return;
            _loadedKey = key;
            _loadedPath = item.LocalFile?.Path;

            SetBusy(true);
            try
            {
                var lines = await LyricsService.GetLyricsAsync(item);
                if (lines.Count > 0) SetLines(lines);
                else ShowEmpty(Loc.Get("CsLy265", "未找到歌词"),
                    item.CloudSongId is not null
                        ? Loc.Get("CsLy267", "点击右上角「获取在线歌词」从云来源拉取")
                        : Loc.Get("CsLy268", "可将同名 .lrc 放在歌曲目录，或点击右上角「获取在线歌词」在线搜索"));
            }
            catch
            {
                ShowEmpty(Loc.Get("CsLy272", "歌词读取失败"), Loc.Get("CsLy272", "歌词服务读取异常，请稍后再试"));
            }
            finally
            {
                SetBusy(false);
            }
            _ = LoadCoverAsync(item);
        }

        private void SetLines(IReadOnlyList<LrcLine> lines)
        {
            _lines = lines;
            _currentIndex = -1;
            _staticMode = lines.Count == 1 && lines[0].Time == TimeSpan.Zero;

            EmptyPanel.Visibility = Visibility.Collapsed;
            LyricsScroll.Visibility = Visibility.Collapsed;
            StaticScroll.Visibility = Visibility.Collapsed;

            if (_staticMode)
            {
                StaticText.Text = lines[0].Text.Trim();
                StaticScroll.Visibility = Visibility.Visible;
                return;
            }

            BuildRows();
            LyricsScroll.Visibility = Visibility.Visible;
            UpdateSpacers();
            UpdateHighlight(-1);
        }

        private void BuildRows()
        {
            LyricsPanel.Children.Clear();
            _rows.Clear();
            _rowBlocks.Clear();

            bool showTranslation = SettingsStore.LyricsShowTranslation;
            var baseFont = BaseFont;
            var subFont = SubFont;
            var translationBrush = (Brush?)Application.Current.Resources["LyricsTranslationBrush"];
            var spacing = LineSpacing;

            LyricsPanel.Children.Add(_topSpacer);
            foreach (var line in _lines)
            {
                bool hasTranslation = showTranslation && !string.IsNullOrWhiteSpace(line.Translation);
                var row = new Grid
                {
                    MinHeight = baseFont + 22,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 0, 0, spacing),
                };

                var tb = new TextBlock
                {
                    Text = line.Text,
                    FontSize = baseFont,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                };

                if (hasTranslation)
                {
                    row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    tb.VerticalAlignment = VerticalAlignment.Center;
                    tb.Margin = new Thickness(0, 0, 0, 4);
                    Grid.SetRow(tb, 0);
                    row.Children.Add(tb);

                    var sub = new TextBlock
                    {
                        Text = line.Translation,
                        FontSize = subFont,
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = translationBrush ?? new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x80, 0x80, 0x80)),
                        Opacity = 0.85,
                    };
                    Grid.SetRow(sub, 1);
                    row.Children.Add(sub);
                }
                else
                {
                    tb.VerticalAlignment = VerticalAlignment.Center;
                    row.Children.Add(tb);
                }

                _rows.Add(row);
                _rowBlocks.Add(tb);
                LyricsPanel.Children.Add(row);
            }
            LyricsPanel.Children.Add(_bottomSpacer);
        }

        private void UpdateSpacers()
        {
            if (LyricsScroll.ViewportHeight <= 0) return;
            var half = LyricsScroll.ViewportHeight / 2;
            _topSpacer.Height = half;
            _bottomSpacer.Height = half;
        }

        private void OnTick()
        {
            if (_staticMode || _lines.Count == 0) return;

            var pos = PlaybackService.Instance.PositionMs;
            int idx = 0;
            for (int i = _lines.Count - 1; i >= 0; i--)
            {
                if (_lines[i].Time.TotalMilliseconds <= pos) { idx = i; break; }
            }

            if (idx == _currentIndex) return;
            if (idx > _currentIndex || _currentIndex - idx >= 5)
                UpdateHighlight(idx);
        }

        private void UpdateHighlight(int index)
        {
            if (index == _currentIndex) return;
            _currentIndex = index;

            var accent = (Brush?)Application.Current.Resources["LyricsHighlightBrush"];
            var semibold = Windows.UI.Text.FontWeights.SemiBold;
            var normal = Windows.UI.Text.FontWeights.Normal;
            double big = BaseFont + 2, small = BaseFont;

            for (int i = 0; i < _rowBlocks.Count; i++)
            {
                var tb = _rowBlocks[i];
                bool isCurrent = i == index;
                tb.FontSize = isCurrent ? big : small;
                tb.FontWeight = isCurrent ? semibold : normal;
                if (isCurrent && accent is not null)
                    tb.Foreground = accent;
                else
                    tb.ClearValue(TextBlock.ForegroundProperty);
            }

            if (index >= 0 && index < _rows.Count)
                StartCenteredScroll(index);
        }

        private void StartCenteredScroll(int index)
        {
            if (LyricsScroll.ViewportHeight <= 0) return;
            try
            {
                var row = _rows[index];
                var pt = row.TransformToVisual(LyricsScroll).TransformPoint(new Windows.Foundation.Point(0, 0));
                var rowH = row.ActualHeight > 0 ? row.ActualHeight : DefaultRowHeight;
                var desired = (LyricsScroll.ViewportHeight - rowH) / 2;
                var target = LyricsScroll.VerticalOffset + (pt.Y - desired);
                target = Math.Max(0, Math.Min(target, LyricsScroll.ScrollableHeight));
                LyricsScroll.ChangeView(null, target, null, false);
            }
            catch { }
        }

        private void ShowEmpty(string title, string hint)
        {
            _lines = Array.Empty<LrcLine>();
            _staticMode = false;
            _currentIndex = -1;
            EmptyText.Text = title;
            EmptyHint.Text = hint;
            EmptyPanel.Visibility = Visibility.Visible;
            LyricsScroll.Visibility = Visibility.Collapsed;
            StaticScroll.Visibility = Visibility.Collapsed;
        }

        private void SetBusy(bool busy)
        {
            LoadingRing.IsActive = busy;
            LoadingRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (busy)
            {
                LyricsScroll.Visibility = Visibility.Collapsed;
                StaticScroll.Visibility = Visibility.Collapsed;
                EmptyPanel.Visibility = Visibility.Collapsed;
            }
        }

        // ---------------- 封面（异形封面解析：内嵌封面优先 + 系统缩略图回退） ----------------

        private async Task LoadCoverAsync(PlaybackRequest item)
        {
            if (item is not { LocalFile: not null })
            {
                // 在线歌曲：直接加载请求携带的网络封面 URL
                if (!string.IsNullOrWhiteSpace(item.CoverUri))
                {
                    try
                    {
                        var webImg = new BitmapImage(new Uri(item.CoverUri));
                        await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                        {
                            CoverImage.Source = webImg;
                            CoverFallback.Visibility = Visibility.Collapsed;
                            ApplyBackground();
                        });
                    }
                    catch { }
                }
                return;
            }
            BitmapImage? bmp = null;
            try
            {
                // 与音乐页同一条封面链路：内嵌（头/尾/整文件 + 签名扫描）→ 系统缩略图
                bmp = await CoverService.LoadBitmapAsync(item.LocalFile, 220);
            }
            catch { }

            if (bmp is null)
                return;

            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                try
                {
                    CoverImage.Source = bmp;
                    CoverFallback.Visibility = Visibility.Collapsed;
                    ApplyBackground();
                }
                catch { }
            });
        }

        private void OnCoverFailed(object sender, ExceptionRoutedEventArgs e)
        {
            if (sender is Image img)
            {
                img.Source = null;
                if (CoverFallback is not null)
                    CoverFallback.Visibility = Visibility.Visible;
            }
        }

        private async void OnFetchCloudClick(object sender, RoutedEventArgs e)
        {
            var item = PlaybackService.Instance.Current;
            if (item is null)
            {
                await ShowDialog(Loc.Get("CsLy521", "云歌词"), Loc.Get("CsLy521", "当前没有正在播放的歌曲。"));
                return;
            }

            CloudLyricsButton.IsEnabled = false;
            CloudLyricsButtonText.Text = Loc.Get("CsLy526", "获取中…");
            try
            {
                var fromCloud = item.CloudSongId is not null;
                var lines = await LyricsService.GetOnlineLyricsAsync(item);
                if (lines is { Count: > 0 })
                {
                    // 保存结果由 LyricsService.LyricsSaved 事件弹出轻提示，不再用对话框打断
                    SetLines(lines);
                }
                else
                {
                    await ShowDialog(Loc.Get("CsLy538", "云歌词"), fromCloud
                        ? Loc.Get("CsLy539", "该歌曲没有可用的在线歌词。")
                        : Loc.Get("CsLy540", "未匹配到在线歌词，可在设置里换一个歌词来源再试。"));
                }
            }
            catch
            {
                await ShowDialog(Loc.Get("CsLy545", "云歌词"), Loc.Get("CsLy545", "在线歌词获取失败，请检查网络后重试。"));
            }
            finally
            {
                CloudLyricsButtonText.Text = Loc.Get("CsLy549", "获取在线歌词");
                CloudLyricsButton.IsEnabled = true;
            }
        }

        // ---------------- 右侧评论栏 ----------------

        private const double CommentsPaneWidth = 340;
        private bool _commentsOpen;
        private string _commentsKey = "";
        private bool _commentsBusy;
        private Storyboard? _commentsStoryboard;

        private ICloudSocialService? SocialOf(PlaybackRequest? item)
        {
            // 目前只有网易云实现了点赞/评论后端；酷狗按「不支持」处理
            if (!string.Equals(item?.CloudProviderId, "netease", StringComparison.OrdinalIgnoreCase))
                return null;
            return new NeteaseCloudMusicService();
        }

        private void OnToggleCommentsClick(object sender, RoutedEventArgs e)
        {
            _commentsOpen = !_commentsOpen;
            SettingsStore.LyricsCommentsOpen = _commentsOpen;
            ApplyCommentsPane(animate: true);
            if (_commentsOpen)
                _ = LoadCommentsAsync(force: true);
        }

        private void ApplyCommentsPane(bool animate)
        {
            if (!animate)
            {
                CommentsPane.Visibility = _commentsOpen ? Visibility.Visible : Visibility.Collapsed;
                CommentsPane.Width = _commentsOpen ? CommentsPaneWidth : 0;
                return;
            }

            _commentsStoryboard?.Stop();
            if (_commentsOpen)
            {
                CommentsPane.Visibility = Visibility.Visible;
                var open = new DoubleAnimation
                {
                    From = 0,
                    To = CommentsPaneWidth,
                    Duration = TimeSpan.FromMilliseconds(260),
                    EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut },
                    EnableDependentAnimation = true,
                };
                Storyboard.SetTarget(open, CommentsPane);
                Storyboard.SetTargetProperty(open, "Width");
                _commentsStoryboard = new Storyboard();
                _commentsStoryboard.Children.Add(open);
                _commentsStoryboard.Begin();
            }
            else
            {
                var close = new DoubleAnimation
                {
                    From = CommentsPane.ActualWidth > 0 ? CommentsPane.ActualWidth : CommentsPaneWidth,
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(260),
                    EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut },
                    EnableDependentAnimation = true,
                };
                Storyboard.SetTarget(close, CommentsPane);
                Storyboard.SetTargetProperty(close, "Width");
                var sb = new Storyboard();
                sb.Children.Add(close);
                _commentsStoryboard = sb;
                sb.Completed += (_, _) =>
                {
                    if (!_commentsOpen) CommentsPane.Visibility = Visibility.Collapsed;
                };
                sb.Begin();
            }
        }

        // ---------------- 点赞 ----------------

        private bool _liked;

        private void SetLikeUi(bool liked)
        {
            _liked = liked;
            LikeIcon.Glyph = liked ? "\uEB51" : "\uEB52";
            LikeText.Text = liked ? Loc.Get("CsCm9", "已点赞") : Loc.Get("CsCm10", "点赞");
        }

        private async void OnLikeClick(object sender, RoutedEventArgs e)
        {
            var item = PlaybackService.Instance.Current;
            var social = SocialOf(item);
            if (social is null || item is null) return;

            if (!NeteaseCloudMusicService.IsLoggedIn)
            {
                CommentsStatusText.Text = Loc.Get("CsSocNeedLogin", "需要登录后操作");
                CommentsStatusText.Visibility = Visibility.Visible;
                return;
            }

            LikeButton.IsEnabled = false;
            try
            {
                var song = SongOf(item);
                var want = !_liked;
                var result = await social.SetSongLikeAsync(song, want);
                if (result.Ok)
                {
                    SetLikeUi(want);
                    CommentsStatusText.Text = result.Message;
                    CommentsStatusText.Visibility = Visibility.Visible;
                }
                else
                {
                    CommentsStatusText.Text = result.Message;
                    CommentsStatusText.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                AppLog.Log("like failed: " + ex.GetType().Name);
            }
            finally
            {
                LikeButton.IsEnabled = true;
            }
        }

        private static CloudSong SongOf(PlaybackRequest item) => new()
        {
            Id = item.CloudSongId ?? "",
            CloudSongId = item.CloudSongId ?? "",
            ProviderId = item.CloudProviderId ?? "",
            Title = item.Title ?? "",
            Artist = item.Artist ?? "",
        };

        /// <summary>按当前曲目刷新点赞按钮的收藏状态（失败就保持未点赞态）。</summary>
        private async Task RefreshLikeStateAsync(PlaybackRequest item)
        {
            LikeButton.Visibility = Visibility.Visible;
            SetLikeUi(false);
            if (!NeteaseCloudMusicService.IsLoggedIn || string.IsNullOrEmpty(item.CloudSongId))
                return;
            try
            {
                var ids = await NeteaseCloudMusicService.GetLikedSongIdsAsync();
                SetLikeUi(ids.Contains(item.CloudSongId!));
            }
            catch { }
        }
        private void OnRefreshCommentsClick(object sender, RoutedEventArgs e) => _ = LoadCommentsAsync(force: true);

        private async Task LoadCommentsAsync(bool force = false)
        {
            var item = PlaybackService.Instance.Current;
            var social = SocialOf(item);

            CommentsStatusText.Visibility = Visibility.Visible;
            CommentsList.Visibility = Visibility.Collapsed;
            CommentsList.ItemsSource = null;

            if (item is null)
            {
                CommentsHeaderText.Text = Loc.Get("CsCm1", "评论");
                CommentsStatusText.Text = Loc.Get("CsCm2", "暂无播放歌曲");
                CommentInputRow.Visibility = Visibility.Collapsed;
                CommentsLoginHint.Visibility = Visibility.Collapsed;
                return;
            }

            CommentsHeaderText.Text = Loc.Get("CsCm1", "评论");
            _ = RefreshLikeStateAsync(item);

            if (social is null)
            {
                CommentsStatusText.Text = string.Equals(item.CloudProviderId, "kugou", StringComparison.OrdinalIgnoreCase)
                    ? Loc.Get("CsCm3", "酷狗暂不支持评论")
                    : Loc.Get("CsCm4", "该曲目来自本地或暂不支持的来源");
                CommentInputRow.Visibility = Visibility.Collapsed;
                CommentsLoginHint.Visibility = Visibility.Collapsed;
                return;
            }

            var key = item.CloudProviderId + ":" + item.CloudSongId;
            if (!force && key == _commentsKey && CommentsList.ItemsSource is not null)
                return;
            _commentsKey = key;

            if (_commentsBusy) return;
            _commentsBusy = true;
            CommentsStatusText.Text = Loc.Get("CsCm5", "正在加载评论…");
            try
            {
                var song = new CloudSong
                {
                    Id = item.CloudSongId ?? "",
                    CloudSongId = item.CloudSongId ?? "",
                    ProviderId = item.CloudProviderId ?? "",
                    Title = item.Title ?? "",
                    Artist = item.Artist ?? "",
                };
                var list = await social.GetCommentsAsync(song, 0, 50);
                if (list is null)
                {
                    CommentsStatusText.Text = Loc.Get("CsCm6", "评论加载失败，请稍后再试");
                    CommentsStatusText.Visibility = Visibility.Visible;
                    return;
                }

                if (list.Count == 0)
                {
                    CommentsStatusText.Text = Loc.Get("CsCm7", "暂无评论");
                    CommentsStatusText.Visibility = Visibility.Visible;
                }
                else
                {
                    CommentsList.ItemsSource = list;
                    CommentsList.Visibility = Visibility.Visible;
                    CommentsStatusText.Visibility = Visibility.Collapsed;
                }

                var loggedIn = NeteaseCloudMusicService.IsLoggedIn;
                CommentInputRow.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;
                CommentsLoginHint.Visibility = loggedIn ? Visibility.Collapsed : Visibility.Visible;
            }
            catch (Exception ex)
            {
                AppLog.Log("comments load failed: " + ex.GetType().Name);
                CommentsStatusText.Text = Loc.Get("CsCm6", "评论加载失败，请稍后再试");
                CommentsStatusText.Visibility = Visibility.Visible;
            }
            finally
            {
                _commentsBusy = false;
            }
        }

        private async void OnSendCommentClick(object sender, RoutedEventArgs e)
        {
            var item = PlaybackService.Instance.Current;
            var social = SocialOf(item);
            if (social is null || item is null) return;

            var text = CommentBox.Text?.Trim() ?? "";
            if (text.Length == 0) return;

            CommentSendButton.IsEnabled = false;
            try
            {
                var song = new CloudSong
                {
                    Id = item.CloudSongId ?? "",
                    CloudSongId = item.CloudSongId ?? "",
                    ProviderId = item.CloudProviderId ?? "",
                    Title = item.Title ?? "",
                    Artist = item.Artist ?? "",
                };
                var result = await social.PostCommentAsync(song, text);
                CommentsStatusText.Text = result.Message;
                CommentsStatusText.Visibility = Visibility.Visible;
                if (result.Ok)
                {
                    CommentBox.Text = "";
                    await LoadCommentsAsync(force: true);
                }
            }
            catch (Exception ex)
            {
                AppLog.Log("comment post failed: " + ex.GetType().Name);
                CommentsStatusText.Text = Loc.Get("CsCm8", "发送失败，请稍后再试");
                CommentsStatusText.Visibility = Visibility.Visible;
            }
            finally
            {
                CommentSendButton.IsEnabled = true;
            }
        }
        private static async Task ShowDialog(string title, string content)
        {
            try
            {
                await new ContentDialog
                {
                    Title = title,
                    Content = content,
                    CloseButtonText = Loc.Get("CsLy562", "好"),
                }.ShowAsync();
            }
            catch { }
        }
    }
}