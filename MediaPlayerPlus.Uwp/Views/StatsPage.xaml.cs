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
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace MediaPlayerPlus.Uwp.Views
{
    /// <summary>播放统计页：按次数 / 名称 / 总时长排序展示每首歌的统计。</summary>
    public sealed partial class StatsPage : Page
    {
        /// <summary>列表行：预格式化后直接绑定。</summary>
        public sealed class StatRow
        {
            public string Title { get; init; } = "";
            public string Artist { get; init; } = "";
            public string CountText { get; init; } = "";
            public string TimeText { get; init; } = "";
            public string Key { get; init; } = "";
        }

        private string _sort = "count";

        public StatsPage()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += (_, _) => PlayStatsService.Instance.Changed -= OnStatsChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AppLog.Log("stats page: loaded");
            ApplyTexts();
            SortBox.SelectedIndex = 0;
            PlayStatsService.Instance.Changed += OnStatsChanged;
            Refresh();
        }

        private void OnItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is StatRow row && !string.IsNullOrEmpty(row.Key))
                Frame.Navigate(typeof(StatsDetailPage), row.Key);
        }

        private void OnStatsChanged() => _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, Refresh);

        private void ApplyTexts()
        {
            ResetButton.Content = Loc.Get("CsSt91", "清空统计");
            BackupPlaylistsButton.Content = Loc.Get("StlBkExport", "备份播放列表");
            RestorePlaylistsButton.Content = Loc.Get("StlBkImport", "恢复播放列表");
        }

        private void OnSortChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SortBox.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                _sort = tag;
                Refresh();
            }
        }

        private void Refresh()
        {
            var all = PlayStatsService.Instance.All();
            IEnumerable<SongPlayStat> ordered = _sort switch
            {
                "name" => all.OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase)
                             .ThenBy(s => s.Artist, StringComparer.CurrentCultureIgnoreCase),
                "time" => all.OrderByDescending(s => s.TotalMs).ThenByDescending(s => s.Count),
                _ => all.OrderByDescending(s => s.Count).ThenByDescending(s => s.TotalMs),
            };

            var rows = ordered.Select(s => new StatRow
            {
                Title = string.IsNullOrWhiteSpace(s.Title) ? Loc.Get("CsSt92", "未知曲目") : s.Title,
                Artist = string.IsNullOrWhiteSpace(s.Artist) ? "" : s.Artist,
                CountText = Loc.Format("CsSt93", "{0} 次", s.Count),
                TimeText = FormatDuration(s.TotalMs),
                Key = s.Key,
            }).ToList();

            StatList.ItemsSource = rows;
            var hasAny = rows.Count > 0;
            StatList.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
            EmptyPanel.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;

            long totalMs = all.Sum(s => s.TotalMs);
            int totalCount = all.Sum(s => s.Count);
            SummaryText.Text = hasAny
                ? Loc.Format("CsSt94", "{0} 首 · 共 {1} 次 · {2}", all.Count, totalCount, FormatDuration(totalMs))
                : Loc.Get("CsSt95", "暂无记录");
        }

        /// <summary>时长显示：不足 1 小时用 m:ss，超过用 h:mm:ss。</summary>
        private static string FormatDuration(long ms)
        {
            var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            return t.TotalHours >= 1
                ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
                : $"{t.Minutes}:{t.Seconds:00}";
        }

        private async void OnResetClick(object sender, RoutedEventArgs e)
        {
            var dialog = new ContentDialog
            {
                Title = Loc.Get("CsSt96", "清空播放统计"),
                Content = Loc.Get("CsSt97", "所有播放次数与时长记录将被删除，且无法恢复。"),
                PrimaryButtonText = Loc.Get("CsSt98", "清空"),
                CloseButtonText = Loc.Get("CsSt99", "取消"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                PlayStatsService.Instance.Reset();
        }

        // ---------------- 本地播放列表备份 ----------------

        private async void OnBackupPlaylistsClick(object sender, RoutedEventArgs e)
        {
            var lists = PlaylistStore.Load();
            if (lists.Count == 0)
            {
                await ShowInfoAsync(Loc.Get("StlBkEmptyTitle", "没有可备份的播放列表"),
                    Loc.Get("StlBkEmpty", "当前还没有自建播放列表。"));
                return;
            }

            try
            {
                var picker = new Windows.Storage.Pickers.FileSavePicker
                {
                    SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = $"PlayerMinus-playlists-{DateTime.Now:yyyyMMdd}",
                };
                picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
                InitPicker(picker);

                var file = await picker.PickSaveFileAsync();
                if (file is null) return;

                await Windows.Storage.FileIO.WriteTextAsync(file, PlaylistStore.ExportJson(lists));
                await ShowInfoAsync(Loc.Get("StlBkDoneTitle", "备份完成"),
                    Loc.Format("StlBkDone", "已导出 {0} 个播放列表。", lists.Count));
            }
            catch (Exception ex)
            {
                AppLog.Log("playlist backup failed: " + ex.Message);
                await ShowInfoAsync(Loc.Get("StlBkFailTitle", "备份失败"),
                    Loc.Format("StlBkFail", "操作失败：{0}", ex.Message));
            }
        }

        private async void OnRestorePlaylistsClick(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker
                {
                    ViewMode = Windows.Storage.Pickers.PickerViewMode.List,
                    SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                };
                picker.FileTypeFilter.Add(".json");
                InitPicker(picker);

                var file = await picker.PickSingleFileAsync();
                if (file is null) return;

                var confirm = new ContentDialog
                {
                    Title = Loc.Get("StlBkImport", "恢复播放列表"),
                    Content = Loc.Get("StlBkConfirm", "将按 ID 合并导入播放列表，已存在的列表会被跳过，不会覆盖现有内容。"),
                    PrimaryButtonText = Loc.Get("StlBkDoImport", "导入"),
                    CloseButtonText = Loc.Get("CsSt99", "取消"),
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

                var text = await Windows.Storage.FileIO.ReadTextAsync(file);
                var (added, skipped) = PlaylistStore.ImportJson(text);
                await ShowInfoAsync(Loc.Get("StlBkDoneTitle", "备份完成"),
                    Loc.Format("StlBkImported", "已导入 {0} 个播放列表，跳过重复 {1} 个。", added, skipped));
            }
            catch (Exception ex)
            {
                AppLog.Log("playlist restore failed: " + ex.Message);
                await ShowInfoAsync(Loc.Get("StlBkFailTitle", "备份失败"),
                    Loc.Format("StlBkFail", "操作失败：{0}", ex.Message));
            }
        }

        /// <summary>UWP 的 Picker 必须先绑定当前窗口句柄，否则在桌面托管下直接抛异常。</summary>
        private static void InitPicker(object picker)
        {
            try
            {
                WinRT.Interop.InitializeWithWindow.Initialize(
                    picker, WinRT.Interop.WindowNative.GetWindowHandle(Window.Current));
            }
            catch (Exception ex)
            {
                AppLog.Log("picker init failed: " + ex.Message);
            }
        }

        private static async Task ShowInfoAsync(string title, string content)
        {
            await new ContentDialog
            {
                Title = title,
                Content = content,
                CloseButtonText = Loc.Get("StlBkOk", "好"),
                DefaultButton = ContentDialogButton.Close,
            }.ShowAsync();
        }
    }
}
