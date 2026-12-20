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
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using MediaPlayerPlus.Uwp.Services;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;

namespace MediaPlayerPlus.Uwp.Controls
{
    /// <summary>
    /// 底部播放栏——复用 WinUI3 NowPlayingBar 的逻辑与外观，
    /// 仅替换为 UWP API（PlaybackService 调用名、命名空间、x:Uid 本地化去掉）。
    /// </summary>
    public sealed partial class NowPlayingBar : UserControl
    {
        private readonly DispatcherTimer _tick = new();
        private readonly DispatcherTimer _hideError = new();
        /// <summary>倍速拖动防抖：拖动中不反复写底层引擎，松手后统一应用。</summary>
        private readonly DispatcherTimer _speedApply = new();
        /// <summary>常规状态下的播放栏底色（视频页时切为全透明）。</summary>
        private readonly Brush _barBackground;
        private bool _seeking;
        private bool? _iconPlaying;
        // 封面图动态创建（复用 WinUI3 方式，避免 XBF 额外命名元素）
        private Image? _artImage;

        // 播放/暂停图标滑动 tween（CompositionTarget.Rendering 逐帧，ease-out cubic）
        private DateTimeOffset _tweenStart;
        private double _tweenH;
        private bool _swapActive;
        private SymbolIcon _outI = null!, _inI = null!;
        private TranslateTransform _outT = null!, _inT = null!;
        private bool _renderingHooked;
        private EventHandler<object>? _renderHandler;
        /// <summary>封面加载令牌：快速切歌时丢弃先发起、后完成的旧封面。</summary>
        private int _artToken;

        /// <summary>点击标题/封面时触发（Shell 据此进出歌词页）。</summary>
        public event EventHandler? TitleClicked;

        public NowPlayingBar()
        {
            this.InitializeComponent();
            _barBackground = RootBorder.Background;
            _tick.Interval = TimeSpan.FromMilliseconds(500);
            _tick.Tick += (_, _) => OnTick();
            _speedApply.Interval = TimeSpan.FromMilliseconds(180);
            _speedApply.Tick += (_, _) =>
            {
                _speedApply.Stop();
                ApplySpeed(SpeedSlider.Value);
            };
            _hideError.Interval = TimeSpan.FromSeconds(8);
            _hideError.Tick += (_, _) =>
            {
                _hideError.Stop();
                ErrorText.Visibility = Visibility.Collapsed;
            };

            // 滑动图标裁剪在按钮内，防止动画时溢出
            PlayPauseHost.SizeChanged += (_, e) =>
            {
                var w = e.NewSize.Width;
                var h = e.NewSize.Height;
                if (w <= 0 || h <= 0) return;
                PlayPauseHost.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, w, h) };
            };

