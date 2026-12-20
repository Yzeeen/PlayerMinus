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
using MediaPlayerPlus.Uwp.Models;
using MediaPlayerPlus.Uwp.Services;
using MediaPlayerPlus.Uwp.Views;
using Windows.ApplicationModel.Core;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Shapes;
using Windows.Foundation;

namespace MediaPlayerPlus.Uwp
{
    /// <summary>
    /// 侧边栏布局式（WinUI3 同款）：NavigationView 左侧栏 + ContentFrame 承载各页。
    /// 目前仅有"音乐"主页；将来加设置/云音乐等项只需加一个 NavigationViewItem。
    /// </summary>
    public sealed partial class Shell : Page
    {
        private const double MinPaneWidth = 160;
        private const double MaxPaneWidth = 400;
        private static readonly NavigationTransitionInfo NavTrans = new EntranceNavigationTransitionInfo();
        private string? _lyricsReturnSection;
        private bool _overlayMode;

        /// <summary>磁贴离屏合成宿主（透明、1x1、位于可视区外），仅供 RenderTargetBitmap 使用。</summary>
        public Panel TileHost => TileRenderHost;

        public Shell()
        {
            this.InitializeComponent();
            Loaded += OnLoaded;
            NowPlayingBar.TitleClicked += (_, _) => HandleNowPlayingTitleClick();
            ContentFrame.Navigated += OnContentNavigated;
            Unloaded += OnShellUnloaded;

            // 视频播放下播放栏自动隐藏：任意鼠标移动/按下都唤出并重置 3 秒计时
            RootGrid.AddHandler(UIElement.PointerMovedEvent,
                new Windows.UI.Xaml.Input.PointerEventHandler(OnShellPointerActivity), true);
            RootGrid.AddHandler(UIElement.PointerPressedEvent,
                new Windows.UI.Xaml.Input.PointerEventHandler(OnShellPointerActivity), true);
            PlaybackService.Instance.StateChanged += OnPlaybackStateChangedForChrome;
        }

        private void OnShellUnloaded(object sender, RoutedEventArgs e)
            => PlaybackService.Instance.StateChanged -= OnPlaybackStateChangedForChrome;

        // ---------------- 视频模式：播放栏滑动隐藏 + 全屏按钮 ----------------

        private bool _videoMode;
        private bool _barHidden;
        private double _barHeight = 120;
        private DateTime _barLastActivity = DateTime.Now;
        private Windows.UI.Xaml.DispatcherTimer? _barHideTimer;
        private Storyboard? _barStoryboard;
        private string? _videoReturnSection;
        private string? _lastChromeSig;

        private static bool IsVideoRequest(PlaybackRequest? request)
        {
            var path = request?.LocalFile?.Path;
            if (string.IsNullOrEmpty(path)) return false;
            return System.IO.Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm"
                    or ".m4v" or ".flv" or ".ts" or ".mpg" or ".mpeg" or ".3gp" => true,
                _ => false,
            };
        }

