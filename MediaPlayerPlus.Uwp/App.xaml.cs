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
using MediaPlayerPlus.Uwp.Models;
using MediaPlayerPlus.Uwp.Services;
using Windows.ApplicationModel.Activation;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace MediaPlayerPlus.Uwp
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        public App()
        {
            // 计时从 App 构造开始（在此之前只剩框架启动），供日志判断每一段耗时
            StartupClock.Restart();
            UnhandledException += OnUnhandledException;
            Suspending += OnSuspending;
            this.InitializeComponent();
            AppLog.Log("startup: app ctor done at 0 ms");
        }

        private void OnUnhandledException(object sender, Windows.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            try
            {
                AppLog.Log("UnhandledException: " + e.Exception);
                var path = System.IO.Path.Combine(ApplicationData.Current.LocalFolder.Path, "crash.log");
                // 记录异常自身的堆栈（e.Exception），而不是 handler 内的 StackTrace。
                System.IO.File.AppendAllText(path,
                    $"[{DateTime.Now:HH:mm:ss}] {e.Exception}\r\n----\r\n");
            }
            catch { }
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            ApplyLanguageOverride();
            EnsureRootFrame();
            Window.Current.Activate();
        }

        /// <summary>
        /// 语言覆盖必须在建任何界面之前设置：UWP 的 resw/PRI 按启动时的语言解析，
        /// 之后再改 PrimaryLanguageOverride 也不会刷新已加载的资源。
        /// 空值 = 跟随系统（清空覆盖）。
        /// </summary>
        private static void ApplyLanguageOverride()
        {
            try
            {
                var lang = SettingsStore.Language;
                Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = lang;
                AppLog.Log($"startup: language override = {(string.IsNullOrEmpty(lang) ? "(system)" : lang)}");
            }
            catch (Exception ex)
            {
                AppLog.Log("language override failed: " + ex.Message);
            }
        }

        /// <summary>文件关联启动（作为默认播放器双击文件）：直接入队并播放；视频文件自动进入视频播放页。</summary>
        protected override void OnFileActivated(FileActivatedEventArgs args)
        {
            var requests = new List<PlaybackRequest>();
            foreach (var file in args.Files.OfType<StorageFile>())
                requests.Add(PlaybackRequest.FromLocalFile(file, file.DisplayName));

            var firstPath = requests.Count > 0 ? requests[0].LocalFile?.Path : null;
            var openVideo = firstPath is not null
                && VideoExtensions.Contains(System.IO.Path.GetExtension(firstPath));

            var rootFrame = EnsureRootFrame(restoreSession: false);            Window.Current.Activate();

            if (requests.Count > 0)
                _ = PlaybackService.Instance.PlayQueueAsync(requests, 0);

            // 双击视频时直接落到视频播放页（全窗口视频面），而不是停留在音乐页后台播放
            if (openVideo && rootFrame.Content is Shell shell)
                shell.OpenVideoPageForActivation();
        }

        private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".m4v", ".mkv", ".avi", ".mov", ".wmv",
            ".webm", ".flv", ".ts", ".mpg", ".mpeg", ".3gp",
        };

        /// <summary>启动计时（进程内首个 App 访问即开始），供日志定位"开窗慢"的具体阶段。</summary>
        internal static readonly System.Diagnostics.Stopwatch StartupClock = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>创建窗口根 Frame 并完成一次性初始化；已初始化时直接返回现有 Frame。</summary>
        private Frame EnsureRootFrame(bool restoreSession = true)
        {
            var rootFrame = Window.Current.Content as Frame;

            // Do not repeat app initialization when the Window already has content,
            // just ensure that the window is active
            if (rootFrame == null)
            {
                rootFrame = new Frame();
                Window.Current.Content = rootFrame;
            }

            if (rootFrame.Content == null)
            {
                // 初始化界面外观（亚克力/纯色），须在 Shell 创建前完成，避免首帧闪烁
                AppearanceService.Apply();
                // 初始化播放引擎（MediaPlayer）——只建对象，不做任何 IO
                _ = PlaybackService.Instance.InitializeAsync();
                // 配置值可能被外部改成越界数字，强转前必须校验，否则 switch 会落到未定义分支。
                var savedMode = SettingsStore.DefaultPlaybackMode;
                var mode = Enum.IsDefined(typeof(PlaybackMode), savedMode)
                    ? (PlaybackMode)savedMode
                    : PlaybackMode.Sequential;
                PlaybackService.Instance.SetMode(mode);

                rootFrame.Navigate(typeof(Shell), null);
                AppLog.Log($"startup: shell navigated at {StartupClock.ElapsedMilliseconds} ms");

                // 以下三件事都会打开文件或查询系统服务（SMTC 会话、封面解码、媒体源）：
                // 全部推迟到首帧之后再做，开窗阶段只保留纯 UI 与内存初始化。
                _ = DeferBackgroundInitAsync(rootFrame, restoreSession);
            }

            return rootFrame;
        }

        /// <summary>
        /// 延迟初始化：先让首帧画出来，再挂系统媒体控制 / 磁贴 / 恢复上次播放。
        /// 每一项都各自 try/catch，任何一项失败都不影响开窗。
        /// </summary>
        private async System.Threading.Tasks.Task DeferBackgroundInitAsync(Frame rootFrame, bool restoreSession)
        {
            await System.Threading.Tasks.Task.Delay(250);
            var dispatcher = rootFrame.Dispatcher;

            try
            {
                SystemMediaService.Instance.Start(dispatcher);
                AppLog.Log($"startup: smtc started at {StartupClock.ElapsedMilliseconds} ms");
            }
            catch (Exception ex) { AppLog.Log("startup: smtc failed " + ex.Message); }

            // 磁贴要在 Shell 的离屏画布上做 RenderTargetBitmap，是最抢 UI 线程的一步。
            // 推到音乐列表铺完之后：宁可磁贴晚两秒，也不要挡住首屏。
            await System.Threading.Tasks.Task.Delay(3000);
            try
            {
                var shell = (rootFrame.Content as Shell);
                LiveTileService.Instance.Start(dispatcher, shell?.TileHost);
                AppLog.Log($"startup: tile started at {StartupClock.ElapsedMilliseconds} ms");
            }
            catch (Exception ex) { AppLog.Log("startup: tile failed " + ex.Message); }

            // 恢复上次曲目会打开媒体文件并初始化解码器（还会撞上音乐库扫描的同一块盘），放到最后
            if (restoreSession)
            {
                await System.Threading.Tasks.Task.Delay(500);
                _ = PlaybackService.Instance.RestoreLastSessionAsync()
                    .ContinueWith(t => AppLog.Log($"startup: session restore at {StartupClock.ElapsedMilliseconds} ms"),
                        System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously);
            }
        }

        /// <summary>挂起前把当前曲目/进度写盘，保证会话恢复拿到最新位置。</summary>
        private void OnSuspending(object sender, Windows.ApplicationModel.SuspendingEventArgs e)
        {
            try { PlaybackService.Instance.SaveSession(); } catch { }
            try { PlayStatsService.Instance.Save(); } catch { }
        }
    }
}
