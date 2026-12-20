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
using MediaPlayerPlus.Uwp.Models;
using MediaPlayerPlus.Uwp.Services;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;

namespace MediaPlayerPlus.Uwp.Views
{
    /// <summary>
    /// 视频库列表页：只做扫描、列表与右键菜单。点条目后起播并跳到独立的 VideoPlayerPage，
    /// 侧栏「视频」永远落在这里，不会再被后台正在播的视频拽进播放画面。
    /// </summary>
    public sealed partial class VideoPage : Page
    {
        private List<MediaItem> _items = new();

        public VideoPage()
        {
            this.InitializeComponent();
            Loaded += OnLoaded;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (VideoList.ItemsSource is null)
                await LoadAsync();
        }

        private async void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            await LoadAsync();
        }

        private async Task LoadAsync()
        {
            LoadingRing.IsActive = true;
            LoadingRing.Visibility = Visibility.Visible;
            VideoList.Visibility = Visibility.Collapsed;
            EmptyPanel.Visibility = Visibility.Collapsed;
            SubtitleText.Text = Loc.Get("CsVi136", "正在扫描视频库…");
            try
            {
                _items = new List<MediaItem>(await VideoLibraryService.GetVideosAsync());
            }
            catch { _items = new List<MediaItem>(); }

            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;

            if (_items.Count == 0)
            {
                SubtitleText.Text = Loc.Get("CsVi148", "暂无视频");
                EmptyText.Text = Loc.Get("CsVi149", "系统视频库暂无视频");
                EmptyPanel.Visibility = Visibility.Visible;
                return;
            }

            SubtitleText.Text = Loc.Format("CsVi154", "共 {0} 个视频", _items.Count);
            VideoList.ItemsSource = _items;
            VideoList.Visibility = Visibility.Visible;
            _ = LoadCoversAsync(_items);
        }

        private async Task LoadCoversAsync(List<MediaItem> items)
        {
            foreach (var m in items)
            {
                if (m.File == null || m.AlbumArt != null) continue;
                try
                {
                    var thumb = await m.File.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.VideosView, 180);
                    if (thumb == null) continue;
                    await Dispatcher.RunAsync(CoreDispatcherPriority.Low, async () =>
                    {
                        try
                        {
                            var bmp = new BitmapImage();
                            await bmp.SetSourceAsync(thumb);
                            m.AlbumArt = bmp;
                        }
                        catch { }
                        finally { thumb.Dispose(); }
                    });
                }
                catch { }
            }
        }

        private void OnCoverFailed(object sender, ExceptionRoutedEventArgs e)
        {
            if (sender is Image img) img.Visibility = Visibility.Collapsed;
        }

        /// <summary>点击播放：从本页视频列表构建队列，起播后进入独立播放页。</summary>
        private async void OnVideoItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not MediaItem item || item.File == null) return;

            var reqs = new List<PlaybackRequest>();
            int reqIdx = 0, found = -1;
            foreach (var m in _items)
            {
                if (m.File == null) continue;
                reqs.Add(PlaybackRequest.FromLocalFile(m.File, m.Title));
                if (found < 0 && ReferenceEquals(m, item)) found = reqIdx;
                reqIdx++;
            }
            if (found < 0 || reqs.Count == 0) return;

            await PlaybackService.Instance.PlayQueueAsync(reqs, found);

            // 引擎没起来时不要进播放页：那会是一块纯黑
            if (PlaybackService.Instance.PlayerInstance == null)
            {
                var dialog = new ContentDialog
                {
                    Title = Loc.Get("CsVi248", "无法播放"),
                    Content = Loc.Get("CsVi251", "播放器引擎未能初始化，请重新打开应用再试。"),
                    CloseButtonText = Loc.Get("CsVi249", "知道了"),
                    DefaultButton = ContentDialogButton.Close,
                };
                try { await dialog.ShowAsync(); } catch { }
                return;
            }

            Frame.Navigate(typeof(VideoPlayerPage));
        }

        // ---------------- 右键菜单（复用 MusicPage 逻辑） ----------------

        private void OnContextMenuOpening(object sender, object e)
        {
            if (sender is not MenuFlyout flyout || flyout.Target?.DataContext is not MediaItem item) return;
            foreach (var it in flyout.Items)
                if (it is FrameworkElement fe) fe.Tag = item;

            var subMenu = flyout.Items.OfType<MenuFlyoutSubItem>().FirstOrDefault();
            if (subMenu is null) return;
            subMenu.Items.Clear();
            var playlists = PlaylistStore.Load();
            if (playlists.Count == 0) { subMenu.IsEnabled = false; return; }
            subMenu.IsEnabled = true;
            foreach (var pl in playlists)
            {
                var name = string.IsNullOrWhiteSpace(pl.Name) ? "?" : pl.Name;
                var pick = new ToggleMenuFlyoutItem
                {
                    Text = name,
                    Tag = item,
                    IsChecked = pl.Tracks.Any(t => t.Path == item.Uri),
                };
                pick.Click += (_, _) => TogglePlaylist(pl.Id, item);
                subMenu.Items.Add(pick);
            }
        }

        private async void OnMenuDeleteClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not MediaItem item) return;
            var dialog = new ContentDialog
            {
                Title = Loc.Get("CsVi244", "删除视频"),
                Content = Loc.Format("CsVi245", "确定删除《{0}》？（UWP 沙箱内为永久删除，不进回收站）", item.DisplayTitle),
                PrimaryButtonText = Loc.Get("CsVi246", "删除"),
                CloseButtonText = Loc.Get("CsVi247", "取消"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (item.File != null) { try { await item.File.DeleteAsync(); } catch { } }

            // 删的正是当前播放项：先停播，否则会出现「文件已删、列表没有、后台还在放」
            var currentPath = PlaybackService.Instance.Current?.LocalFile?.Path;
            if (item.File != null && string.Equals(currentPath, item.File.Path, StringComparison.OrdinalIgnoreCase))
                PlaybackService.Instance.Stop();

            await LoadAsync();
        }

        private void OnMenuQueueEndClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not MediaItem item || item.File == null) return;
            PlaybackService.Instance.AddToQueueEnd(PlaybackRequest.FromLocalFile(item.File, item.Title));
        }

        private void OnMenuPlayNextClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not MediaItem item || item.File == null) return;
            PlaybackService.Instance.PlayNext(PlaybackRequest.FromLocalFile(item.File, item.Title));
        }

        private void TogglePlaylist(string playlistId, MediaItem item)
        {
            var playlists = PlaylistStore.Load();
            // 列表可重名：只按 Id 定位。菜单打开后列表被删掉就什么都不做，
            // 早先按同名重建会凭空造出一个同名幽灵列表。
            var pl = playlists.FirstOrDefault(p => p.Id == playlistId);
            if (pl is null) return;

            if (PlaylistStore.Contains(pl, item.Uri))
                PlaylistStore.RemoveByPath(pl, item.Uri);
            else
                PlaylistStore.Add(pl, item);
            PlaylistStore.Save(playlists);
        }
    }
}