        private void OnPlaybackStateChangedForChrome(object? sender, (PlaybackRequest Request, bool IsPlaying) e)
            => _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                UpdateVideoChrome();
                SyncSpectrumSource();
            });

        /// <summary>播放项/页面变化时切换视频模式：侧栏与亚克力只在视频播放页停用。</summary>
        private void UpdateVideoChrome()
        {
            var onVideoPage = ContentFrame.CurrentSourcePageType == typeof(VideoPlayerPage);
            var isVideo = IsVideoRequest(PlaybackService.Instance.Current);
            var active = onVideoPage && isVideo;
            var playing = PlaybackService.Instance.IsPlaying;

            var sig = $"page={onVideoPage} video={isVideo} playing={playing}";
            if (sig != _lastChromeSig)
            {
                _lastChromeSig = sig;
                AppLog.Log($"chrome: {sig} active={active} hidden={_barHidden}");
            }

            NowPlayingBar.SetFullscreenVisible(active);
            NowPlayingBar.SetBarTransparent(active);

            if (!active)
            {
                var wasVideo = _videoMode;
                _videoMode = false;
                if (wasVideo) ExitVideoModeChrome();
                StopBarHideTimer();
                ExitBarOverlay();
                ShowBar(false);
                return;
            }

            if (!_videoMode)
            {
                _videoMode = true;
                EnterVideoModeChrome();
                EnterBarOverlay();
            }

            // 视频时：播放时 3 秒后滑出；暂停时保持可见
            if (!playing)
            {
                StopBarHideTimer();
                ShowBar(true);
            }
            else if (_barHidden)
            {
                // 已隐藏则等待鼠标唤出，不自动弹出
            }
            else
            {
                RestartBarHideTimer();
            }
        }

        /// <summary>视频模式：隐藏侧边栏，并停用所有亚克力采样（改用纯色背景）。</summary>
        private void EnterVideoModeChrome()
        {
            NavView.IsPaneToggleButtonVisible = false;
            NavView.PaneDisplayMode = NavigationViewPaneDisplayMode.LeftMinimal;
            NavView.IsPaneOpen = false;
            ContentFrame.Padding = new Thickness(0);

            ApplyBackdrop();
        }

        private void ExitVideoModeChrome()
        {
            NavView.IsPaneToggleButtonVisible = true;
            _overlayMode = false;

            var width = Math.Clamp(SettingsStore.SidebarWidth, MinPaneWidth, MaxPaneWidth);
            var overlay = ActualWidth < width * 2;
            if (overlay)
            {
                UpdateDisplayMode(); // 会切回紧凑图标列并收起
            }
            else
            {
                NavView.OpenPaneLength = width;
                NavView.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
                NavView.IsPaneOpen = true;
                ContentFrame.Padding = new Thickness(0);
                UpdateResizerPosition();
                ApplyPaneMaterial();
            }

            ApplyBackdrop();
        }

        private void EnterBarOverlay()
        {
            BarRow.Height = new GridLength(0);
            Grid.SetRow(NowPlayingBar, 1);
            NowPlayingBar.VerticalAlignment = VerticalAlignment.Bottom;
            NowPlayingBar.HorizontalAlignment = HorizontalAlignment.Stretch;
            NowPlayingBar.Visibility = Visibility.Visible;
            _barHidden = false;
            BarSlide.Y = 0;
            _barLastActivity = DateTime.Now;
            EnsureBarWatchdog();
        }

        private void ExitBarOverlay()
        {
            Grid.SetRow(NowPlayingBar, 2);
            NowPlayingBar.VerticalAlignment = VerticalAlignment.Stretch;
            NowPlayingBar.HorizontalAlignment = HorizontalAlignment.Stretch;
            NowPlayingBar.Visibility = Visibility.Visible;
            BarSlide.Y = 0;
            BarRow.Height = GridLength.Auto;
            _barHidden = false;
        }

        /// <summary>任意鼠标活动：立即唤出并重置空闲计时。</summary>
        private void OnShellPointerActivity(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (!_videoMode) return;
            ShowBar(true);
            RestartBarHideTimer();
        }

        /// <summary>
        /// 看门狗：每秒自检一次，而不是等 PlaybackStateChanged 事件来启动一次性计时器。
        /// 原来那种"事件来了才计时"的写法，一旦事件被 Buffering/暂停续播吞掉，
        /// 就再也不会有人唤醒计时器，表现就是"播放栏不自动收起"。
        /// </summary>
        private void EnsureBarWatchdog()
        {
            if (_barHideTimer is null)
            {
                _barHideTimer = new Windows.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _barHideTimer.Tick += OnBarWatchdogTick;
            }
            if (!_barHideTimer.IsEnabled) _barHideTimer.Start();
        }

        private void OnBarWatchdogTick(object? sender, object e)
        {
            if (!_videoMode)
            {
                StopBarHideTimer();
                return;
            }
            if (_barHidden) return;
            if (!PlaybackService.Instance.IsPlaying)
            {
                // 暂停时保持可见，且不累计空闲时间
                _barLastActivity = DateTime.Now;
                return;
            }
            if ((DateTime.Now - _barLastActivity).TotalSeconds >= BarIdleSeconds)
            {
                AppLog.Log($"chrome: bar auto-hide after {BarIdleSeconds}s");
                HideBar();
            }
        }

        private const double BarIdleSeconds = 3;

        private void RestartBarHideTimer()
        {
            _barLastActivity = DateTime.Now;
            EnsureBarWatchdog();
        }

        private void StopBarHideTimer() => _barHideTimer?.Stop();

        private void ShowBar(bool animate)
        {
            if (!_barHidden && NowPlayingBar.Visibility == Visibility.Visible) return;

            _barHidden = false;
            NowPlayingBar.Visibility = Visibility.Visible;
            if (!animate)
            {
                BarSlide.Y = 0;
                return;
            }
            if (_barHeight <= 0)
            {
                BarSlide.Y = 0;
                return;
            }
            BarSlide.Y = _barHeight;
            AnimateBarSlide(0);
        }

        private void HideBar()
        {
            if (_barHidden) return;

            _barHidden = true;
            _barHeight = NowPlayingBar.ActualHeight > 0 ? NowPlayingBar.ActualHeight : _barHeight;
            if (_barHeight <= 0)
            {
                NowPlayingBar.Visibility = Visibility.Collapsed;
                return;
            }
            BarSlide.Y = 0;
            AnimateBarSlide(_barHeight, () =>
            {
                if (!_barHidden) return;
                NowPlayingBar.Visibility = Visibility.Collapsed;
                BarSlide.Y = 0;
            });
        }

        private void AnimateBarSlide(double to, Action? onCompleted = null)
        {
            _barStoryboard?.Stop();
            var sb = new Storyboard();
            var anim = new DoubleAnimation
            {
                To = to,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(anim, BarSlide);
            // TranslateTransform 的属性名是 Y（不是 CompositeTransform 的 TranslateY）
            Storyboard.SetTargetProperty(anim, "Y");
            sb.Children.Add(anim);
            if (onCompleted is not null) sb.Completed += (_, __) => onCompleted();
            _barStoryboard = sb;
            try { sb.Begin(); }
            catch (Exception ex) { AppLog.Log("Bar slide animation failed: " + ex.Message); }
        }


        private void OnContentNavigated(object sender, Windows.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            // 歌词页、视频播放页都不是侧栏项，取消/保持选中时不要用页面类型反推
            if (e.SourcePageType == typeof(LyricsPage)) NavView.SelectedItem = null;
            else if (e.SourcePageType == typeof(VideoPlayerPage)) SelectNavItemSuppressed("video");

            // 统一把当前页里的下拉弹层展开动画换成滑出
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () =>
            {
                if (ContentFrame.Content is DependencyObject page)
                    DropDownMotion.ApplyTo(page);
                UpdateVideoChrome();
            });
        }

        // ---------------- 侧栏宽度拖拽 ----------------

        private void OnPaneResizeDragDelta(object sender, DragDeltaEventArgs e)
        {
            var width = Math.Clamp(NavView.OpenPaneLength + e.HorizontalChange, MinPaneWidth, MaxPaneWidth);
            NavView.OpenPaneLength = width;
            SettingsStore.SidebarWidth = width;
            UpdateResizerPosition();
        }

        private void OnPaneResizeCompleted(object sender, DragCompletedEventArgs e) => UpdateDisplayMode();

        private void OnPaneStateChanged(NavigationView sender, object args)
        {
            LocalizeSettingsItemAsync();
            UpdateResizerPosition();
            ApplyPaneMaterial();
            if (!NavView.IsPaneOpen && _paneElement is not null)
            {
                // 收起完成：复位滑入动画留下的位移与透明度
                if (_paneElement.RenderTransform is CompositeTransform transform)
                    transform.TranslateX = 0;
                _paneElement.Opacity = 1;
            }
        }

        /// <summary>展开动画开始时就换上亚克力，避免完全展开后才出现材质；并带滑入效果。</summary>
        private void OnPaneOpening(NavigationView sender, object args)
        {
            ApplyPaneMaterial(forceAcrylic: true);
            if (_overlayMode && _paneElement is not null)
                AnimateSlideX(_paneElement, -36, 0, 200, 0.85, 1);
        }

        private void OnPaneClosing(NavigationView sender, object args)
        {
            ClearPaneMaterial();
            if (_overlayMode && _paneElement is not null)
                AnimateSlideX(_paneElement, 0, -36, 150, 1, 0.6);
        }

        /// <summary>水平滑入/滑出动画（同时可淡入淡出）。</summary>
        private static void AnimateSlideX(FrameworkElement element, double fromX, double toX,
            double durationMs, double fromOpacity, double toOpacity)
        {
            try
            {
                var transform = element.RenderTransform as CompositeTransform;
                if (transform is null)
                {
                    transform = new CompositeTransform();
                    element.RenderTransform = transform;
                }
                transform.TranslateX = fromX;
                element.Opacity = fromOpacity;

                var sb = new Storyboard();
                var slide = new DoubleAnimation
                {
                    To = toX,
                    Duration = TimeSpan.FromMilliseconds(durationMs),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(slide, transform);
                Storyboard.SetTargetProperty(slide, "TranslateX");
                sb.Children.Add(slide);

                if (Math.Abs(fromOpacity - toOpacity) > 0.001)
                {
                    var fade = new DoubleAnimation
                    {
                        To = toOpacity,
                        Duration = TimeSpan.FromMilliseconds(durationMs),
                    };
                    Storyboard.SetTarget(fade, element);
                    Storyboard.SetTargetProperty(fade, "Opacity");
                    sb.Children.Add(fade);
                }

                sb.Begin();
            }
            catch (Exception ex)
            {
                AppLog.Log("Sidebar slide animation failed: " + ex.Message);
            }
        }

        // ---------------- 覆盖式 pane：直接给系统 pane 赋亚克力刷子 ----------------

        private Panel? _paneElement;

        /// <summary>
        /// 覆盖模式展开时，系统 pane 直接采样窗口之后的桌面背景（HostBackdrop），
        /// 从而遮住下层内容区，同时保留亚克力；推拉/紧凑态恢复透明背景。
        /// </summary>
        private void ApplyPaneMaterial(bool forceAcrylic = false)
        {
            try
            {
                if (_overlayMode && (forceAcrylic || NavView.IsPaneOpen))
                {
                    _paneElement ??= FindPaneElement();
                    if (_paneElement is not null)
                        _paneElement.Background = AppearanceService.CreatePaneAcrylic();
                }
                else
                {
                    ClearPaneMaterial();
                }
            }
            catch (Exception ex)
            {
                AppLog.Log("ApplyPaneMaterial failed: " + ex.Message);
            }
        }

        private void ClearPaneMaterial()
        {
            // 清除本地值，恢复 Page.Resources 中的透明 pane 背景
            _paneElement?.ClearValue(Panel.BackgroundProperty);
        }

        private Panel? FindPaneElement()
        {
            // NavigationView 模板中的 pane 容器：PaneRoot > PaneContentGrid
            var pane = FindByName(NavView, "PaneRoot") ?? FindByName(NavView, "PaneContentGrid");
            return pane as Panel;
        }

        private static DependencyObject? FindByName(DependencyObject root, string name)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is FrameworkElement fe && fe.Name == name) return child;
                var found = FindByName(child, name);
                if (found is not null) return found;
            }
            return null;
        }

        // ---------------- 外观刷新：直接赋值刷子 ----------------

        private void OnAppearanceChanged()
        {
            ApplyBackdrop();
        }

        /// <summary>直接给根网格与 NavView 赋新刷子，避免依赖 ThemeResource 的缓存刷新。</summary>
        private void ApplyBackdrop()
        {
            if (_videoMode)
            {
                // 视频播放时暂停所有亚克力采样，统一使用纯色底
                _videoBackdrop ??= new SolidColorBrush(Color.FromArgb(255, 0x0F, 0x0F, 0x0F));
                RootGrid.Background = _videoBackdrop;
                NavView.Background = _videoBackdrop;
                ClearPaneMaterial();
                ApplyCaptionColors(false);
                ApplyVideoBackdrop();
                ApplySpectrum();
                return;
            }

            var brush = AppearanceService.CreateBackdrop();
            RootGrid.Background = brush;
            // 视频背景需要穿透到 NavView 之下：这时 NavView 必须透明，否则被亚克力色挡住
            NavView.Background = AppearanceService.HasDynamicBackground ? TransparentBrush : brush;
            ApplyPaneMaterial();
            ApplyCaptionColors(AppearanceService.IsLightActive());
            ApplyVideoBackdrop();
            ApplySpectrum();
        }

        /// <summary>视频模式下的纯色背景（避免反复创建亚克力刷子）。</summary>
        private SolidColorBrush? _videoBackdrop;


        // ---------------- 音频频谱背景 ----------------

        private Rectangle[] _spectrumBars = Array.Empty<Rectangle>();
        private readonly float[] _spectrumLatest = new float[SpectrumService.BandCount];
        private readonly float[] _spectrumShown = new float[SpectrumService.BandCount];
        private readonly object _spectrumLock = new();
        private Windows.UI.Xaml.DispatcherTimer? _spectrumTimer;
        private double _spectrumBuiltW = -1;
        private double _spectrumBuiltH = -1;
        private LinearGradientBrush? _spectrumBrush;

        private void ApplySpectrum()
        {
            if (!SettingsStore.SpectrumEnabled)
            {
                SpectrumLayer.Visibility = Visibility.Collapsed;
                StopSpectrum();
                return;
            }

            SpectrumLayer.Visibility = Visibility.Visible;
            // 样式/颜色/高度都参与建条，重新装配时丢掉旧的缓存，强制重建
            _spectrumBrush = null;
            _spectrumBuiltW = -1;
            _spectrumBuiltH = -1;
            BuildSpectrumBars();
            StartSpectrum();
        }

        private void SyncSpectrumSource()
        {
            if (!SettingsStore.SpectrumEnabled) return;
            var service = SpectrumService.Instance;
            service.Attach(PlaybackService.Instance.Current, TimeSpan.FromMilliseconds(PlaybackService.Instance.PositionMs));
            if (PlaybackService.Instance.IsPlaying) service.Resume();
            else service.Pause();
        }

        private void StartSpectrum()
        {
            if (_spectrumTimer is null)
            {
                _spectrumTimer = new Windows.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
                _spectrumTimer.Tick += OnSpectrumTick;
            }
            if (!_spectrumTimer.IsEnabled) _spectrumTimer.Start();

            SpectrumService.Instance.Bands -= OnSpectrumBands;
            SpectrumService.Instance.Bands += OnSpectrumBands;
            SyncSpectrumSource();
        }

        private void StopSpectrum()
        {
            _spectrumTimer?.Stop();
            SpectrumService.Instance.Bands -= OnSpectrumBands;
            SpectrumService.Instance.Reset();
        }

        private bool _spectrumLoggedLive;
        private int _spectrumSyncTick;

        private void OnSpectrumBands(float[] bands)
        {
            lock (_spectrumLock)
            {
                var n = Math.Min(bands.Length, _spectrumLatest.Length);
                Array.Copy(bands, _spectrumLatest, n);
            }
            if (!_spectrumLoggedLive)
            {
                var peak = 0f;
                foreach (var b in bands) if (b > peak) peak = b;
                if (peak > 0.01f)
                {
                    _spectrumLoggedLive = true;
                    AppLog.Log($"spectrum: live, peak={peak:0.000}");
                }
            }
        }

        /// <summary>按窗口尺寸铺一排等宽竖条，更新时只改高度与纵向位置。</summary>
        private void BuildSpectrumBars()
        {
            var w = RootGrid.ActualWidth;
            var h = RootGrid.ActualHeight;
            if (w <= 0 || h <= 0) return;
            if (Math.Abs(w - _spectrumBuiltW) < 1 && Math.Abs(h - _spectrumBuiltH) < 1 && _spectrumBars.Length > 0) return;

            _spectrumBuiltW = w;
            _spectrumBuiltH = h;

            if (_spectrumBrush is null)
            {
                var accent = ResolveSpectrumColor();
                var brush = new LinearGradientBrush
                {
                    StartPoint = new Point(0, 1),
                    EndPoint = new Point(0, 0),
                };
                brush.GradientStops.Add(new GradientStop
                {
                    Color = Color.FromArgb(0xC8, accent.R, accent.G, accent.B),
                    Offset = 0,
                });
                brush.GradientStops.Add(new GradientStop
                {
                    Color = Color.FromArgb(0x2E, accent.R, accent.G, accent.B),
                    Offset = 1,
                });
                _spectrumBrush = brush;
            }

            _spectrumStyle = SettingsStore.SpectrumStyle;
            SpectrumCanvas.Children.Clear();
            var n = SpectrumService.BandCount;
            var margin = Math.Max(24, w * 0.06);
            var usable = Math.Max(120, w - margin * 2);
            var slot = usable / n;
            var widthRatio = _spectrumStyle switch { 1 => 0.26, 2 => 0.44, _ => 0.58 };
            var barW = Math.Max(2, slot * widthRatio);
            var radius = _spectrumStyle switch { 1 => barW / 2, 2 => barW / 2, _ => 2 };

            var bars = new Rectangle[n];
            for (var i = 0; i < n; i++)
            {
                var bar = new Rectangle
                {
                    Width = barW,
                    Height = 2,
                    Fill = _spectrumBrush,
                    RadiusX = radius,
                    RadiusY = radius,
                };
                Canvas.SetLeft(bar, margin + slot * i + (slot - barW) / 2);
                Canvas.SetTop(bar, h - 8);
                SpectrumCanvas.Children.Add(bar);
                bars[i] = bar;
            }
            _spectrumBars = bars;
        }

        private int _spectrumStyle;

        /// <summary>频谱颜色：设置里填了 #RRGGBB 就用它，否则跟随系统强调色。</summary>
        private static Color ResolveSpectrumColor()
        {
            var custom = SettingsStore.SpectrumColor;
            if (!string.IsNullOrWhiteSpace(custom))
            {
                try
                {
                    var s = custom.Trim().TrimStart('#');
                    if (s.Length == 6)
                        return Color.FromArgb(255,
                            Convert.ToByte(s.Substring(0, 2), 16),
                            Convert.ToByte(s.Substring(2, 2), 16),
                            Convert.ToByte(s.Substring(4, 2), 16));
                }
                catch { }
            }
            return (Color)Application.Current.Resources["SystemAccentColor"];
        }

        private void OnSpectrumTick(object? sender, object e)
        {
            if (_spectrumBars.Length == 0) return;

            if (++_spectrumSyncTick >= 30)
            {
                _spectrumSyncTick = 0;
                SpectrumService.Instance.SyncPosition(TimeSpan.FromMilliseconds(PlaybackService.Instance.PositionMs));
            }

            var h = RootGrid.ActualHeight;
            if (h <= 0) return;
            var heightPercent = Math.Clamp(SettingsStore.SpectrumHeight, 8, 60);
            var maxH = Math.Max(40, h * heightPercent / 100.0);
            var baseline = h - 8;
            var mirror = _spectrumStyle == 2;

            for (var i = 0; i < _spectrumBars.Length; i++)
            {
                float target;
                lock (_spectrumLock) target = i < _spectrumLatest.Length ? _spectrumLatest[i] : 0f;

                // 抬升立刻跟手、回落带阻尼，看着不像呼吸灯
                var shown = _spectrumShown[i];
                shown = target > shown ? target : Math.Max(target, shown * 0.86f);
                _spectrumShown[i] = shown;

                var barH = Math.Max(2, shown * maxH);
                var bar = _spectrumBars[i];
                if (mirror)
                {
                    // 镜像：以窗口垂直中线为轴上下对称展开
                    bar.Height = barH * 2;
                    Canvas.SetTop(bar, h / 2 - barH);
                }
                else
                {
                    bar.Height = barH;
                    Canvas.SetTop(bar, baseline - barH);
                }
            }
        }

        // ---------------- 动态视频背景 ----------------

        private Windows.Media.Playback.MediaPlayer? _backdropPlayer;
        private string _backdropLoadedToken = "";
        private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0, 0, 0, 0));

        private static bool HasVideoBackdrop()
            => SettingsStore.VideoBackdropEnabled && !string.IsNullOrEmpty(SettingsStore.VideoBackdropToken);

        /// <summary>按设置装配视频背景：开启且选过文件才显示；播放视频时让位。</summary>
        private void ApplyVideoBackdrop()
        {
            var token = SettingsStore.VideoBackdropToken;
            var enabled = SettingsStore.VideoBackdropEnabled && !string.IsNullOrEmpty(token) && !_videoMode;

            if (!enabled)
            {
                VideoBackdropLayer.Visibility = Visibility.Collapsed;
                StopBackdropPlayer();
                return;
            }

            VideoBackdropLayer.Visibility = Visibility.Visible;
            VideoBackdropElement.Opacity = Math.Clamp(SettingsStore.VideoBackdropOpacity / 100.0, 0.05, 1.0);

            // 亚克力开启：视频之上压一层同色亚克力色罩（含明暗自适应）；关闭：视频直接垫在卡片下
            if (SettingsStore.AcrylicEnabled)
            {
                VideoBackdropWash.Visibility = Visibility.Visible;
                VideoBackdropWash.Background = AppearanceService.CreateBackdropWash();
            }
            else
            {
                VideoBackdropWash.Visibility = Visibility.Collapsed;
            }

            if (_backdropPlayer is null || _backdropLoadedToken != token)
                _ = StartBackdropPlayerAsync(token);
        }

        private async Task StartBackdropPlayerAsync(string token)
        {
            try
            {
                var file = await Windows.Storage.AccessCache.StorageApplicationPermissions
                    .FutureAccessList.GetFileAsync(token);
                StopBackdropPlayer();

                var player = new Windows.Media.Playback.MediaPlayer
                {
                    IsLoopingEnabled = true,
                    IsMuted = true,
                    AutoPlay = true,
                    Source = Windows.Media.Core.MediaSource.CreateFromStorageFile(file),
                };
                // 不接管 SMTC，避免和正在播放的音乐抢系统媒体面板
                player.CommandManager.IsEnabled = false;

                VideoBackdropElement.SetMediaPlayer(player);
                player.Play();

                _backdropPlayer = player;
                _backdropLoadedToken = token;
                AppLog.Log("backdrop video: playing " + file.Name);
            }
            catch (Exception ex)
            {
                AppLog.Log("backdrop video failed: " + ex.GetType().Name + " " + ex.Message);
                VideoBackdropLayer.Visibility = Visibility.Collapsed;
            }
        }

        private void StopBackdropPlayer()
        {
            if (_backdropPlayer is null) return;
            try
            {
                _backdropPlayer.Pause();
                VideoBackdropElement.SetMediaPlayer(null);
                _backdropPlayer.Dispose();
            }
            catch { }
            _backdropPlayer = null;
            _backdropLoadedToken = "";
        }

        // ---------------- 扩展标题栏：亚克力覆盖窗口标题栏 ----------------

        private void ApplyTitleBar()
        {
            try
            {
                CoreApplication.GetCurrentView().TitleBar.ExtendViewIntoTitleBar = true;

                ApplyCaptionColors(AppearanceService.IsLightActive());
                Window.Current.SetTitleBar(TitleDragRegion);
            }
            catch (Exception ex)
            {
                AppLog.Log("ExtendViewIntoTitleBar failed: " + ex.Message);
            }
        }

        /// <summary>标题栏三个按钮随明暗反转：浅色模式黑色前景、深色模式白色前景。</summary>
        private void ApplyCaptionColors(bool light)
        {
            try
            {
                var bar = ApplicationView.GetForCurrentView().TitleBar;
                var foreground = light ? Colors.Black : Colors.White;
                var inactiveForeground = light
                    ? Color.FromArgb(0x66, 0x00, 0x00, 0x00)
                    : Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF);
                var hoverBackground = light
                    ? Color.FromArgb(0x14, 0x00, 0x00, 0x00)
                    : Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF);
                var pressedBackground = light
                    ? Color.FromArgb(0x28, 0x00, 0x00, 0x00)
                    : Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF);

                bar.ButtonBackgroundColor = Colors.Transparent;
                bar.ButtonInactiveBackgroundColor = Colors.Transparent;
                bar.ButtonForegroundColor = foreground;
                bar.ButtonInactiveForegroundColor = inactiveForeground;
                bar.ButtonHoverBackgroundColor = hoverBackground;
                bar.ButtonHoverForegroundColor = foreground;
                bar.ButtonPressedBackgroundColor = pressedBackground;
                bar.ButtonPressedForegroundColor = foreground;
            }
            catch (Exception ex)
            {
                AppLog.Log("caption colors failed: " + ex.Message);
            }
        }

        private void UpdateResizerPosition()
        {
            // 覆盖模式下不允许自定义宽度：拖拽条只在普通推拉侧栏可用
            PaneResizer.Visibility = NavView.IsPaneOpen && !_overlayMode ? Visibility.Visible : Visibility.Collapsed;
            PaneResizer.Margin = new Thickness(Math.Max(0, NavView.OpenPaneLength - PaneResizer.Width / 2), 0, 0, 0);
        }

        // ---------------- 窄窗自适应：侧栏宽于窗口时折叠为汉堡 + 覆盖滑出 ----------------

        private void OnShellSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateDisplayMode();
            if (SpectrumLayer.Visibility == Visibility.Visible) BuildSpectrumBars();
        }

        private void UpdateDisplayMode()
        {
            if (ActualWidth <= 0) return;
            // 视频播放时侧边栏隐藏，不参与自适应布局
            if (_videoMode) return;

            // 侧栏宽度超过窗口宽度一半时，内容区过窄：收起为一列图标（紧凑态），点击汉堡展开
            var overlay = ActualWidth < Math.Clamp(SettingsStore.SidebarWidth, MinPaneWidth, MaxPaneWidth) * 2;
            if (overlay)
            {
                // 覆盖模式宽度自适应（最大 320），不接受用户自定义宽度
                NavView.OpenPaneLength = Math.Min(320, ActualWidth);
                if (!_overlayMode)
                {
                    _overlayMode = true;
                    // 进入窄窗时的默认收起：左侧保留一列图标，点击顶部汉堡才展开
                    NavView.PaneDisplayMode = NavigationViewPaneDisplayMode.LeftCompact;
                    NavView.IsPaneOpen = false;
                    ContentFrame.Padding = new Thickness(0);
                    // 收缩成图标列时，内容区从左侧滑入，避免布局突变
                    AnimateSlideX(ContentFrame, -28, 0, 220, 0.92, 1);
                }
            }
            else if (_overlayMode)
            {
                _overlayMode = false;
                NavView.OpenPaneLength = Math.Clamp(SettingsStore.SidebarWidth, MinPaneWidth, MaxPaneWidth);
                NavView.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
                NavView.IsPaneOpen = true;
                ContentFrame.Padding = new Thickness(0);
            }
            UpdateResizerPosition();
            ApplyPaneMaterial();
        }

        /// <summary>点击底部栏左侧歌名：视频时在视频页与来源页之间切换；否则进入歌词页或返回。</summary>
        public void HandleNowPlayingTitleClick()
        {
            if (IsVideoRequest(PlaybackService.Instance.Current))
                ToggleVideoPage();
            else if (ContentFrame.CurrentSourcePageType == typeof(LyricsPage))
                ReturnFromLyrics();
            else
                OpenLyrics();
        }

        /// <summary>文件关联启动打开视频时：直接进入视频播放页（返回来源记为原页面或音乐页）。</summary>
        public void OpenVideoPageForActivation()
        {
            var current = SectionOf(ContentFrame.CurrentSourcePageType);
            _videoReturnSection = current is not null && current != "video" ? current : "music";
            NavigateTo("videoplayer");
            UpdateVideoChrome();
        }

        /// <summary>视频播放页 ↔ 进入视频页之前的页面。</summary>
        private void ToggleVideoPage()
        {
            if (ContentFrame.CurrentSourcePageType == typeof(VideoPlayerPage))
            {
                var back = _videoReturnSection ?? "video";
                NavigateTo(back);
                SelectNavItem(back == "video" ? "video" : back);
                return;
            }

            if (ContentFrame.CurrentSourcePageType == typeof(LyricsPage))
                ReturnFromLyrics();

            _videoReturnSection = SectionOf(ContentFrame.CurrentSourcePageType) ?? "music";
            NavigateTo("videoplayer");
        }

        private static string? SectionOf(Type? pageType) => pageType switch
        {
            _ when pageType == typeof(MusicPage) => "music",
            _ when pageType == typeof(VideoPage) => "video",
            _ when pageType == typeof(VideoPlayerPage) => "video",
            _ when pageType == typeof(QueuePage) => "queue",
            _ when pageType == typeof(PlaylistsPage) => "playlists",
            _ when pageType == typeof(EqualizerPage) => "eq",
            _ when pageType == typeof(CloudPage) => "cloud",
            _ when pageType == typeof(CloudFavoritesPage) => "cloudfav",
            _ when pageType == typeof(StatsPage) => "stats",
            _ when pageType == typeof(SettingsPage) => "settings",
            _ => null,
        };

        private void OpenLyrics()
        {
            _lyricsReturnSection = (NavView.SelectedItem as NavigationViewItem)?.Tag as string ?? "music";
            NavigateTo("lyrics");
        }

        private void ReturnFromLyrics()
        {
            var target = _lyricsReturnSection ?? "music";
            NavigateTo(target);
            SelectNavItem(target);
        }

        private void SelectNavItem(string id)
        {
            if (id == "settings")
            {
                NavView.SelectedItem = NavView.SettingsItem;
                return;
            }

            var found = FindNavItem(id);
            if (found is not null) NavView.SelectedItem = found;
        }

        /// <summary>选中侧栏项但不再触发导航（播放页挂在「视频」项下，切换时不能反向把页面拉回列表）。</summary>
        private void SelectNavItemSuppressed(string id)
        {
            _suppressNavSelection = true;
            try
            {
                if (id == "settings") NavView.SelectedItem = NavView.SettingsItem;
                else
                {
                    var found = FindNavItem(id);
                    if (found is not null) NavView.SelectedItem = found;
                }
            }
            finally { _suppressNavSelection = false; }
        }

        private bool _suppressNavSelection;

        private NavigationViewItem? FindNavItem(string id)
        {
            foreach (var item in NavView.MenuItems)
                if (item is NavigationViewItem n && n.Tag is string t && t == id) return n;
            return null;
        }

        /// <summary>
        /// 侧边栏底部「设置」的文字由 NavigationView 内部模板生成，走的是框架自己的资源，
        /// 不吃应用的 PrimaryLanguageOverride。之前按「不带 Tag 的导航项」定位到的是另一个空壳项，
        /// 所以改了也不生效。这里改为在侧栏 pane 的可视树里按“已知的『设置』各语言写法”命中文字块再替换，
        /// 不依赖具体容器层级。
        /// </summary>
        private bool _settingsTextDone;
        private int _settingsTextTries;

        private async void LocalizeSettingsItemAsync()
        {
            try
            {
                _settingsTextDone = false;
                if (PatchSettingsLabel())
                {
                    _settingsTextDone = true;
                    NavView.LayoutUpdated -= OnNavLayoutUpdated;
                    return;
                }

                for (var attempt = 0; attempt < 10 && !_settingsTextDone; attempt++)
                {
                    await Task.Delay(120);
                    if (PatchSettingsLabel())
                    {
                        _settingsTextDone = true;
                        NavView.LayoutUpdated -= OnNavLayoutUpdated;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Log($"settings item: localize failed {ex.GetType().Name}: {ex.Message}");
            }
        }

        private void OnNavLayoutUpdated(object? sender, object e)
        {
            if (_settingsTextDone) return;
            if (!NavView.IsPaneOpen) return;                    // 收起态没有文字块，不做无谓遍历
            if (_settingsTextTries++ > 400)                     // 兜底：长时间没结果就停止监听，避免每帧遍历
            {
                NavView.LayoutUpdated -= OnNavLayoutUpdated;
                return;
            }
            if (PatchSettingsLabel())
            {
                _settingsTextDone = true;
                NavView.LayoutUpdated -= OnNavLayoutUpdated;
            }
        }

        private bool _settingsLabelDumped;

        /// <summary>
        /// 设置项文案：直接按应用语言覆盖值决定，不走 ResourceLoader。
        /// 实测在 Shell 初始化早期，ResourceLoader 仍按系统语言（中文）解析，
        /// 取回来的就是「设置」，导致替换目标与原文相同、替换被跳过。
        /// </summary>
        private static string SettingsLabelText()
        {
            var tag = Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride;
            if (string.IsNullOrEmpty(tag))
                tag = Windows.Globalization.ApplicationLanguages.Languages[0];
            tag = tag.ToLowerInvariant();

            if (tag.StartsWith("en")) return "Settings";
            if (tag.StartsWith("fr")) return "Paramètres";
            if (tag.StartsWith("de")) return "Einstellungen";
            if (tag.StartsWith("ja")) return "設定";
            return "设置";
        }

        /// <summary>把侧栏里显示「设置」的文字块换成当前语言；命中并修改返回 true。</summary>
        private bool PatchSettingsLabel()
        {
            var target = SettingsLabelText();

            // 框架可能按任意语言显示这条文案，全部列为待替换候选
            var candidates = new List<string> { "设置", "Settings", "Paramètres", "Einstellungen", "設定" };

            var blocks = new List<TextBlock>();
            if (_paneElement is not null) CollectTextBlocks(_paneElement, blocks);
            else CollectTextBlocksSkip(NavView, blocks, ContentFrame);   // 避开内容区，防止改到页面自身标题

            var hit = 0;
            foreach (var block in blocks)
            {
                if (string.IsNullOrWhiteSpace(block.Text)) continue;
                var norm = NormalizeLabelText(block.Text);
                if (norm.Length == 0 || norm.Length > 10) continue;   // 只认短标签，避免误伤长句
                foreach (var c in candidates)
                {
                    // 用 Contains 而不是相等：框架可能在文字里夹不可见标记/前后缀
                    if (!norm.Contains(c, StringComparison.OrdinalIgnoreCase)) continue;
                    if (block.Text != target)
                    {
                        block.Text = target;
                        hit++;
                        AppLog.Log($"settings label: hit raw=0x{ToCodePoints(block.Text)} norm='{norm}' -> {target}");
                    }
                    break;
                }
            }

            if (hit > 0)
            {
                AppLog.Log($"settings label: replaced {hit} TextBlock(s) -> {target}");
                return true;
            }

            if (!_settingsLabelDumped)
            {
                _settingsLabelDumped = true;
                var seen = new List<string>();
                foreach (var b in blocks)
                {
                    var t = b.Text?.Trim();
                    if (string.IsNullOrEmpty(t) || t.Length > 24 || seen.Contains(t)) continue;
                    if (seen.Count >= 24) break;
                    seen.Add(t);
                }
                AppLog.Log("settings label: pane texts = [" + string.Join(" | ", seen) + "]");
            }
            return false;
        }

        /// <summary>
        /// 去掉不可见字符（零宽空格 / BOM / 方向标记等）后再比较：
        /// 框架给设置项文字可能带 U+200B 之类，直接 Trim 后肉眼相同却匹配不上。
        /// </summary>
        private static string NormalizeLabelText(string text)
        {
            var sb = new System.Text.StringBuilder(text.Length);
            foreach (var ch in text)
            {
                if (char.IsControl(ch)) continue;
                if (ch == '\u200B' || ch == '\u200C' || ch == '\u200D' || ch == '\u200E' || ch == '\u200F') continue;
                if (ch == '\uFEFF') continue;
                sb.Append(ch);
            }
            return sb.ToString().Trim();
        }

        private static string ToCodePoints(string text)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var ch in text) sb.Append(((int)ch).ToString("X4")).Append(' ');
            return sb.ToString().Trim();
        }

        private static void CollectTextBlocksSkip(DependencyObject root, List<TextBlock> sink, DependencyObject skip)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (ReferenceEquals(child, skip)) continue;
                if (child is TextBlock t) { sink.Add(t); continue; }
                CollectTextBlocksSkip(child, sink, skip);
            }
        }

        private static void CollectTextBlocks(DependencyObject root, List<TextBlock> sink)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is TextBlock t) sink.Add(t);
                else CollectTextBlocks(child, sink);
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // 首屏只有音乐页：先导航，剩下的外观/文案/尺寸都在导航之后再补。
            // 原来这些排在导航前面，等于让首帧多等一遍模板应用。
            if (ContentFrame.Content == null)
            {
                if (NavView.MenuItems.Count > 0)
                    NavView.SelectedItem = NavView.MenuItems[0];
                NavigateTo("music");
            }

            // 设置项文字要等模板应用，用 LayoutUpdated 兜到文字块出现为止
            NavView.LayoutUpdated += OnNavLayoutUpdated;
            LocalizeSettingsItemAsync();
            AppearanceService.ApplyAppTheme();
            AppearanceService.Apply();
            ApplyTitleBar();
            ApplyBackdrop();
            AppearanceService.Changed += OnAppearanceChanged;

            NavView.OpenPaneLength = Math.Clamp(SettingsStore.SidebarWidth, MinPaneWidth, MaxPaneWidth);
            UpdateDisplayMode();
            UpdateResizerPosition();

            AppLog.Log($"startup: shell loaded at {App.StartupClock.ElapsedMilliseconds} ms");

            // 首帧真正上屏的时刻：CompositionTarget.Rendering 第一次回调
            void OnFirstRender(object? s, object? ev)
            {
                Windows.UI.Xaml.Media.CompositionTarget.Rendering -= OnFirstRender;
                AppLog.Log($"startup: first frame at {App.StartupClock.ElapsedMilliseconds} ms");
            }
            Windows.UI.Xaml.Media.CompositionTarget.Rendering += OnFirstRender;

            // 播放统计落盘、视频框计算、侧栏文案替换都不影响首帧，推到 Low 优先级之后再做
            _ = DeferNonVisualStartupAsync();
        }

        private async Task DeferNonVisualStartupAsync()
        {
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });

            try { PlayStatsService.Instance.StartTracking(); }
            catch (Exception ex) { AppLog.Log("startup: stats failed " + ex.Message); }

            try { UpdateVideoChrome(); }
            catch (Exception ex) { AppLog.Log("startup: chrome failed " + ex.Message); }

            AppLog.Log($"startup: deferred init at {App.StartupClock.ElapsedMilliseconds} ms");
        }

        private void OnSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (_suppressNavSelection) return;

            // 底部内置的设置项不携带 Tag，单独判断
            if (args.IsSettingsSelected)
            {
                NavigateTo("settings");
                return;
            }

            if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
                NavigateTo(tag);
        }

        private void NavigateTo(string id)
        {
            // 进入视频页前记录来源页面，供播放栏标题点击时来回切换
            if (id == "videoplayer" && ContentFrame.CurrentSourcePageType != typeof(VideoPlayerPage))
            {
                var current = SectionOf(ContentFrame.CurrentSourcePageType);
                if (current is not null && current != "video")
                    _videoReturnSection = current;
            }

            var pageType = id switch
            {
                "music" => typeof(MusicPage),
                "lyrics" => typeof(LyricsPage),
                "video" => typeof(VideoPage),
                "videoplayer" => typeof(VideoPlayerPage),
                "queue" => typeof(QueuePage),
                "playlists" => typeof(PlaylistsPage),
                "eq" => typeof(EqualizerPage),
                "cloud" => typeof(CloudPage),
                "cloudfav" => typeof(CloudFavoritesPage),
                "stats" => typeof(StatsPage),
                "settings" => typeof(SettingsPage),
                _ => typeof(MusicPage),
            };
            if (ContentFrame.CurrentSourcePageType != pageType)
            {
                if (pageType == typeof(VideoPlayerPage))
                {
                    SelectNavItemSuppressed("video");
                    ContentFrame.Navigate(pageType, null, NavTrans);
                }
                else ContentFrame.Navigate(pageType, null, NavTrans);
            }
        }
    }
}