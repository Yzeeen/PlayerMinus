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
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using MediaPlayerPlus.Uwp.Services;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace MediaPlayerPlus.Uwp.Views
{
    /// <summary>
    /// 自定义播放列表页：三态（列表 / 详情 / 加歌）。
    /// 曲目增删一律走 PlaylistStore.Add/Remove/RemoveByPath，令牌登记与释放只有那一处实现。
    /// </summary>
    public sealed partial class PlaylistsPage : Page
    {
        private readonly ObservableCollection<Playlist> _playlists = new();
        private readonly ObservableCollection<DetailRow> _detailRows = new();
        private readonly List<AddRow> _addRows = new();
        private readonly ObservableCollection<AddRow> _visibleAddRows = new();

        private Playlist? _selected;
        private List<MediaItem> _library = new();
        private int _addLoadId;
        private bool _hooked;

        public PlaylistsPage()
        {
            this.InitializeComponent();
            PlaylistList.ItemsSource = _playlists;
            DetailList.ItemsSource = _detailRows;
            AddList.ItemsSource = _visibleAddRows;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (!_hooked)
            {
                PlaybackService.Instance.StateChanged += OnPlaybackStateChanged;
                _hooked = true;
            }
            ReloadPlaylists();
            ShowList();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (!_hooked) return;
            PlaybackService.Instance.StateChanged -= OnPlaybackStateChanged;
            _hooked = false;
        }

        private void ReloadPlaylists()
        {
            // 别的页面（音乐/视频页右键加到播放列表）可能改过 JSON，每次进页都重读。
            _playlists.Clear();
            foreach (var p in PlaylistStore.Load()) _playlists.Add(p);
        }

        // ---- 状态切换 -------------------------------------------

        private void ShowList()
        {
            _selected = null;
            ListPanel.Visibility = Visibility.Visible;
            DetailPanel.Visibility = Visibility.Collapsed;
            AddPanel.Visibility = Visibility.Collapsed;

            SubtitleText.Text = _playlists.Count == 0
                ? Loc.Get("CsPl47", "暂无播放列表")
                : Loc.Format("CsPl48", "共 {0} 个播放列表", _playlists.Count);

            PlaylistList.Visibility = _playlists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ListEmpty.Visibility = _playlists.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowDetail(Playlist p)
        {
            _selected = p;
            _addLoadId++;                       // 让在途的加歌加载失效
            ListPanel.Visibility = Visibility.Collapsed;
            AddPanel.Visibility = Visibility.Collapsed;
            DetailPanel.Visibility = Visibility.Visible;

            NameBox.Text = p.Name;
            RefreshDetail();
        }

        private void RefreshDetail()
        {
            if (_selected is not { } p) return;

            _detailRows.Clear();
            for (var i = 0; i < p.Tracks.Count; i++)
            {
                _detailRows.Add(new DetailRow(i, p.Tracks[i])
                {
                    IsCurrent = IsCurrentTrack(p.Tracks[i]),
                });
            }

            SubtitleText.Text = p.Tracks.Count == 0
                ? Loc.Get("CsPl66", "空列表")
                : Loc.Format("CsPl65", "共 {0} 首", p.Tracks.Count);
            PlayAllButton.IsEnabled = p.Tracks.Count > 0;
            DetailEmpty.Visibility = p.Tracks.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowAdd()
        {
            if (_selected is not { } p) return;
            var loadId = ++_addLoadId;

            AddPanel.Visibility = Visibility.Visible;
            ListPanel.Visibility = Visibility.Collapsed;
            DetailPanel.Visibility = Visibility.Collapsed;
            SubtitleText.Text = Loc.Format("CsPl76", "编辑歌曲 — {0}", p.Name);

            AddSearchBox.Text = "";
            _addRows.Clear();
            _visibleAddRows.Clear();
            AddList.Visibility = Visibility.Collapsed;
            AddEmpty.Visibility = Visibility.Collapsed;
            AddLoading.Visibility = Visibility.Visible;
            AddLoading.IsActive = true;

            // 每次进入都重建行模型：上一版把勾选状态塞在字段里，跨列表、跨次进入都会串。
            var inList = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in p.Tracks)
                if (!string.IsNullOrEmpty(t.Path)) inList.Add(t.Path);

            _ = LoadLibraryAsync(loadId, inList);
        }

        private async Task LoadLibraryAsync(int loadId, HashSet<string> inList)
        {
            List<MediaItem> lib;
            try { lib = new List<MediaItem>(await MusicLibraryService.GetMusicAsync()); }
            catch { lib = new List<MediaItem>(); }

            if (loadId != _addLoadId) return;    // 期间已切走

            AddLoading.IsActive = false;
            AddLoading.Visibility = Visibility.Collapsed;

            _library = lib;
            foreach (var m in lib)
            {
                var row = new AddRow(m, !string.IsNullOrEmpty(m.Uri) && inList.Contains(m.Uri));
                row.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(AddRow.IsChecked)) UpdateAddHint();
                };
                _addRows.Add(row);
            }

            FilterAddRows();
        }

        private void FilterAddRows()
        {
            var q = (AddSearchBox.Text ?? "").Trim();
            _visibleAddRows.Clear();
            foreach (var r in _addRows)
                if (q.Length == 0 || r.SearchKey.Contains(q, StringComparison.OrdinalIgnoreCase))
                    _visibleAddRows.Add(r);

            var has = _visibleAddRows.Count > 0;
            AddList.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            AddEmpty.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
            if (!has)
            {
                AddEmpty.Text = _library.Count == 0
                    ? Loc.Get("AddEmpty.Text", "音乐库暂无音频")
                    : Loc.Get("CsPl106", "没有匹配的曲目");
            }

            UpdateAddHint();
        }

        private void UpdateAddHint()
        {
            var checkedCount = _addRows.Count(r => r.IsChecked == true);
            AddHintText.Text = Loc.Format("CsPl105", "显示 {0} / 共 {1} 首 · 已勾选 {2} 首",
                _visibleAddRows.Count, _addRows.Count, checkedCount);
        }

        private void Persist() => PlaylistStore.Save(_playlists);

        // ---- 列表状态 ---------------------------------------------

        private void OnNewPlaylistClick(object sender, RoutedEventArgs e)
        {
            var p = new Playlist { Name = Loc.Format("CsPl112", "播放列表 {0}", _playlists.Count + 1) };
            _playlists.Add(p);
            Persist();
            ShowDetail(p);
            NameBox.Focus(FocusState.Programmatic);
            NameBox.SelectAll();
        }

        private void OnPlaylistClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is Playlist p) ShowDetail(p);
        }

        private async void OnDeletePlaylistClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not Playlist p) return;
            if (!await ConfirmAsync(
                    Loc.Get("CsPl124", "删除播放列表"),
                    Loc.Format("CsPl125", "确定删除「{0}」？{1} 首曲目会一并从列表移除（不会删除文件）。", p.DisplayName, p.Tracks.Count),
                    Loc.Get("CsPl126", "删除")))
                return;

            foreach (var t in p.Tracks) PlaylistStore.ReleaseToken(t);
            _playlists.Remove(p);
            Persist();
            ShowList();
        }

        // ---- 详情状态 ---------------------------------------------

        private void OnBackToListClick(object sender, RoutedEventArgs e) => ShowList();

        private void OnNameBoxKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                OnRenameClick(sender, e);
            }
        }

        private async void OnRenameClick(object sender, RoutedEventArgs e)
        {
            if (_selected is not { } p) return;
            var name = NameBox.Text?.Trim() ?? "";
            if (name.Length == 0)
            {
                NameBox.Text = p.Name;
                await ShowMessageAsync(Loc.Get("CsPl127", "名称不能为空"));
                return;
            }
            if (name != p.Name)
            {
                p.Name = name;
                Persist();
            }
            ShowDetail(p);
        }

        private async void OnPlayPlaylistClick(object sender, RoutedEventArgs e)
        {
            if (_selected is not { } p || p.Tracks.Count == 0) return;
            await PlayTracksAsync(p, 0);
        }

        private async void OnDeletePlaylistFromDetailClick(object sender, RoutedEventArgs e)
        {
            if (_selected is not { } p) return;
            if (!await ConfirmAsync(
                    Loc.Get("CsPl124", "删除播放列表"),
                    Loc.Format("CsPl125", "确定删除「{0}」？{1} 首曲目会一并从列表移除（不会删除文件）。", p.DisplayName, p.Tracks.Count),
                    Loc.Get("CsPl126", "删除")))
                return;

            foreach (var t in p.Tracks) PlaylistStore.ReleaseToken(t);
            _playlists.Remove(p);
            Persist();
            ShowList();
        }

        private async void OnDetailItemClick(object sender, ItemClickEventArgs e)
        {
            if (_selected is not { } p || e.ClickedItem is not DetailRow row) return;
            if (row.Index < 0 || row.Index >= p.Tracks.Count) return;
            await PlayTracksAsync(p, row.Index);
        }

        private void OnRemoveTrackClick(object sender, RoutedEventArgs e)
        {
            if (_selected is not { } p) return;
            if ((sender as FrameworkElement)?.DataContext is not DetailRow row) return;
            PlaylistStore.Remove(p, row.Track);
            Persist();
            RefreshDetail();
        }

        private void OnTrackMenuOpening(object sender, object e)
        {
            if (sender is not MenuFlyout flyout || flyout.Target?.DataContext is not DetailRow row) return;
            foreach (var it in flyout.Items)
                if (it is FrameworkElement fe) fe.Tag = row;
        }

        private async void OnTrackPlayClick(object sender, RoutedEventArgs e)
        {
            if (_selected is not { } p) return;
            if ((sender as FrameworkElement)?.Tag is not DetailRow row) return;
            await PlayTracksAsync(p, row.Index);
        }

        private void OnTrackRemoveClick(object sender, RoutedEventArgs e)
        {
            if (_selected is not { } p) return;
            if ((sender as FrameworkElement)?.Tag is not DetailRow row) return;
            PlaylistStore.Remove(p, row.Track);
            Persist();
            RefreshDetail();
        }

        private void OnTrackMoveUpClick(object sender, RoutedEventArgs e) => MoveTrack(sender, -1);
        private void OnTrackMoveDownClick(object sender, RoutedEventArgs e) => MoveTrack(sender, +1);

        private void MoveTrack(object sender, int delta)
        {
            if (_selected is not { } p) return;
            if ((sender as FrameworkElement)?.Tag is not DetailRow row) return;
            var from = p.Tracks.IndexOf(row.Track);
            var to = from + delta;
            if (from < 0 || to < 0 || to >= p.Tracks.Count) return;

            p.Tracks.RemoveAt(from);
            p.Tracks.Insert(to, row.Track);
            Persist();
            RefreshDetail();
        }

        // ---- 加歌状态 ---------------------------------------------

        private void OnAddSongsClick(object sender, RoutedEventArgs e) => ShowAdd();

        private void OnAddSearchChanged(object sender, TextChangedEventArgs e) => FilterAddRows();

        private void OnSelectAllClick(object sender, RoutedEventArgs e)
        {
            foreach (var r in _visibleAddRows) r.IsChecked = true;
        }

        private void OnClearCheckedClick(object sender, RoutedEventArgs e)
        {
            foreach (var r in _visibleAddRows) r.IsChecked = false;
        }

        private void OnCancelAddClick(object sender, RoutedEventArgs e)
        {
            _addLoadId++;
            _addRows.Clear();
            _visibleAddRows.Clear();
            if (_selected is { } p) ShowDetail(p); else ShowList();
        }

        private void OnDoneAddClick(object sender, RoutedEventArgs e)
        {
            if (_selected is not { } p) return;
            if (AddLoading.IsActive) return;     // 库还没扫完，先别落盘
            var changed = false;

            foreach (var r in _addRows)
            {
                if (r.IsChecked == true && !r.WasIn)
                {
                    if (PlaylistStore.Add(p, r.Item)) changed = true;
                }
                else if (r.IsChecked != true && r.WasIn)
                {
                    if (PlaylistStore.RemoveByPath(p, r.Item.Uri) > 0) changed = true;
                }
            }

            if (changed) Persist();
            _addRows.Clear();
            _visibleAddRows.Clear();
            ShowDetail(p);       // 详情里曲目数/勾选结果全部重建
        }

        // ---- 播放 -------------------------------------------------

        private async Task PlayTracksAsync(Playlist p, int idx)
        {
            if (p.Tracks.Count == 0) return;

            // 音乐库只需查一次，用闸门避免并发重复扫描。
            List<MediaItem>? libCache = null;
            var libGate = new System.Threading.SemaphoreSlim(1, 1);

            async Task<StorageFile?> ResolveAsync(PlaylistTrack t)
            {
                // 1. 优先用加入列表时登记的沙箱令牌
                if (!string.IsNullOrEmpty(t.FileToken))
                {
                    try { return await StorageApplicationPermissions.FutureAccessList.GetFileAsync(t.FileToken); }
                    catch { t.FileToken = null; }
                }
                // 2. 直接按路径（音乐库目录通常被沙箱拒绝）
                try { return await StorageFile.GetFileFromPathAsync(t.Path); }
                catch { }
                // 3. 在当前音乐库里按路径匹配，命中即合法，并补登记令牌
                try
                {
                    await libGate.WaitAsync();
                    try
                    {
                        if (libCache == null)
                            libCache = new List<MediaItem>(await MusicLibraryService.GetMusicAsync());
                    }
                    finally { libGate.Release(); }

                    var hit = libCache?.FirstOrDefault(x => PlaylistStore.SamePath(x.Uri, t.Path));
                    if (hit?.File != null)
                    {
                        try { t.FileToken = StorageApplicationPermissions.FutureAccessList.Add(hit.File); } catch { }
                        return hit.File;
                    }
                }
                catch { }
                return null;
            }

            // 并发解析，顺序由索引保序（之前是串行 await，几十首要等十几秒）。
            var files = new StorageFile?[p.Tracks.Count];
            await Task.WhenAll(p.Tracks.Select(async (t, i) => files[i] = await ResolveAsync(t)));

            var reqs = new List<PlaybackRequest>();
            var map = new int[p.Tracks.Count];
            for (var i = 0; i < p.Tracks.Count; i++)
            {
                map[i] = -1;
                if (files[i] is { } f)
                {
                    map[i] = reqs.Count;
                    reqs.Add(PlaybackRequest.FromLocalFile(f, p.Tracks[i].DisplayTitle));
                }
            }

            var dead = map.Count(x => x < 0);
            if (dead > 0)
                AppLog.Log($"playlist: play '{p.Name}' dead={dead}/{p.Tracks.Count}");

            if (reqs.Count == 0)
            {
                await OfferCleanupAsync(p);
                return;
            }

            // 起点：优先原索引；该曲失效则向后找，再向前找。
            var start = Math.Min(Math.Max(idx, 0), p.Tracks.Count - 1);
            var target = map[start];
            if (target < 0)
            {
                for (var i = start; i < p.Tracks.Count && target < 0; i++) target = map[i];
                for (var i = start - 1; i >= 0 && target < 0; i--) target = map[i];
            }
            await PlaybackService.Instance.PlayQueueAsync(reqs, Math.Max(target, 0));

            if (dead > 0 && dead < p.Tracks.Count)
                await ShowMessageAsync(Loc.Format("CsPl128", "有 {0} 首曲目已失效，已跳过。", dead));
        }

        private async Task OfferCleanupAsync(Playlist p)
        {
            var dlg = new ContentDialog
            {
                Title = Loc.Get("CsPl129", "曲目全部失效"),
                Content = Loc.Format("CsPl130", "「{0}」里的 {1} 首曲目都无法打开（文件可能被移动或删除），是否清空该列表？", p.DisplayName, p.Tracks.Count),
                PrimaryButtonText = Loc.Get("CsPl131", "清空列表"),
                CloseButtonText = Loc.Get("CsPl132", "保留"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await ShowDialogAsync(dlg) != ContentDialogResult.Primary) return;

            foreach (var t in p.Tracks) PlaylistStore.ReleaseToken(t);
            p.Tracks.Clear();
            p.RaiseTrackCount();
            Persist();
            RefreshDetail();
        }

        // ---- 播放状态高亮 -----------------------------------------

        private void OnPlaybackStateChanged(object? sender, (PlaybackRequest Request, bool IsPlaying) e)
            => RunOnUi(UpdateCurrentFlags);

        private void RunOnUi(Action action)
        {
            if (Dispatcher.HasThreadAccess) action();
            else _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action());
        }

        private void UpdateCurrentFlags()
        {
            if (DetailPanel.Visibility != Visibility.Visible || _selected is null) return;
            foreach (var row in _detailRows)
                row.IsCurrent = IsCurrentTrack(row.Track);
        }

        private static bool IsCurrentTrack(PlaylistTrack t)
        {
            var cur = PlaybackService.Instance.Current;
            var path = cur?.LocalFile?.Path;
            return !string.IsNullOrEmpty(path) && PlaylistStore.SamePath(path, t.Path);
        }

        // ---- 对话辅助 ---------------------------------------------

        private async Task<bool> ConfirmAsync(string title, string message, string primary)
        {
            var dlg = new ContentDialog
            {
                Title = title,
                Content = message,
                PrimaryButtonText = primary,
                CloseButtonText = Loc.Get("CsPl133", "取消"),
                DefaultButton = ContentDialogButton.Close,
            };
            return await ShowDialogAsync(dlg) == ContentDialogResult.Primary;
        }

        private async Task ShowMessageAsync(string message)
        {
            await ShowDialogAsync(new ContentDialog
            {
                Content = message,
                CloseButtonText = Loc.Get("CsPl134", "知道了"),
                DefaultButton = ContentDialogButton.Close,
            });
        }

        private static async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dlg)
        {
            try { return await dlg.ShowAsync(); }
            catch { return ContentDialogResult.None; }
        }
    }

    /// <summary>详情列表的一行：把"序号 / 正在播放"这类视图状态从 PlaylistTrack 里剥离出来。</summary>
    public sealed class DetailRow : INotifyPropertyChanged
    {
        public DetailRow(int index, PlaylistTrack track)
        {
            Index = index;
            Track = track;
        }

        public int Index { get; }
        public PlaylistTrack Track { get; }

        private bool _isCurrent;
        public bool IsCurrent
        {
            get => _isCurrent;
            set
            {
                if (_isCurrent == value) return;
                _isCurrent = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrent)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentVisibility)));
            }
        }

        public Visibility CurrentVisibility => _isCurrent ? Visibility.Visible : Visibility.Collapsed;

        public string NumberText => (Index + 1).ToString();

        public string DisplayTitle => Track.DisplayTitle;

        public string Subtitle
        {
            get
            {
                var parts = new[] { Track.DisplayArtist, Track.FolderName }
                    .Where(x => !string.IsNullOrWhiteSpace(x));
                return string.Join(" · ", parts);
            }
        }

        public string DurationText => Track.DurationText;

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>加歌列表的一行：IsChecked 双向绑定到 CheckBox，勾选状态不再靠事件回填。</summary>
    public sealed class AddRow : INotifyPropertyChanged
    {
        public AddRow(MediaItem item, bool wasIn)
        {
            Item = item;
            WasIn = wasIn;
            _isChecked = wasIn;
            SearchKey = string.Join(" ", new[] { item.Title, item.Artist, item.Album, item.File?.Name ?? "" });
        }

        public MediaItem Item { get; }

        /// <summary>进入本面板时是否已在列表里（决定"完成"时是加还是删）。</summary>
        public bool WasIn { get; }

        public string SearchKey { get; }

        private bool? _isChecked;
        public bool? IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }

        public string TitleText => Item.DisplayTitle;
        public string SubLine => Item.Subtitle;
        public string DurationText => Item.DurationText;

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
