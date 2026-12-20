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
using System.Linq;
using MediaPlayerPlus.Uwp.Models;
using MediaPlayerPlus.Uwp.Services;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace MediaPlayerPlus.Uwp.Views
{
    /// <summary>
    /// 播放队列页：显示 PlaybackService 当前队列，点击跳到指定曲目，
    /// 可移除当前 / 清空队列。当前曲目用 ListView 选中态高亮。
    /// </summary>
    public sealed partial class QueuePage : Page
    {
        public QueuePage()
        {
            this.InitializeComponent();

            // 事件在媒体线程触发，成对订阅/退订且刷新一律回 UI 线程。
            var ps = PlaybackService.Instance;
            ps.QueueChanged += OnQueueChanged;
            ps.StateChanged += OnStateChanged;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => RefreshOnUi();

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            var ps = PlaybackService.Instance;
            ps.QueueChanged -= OnQueueChanged;
            ps.StateChanged -= OnStateChanged;
        }

        private void OnQueueChanged(object? sender, EventArgs e) => RefreshOnUi();

        private void OnStateChanged(object? sender, (PlaybackRequest Request, bool IsPlaying) e) => RefreshOnUi();

        private void RefreshOnUi()
        {
            if (Dispatcher.HasThreadAccess) Refresh();
            else _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, Refresh);
        }

        private void Refresh()
        {
            var ps = PlaybackService.Instance;
            var list = ps.Queue.ToList();
            QueueList.ItemsSource = list;
            QueueList.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            var idx = ps.CurrentIndex;
            RemoveButton.IsEnabled = idx >= 0;
            ClearButton.IsEnabled = list.Count > 0;
            CountText.Text = list.Count > 0 ? Loc.Format("Qu58", "共 {0} 首", list.Count) : Loc.Get("CsQu58b", "队列为空");
            EmptyPanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void OnItemClick(object sender, ItemClickEventArgs e)
        {
            var ps = PlaybackService.Instance;
            var idx = ps.Queue.ToList().IndexOf((PlaybackRequest)e.ClickedItem);
            if (idx >= 0)
                await PlaybackService.Instance.PlayAtAsync(idx);
        }

        private void OnRemoveClick(object sender, RoutedEventArgs e)
        {
            var ps = PlaybackService.Instance;
            var idx = ps.CurrentIndex;
            if (idx >= 0)
            {
                ps.RemoveAt(idx);
                Refresh();
            }
        }

        private void OnClearClick(object sender, RoutedEventArgs e)
        {
            PlaybackService.Instance.ClearQueue();
            Refresh();
        }
    }
}