            // Slider 内部 thumb 吞 pointer 事件 → handledEventsToo，否则拖拽被 500ms tick 顶回
            ProgressSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(OnSliderPointerPressed), true);
            ProgressSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnSliderPointerReleased), true);
            ProgressSlider.AddHandler(PointerCanceledEvent, new PointerEventHandler(OnSliderPointerCanceled), true);
            ProgressSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnSliderPointerCaptureLost), true);

            var svc = PlaybackService.Instance;
            svc.StateChanged += OnServiceStateChanged;
            svc.ModeChanged += OnServiceModeChanged;
            svc.RateChanged += OnServiceRateChanged;
            svc.Ended += OnServiceEnded;
            svc.PlaybackFailed += OnServicePlaybackFailed;
            Unloaded += OnBarUnloaded;

            SpeedSlider.Value = PlaybackService.Instance.PlaybackRate;
            UpdateSpeedLabels(PlaybackService.Instance.PlaybackRate);
            _tick.Start();
            RefreshFromCurrent();
            RefreshPlayPauseIcon();
        }

        // ---------------- 服务事件（成对退订，且一律回 UI 线程） ----------------

        private void OnServiceStateChanged(object? sender, (PlaybackRequest Request, bool IsPlaying) e)
            => _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                RefreshFromCurrent();
                RefreshPlayPauseIcon();
            });

        private void OnServiceModeChanged(object? sender, PlaybackMode e)
            => _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, RefreshModeIcon);

        private void OnServiceRateChanged(object? sender, double e)
            => _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => UpdateSpeedLabels(e));

        private void OnServiceEnded(object? sender, PlaybackRequest e)
            => _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, RefreshPlayPauseIcon);

        private void OnServicePlaybackFailed(object? sender, string message)
            => _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                ErrorText.Text = message;
                ErrorText.Visibility = Visibility.Visible;
                _hideError.Start();
            });

        private void OnBarUnloaded(object sender, RoutedEventArgs e)
        {
            var svc = PlaybackService.Instance;
            svc.StateChanged -= OnServiceStateChanged;
            svc.ModeChanged -= OnServiceModeChanged;
            svc.RateChanged -= OnServiceRateChanged;
            svc.Ended -= OnServiceEnded;
            svc.PlaybackFailed -= OnServicePlaybackFailed;

            _tick.Stop();
            _hideError.Stop();
            _speedApply.Stop();
            if (_renderingHooked && _renderHandler != null)
            {
                CompositionTarget.Rendering -= _renderHandler;
                _renderHandler = null;
                _renderingHooked = false;
            }
        }

        private void OnTitleClick(object sender, RoutedEventArgs e)
            => TitleClicked?.Invoke(this, EventArgs.Empty);

        // ---------------- 当前项 + 封面 ----------------

        private void EnsureArtImage()
        {
            if (_artImage != null) return;
            if (ArtBadge.Child is not Grid host) return;
            _artImage = new Image
            {
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            host.Children.Add(_artImage);
        }

        private void RefreshFromCurrent()
        {
            var item = PlaybackService.Instance.Current;
            if (item is null)
            {
                _artToken++;
                TitleText.Text = Loc.Get("CsBar165", "未在播放");
                ArtistText.Text = "";
                return;
            }
            TitleText.Text = item.Title;
            ArtistText.Text = item.Artist ?? "";
            _ = LoadArtAsync(item, ++_artToken);
            var duration = TimeSpan.FromMilliseconds(PlaybackService.Instance.LengthMs);
            ProgressSlider.Maximum = Math.Max(1, duration.TotalSeconds);
            TotalTimeText.Text = FormatTime(duration);
            RefreshPlayPauseIcon();
        }

        private async Task LoadArtAsync(PlaybackRequest item, int token)
        {
            try
            {
                // 本地文件：统一走 CoverService（内嵌封面优先，失败再回退系统缩略图）；在线歌曲：网络封面 URL。
                if (item.LocalFile != null)
                {
                    var bmp = await Services.CoverService.LoadBitmapAsync(item.LocalFile, 96);
                    if (token != _artToken) return;
                    if (bmp != null)
                    {
                        ArtIcon.Opacity = 0;
                        EnsureArtImage();
                        _artImage!.Source = bmp;
                        return;
                    }
                }
                if (token != _artToken) return;
                if (!string.IsNullOrWhiteSpace(item.CoverUri))
                {
                    var bmp = new BitmapImage(new Uri(item.CoverUri));
                    ArtIcon.Opacity = 0;
                    EnsureArtImage();
                    _artImage!.Source = bmp;
                    return;
                }
                ArtIcon.Opacity = 0.7;
                ArtImageClear();
            }
            catch
            {
                if (token != _artToken) return;
                ArtIcon.Opacity = 0.7;
                ArtImageClear();
            }
        }

        private void ArtImageClear()
        {
            if (_artImage != null) _artImage.Source = null;
        }

        // ---------------- 播放/暂停图标（复用 WinUI3 滑动动画） ----------------

        private void RefreshPlayPauseIcon()
        {
            var playing = PlaybackService.Instance.IsPlaying;
            if (_iconPlaying is null)
            {
                _iconPlaying = playing;
                SnapIcons(playing);
            }
            else if (_iconPlaying != playing)
            {
                _iconPlaying = playing;
                AnimateSwap(playing);
            }
            RefreshModeIcon();
        }

        private void SnapIcons(bool playing)
        {
            var h = SlideHeight();
            PlayIcon.Opacity = playing ? 0 : 1;
            PauseIcon.Opacity = playing ? 1 : 0;
            PlayIconTrans.Y = playing ? h : 0;
            PauseIconTrans.Y = playing ? 0 : -h;
        }

        /// <summary>旧图标滑出、新图标滑入（复用 WinUI3：CompositionTarget.Rendering 每帧，ease-out cubic）。</summary>
        private void AnimateSwap(bool toPlaying)
        {
            var h = SlideHeight();
            _outI = toPlaying ? PlayIcon : PauseIcon;
            _inI = toPlaying ? PauseIcon : PlayIcon;
            _outT = toPlaying ? PlayIconTrans : PauseIconTrans;
            _inT = toPlaying ? PauseIconTrans : PlayIconTrans;
            _tweenH = h;
            _outT.Y = 0; _outI.Opacity = 1;
            _inT.Y = -h; _inI.Opacity = 0;

            _tweenStart = DateTimeOffset.UtcNow;
            _swapActive = true;
            if (!_renderingHooked)
            {
                _renderHandler = (_, _) => TickSwap();
                CompositionTarget.Rendering += _renderHandler;
                _renderingHooked = true;
            }
        }

        private void TickSwap()
        {
            if (!_swapActive) return;
            var p = (DateTimeOffset.UtcNow - _tweenStart).TotalMilliseconds / 220.0;
            if (p >= 1)
            {
                _swapActive = false;
                if (_renderingHooked)
                {
                    CompositionTarget.Rendering -= _renderHandler;
                    _renderHandler = null;
                    _renderingHooked = false;
                }
                _inT.Y = 0; _inI.Opacity = 1;
                _outT.Y = _tweenH; _outI.Opacity = 0;
                return;
            }
            var k = 1 - Math.Pow(1 - p, 3);
            var h = _tweenH;
            _outT.Y = h * k;
            _outI.Opacity = 1 - k;
            _inT.Y = -h + h * k;
            _inI.Opacity = k;
        }

        private double SlideHeight()
        {
            var h = PlayPauseHost.ActualHeight;
            return Math.Max(20, h > 0 ? h : 36);
        }

        // ---------------- 模式图标（复用 WinUI3） ----------------

        private void OnModeClick(object sender, RoutedEventArgs e)
        {
            PlaybackService.Instance.CyclePlaybackMode();
            RefreshModeIcon();
        }

        private void RefreshModeIcon()
        {
            var m = PlaybackService.Instance.Mode;
            ModeIcon.Symbol = m switch
            {
                PlaybackMode.Shuffle => Symbol.Shuffle,
                PlaybackMode.RepeatOne => Symbol.RepeatOne,
                _ => Symbol.RepeatAll,
            };
            var active = m != PlaybackMode.Sequential;
            ModeIcon.Opacity = active ? 1.0 : 0.45;
            if (active)
                ModeIcon.Foreground = (Brush)Application.Current.Resources["LyricsHighlightBrush"];
            else
                ModeIcon.ClearValue(SymbolIcon.ForegroundProperty);
            ToolTipService.SetToolTip(ModeButton, m switch
            {
                PlaybackMode.Shuffle => Loc.Get("CsBar325", "随机播放"),
                PlaybackMode.RepeatOne => Loc.Get("CsBar326", "单曲循环"),
                PlaybackMode.RepeatAll => Loc.Get("CsBar327", "顺序循环"),
                _ => Loc.Get("CsBar328", "顺序播放（循环关）"),
            });
        }

        // ---------------- 进度（复用 WinUI3 OnTick 逻辑） ----------------

        private void OnTick()
        {
            RefreshPlayPauseIcon(); // 与真实引擎状态对齐（500ms 兜底，无变化则 no-op）
            if (FullscreenButton.Visibility == Visibility.Visible)
                RefreshFullscreenIcon();

            var len = PlaybackService.Instance.LengthMs;
            var max = Math.Max(1, len / 1000.0);
            if (Math.Abs(ProgressSlider.Maximum - max) > 0.001)
                ProgressSlider.Maximum = max;
            var total = FormatTime(TimeSpan.FromMilliseconds(len));
            if (TotalTimeText.Text != total) TotalTimeText.Text = total;

            var pos = PlaybackService.Instance.PositionMs;
            if (!_seeking)
            {
                var secs = pos / 1000.0;
                if (Math.Abs(ProgressSlider.Value - secs) > 0.05)
                    ProgressSlider.Value = secs;
            }
            var cur = FormatTime(TimeSpan.FromMilliseconds(pos));
            if (CurrentTimeText.Text != cur) CurrentTimeText.Text = cur;
        }

        private void OnSliderPointerPressed(object sender, PointerRoutedEventArgs e) => _seeking = true;
        private void OnSliderPointerReleased(object sender, PointerRoutedEventArgs e) => CommitSeek();
        private void OnSliderPointerCanceled(object sender, PointerRoutedEventArgs e) => _seeking = false;
        private void OnSliderPointerCaptureLost(object sender, PointerRoutedEventArgs e) => CommitSeek();

        private void CommitSeek()
        {
            if (!_seeking) return;
            PlaybackService.Instance.Seek((long)(ProgressSlider.Value * 1000));
            _seeking = false;
        }

        private void OnProgressValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_seeking) CurrentTimeText.Text = FormatTime(TimeSpan.FromSeconds(e.NewValue));
            UpdateProgressVisuals();
        }

        private void OnProgressAreaSizeChanged(object sender, SizeChangedEventArgs e) => UpdateProgressVisuals();

        /// <summary>hover：外圈放大到 1.12、内圆缩到 0.78，cubic ease-out 170ms（无回弹、无光效）。</summary>
        private void OnProgressPointerEntered(object sender, PointerRoutedEventArgs e) => AnimateProgressThumb(true);

        private void OnProgressPointerExited(object sender, PointerRoutedEventArgs e) => AnimateProgressThumb(false);

        private void AnimateProgressThumb(bool hover)
        {
            var sb = new Storyboard();
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            AddThumbAnim(sb, ThumbOuterScale, hover ? 1.12 : 1.0, ease);
            AddThumbAnim(sb, ThumbInnerScale, hover ? 0.78 : 1.0, ease);

            sb.Begin();
        }

        private static void AddThumbAnim(Storyboard sb, ScaleTransform target, double scale, EasingFunctionBase ease)
        {
            foreach (var prop in new[] { "ScaleX", "ScaleY" })
            {
                var anim = new DoubleAnimation
                {
                    To = scale,
                    Duration = TimeSpan.FromMilliseconds(170),
                    EasingFunction = ease,
                    EnableDependentAnimation = false,
                };
                Storyboard.SetTarget(anim, target);
                Storyboard.SetTargetProperty(anim, prop);
                sb.Children.Add(anim);
            }
        }

        /// <summary>把自绘的进度轨道/已播段/圆点对齐到 Slider 的当前值（Slider 本体透明，只管拖拽）。</summary>
        private void UpdateProgressVisuals()
        {
            var w = ProgressArea.ActualWidth;
            if (w <= 0) return;

            var max = Math.Max(0.001, ProgressSlider.Maximum);
            var frac = Math.Clamp(ProgressSlider.Value / max, 0, 1);
            var thumbW = ProgressThumb.Width;
            if (double.IsNaN(thumbW) || thumbW <= 0) thumbW = 16;

            ProgressFill.Width = Math.Max(0, frac * w);

            var left = frac * (w - thumbW);
            if (left < 0) left = 0;
            if (left > w - thumbW) left = Math.Max(0, w - thumbW);
            ProgressThumb.Margin = new Thickness(left, 0, 0, 0);
        }

        // ---------------- 控制按钮 ----------------

        private void OnPrevClick(object sender, RoutedEventArgs e) => _ = PlaybackService.Instance.PrevAsync();
        private void OnNextClick(object sender, RoutedEventArgs e) => _ = PlaybackService.Instance.NextAsync();
        private void OnPlayPauseClick(object sender, RoutedEventArgs e) => PlaybackService.Instance.PlayPause();

        // 视频全屏：在窗口全屏/还原之间切换
        private void OnFullscreenClick(object sender, RoutedEventArgs e)
        {
            var view = Windows.UI.ViewManagement.ApplicationView.GetForCurrentView();
            if (view.IsFullScreenMode)
                view.ExitFullScreenMode();
            else
                view.TryEnterFullScreenMode();
            RefreshFullscreenIcon();
        }

        private void RefreshFullscreenIcon()
        {
            var view = Windows.UI.ViewManagement.ApplicationView.GetForCurrentView();
            FullscreenIcon.Symbol = view.IsFullScreenMode ? Symbol.BackToWindow : Symbol.FullScreen;
        }

        /// <summary>视频播放时在播放栏右侧显示全屏按钮。</summary>
        public void SetFullscreenVisible(bool visible)
            => FullscreenButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>仅视频播放页把播放栏底色改为全透明，让画面直接透出；其余页面恢复原来的底色。</summary>
        public void SetBarTransparent(bool transparent)
            => RootBorder.Background = transparent ? TransparentBrush : _barBackground;

        private static readonly Brush TransparentBrush = new SolidColorBrush(Windows.UI.Colors.Transparent);

        // ---------------- 倍速 Flyout（复用 WinUI3） ----------------

        private void OnSpeedFlyoutOpening(object sender, object e)
        {
            SpeedSlider.Value = PlaybackService.Instance.PlaybackRate;
            UpdateSpeedLabels(PlaybackService.Instance.PlaybackRate);
        }

        private void OnSpeedValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            var rate = Math.Round(e.NewValue, 2);
            UpdateSpeedLabels(rate);
            // 防抖：停止拖动 180ms 后才真正写入引擎，避免拖动过程中频繁切倍速
            _speedApply.Stop();
            _speedApply.Start();
        }

        private void ApplySpeed(double value)
        {
            var rate = Math.Round(value, 2);
            if (Math.Abs(rate - PlaybackService.Instance.PlaybackRate) < 0.001) return;
            PlaybackService.Instance.SetPlaybackRate(rate);
        }

        private void OnSpeedPreset(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not string s) return;
            if (!double.TryParse(s, out var rate)) return;
            SpeedSlider.Value = rate;
            ApplySpeed(rate);
            UpdateSpeedLabels(rate);
        }

        private void UpdateSpeedLabels(double rate)
        {
            var text = $"{rate:0.#}×";
            SpeedButton.Content = text;
            SpeedValueLabel.Text = text;
        }

        private static string FormatTime(TimeSpan t)
        {
            if (t <= TimeSpan.Zero) return "0:00";
            if (t.TotalHours >= 1)
                return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";
            return $"{(int)t.TotalMinutes}:{t.Seconds:00}";
        }
    }
}