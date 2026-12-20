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
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Search;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>播放模式。</summary>
    public enum PlaybackMode
    {
        Sequential, // 顺序播放：播到队尾停止
        Shuffle,    // 随机播放
        RepeatOne,  // 单曲循环
        RepeatAll,  // 顺序循环播放
    }

    /// <summary>
    /// UWP 原生 MediaPlayer 播放引擎。支持：
    ///  - 本地文件（StorageFile → MediaSource.CreateFromStorageFile，沙箱内安全）
    ///  - 在线 URL（http/https → MediaSource.CreateFromUri）—— 在线播放的地基
    ///  - 队列 + 播放/暂停/停止/Seek + 进度/时长
    ///  - 播放模式（顺序/随机/单曲循环/顺序循环）+ 倍速 + 自动下一首
    /// 将来的云音乐服务把搜索结果解析成 URL 后，直接走 PlayAsync(PlaybackRequest.FromRemote(...))。
    /// </summary>
    public sealed class PlaybackService
    {
        private static readonly Lazy<PlaybackService> _instance = new(() => new PlaybackService());
        public static PlaybackService Instance => _instance.Value;

        private readonly Random _random = new();
        private MediaPlayer? _player;
        private MediaSource? _currentSource;
        // 本地音频的均衡器通道（开启均衡器时启用，其余情况为 null）
        private EqAudioPlayer? _eq;
        private bool _usingEq;
        private readonly List<PlaybackRequest> _queue = new();
        private readonly List<PlaybackRequest> _preShuffleOrder = new();
        private int _index = -1;
        private PlaybackMode _mode = PlaybackMode.Sequential;

        /// <summary>会话快照当前持有的文件令牌与路径（避免重复 Add 占满 FutureAccessList）。</summary>
        private string _sessionToken = "";
        private string _sessionPath = "";

        /// <summary>状态变化：正在播的项 + 是否播放中。</summary>
        public event EventHandler<(PlaybackRequest Request, bool IsPlaying)>? StateChanged;
        /// <summary>队列自然播完（顺序模式到队尾）时触发。</summary>
        public event EventHandler<PlaybackRequest>? Ended;
        /// <summary>播放模式变化。</summary>
        public event EventHandler<PlaybackMode>? ModeChanged;
        /// <summary>倍速变化。</summary>
        public event EventHandler<double>? RateChanged;
        /// <summary>队列变化（增删清空）。</summary>
        public event EventHandler? QueueChanged;
        /// <summary>当前曲目解码/播放失败（携带原因，供 UI 提示）。</summary>
        public event EventHandler<string>? PlaybackFailed;

        private PlaybackService()
        {
            // 曲线改动实时落到正在跑的 AudioGraph（开关切换由页面显式调用 ApplyEqualizerChange 重开）
            EqualizerService.Instance.Changed += () =>
            {
                if (_usingEq) _eq?.RefreshEqualizer();
            };
            EffectsService.Instance.Changed += () =>
            {
                if (_usingEq) _eq?.RefreshEffects();
            };
        }

        public PlaybackMode Mode => _mode;
        public double PlaybackRate => _playbackRate;
        private double _playbackRate = 1.0;

        public bool IsPlaying => _usingEq
            ? _eq?.IsPlaying == true
            : _player?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        public bool HasMedia => LengthMs > 0;

        /// <summary>暴露底层 MediaPlayer，供视频页等把画面绑定到共享引擎（对齐 WinUI3 内嵌视频面）。</summary>
        public MediaPlayer? PlayerInstance => _player;

        public long PositionMs => _usingEq
            ? (long)(_eq?.Position.TotalMilliseconds ?? 0)
            : (long)(_player?.PlaybackSession.Position.TotalMilliseconds ?? 0);

        public long LengthMs
        {
            get
            {
                if (_usingEq)
                {
                    var eqDur = _eq?.Duration ?? TimeSpan.Zero;
                    return (long)eqDur.TotalMilliseconds;
                }
                var t = _player?.PlaybackSession.NaturalDuration;
                return t.HasValue && t.Value != TimeSpan.Zero ? (long)t.Value.TotalMilliseconds : 0;
            }
        }

        /// <summary>初始化 MediaPlayer。本地(StorageFile)与在线(Uri)共用一套。</summary>
        public Task InitializeAsync()
        {
            if (_player != null) return Task.CompletedTask;
            _player = new MediaPlayer();
            _player.PlaybackSession.PlaybackStateChanged += (_, _) => RaiseState(IsPlaying);
            // 每次新媒体打开后再应用倍速：在 Source 切换瞬间设置容易触发底层异常
            _player.MediaOpened += (_, _) =>
            {
                if (_pendingSeekMs > 0)
                {
                    try { _player.PlaybackSession.Position = TimeSpan.FromMilliseconds(_pendingSeekMs); } catch { }
                    _pendingSeekMs = 0;
                }
                TryApplyPlaybackRate();
            };
            // MediaEnded/MediaFailed 均在媒体线程触发：异步推进包 try/catch，避免未观测异常。
            _player.MediaEnded += (_, _) => _ = RunAsync(OnMediaEndedAsync);
            _player.MediaFailed += (_, e) => OnMediaFailed(e.ErrorMessage);
            return Task.CompletedTask;
        }

        /// <summary>
        /// 播放代数：每次 PlayAsync 自增。打开 AudioGraph 是异步的，连续切换（如快速开关效果、
        /// 拖动后立刻重开）会让多次打开交错——旧的那次开完时才发现自己已经过期，必须自己收掉，
        /// 否则会留下第二个还在出声的图（表现为「有时有效果、有时两路都在响」）。
        /// </summary>
        private int _playGeneration;

        /// <summary>打开队列项时如果指定了起始位置，等 MediaOpened 再落进度（开播前设置无效）。</summary>
        private long _pendingSeekMs;

        /// <summary>
        /// 播队列中的一项：本地文件 或 在线 URL。开启均衡器时，本地音频改走 AudioGraph 通道。
        /// <paramref name="playImmediately"/> 为 false 时开完即停（切换引擎不该把暂停的歌放出来），
        /// <paramref name="startAtMs"/> 用于切引擎时无缝续播。
        /// </summary>
        public async Task PlayAsync(PlaybackRequest request, bool? playImmediately = null, long? startAtMs = null)
        {
            var generation = ++_playGeneration;
            var shouldPlay = playImmediately ?? true;

            // 均衡器通道：只处理本地音频文件，失败则回落到 MediaPlayer
            if (ShouldUseEq(request))
            {
                DetachSource();

                EqAudioPlayer? player = null;
                var ok = false;
                for (var attempt = 0; attempt < 2 && !ok; attempt++)
                {
                    player = CreateEqPlayer();
                    ok = await player.OpenAsync(request.LocalFile!);

                    if (generation != _playGeneration)
                    {
                        // 已被后一次播放取代：这份图不能留，否则会和新的同时出声
                        try { player.Dispose(); } catch { }
                        if (ReferenceEquals(_eq, player)) _eq = null;
                        AppLog.Log("eq: stale open discarded");
                        return;
                    }

                    if (!ok)
                    {
                        // 刚把 MediaPlayer 的源摘掉时音频设备可能还没释放，重试一次就能建起来。
                        try { player.Dispose(); } catch { }
                        player = null;
                        if (attempt == 0)
                        {
                            AppLog.Log("eq: open failed, retrying");
                            await Task.Delay(150);
                        }
                    }
                }

                if (ok && player is not null)
                {
                    _eq = player;
                    _usingEq = true;
                    _pendingSeekMs = 0;      // 别让上次的待定位值漏到下一次 MediaPlayer 打开
                    player.SetSpeed(_playbackRate);
                    if (startAtMs is > 0) player.Seek(startAtMs.Value);
                    if (!shouldPlay) player.Pause();
                    RaiseState(shouldPlay);
                    return;
                }

                AppLog.Log("eq: open failed after retry, fallback to MediaPlayer");
                _eq = null;
                _usingEq = false;
            }

            if (generation != _playGeneration) return;

            // 从均衡器通道切回 MediaPlayer（如关掉均衡器）时必须先拆掉 AudioGraph，
            // 否则两路输出同时出声——用户听到的「两个音乐」就是这个。
            if (_eq is not null || _usingEq)
            {
                try { _eq?.Dispose(); } catch { }
                _eq = null;
                _usingEq = false;
            }

            if (_player == null) return;

            MediaSource? source = null;
            if (request.IsLocal && request.LocalFile != null)
                source = MediaSource.CreateFromStorageFile(request.LocalFile);
            else if (request.IsRemote && request.RemoteUri != null)
                source = MediaSource.CreateFromUri(request.RemoteUri);

            if (source == null) return;
            var previous = _currentSource;
            _currentSource = source;
            _pendingSeekMs = startAtMs is > 0 ? startAtMs.Value : 0;
            _player.Source = source;
            if (shouldPlay) _player.Play();
            else
            {
                // 不播时也要让它完成打开，否则下次进来还得重开一次
                _player.Play();
                _player.Pause();
            }
            // 视频不写会话历史：一旦开始播视频就清掉音频会话快照，避免下次启动恢复旧曲目
            if (IsVideoPath(request.LocalFile?.Path))
                SettingsStore.ClearSession();
            // 切换成功后再释放上一份源，避免 MediaPlayer 仍持有旧源时被关闭。
            try { previous?.Dispose(); } catch { }
            RaiseState(shouldPlay);
            await Task.CompletedTask;
        }

        /// <summary>播单个请求并作为当前项（云音乐页单曲点播用）：清空队列，仅保留这一首，使 Current 指向它。</summary>
        public async Task PlaySingleAsync(PlaybackRequest request)
        {
            if (_player == null) return;
            _queue.Clear();
            _queue.Add(request);
            _index = 0;
            ResetShuffleBaseline();
            QueueChanged?.Invoke(this, EventArgs.Empty);
            await PlayAsync(request);
        }

        /// <summary>播放整个队列（从 index 开始）。</summary>
        public async Task PlayQueueAsync(IReadOnlyList<PlaybackRequest> queue, int index)
        {
            _queue.Clear();
            _queue.AddRange(queue);
            _index = Math.Clamp(index, 0, Math.Max(0, _queue.Count - 1));
            ResetShuffleBaseline();
            QueueChanged?.Invoke(this, EventArgs.Empty);
            if (_queue.Count > 0)
                await PlayAsync(_queue[_index]);
        }

        /// <summary>当前只读队列。</summary>
        public IReadOnlyList<PlaybackRequest> Queue => _queue;

        /// <summary>当前播放索引（无则 -1）。</summary>
        public int CurrentIndex => _index;

        /// <summary>从队列中移除一项（移除当前项之前的索引会自动前移）。</summary>
        public void RemoveAt(int idx)
        {
            if (_queue.Count == 0 || idx < 0 || idx >= _queue.Count) return;
            var wasCurrent = idx == _index;
            _queue.RemoveAt(idx);
            _preShuffleOrder.Clear();
            if (idx < _index) _index--;
            if (wasCurrent)
            {
                // 当前曲目被移除：停止播放并让 Current 指向接替项（或队尾），
                // 否则会出现「界面显示下一首、音频仍在放已删除的旧曲」。
                DetachSource();
                if (_queue.Count == 0) _index = -1;
                else _index = Math.Min(idx, _queue.Count - 1);
                RaiseState(false);
            }
            QueueChanged?.Invoke(this, EventArgs.Empty);
            SaveSession();
        }

        /// <summary>清空队列并停止播放。</summary>
        public void ClearQueue()
        {
            _queue.Clear();
            _preShuffleOrder.Clear();
            _index = -1;
            DetachSource();
            RaiseState(false);
            QueueChanged?.Invoke(this, EventArgs.Empty);
            SettingsStore.ClearSession();
        }

        /// <summary>跳到队列指定位置播放。</summary>
        public async Task PlayAtAsync(int idx)
        {
            if (_queue.Count == 0 || idx < 0 || idx >= _queue.Count) return;
            _index = idx;
            await PlayAsync(_queue[idx]);
        }

        /// <summary>加入队列末尾（右键菜单"加入队列"用）。</summary>
        public void AddToQueueEnd(PlaybackRequest r)
        {
            _queue.Add(r);
            _preShuffleOrder.Clear();
            QueueChanged?.Invoke(this, EventArgs.Empty);
            SaveSession();
        }

        /// <summary>在当前项之后插入并作为"下一首播放"（右键菜单用，不打断当前播放）。</summary>
        public void PlayNext(PlaybackRequest r)
        {
            if (_index >= 0 && _index < _queue.Count)
                _queue.Insert(_index + 1, r);
            else
                _queue.Add(r);
            _preShuffleOrder.Clear();
            QueueChanged?.Invoke(this, EventArgs.Empty);
            SaveSession();
        }

        public void PlayPause()
        {
            if (_usingEq && _eq is not null)
            {
                if (_eq.IsPlaying) _eq.Pause();
                else _eq.Play();
                RaiseState(_eq.IsPlaying);
                return;
            }
            if (_player == null) return;
            if (IsPlaying) _player.Pause();
            else _player.Play();
        }

        public async Task NextAsync()
        {
            if (_queue.Count == 0) return;

            switch (_mode)
            {
                case PlaybackMode.RepeatAll:
                    _index = (_index + 1) % _queue.Count;
                    break;

                case PlaybackMode.Shuffle:
                    // 一轮播完即重洗（当前曲目保持在首位），实现循环随机
                    if (_index >= _queue.Count - 1) ReshuffleKeepingCurrent();
                    _index = Math.Min(_index + 1, _queue.Count - 1);
                    break;

                default:
                    // 顺序 / 单曲循环：队尾再按下一首即停止，不绕回第一首
                    if (_index >= _queue.Count - 1) { StopAtEnd(); return; }
                    _index++;
                    break;
            }

            await PlayAsync(_queue[_index]);
        }

        /// <summary>上一首：始终切到队列中的前一首（不再按播放时长决定回到开头）。</summary>
        public async Task PrevAsync()
        {
            if (_queue.Count == 0) return;

            if (_index > 0)
                _index--;
            else if (_mode == PlaybackMode.RepeatAll)
                _index = _queue.Count - 1;
            else
            {
                // 已是首曲：就地回到开头
                Seek(0);
                return;
            }

            await PlayAsync(_queue[_index]);
        }

        /// <summary>队列播完的统一收尾：通知 Ended、释放源、置为未播放。</summary>
        private void StopAtEnd()
        {
            var cur = Current;
            if (cur != null) Ended?.Invoke(this, cur);
            DetachSource();
            RaiseState(false);
        }

        /// <summary>循环切换播放模式：顺序 → 随机 → 单曲循环 → 顺序循环。</summary>
        public PlaybackMode CyclePlaybackMode()
        {
            _mode = _mode switch
            {
                PlaybackMode.Sequential => PlaybackMode.Shuffle,
                PlaybackMode.Shuffle => PlaybackMode.RepeatOne,
                PlaybackMode.RepeatOne => PlaybackMode.RepeatAll,
                _ => PlaybackMode.Sequential,
            };
            OnModeApplied();
            ModeChanged?.Invoke(this, _mode);
            return _mode;
        }

        /// <summary>直接设置播放模式（启动时应用默认模式用）。</summary>
        public void SetMode(PlaybackMode mode)
        {
            if (_mode == mode) return;
            _mode = mode;
            OnModeApplied();
            ModeChanged?.Invoke(this, _mode);
        }

        /// <summary>
        /// 切换播放模式：进入随机时重排队列（当前曲目置首、其余洗牌），
        /// 离开随机时按进入前记录的顺序还原，避免顺序播放被永久打乱。
        /// </summary>
        private void OnModeApplied()
        {
            if (_mode == PlaybackMode.Shuffle)
            {
                if (_preShuffleOrder.Count == 0) _preShuffleOrder.AddRange(_queue);
                ReshuffleKeepingCurrent();
            }
            else RestorePreShuffleOrder();

            QueueChanged?.Invoke(this, EventArgs.Empty);
            SaveSession();
        }

        /// <summary>队列被整体替换后重建随机基线：随机模式下立即生效，其余模式清空。</summary>
        private void ResetShuffleBaseline()
        {
            _preShuffleOrder.Clear();
            if (_mode != PlaybackMode.Shuffle || _queue.Count <= 1) return;
            _preShuffleOrder.AddRange(_queue);
            ReshuffleKeepingCurrent();
        }

        /// <summary>当前曲目放在首位，其余全部重洗。</summary>
        private void ReshuffleKeepingCurrent()
        {
            if (_queue.Count <= 1) return;

            var current = Current;
            var rest = new List<PlaybackRequest>(_queue.Count);
            for (var i = 0; i < _queue.Count; i++)
            {
                if (i == _index) continue;
                rest.Add(_queue[i]);
            }

            for (var i = rest.Count - 1; i > 0; i--)
            {
                var j = _random.Next(0, i + 1);
                (rest[i], rest[j]) = (rest[j], rest[i]);
            }

            _queue.Clear();
            if (current != null)
            {
                _queue.Add(current);
                _queue.AddRange(rest);
                _index = 0;
            }
            else
            {
                _queue.AddRange(rest);
                _index = -1;
            }
        }

        /// <summary>退出随机：还原进入随机前的队列顺序，并让索引指回当前曲目。</summary>
        private void RestorePreShuffleOrder()
        {
            if (_preShuffleOrder.Count != _queue.Count || _preShuffleOrder.Count == 0) return;

            var current = Current;
            _queue.Clear();
            _queue.AddRange(_preShuffleOrder);
            _preShuffleOrder.Clear();
            _index = current == null ? -1 : _queue.FindIndex(q => ReferenceEquals(q, current));
        }

        /// <summary>设置倍速（0.5–2.0）。视频在播放中改倍速会触发底层异常，改为先暂停再写入。</summary>
        public void SetPlaybackRate(double rate)
        {
            _playbackRate = Math.Clamp(rate, 0.5, 2.0);
            if (_usingEq)
                _eq?.SetSpeed(_playbackRate);
            else if (IsVideoPath(Current?.LocalFile?.Path))
                ApplyPlaybackRateForVideo();
            else
                TryApplyPlaybackRate();
            RateChanged?.Invoke(this, _playbackRate);
        }

        private void TryApplyPlaybackRate()
        {
            try
            {
                if (_player is not null)
                    _player.PlaybackRate = _playbackRate;
            }
            catch (Exception ex)
            {
                AppLog.Log("SetPlaybackRate failed: " + ex.Message);
            }
        }

        /// <summary>视频播放中改倍速：先暂停、等管线停下来再写倍速、最后恢复播放，避免运行中切换解码速率崩溃。</summary>
        private async void ApplyPlaybackRateForVideo()
        {
            if (_player is null) return;

            var token = ++_rateApplyToken;
            var player = _player;
            var wasPlaying = IsPlaying;
            try
            {
                if (wasPlaying) player.Pause();
                await Task.Delay(180);
                if (token != _rateApplyToken) return;
                player.PlaybackRate = _playbackRate;
            }
            catch (Exception ex)
            {
                AppLog.Log("Video SetPlaybackRate failed: " + ex.Message);
            }
            finally
            {
                if (wasPlaying && token == _rateApplyToken)
                {
                    try { player.Play(); }
                    catch (Exception ex) { AppLog.Log("Resume after rate change failed: " + ex.Message); }
                }
            }
        }

        private int _rateApplyToken;

        /// <summary>按扩展名判断是否为视频文件（与 Shell/VideoPage 保持一致的清单）。</summary>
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

        public void Stop()
        {
            if (_player == null && _eq == null) return;
            DetachSource();
            RaiseState(false);
        }

        public void Seek(long ms)
        {
            if (_usingEq)
            {
                _eq?.Seek(ms);
                return;
            }
            try { if (_player != null) _player.PlaybackSession.Position = TimeSpan.FromMilliseconds(ms); } catch { }
        }

        // ================= 均衡器通道 =================

        /// <summary>只有「开启均衡器 + 本地音频文件」才走 AudioGraph；视频和在线流仍用 MediaPlayer。</summary>
        private static bool ShouldUseEq(PlaybackRequest request)
        {
            if (!EqualizerService.Instance.Enabled && !EffectsService.Instance.AnyEnabled) return false;
            var file = request.LocalFile;
            if (file is null) return false;
            return !IsVideoPath(file.Path);
        }

        private EqAudioPlayer CreateEqPlayer()
        {
            var player = new EqAudioPlayer();
            player.Completed += () => _ = RunAsync(OnEqCompletedAsync);
            return player;
        }

        private async Task OnEqCompletedAsync()
        {
            // 从音频线程回调里推进队列会重入 Dispose 自身，先让出栈
            await Task.Delay(50);
            if (!_usingEq) return;
            await OnMediaEndedAsync();
        }

        /// <summary>均衡器开关/曲线改变后重开当前曲目：本地音频从原进度继续，保持原来的播放/暂停状态。</summary>
        public async void ApplyEqualizerChange(bool force = false)
        {
            // 关闭状态下调整曲线只是在存设置，不必打断播放；开关切换（force）始终重建
            if (!force && !EqualizerService.Instance.Enabled && !EffectsService.Instance.AnyEnabled) return;

            var cur = Current;
            if (cur?.LocalFile is null || IsVideoPath(cur.LocalFile.Path)) return;

            var pos = PositionMs;
            var wasPlaying = IsPlaying;
            if (wasPlaying) AppLog.Log($"eq: reopen at {pos} ms");

            // 直接把「要不要继续播 / 从哪继续」交给 PlayAsync：
            // 之前是先无条件起播再回退暂停，暂停状态下切开关会漏出一小段声音。
            await PlayAsync(cur, playImmediately: wasPlaying, startAtMs: pos > 0 ? pos : null);
        }

        private void PauseCurrent()
        {
            if (_usingEq && _eq is not null)
            {
                _eq.Pause();
                RaiseState(false);
                return;
            }
            try { _player?.Pause(); } catch { }
        }

        public PlaybackRequest? Current => _index >= 0 && _index < _queue.Count ? _queue[_index] : null;

        private async Task OnMediaEndedAsync()
        {
            if (_queue.Count == 0) { RaiseState(false); return; }

            // 关闭「自动下一首」时：除单曲循环外都停在当前曲目（不再推进队列）。
            if (!SettingsStore.AutoAdvance && _mode != PlaybackMode.RepeatOne)
            {
                var cur = Current;
                DetachSource();
                if (cur != null) Ended?.Invoke(this, cur);
                RaiseState(false);
                return;
            }

            switch (_mode)
            {
                case PlaybackMode.RepeatOne:
                    await PlayAsync(_queue[_index]); // 重播当前
                    return;
                case PlaybackMode.Sequential:
                    if (_index >= _queue.Count - 1) { StopAtEnd(); return; }
                    _index++;
                    break;
                case PlaybackMode.RepeatAll:
                    _index = (_index + 1) % _queue.Count;
                    break;
                case PlaybackMode.Shuffle:
                    // 一轮播完继续下一轮：重洗后接着播，不停止
                    if (_index >= _queue.Count - 1) ReshuffleKeepingCurrent();
                    _index = Math.Min(_index + 1, _queue.Count - 1);
                    break;
            }
            await PlayAsync(_queue[_index]);
        }

        private void RaiseState(bool isPlaying)
        {
            var cur = Current ?? new PlaybackRequest();
            StateChanged?.Invoke(this, (cur, isPlaying));
            SaveSession();
        }

        // ================= 会话恢复 =================

        /// <summary>保存整个播放队列 + 当前索引 + 进度，供下次启动原样恢复（视频不记录）。</summary>
        public void SaveSession()
        {
            if (!SettingsStore.RestoreLastSession) return;
            var cur = Current;
            if (cur == null || (cur.LocalFile == null && cur.RemoteUri == null)) return;
            // 视频播放历史不记录
            if (IsVideoPath(cur.LocalFile?.Path)) return;
            try
            {
                var snap = new SettingsStore.SessionSnapshot
                {
                    PositionMs = PositionMs,
                    Index = Math.Max(0, _index),
                };

                // 逐首落盘「标题 + 路径/URL」，不占 FutureAccessList（队列可能有上千首）。
                for (var i = 0; i < _queue.Count; i++)
                {
                    var r = _queue[i];
                    var path = r.LocalFile?.Path;
                    if (string.IsNullOrEmpty(path) && r.RemoteUri is null) continue;
                    if (IsVideoPath(path)) continue;
                    snap.Queue.Add(new SettingsStore.SessionItem
                    {
                        Title = r.Title,
                        Artist = r.Artist,
                        CoverUri = r.CoverUri,
                        Path = path,
                        RemoteUri = r.RemoteUri?.ToString(),
                        CloudProviderId = r.CloudProviderId,
                        CloudSongId = r.CloudSongId,
                    });
                    if (i == _index) snap.Index = snap.Queue.Count - 1;
                }

                SettingsStore.SaveSession(snap);
            }
            catch { }
        }

        /// <summary>启动时恢复上次的队列并从上次那一首的进度继续（暂停状态）。</summary>
        public async Task RestoreLastSessionAsync()
        {
            if (!SettingsStore.RestoreLastSession) return;
            if (_player == null || Current != null) return;
            var snap = SettingsStore.LoadSession();
            if (snap is null) return;

            // 新格式：整个队列
            if (snap.Queue.Count > 0)
            {
                var reqs = new List<PlaybackRequest>();
                var target = 0;
                for (var i = 0; i < snap.Queue.Count; i++)
                {
                    var item = snap.Queue[i];
                    var req = await BuildRequestAsync(item);
                    if (req is null) continue;
                    if (i == snap.Index) target = reqs.Count;
                    reqs.Add(req);
                }
                if (reqs.Count == 0) { SettingsStore.ClearSession(); return; }

                await PlayQueueAsync(reqs, Math.Min(target, reqs.Count - 1));
                PauseCurrent();
                if (snap.PositionMs > 0) Seek(snap.PositionMs);
                return;
            }

            // 旧格式：只有单曲
            if (string.IsNullOrWhiteSpace(snap.FileToken) && string.IsNullOrWhiteSpace(snap.RemoteUri)) return;
            PlaybackRequest? single = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(snap.FileToken))
                {
                    var file = await StorageApplicationPermissions.FutureAccessList.GetFileAsync(snap.FileToken);
                    if (IsVideoPath(file.Path)) { SettingsStore.ClearSession(); return; }
                    single = new PlaybackRequest
                    {
                        LocalFile = file,
                        Title = snap.Title ?? "",
                        Artist = snap.Artist,
                        CoverUri = snap.CoverUri,
                        CloudProviderId = snap.CloudProviderId,
                        CloudSongId = snap.CloudSongId,
                    };
                    _sessionToken = snap.FileToken!;
                    _sessionPath = file.Path;
                }
                else if (Uri.TryCreate(snap.RemoteUri, UriKind.Absolute, out var uri))
                {
                    single = new PlaybackRequest
                    {
                        RemoteUri = uri,
                        Title = snap.Title ?? "",
                        Artist = snap.Artist,
                        CoverUri = snap.CoverUri,
                        CloudProviderId = snap.CloudProviderId,
                        CloudSongId = snap.CloudSongId,
                    };
                }
            }
            catch { return; }

            if (single == null) return;
            await PlaySingleAsync(single);
            PauseCurrent();
            if (snap.PositionMs > 0) Seek(snap.PositionMs);
        }

        /// <summary>把快照条目还原成播放请求；本地文件找不到就跳过（返回 null）。</summary>
        private static async Task<PlaybackRequest?> BuildRequestAsync(SettingsStore.SessionItem item)
        {
            if (!string.IsNullOrEmpty(item.Path))
            {
                var file = await ResolveLocalAsync(item.Path);
                if (file is null) return null;
                return PlaybackRequest.FromLocalFile(file, item.Title);
            }
            if (Uri.TryCreate(item.RemoteUri, UriKind.Absolute, out var uri))
            {
                return new PlaybackRequest
                {
                    RemoteUri = uri,
                    Title = item.Title,
                    Artist = item.Artist,
                    CoverUri = item.CoverUri,
                    CloudProviderId = item.CloudProviderId,
                    CloudSongId = item.CloudSongId,
                };
            }
            return null;
        }

        /// <summary>音乐库路径 → StorageFile 的索引（只建一次）。</summary>
        private static Dictionary<string, StorageFile>? _libraryMap;

        /// <summary>按路径找回 StorageFile：先直连，失败再在音乐库/自定义目录里按路径匹配。</summary>
        private static async Task<StorageFile?> ResolveLocalAsync(string path)
        {
            try { return await StorageFile.GetFileFromPathAsync(path); } catch { }

            var map = await GetLibraryMapAsync();
            return map.TryGetValue(path, out var file) ? file : null;
        }

        private static async Task<Dictionary<string, StorageFile>> GetLibraryMapAsync()
        {
            if (_libraryMap is not null) return _libraryMap;
            var map = new Dictionary<string, StorageFile>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var query = KnownFolders.MusicLibrary.CreateFileQueryWithOptions(
                    new QueryOptions(CommonFileQuery.OrderByName, new[]
                    {
                        ".mp3", ".flac", ".wav", ".m4a", ".ogg", ".aac", ".opus",
                    }));
                foreach (var f in await query.GetFilesAsync())
                    map[f.Path] = f;
            }
            catch { }
            _libraryMap = map;
            return map;
        }

        /// <summary>停止播放并释放当前媒体源（MediaPlayer 不再持有 Source；均衡器通道一并拆掉）。</summary>
        private void DetachSource()
        {
            if (_eq is not null || _usingEq)
            {
                try { _eq?.Dispose(); } catch { }
                _eq = null;
                _usingEq = false;
            }
            if (_player != null)
            {
                try { _player.Pause(); } catch { }
                try { _player.Source = null; } catch { }
            }
            var source = _currentSource;
            _currentSource = null;
            try { source?.Dispose(); } catch { }
        }

        /// <summary>媒体线程回调包一层异常兜底，避免 fire-and-forget 变成未观测任务异常。</summary>
        private static async Task RunAsync(Func<Task> work)
        {
            try { await work(); } catch { }
        }

        private void OnMediaFailed(string message)
        {
            // 仅提示并置为暂停态，不自动跳下一首：坏文件连续失败会形成无限推进。
            RaiseState(false);
            PlaybackFailed?.Invoke(this, string.IsNullOrWhiteSpace(message) ? Loc.Get("CsPlayFail", "无法播放该文件") : message);
        }

        public void Dispose()
        {
            try { _eq?.Dispose(); } catch { }
            _eq = null;
            _usingEq = false;
            _player?.Dispose();
            _player = null;
            _currentSource = null;
        }
    }
}
