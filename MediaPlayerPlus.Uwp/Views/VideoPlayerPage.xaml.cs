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
using Windows.Foundation;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace MediaPlayerPlus.Uwp.Views
{
    /// <summary>
    /// 独立的视频播放页：绑定共享 PlaybackService 的 MediaPlayer，负责画面、缩放/平移、失败退场。
    /// 这是「侧栏视频 = 视频库」之外的那一层，只能在有视频在播时进入（列表点播、播放栏标题切换、文件关联启动）。
    /// </summary>
    public sealed partial class VideoPlayerPage : Page
    {
        private bool _loaded;
        private Windows.Media.Playback.MediaPlayer? _attachedPlayer;
        private string? _failedPath;

        public VideoPlayerPage()
        {
            this.InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            PlaybackService.Instance.StateChanged += OnStateChanged;
            PlaybackService.Instance.PlaybackFailed += OnPlaybackFailed;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            PlaybackService.Instance.StateChanged -= OnStateChanged;
            PlaybackService.Instance.PlaybackFailed -= OnPlaybackFailed;
            // 释放对共享 MediaPlayer 的引用，别让离开后的页面一直占着画面资源
            try { VideoHost.SetMediaPlayer(null); } catch { }
            _attachedPlayer = null;
            _loaded = false;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            _loaded = true;
            await Task.Yield();
            if (!_loaded) return;
            if (!TryAttachVideo())
            {
                // 没有可播的视频（被删/失败/引擎没起来）：直接回列表，别留一块纯黑
                LoadingRing.IsActive = false;
                await ShowMessageAsync(Loc.Get("CsVi248", "无法播放"),
                    Loc.Get("CsVi250", "这个视频没能打开，文件可能已损坏或格式不受支持。"));
                if (_loaded) GoToList();
            }
        }

        private static bool IsVideoPath(string? path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return System.IO.Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm"
                    or ".m4v" or ".flv" or ".ts" or ".mpg" or ".mpeg" or ".3gp" => true,
                _ => false,
            };
        }

        /// <summary>把共享引擎挂到本页；只有当前项确实是视频且源已就绪才成功。</summary>
        private bool TryAttachVideo()
        {
            var svc = PlaybackService.Instance;
            var path = svc.Current?.LocalFile?.Path;
            var player = svc.PlayerInstance;

            if (string.IsNullOrEmpty(path) || !IsVideoPath(path)) return false;
            if (player is null || player.Source is null) return false;
            if (string.Equals(path, _failedPath, StringComparison.OrdinalIgnoreCase)) return false;

            if (!ReferenceEquals(_attachedPlayer, player))
            {
                VideoHost.SetMediaPlayer(player);
                _attachedPlayer = player;
            }

            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
            ResetZoom();
            return true;
        }

        private void OnStateChanged(object? sender, (PlaybackRequest Request, bool IsPlaying) e)
        {
            // 媒体线程触发，回到 UI 线程再碰 XAML
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (!_loaded) return;
                // 队列推进到音频项（或视频结束）：本页没有可显示的画面，退回视频库
                if (!TryAttachVideo()) GoToList();
            });
        }

        private void OnPlaybackFailed(object? sender, string message)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                var path = PlaybackService.Instance.Current?.LocalFile?.Path;
                if (string.IsNullOrEmpty(path) || !IsVideoPath(path)) return;

                _failedPath = path;
                if (!_loaded) return;
                await ShowMessageAsync(Loc.Get("CsVi248", "无法播放"),
                    string.IsNullOrWhiteSpace(message)
                        ? Loc.Get("CsVi250", "这个视频没能打开，文件可能已损坏或格式不受支持。")
                        : message);
                if (_loaded) GoToList();
            });
        }

        private async Task ShowMessageAsync(string title, string message)
        {
            try
            {
                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = message,
                    CloseButtonText = Loc.Get("CsVi249", "知道了"),
                    DefaultButton = ContentDialogButton.Close,
                };
                await dialog.ShowAsync();
            }
            catch { }
        }

        private void OnBackClick(object sender, RoutedEventArgs e) => GoToList();

        private void GoToList()
        {
            if (Frame?.CurrentSourcePageType == typeof(VideoPlayerPage))
                Frame.Navigate(typeof(VideoPage));
        }

        // ---------------- 视频缩放（滚轮 / 双指捏合） ----------------

        private const double MinVideoZoom = 1.0;
        private const double MaxVideoZoom = 4.0;

        private double _videoZoom = 1.0;
        private double _zoomAtManipStart = 1.0;
        private double _panX;
        private double _panY;
        private double _viewportW;
        private double _viewportH;

        /// <summary>1× 就是「适应窗口」：元素尺寸等于可视区，Stretch=Uniform 负责留黑边。</summary>
        private void ApplyVideoZoom(bool recenter)
        {
            if (_viewportW <= 0 || _viewportH <= 0) return;
            VideoHost.Width = _viewportW * _videoZoom;
            VideoHost.Height = _viewportH * _videoZoom;
            if (recenter) { _panX = 0; _panY = 0; }
            ClampPan();
        }

        /// <summary>平移量限制在「放大出来的余量」内，1× 时恒为 0，不会把画面拖出可视区。</summary>
        private void ClampPan()
        {
            var maxX = Math.Max(0, (VideoHost.Width - _viewportW) / 2);
            var maxY = Math.Max(0, (VideoHost.Height - _viewportH) / 2);
            _panX = double.IsNaN(_panX) ? 0 : Math.Min(maxX, Math.Max(-maxX, _panX));
            _panY = double.IsNaN(_panY) ? 0 : Math.Min(maxY, Math.Max(-maxY, _panY));
            VideoPan.X = _panX;
            VideoPan.Y = _panY;
        }

        private void ResetZoom()
        {
            _videoZoom = MinVideoZoom;
            ApplyVideoZoom(recenter: true);
        }

        private void OnVideoZoomHostSizeChanged(object sender, SizeChangedEventArgs e)
        {
            var w = e.NewSize.Width;
            var h = e.NewSize.Height;
            if (double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0) return;
            _viewportW = w;
            _viewportH = h;
            // 放大后的元素会溢出容器，必须自己裁剪（Grid 默认不裁）。
            VideoZoomHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
            ApplyVideoZoom(recenter: false);
        }

        /// <summary>滚轮：向上放大，向下缩小，1×–4×。</summary>
        private void OnVideoPointerWheel(object sender, PointerRoutedEventArgs e)
        {
            var delta = e.GetCurrentPoint(VideoZoomHost).Properties.MouseWheelDelta;
            if (delta == 0) return;

            var next = delta > 0 ? _videoZoom * 1.12 : _videoZoom / 1.12;
            next = Math.Min(MaxVideoZoom, Math.Max(MinVideoZoom, next));
            if (Math.Abs(next - _videoZoom) < 0.005) { e.Handled = true; return; }
            _videoZoom = next;
            ApplyVideoZoom(recenter: true);
            e.Handled = true;
        }

        private void OnVideoManipulationStarting(object sender, ManipulationStartingRoutedEventArgs e)
        {
            _zoomAtManipStart = _videoZoom;
        }

        /// <summary>双指捏合缩放 + 拖拽平移（同一套手势，不再和 ScrollViewer 抢）。</summary>
        private void OnVideoManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            var scale = e.Cumulative.Scale;
            if (!double.IsNaN(scale) && scale > 0)
            {
                var next = Math.Min(MaxVideoZoom, Math.Max(MinVideoZoom, _zoomAtManipStart * scale));
                if (Math.Abs(next - _videoZoom) > 0.002)
                {
                    _videoZoom = next;
                    ApplyVideoZoom(recenter: false);
                }
            }

            var t = e.Delta.Translation;
            if (!double.IsNaN(t.X) && t.X != 0) _panX += t.X;
            if (!double.IsNaN(t.Y) && t.Y != 0) _panY += t.Y;
            ClampPan();
        }

        private void OnVideoManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            _zoomAtManipStart = _videoZoom;
        }
    }
}
