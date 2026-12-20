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
using MediaPlayerPlus.Uwp.Models;
using Windows.Media;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Windows.UI.Core;
using Windows.UI.Xaml;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 把播放引擎接到系统媒体控制（SMTC）：锁屏/音量 OSD/媒体键上的标题、封面、进度条与
    /// 播放/暂停/上一首/下一首/停止按钮全部与 PlaybackService 保持同步，反向按钮也回灌播放引擎。
    /// UWP 端直接用真实 MediaPlayer 自带的 SystemMediaTransportControls（无需 WinUI3 那样的静默宿主）。
    /// </summary>
    public sealed class SystemMediaService
    {
        public static SystemMediaService Instance { get; } = new();

        private SystemMediaTransportControls? _smtc;
        private CoreDispatcher? _dispatcher;
        private DispatcherTimer? _timer;

        /// <summary>当前已推送到 SMTC 的曲目（用于判断是否换曲）。</summary>
        private PlaybackRequest? _published;

        private SystemMediaService() { }

        /// <summary>必须在 UI 线程、且 PlaybackService 初始化之后调用。</summary>
        public void Start(CoreDispatcher dispatcher)
        {
            if (_smtc != null) return;
            var player = PlaybackService.Instance.PlayerInstance;
            if (player == null) return;

            _dispatcher = dispatcher;
            try
            {
                // 关掉 CommandManager：它会为 MediaPlayer 再建一个独立的自动会话，GSMTC 里就会出现
                // 两个同 AUMID 的会话，其中一个标题为空，第三方工具取到空的就不再显示。
                player.CommandManager.IsEnabled = false;
            }
            catch { }

            try
            {
                // 用视图级 SMTC 设置标题/封面：CommandManager 关闭时 MediaPlayer 自带实例的
                // DisplayUpdater 会被引擎覆盖成空标题；视图级实例的更新稳定，且仍是同一个应用会话。
                try
                {
                    _smtc = SystemMediaTransportControls.GetForCurrentView();
                }
                catch (Exception ex)
                {
                    AppLog.Log("smtc GetForCurrentView failed: " + ex.Message);
                }
                if (_smtc == null)
                {
                    _smtc = player.SystemMediaTransportControls;
                    AppLog.Log("smtc fallback to MediaPlayer instance");
                }
                _smtc.IsEnabled = true;
                _smtc.IsPlayEnabled = true;
                _smtc.IsPauseEnabled = true;
                _smtc.IsNextEnabled = true;
                _smtc.IsPreviousEnabled = true;
                _smtc.IsStopEnabled = true;
                _smtc.ButtonPressed += OnButtonPressed;
                _smtc.PlaybackPositionChangeRequested += OnPositionChangeRequested;
                AppLog.Log("smtc enabled");
            }
            catch (Exception ex)
            {
                AppLog.Log("smtc init failed: " + ex.Message);
                _smtc = null;
                return;
            }

            WireTransportFlags();

            var svc = PlaybackService.Instance;
            svc.StateChanged += OnStateChanged;
            svc.PlaybackFailed += OnPlaybackFailed;

            PublishItem(svc.Current);
            PublishState();
            PublishTimeline();
            StartTimelineTimer();
        }

        public void Stop()
        {
            _timer?.Stop();
            _timer = null;
            var svc = PlaybackService.Instance;
            svc.StateChanged -= OnStateChanged;
            svc.PlaybackFailed -= OnPlaybackFailed;
            if (_smtc != null)
            {
                try
                {
                    _smtc.ButtonPressed -= OnButtonPressed;
                    _smtc.PlaybackPositionChangeRequested -= OnPositionChangeRequested;
                }
                catch { }
                _smtc = null;
            }
            _published = null;
        }

        /// <summary>
        /// 声明可用按钮。CommandManager 会在播放器进入 Playing 后按「单个 MediaSource 没有下一首」
        /// 重新推导按钮状态，把上一首/下一首置为 False，所以状态变化与每次计时都要重新声明一次。
        /// </summary>
        private void WireTransportFlags()
        {
            var s = _smtc;
            if (s == null) return;
            try
            {
                s.IsPlayEnabled = true;
                s.IsPauseEnabled = true;
                s.IsNextEnabled = true;
                s.IsPreviousEnabled = true;
                s.IsStopEnabled = true;
            }
            catch { }
        }

        private void StartTimelineTimer()
        {
            if (_timer != null) return;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _timer.Tick += OnTimelineTick;
            _timer.Start();
        }

        private void OnTimelineTick(object? sender, object e)
        {
            WireTransportFlags();
            PublishTimeline();
        }

        private void PublishTimeline()
        {
            var s = _smtc;
            if (s == null) return;
            try
            {
                var duration = PlaybackService.Instance.LengthMs;
                // 时长为 0 的 0/0 时间轴会被 SMTC 拒绝，直接跳过。
                if (duration <= 0) return;
                var position = PlaybackService.Instance.PositionMs;
                if (position < 0) position = 0;
                else if (position > duration) position = duration;

                s.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
                {
                    StartTime = TimeSpan.Zero,
                    Position = TimeSpan.FromMilliseconds(position),
                    MinSeekTime = TimeSpan.Zero,
                    MaxSeekTime = TimeSpan.FromMilliseconds(duration),
                    EndTime = TimeSpan.FromMilliseconds(duration),
                });
            }
            catch { }
        }

        private void OnPositionChangeRequested(SystemMediaTransportControls sender,
            PlaybackPositionChangeRequestedEventArgs args)
        {
            try
            {
                var duration = PlaybackService.Instance.LengthMs;
                if (duration <= 0) return;
                var pos = (long)args.RequestedPlaybackPosition.TotalMilliseconds;
                if (pos < 0) pos = 0;
                else if (pos > duration) pos = duration;
                PlaybackService.Instance.Seek(pos);
            }
            catch { }
        }

        private void OnStateChanged(object? sender, (PlaybackRequest Request, bool IsPlaying) e)
        {
            if (!ReferenceEquals(e.Request, _published))
            {
                PublishItem(e.Request);
                PublishTimeline();
            }
            PublishState();
        }


        private void OnPlaybackFailed(object? sender, string message)
        {
            PublishState();
        }

        private void PublishState()
        {
            var s = _smtc;
            if (s == null) return;
            try
            {
                var svc = PlaybackService.Instance;
                s.PlaybackStatus = svc.Current == null
                    ? MediaPlaybackStatus.Closed
                    : svc.IsPlaying ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
                WireTransportFlags();
            }
            catch { }
        }

        private void PublishItem(PlaybackRequest? item)
        {
            _published = item;
            var s = _smtc;
            if (s == null || item == null) return;
            try
            {
                var updater = s.DisplayUpdater;
                updater.Type = MediaPlaybackType.Music;
                updater.MusicProperties.Title = string.IsNullOrWhiteSpace(item.Title) ? Loc.Get("CsSvc.UnknownTrack", "未知曲目") : item.Title;
                updater.MusicProperties.Artist = string.IsNullOrWhiteSpace(item.Artist) ? Loc.Get("CsSvc.UnknownArtist", "未知艺术家") : item.Artist!;
                updater.MusicProperties.AlbumTitle = "";
                updater.MusicProperties.AlbumArtist = string.IsNullOrWhiteSpace(item.Artist) ? "" : item.Artist!;
                updater.Thumbnail = null;
                updater.Update();

                // 封面与标签异步补上：部分第三方灵动岛/媒体面板要求缩略图/艺术家存在才展示会话
                _ = ApplyThumbnailAsync(item);
                _ = ApplyTagsAsync(item);
            }
            catch { }
        }

        /// <summary>
        /// 本地文件播放时 PlaybackRequest 只有标题，艺术家/专辑为空，SMTC 会显示「未知艺术家」。
        /// 这里从文件属性补读标签，让对外的会话信息与其它播放器一致。
        /// </summary>
        private async System.Threading.Tasks.Task ApplyTagsAsync(PlaybackRequest item)
        {
            try
            {
                var s = _smtc;
                var file = item.LocalFile;
                if (s is null || file is null) return;
                if (!string.IsNullOrWhiteSpace(item.Artist)) return;

                var music = await file.Properties.GetMusicPropertiesAsync();
                var artist = music?.Artist;
                if (string.IsNullOrWhiteSpace(artist)) return;
                if (!ReferenceEquals(item, _published)) return;

                item.Artist = artist;
                var u = s.DisplayUpdater;
                u.MusicProperties.Artist = artist;
                u.MusicProperties.AlbumArtist = artist;
                if (!string.IsNullOrWhiteSpace(music!.Album)) u.MusicProperties.AlbumTitle = music.Album;
                u.Update();
            }
            catch { }
        }

        private async System.Threading.Tasks.Task ApplyThumbnailAsync(PlaybackRequest item)
        {
            try
            {
                var s = _smtc;
                if (s is null) return;

                if (!string.IsNullOrWhiteSpace(item.CoverUri)
                    && Uri.TryCreate(item.CoverUri, UriKind.Absolute, out var cover)
                    && (cover.Scheme == Uri.UriSchemeHttp || cover.Scheme == Uri.UriSchemeHttps))
                {
                    if (!ReferenceEquals(item, _published)) return;
                    s.DisplayUpdater.Thumbnail = RandomAccessStreamReference.CreateFromUri(cover);
                    s.DisplayUpdater.Update();
                    return;
                }

                var file = item.LocalFile;
                if (file is null) return;

                // 与界面同一套封面读取（头/尾/整文件解析 + 签名扫描），避免系统面板无图
                var extracted = await CoverService.ReadCoverBytesAsync(file);
                if (extracted is null || extracted.Length == 0) return;
                var art = extracted;

                if (!ReferenceEquals(item, _published)) return;

                // 缩略图必须来自文件：CreateFromStream(内存流) 只在当前进程/线程有效，
                // 第三方媒体面板或灵动岛在别的进程里 OpenReadAsync 会失败（有的会直接丢弃整个会话）。
                var cache = await Windows.Storage.ApplicationData.Current.LocalFolder.CreateFileAsync(
                    "smtc-cover.jpg", Windows.Storage.CreationCollisionOption.ReplaceExisting);
                await Windows.Storage.FileIO.WriteBytesAsync(cache, art);
                if (!ReferenceEquals(item, _published)) return;
                s.DisplayUpdater.Thumbnail = RandomAccessStreamReference.CreateFromFile(cache);
                s.DisplayUpdater.Update();
            }
            catch (Exception ex)
            {
                AppLog.Log("smtc thumbnail failed: " + ex.Message);
            }
        }

        private void OnButtonPressed(SystemMediaTransportControls sender,
            SystemMediaTransportControlsButtonPressedEventArgs args)
        {
            // ButtonPressed 可能在非 UI 线程触发，而 PlaybackService 的事件会被各页面直接更新 XAML，
            // 所以统一切回 UI 线程再处理。
            var button = args.Button;
            var dispatcher = _dispatcher;
            if (dispatcher == null || dispatcher.HasThreadAccess)
                HandleButton(button);
            else
                _ = dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => HandleButton(button));
        }

        private long _lastButtonTicks;
        private SystemMediaTransportControlsButton? _lastButtonKind;

        private void HandleButton(SystemMediaTransportControlsButton button)
        {
            // 视图级 SMTC 的 ButtonPressed 与实际按键可能重复送达，同一按钮 250ms 内去重。
            var now = Environment.TickCount64;
            if (_lastButtonKind == button && now - _lastButtonTicks < 250) return;
            _lastButtonKind = button;
            _lastButtonTicks = now;
            try
            {
                var svc = PlaybackService.Instance;
                switch (button)
                {
                    case SystemMediaTransportControlsButton.Play:
                        if (!svc.IsPlaying) svc.PlayPause();
                        break;
                    case SystemMediaTransportControlsButton.Pause:
                        if (svc.IsPlaying) svc.PlayPause();
                        break;
                    case SystemMediaTransportControlsButton.Next:
                        _ = svc.NextAsync();
                        break;
                    case SystemMediaTransportControlsButton.Previous:
                        _ = svc.PrevAsync();
                        break;
                    case SystemMediaTransportControlsButton.Stop:
                        svc.Stop();
                        break;
                }
            }
            catch { }
        }
    }
}
