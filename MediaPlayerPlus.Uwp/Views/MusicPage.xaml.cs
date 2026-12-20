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
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;

namespace MediaPlayerPlus.Uwp.Views
{
    /// <summary>
    /// 音乐主页——复用 WinUI3 MusicPage 逻辑（7 视图模式 / 分组 / 搜索 / 右键菜单 / 点击播放 / 封面预取），
    /// 仅替换 UWP API（PlaybackService/PlaylistStore/SettingsStore 调用名、x:Uid 文本、封面 BitmapImage）。
    /// </summary>
    public sealed partial class MusicPage : Page
    {
        private List<MediaItem> _items = new();
        private string _searchText = "";
        private readonly Dictionary<int, DataTemplate> _listByMode;
        private readonly Dictionary<int, DataTemplate> _gridByMode;
        private readonly DataTemplate _headerTemplate;
        private readonly RowSelector _selector = new();

        private IEnumerable<MediaItem> FilteredItems =>
            string.IsNullOrWhiteSpace(_searchText)
                ? _items
                : _items.Where(m => Contains(m.DisplayTitle) || Contains(m.Artist) || Contains(m.Album) || Contains(m.Subtitle));

        private bool Contains(string? value)
            => value != null && value.IndexOf(_searchText, StringComparison.OrdinalIgnoreCase) >= 0;

        public MusicPage()
        {
            this.InitializeComponent();
            _listByMode = new Dictionary<int, DataTemplate>
            {
                [0] = (DataTemplate)Resources["MusicListTemplate"],
                [1] = (DataTemplate)Resources["MusicDetailsTemplate"],
                [6] = (DataTemplate)Resources["MusicContentTemplate"],
            };
            _gridByMode = new Dictionary<int, DataTemplate>
            {
                [2] = (DataTemplate)Resources["MusicSmallTemplate"],
                [3] = (DataTemplate)Resources["MusicMediumTemplate"],
                [4] = (DataTemplate)Resources["MusicLargeTemplate"],
                [5] = (DataTemplate)Resources["MusicTileTemplate"],
            };
            _headerTemplate = (DataTemplate)Resources["GroupHeaderTemplate"];
            Loaded += OnLoaded;
            Loaded += OnPageLoadedForAppearance;
            Unloaded += OnPageUnloadedForAppearance;
            ToolTipService.SetToolTip(ReverseButton, Loc.Get("MuReverseTip", "倒序排列（再点一次复原）"));
            // 窗口尺寸变化后裁剪矩形要按新尺寸重算，否则词头带会露出旧宽度的行。
            MusicList.SizeChanged += (_, _) => { if (_stickyVisible) ApplyStickyClip(true); };
        }

        private void OnPageLoadedForAppearance(object sender, RoutedEventArgs e)
            => AppearanceService.Changed += OnAppearanceChangedForSticky;

        private void OnPageUnloadedForAppearance(object sender, RoutedEventArgs e)
            => AppearanceService.Changed -= OnAppearanceChangedForSticky;

        /// <summary>外观设置（含亚克力不透明度）改动后，吸顶词头的底色要跟着重算。</summary>
        private void OnAppearanceChangedForSticky()
        {
            if (_stickyGrouped)
                StickyHeader.Background = AppearanceService.CreateFloatingSurface();
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            ModeBox.SelectedIndex = Math.Clamp(SettingsStore.MusicViewMode, 0, 6);
            GroupBox.SelectedIndex = Math.Clamp(SettingsStore.MusicGroupMode, 0, GroupBox.Items.Count - 1);
            ReverseButton.IsChecked = SettingsStore.MusicSortDescending;
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => SyncReverseArrow(animate: false));

            // 延迟加载：先把窗口/列表画出来，再让扫描占用 IO。
            // 元数据已落 library-meta.tsv，二次启动扫描只比大小/修改时间，通常几百毫秒内完成，
            // 所以这里只让出一帧，不再固定等 180ms。
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            if (!IsLoaded) return;

            // 先用上次的清单把列表铺满，再走真扫描；两者顺序一致时只原地校正
            await LoadSnapshotAsync();
            if (!IsLoaded) return;
            await LoadAsync();
        }

        private async void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            // 手动刷新必须真的重扫，不能吃缓存
            MusicLibraryService.Invalidate();
            _coverCursor = 0;
            await LoadAsync(refresh: true);
        }

        private void OnModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ModeBox.SelectedIndex >= 0)
                SettingsStore.MusicViewMode = ModeBox.SelectedIndex;
            ApplyView();
        }

        private void OnGroupChanged(object sender, SelectionChangedEventArgs e)
        {
            if (GroupBox.SelectedIndex >= 0)
                SettingsStore.MusicGroupMode = GroupBox.SelectedIndex;
            ApplyView();
        }

        private void OnReverseClick(object sender, RoutedEventArgs e)
        {
            SettingsStore.MusicSortDescending = ReverseButton.IsChecked == true;
            SyncReverseArrow(animate: true);
            ApplyView();
        }

        private Storyboard? _reverseStoryboard;

        /// <summary>按当前 IsChecked 控制箭头上下滑动（不依赖模板 VisualState，确保外观一定切换）。</summary>
        private void SyncReverseArrow(bool animate)
        {
            var stack = FindNamedElement(ReverseButton, "ArrowStack");
            if (stack?.RenderTransform is not CompositeTransform transform) return;

            var target = ReverseButton.IsChecked == true ? -36.0 : 0.0;
            if (!animate)
            {
                transform.TranslateY = target;
                return;
            }

            _reverseStoryboard?.Stop();
            var sb = new Storyboard();
            var anim = new DoubleAnimation
            {
                From = transform.TranslateY,
                To = target,
                Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(anim, transform);
            Storyboard.SetTargetProperty(anim, "TranslateY");
            sb.Children.Add(anim);
            _reverseStoryboard = sb;
            try { sb.Begin(); }
            catch (Exception ex) { AppLog.Log("Reverse arrow animation failed: " + ex.Message); }
        }

        private static FrameworkElement? FindNamedElement(DependencyObject root, string name)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is FrameworkElement fe && fe.Name == name) return fe;

                var found = FindNamedElement(child, name);
                if (found is not null) return found;
            }
            return null;
        }

        private void OnSearchChanged(object sender, TextChangedEventArgs e)
        {
            _searchText = SearchBox.Text.Trim();
            ApplyView();
        }

        private void OnClearSearch(object sender, RoutedEventArgs e) => SearchBox.Text = "";

        private async Task LoadAsync(bool refresh = false)
        {
            // 会话内已有扫描结果：直接秒开，不再转圈
            var cached = MusicLibraryService.TryGetCached();
            if (!refresh && cached is not null && cached.Count > 0)
            {
                _items = new List<MediaItem>(cached);
                SubtitleText.Text = Loc.Format("CsMu163", "{0} 首曲目", _items.Count);
                ApplyView();
                StartCoverPass();
                AppLog.Log($"startup: music list reused cache at {App.StartupClock.ElapsedMilliseconds} ms");
                return;
            }

            // 已经有快照铺出来的列表就不要再转圈、也不要把列表藏起来
            var hasSnapshot = _items.Count > 0;
            if (!hasSnapshot)
            {
                LoadingRing.IsActive = true;
                LoadingRing.Visibility = Visibility.Visible;
                MusicList.Visibility = Visibility.Collapsed;
                MusicGrid.Visibility = Visibility.Collapsed;
                EmptyPanel.Visibility = Visibility.Collapsed;
                SubtitleText.Text = Loc.Get("CsMu175", "正在扫描…");
            }

            List<MediaItem> scanned;
            try { scanned = new List<MediaItem>(await MusicLibraryService.GetMusicAsync(force: refresh)); }
            catch { scanned = new List<MediaItem>(); }

            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;

            if (scanned.Count == 0)
            {
                if (hasSnapshot && !refresh) return; // 扫描失败/为空时保留快照，别把已显示的列表清掉
                // 手动刷新扫到空库：清掉旧列表并显示空状态
                _items = new List<MediaItem>();
                MusicList.ItemsSource = null;
                MusicGrid.ItemsSource = null;
                MusicList.Visibility = Visibility.Collapsed;
                MusicGrid.Visibility = Visibility.Collapsed;
                SubtitleText.Text = Loc.Get("CsMu187", "暂无音乐");
                EmptyText.Text = Loc.Get("CsMu188", "系统音乐库暂无音频");
                EmptyPanel.Visibility = Visibility.Visible;
                return;
            }

            // 快照与扫描结果顺序一致：原地补字段，不重建列表（不闪、不丢滚动位置）
            if (hasSnapshot && SameOrder(_items, scanned))
            {
                for (var i = 0; i < scanned.Count; i++)
                {
                    var dst = _items[i];
                    var src = scanned[i];
                    dst.File ??= src.File;
                    dst.Duration = src.Duration;
                    dst.FileSize = src.FileSize;
                    dst.DateModified = src.DateModified;
                }
                AppLog.Log($"startup: music list confirmed {_items.Count} at {App.StartupClock.ElapsedMilliseconds} ms");
                StartCoverPass();
                return;
            }

            _items = scanned;
            SubtitleText.Text = Loc.Format("CsMu163", "{0} 首曲目", _items.Count);
            ApplyView();
            _coverCursor = 0;
            StartCoverPass();
            AppLog.Log($"startup: music list bound {_items.Count} at {App.StartupClock.ElapsedMilliseconds} ms");
        }

        private static bool SameOrder(List<MediaItem> a, List<MediaItem> b)
        {
            if (a.Count != b.Count) return false;
            for (var i = 0; i < a.Count; i++)
                if (!string.Equals(a[i].Uri, b[i].Uri, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        /// <summary>
        /// 冷启动秒开：上次扫描的清单直接铺列表，StorageFile 随后在后台补齐。
        /// 目录枚举 + 每首 stat 在冷盘上要 2~3 秒，这段时间不能让用户对着空白等。
        /// </summary>
        private async Task LoadSnapshotAsync()
        {
            if (_items.Count > 0) return;

            IReadOnlyList<MusicLibraryService.SnapshotEntry> entries;
            try { entries = await Task.Run(() => MusicLibraryService.LoadSnapshot()); }
            catch { return; }

            if (!IsLoaded || entries.Count == 0 || _items.Count > 0) return;

            var list = new List<MediaItem>(entries.Count);
            foreach (var e in entries)
            {
                list.Add(new MediaItem
                {
                    Title = e.Title,
                    Artist = e.Artist,
                    Album = e.Album,
                    Duration = TimeSpan.FromTicks(e.DurationTicks),
                    Uri = e.Path,
                });
            }

            _items = list;
            SubtitleText.Text = Loc.Format("CsMu163", "{0} 首曲目", _items.Count);
            ApplyView();
            AppLog.Log($"startup: music snapshot {_items.Count} at {App.StartupClock.ElapsedMilliseconds} ms");
            _ = HydrateFilesAsync(list);
        }

        /// <summary>给快照项补 StorageFile（8 路并发），补完再开始封面预取。</summary>
        private async Task HydrateFilesAsync(List<MediaItem> items)
        {
            try
            {
                var gate = new System.Threading.SemaphoreSlim(8);
                var tasks = items.Select(async m =>
                {
                    if (m.File is not null || m.IsCloud || string.IsNullOrEmpty(m.Uri)) return;
                    await gate.WaitAsync();
                    try
                    {
                        if (m.File is null)
                            m.File = await Windows.Storage.StorageFile.GetFileFromPathAsync(m.Uri);
                    }
                    catch { }
                    finally { gate.Release(); }
                });
                await Task.WhenAll(tasks);
            }
            finally
            {
                if (IsLoaded) StartCoverPass();
            }
        }

        /// <summary>快照项的 StorageFile 可能还没补齐，播放前按路径补一次。</summary>
        private static async Task EnsureFileAsync(MediaItem item)
        {
            if (item.File is not null || item.IsCloud || string.IsNullOrEmpty(item.Uri)) return;
            try { item.File = await Windows.Storage.StorageFile.GetFileFromPathAsync(item.Uri); }
            catch { }
        }

        /// <summary>
        /// 启动封面后台任务（只允许一份在跑）。封面是纯装饰，绝不能挡启动：
        /// 首帧之后才起，逐首补，每首之间让出 25ms，用户滚动时不至于把 UI 线程饿死。
        /// </summary>
        private void StartCoverPass()
        {
            if (_coverPassRunning) return;
            _ = PreloadCoversAsync();
        }

        /// <summary>
        /// 后台逐首预取封面。解析逻辑集中在 CoverService：
        /// 内嵌封面（头/尾/整文件 + 图片签名扫描）→ 系统缩略图，尺寸不稳定/容器不认识时也不会漏。
        /// 用游标记录进度，页面反复进出不会从头再跑一遍。
        /// </summary>
        private int _coverCursor;
        private bool _coverPassRunning;

        private async Task PreloadCoversAsync()
        {
            if (_coverPassRunning) return;
            _coverPassRunning = true;
            try
            {
                // 首帧后再等一小会儿，把 IO 让给开窗那一段
                await Task.Delay(120);
                while (IsLoaded && _coverCursor < _items.Count)
                {
                    var m = _items[_coverCursor];
                    _coverCursor++;
                    if (m.AlbumArt != null || m.File is null) continue;

                    var bmp = await LoadCoverAsync(m.File);
                    if (bmp is not null) m.AlbumArt = bmp;
                    await Task.Delay(25);
                }
            }
            finally
            {
                _coverPassRunning = false;
            }
        }

        private static Task<BitmapImage?> LoadCoverAsync(Windows.Storage.StorageFile file)
            => CoverService.LoadBitmapAsync(file, 180, preferEmbedded: false);


        /// <summary>应用当前视图模式 + 分组到可见列表控件；按专辑/艺术家分组时一律纵向排列。</summary>
        private void ApplyView()
        {
            if (_items.Count == 0) return;

            int mode = Math.Clamp(ModeBox.SelectedIndex, 0, 6);
            int groupMode = Math.Clamp(GroupBox.SelectedIndex, 0, 5);
            // 按专辑 / 艺术家 / 字母分组在列表类视图下纵向排列
            bool grouped = groupMode >= 1 && groupMode <= 3;
            bool iconMode = _gridByMode.ContainsKey(mode);

            MusicList.Visibility = iconMode ? Visibility.Collapsed : Visibility.Visible;
            MusicGrid.Visibility = iconMode ? Visibility.Visible : Visibility.Collapsed;

            if (iconMode)
            {
                // 图标模式：分组时用原生分组（组内从左到右排列）
                if (grouped) BindIconGrouped(mode, groupMode);
                else BindFlatGrid(mode);
            }
            else
            {
                _currentGroups = null;
                if (grouped)
                {
                    _selector.Header = _headerTemplate;
                    _selector.Item = _listByMode[mode];
                    Bind(MusicList, BuildGrouped(groupMode), null, _selector);
                }
                else
                {
                    Bind(MusicList, OrderedItems(), _listByMode[mode], null);
                }
            }

            // 吸顶标题仅用于纵向列表；图标分组由原生组头负责
            _stickyGrouped = grouped && !iconMode;
            _stickyVisible = false;
            StickyHeader.Visibility = Visibility.Collapsed;
            // 词头区域必须"对视频透明、对下方歌曲行不透明"：不能在词头上刷底色（会糊住视频），
            // 也不能给列表加上边距（会让整个列表下沉）。这里用裁剪：词头出现时把列表顶部
            // 一个词头高度裁掉，行不会渲染到词头带里，布局也不发生位移。
            ApplyStickyClip(false);
            if (_stickyGrouped)
            {
                StickyHeader.Background = AppearanceService.CreateFloatingSurface();
                MusicList.UpdateLayout();
                HookScrollViewer();
                UpdateStickyHeader();
            }
        }

        private List<MediaGroup>? _currentGroups;

        private void BindFlatGrid(int mode)
        {
            _currentGroups = null;
            MusicGrid.ItemTemplate = _gridByMode[mode];
            MusicGrid.ItemTemplateSelector = null;
            MusicGrid.ItemsSource = OrderedItems();
        }

        /// <summary>图标模式的分组：原生分组让每组内条目从左到右排布，组头独占一行。</summary>
        private void BindIconGrouped(int mode, int groupMode)
        {
            _currentGroups = BuildMediaGroups(groupMode);
            MusicGrid.ItemTemplate = _gridByMode[mode];
            MusicGrid.ItemTemplateSelector = null;

            var view = new Windows.UI.Xaml.Data.CollectionViewSource
            {
                IsSourceGrouped = true,
                ItemsPath = new PropertyPath("Items"),
                Source = _currentGroups,
            };
            MusicGrid.ItemsSource = view.View;
        }

        private List<MediaGroup> BuildMediaGroups(int groupMode)
        {
            var result = new List<MediaGroup>();

            if (groupMode == 3)
            {
                var letterGroups = FilteredItems.GroupBy(m => TitleGrouping.GetLabel(m.DisplayTitle))
                    .OrderBy(g => TitleGrouping.GetOrder(g.Key))
                    .ThenBy(g => g.Key, StringComparer.Ordinal)
                    .ToList();
                if (SettingsStore.MusicSortDescending) letterGroups.Reverse();

                foreach (var g in letterGroups)
                {
                    var group = new MediaGroup(g.Key);
                    var items = g.OrderBy(m => m.DisplayTitle, StringComparer.CurrentCulture).ToList();
                    if (SettingsStore.MusicSortDescending) items.Reverse();
                    group.Items.AddRange(items);
                    result.Add(group);
                }
                return result;
            }

            Func<MediaItem, string> key = groupMode == 1
                ? m => string.IsNullOrWhiteSpace(m.Album) ? Loc.Get("CsMu345", "未知专辑") : m.Album
                : m => string.IsNullOrWhiteSpace(m.Artist) ? Loc.Get("CsMu346", "未知艺术家") : m.Artist;

            var groups = FilteredItems.GroupBy(key)
                .OrderBy(g => g.Key, StringComparer.CurrentCulture)
                .ToList();
            if (SettingsStore.MusicSortDescending) groups.Reverse();

            foreach (var g in groups)
            {
                var group = new MediaGroup(g.Key);
                var items = g.ToList();
                if (SettingsStore.MusicSortDescending) items.Reverse();
                group.Items.AddRange(items);
                result.Add(group);
            }
            return result;
        }

        /// <summary>不分组时的排序：修改时间 / 文件大小，倒序按钮翻转整个顺序。</summary>
        private List<MediaItem> OrderedItems()
        {
            var items = FilteredItems.ToList();
            switch (GroupBox.SelectedIndex)
            {
                case 4:
                    items = items.OrderBy(m => m.DateModified).ToList();
                    break;
                case 5:
                    items = items.OrderBy(m => m.FileSize).ToList();
                    break;
            }
            if (SettingsStore.MusicSortDescending) items.Reverse();
            return items;
        }

        private List<object> BuildGrouped(int groupMode)
        {
            if (groupMode == 3) return BuildLetterGroups();

            Func<MediaItem, string> key = groupMode == 1
                ? m => string.IsNullOrWhiteSpace(m.Album) ? Loc.Get("CsMu386", "未知专辑") : m.Album
                : m => string.IsNullOrWhiteSpace(m.Artist) ? Loc.Get("CsMu387", "未知艺术家") : m.Artist;

            var groups = FilteredItems.GroupBy(key)
                .OrderBy(g => g.Key, StringComparer.CurrentCulture)
                .ToList();
            if (SettingsStore.MusicSortDescending) groups.Reverse();

            var list = new List<object>();
            foreach (var g in groups)
            {
                list.Add(new GroupHeader(g.Key));
                var items = g.ToList();
                if (SettingsStore.MusicSortDescending) items.Reverse();
                list.AddRange(items);
            }
            return list;
        }

        /// <summary>按首字母分组：拼音序号头（拼音A、拼音B……，非 A-Z 归入 #）统领各队，组内按标题排序。</summary>
        private List<object> BuildLetterGroups()
        {
            var groups = FilteredItems.GroupBy(m => TitleGrouping.GetLabel(m.DisplayTitle))
                .OrderBy(g => TitleGrouping.GetOrder(g.Key))
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .ToList();
            if (SettingsStore.MusicSortDescending) groups.Reverse();

            var list = new List<object>();
            foreach (var g in groups)
            {
                list.Add(new GroupHeader(g.Key));
                var items = g.OrderBy(m => m.DisplayTitle, StringComparer.CurrentCulture).ToList();
                if (SettingsStore.MusicSortDescending) items.Reverse();
                list.AddRange(items);
            }
            return list;
        }

        /// <summary>点击组标题：字母分组时唤出全页序号选择界面。</summary>
        private void OnGroupHeaderTapped(object sender, Windows.UI.Xaml.Input.TappedRoutedEventArgs e)
            => e.Handled = ShowLetterPicker();

        private void OnStickyHeaderTapped(object sender, Windows.UI.Xaml.Input.TappedRoutedEventArgs e)
            => e.Handled = ShowLetterPicker();

        /// <summary>唤出全页（不遮盖侧边栏）序号选择界面，平铺全部已有序号；返回是否真的打开了。</summary>
        private bool ShowLetterPicker()
        {
            if (GroupBox.SelectedIndex != 3) return false;

            var display = new List<GroupHeader>();
            _letterPickerTargets = new List<Action>();

            if (MusicGrid.Visibility == Visibility.Visible && _currentGroups is not null)
            {
                // 图标模式的原生分组：按组定位到该组第一个条目
                foreach (var group in _currentGroups)
                {
                    var captured = group;
                    display.Add(new GroupHeader(captured.Title));
                    _letterPickerTargets.Add(() =>
                    {
                        if (captured.Items.Count > 0)
                            MusicGrid.ScrollIntoView(captured.Items[0], ScrollIntoViewAlignment.Leading);
                    });
                }
            }
            else
            {
                var headers = (MusicList.ItemsSource as List<object>)?.OfType<GroupHeader>().ToList();
                if (headers is null || headers.Count == 0) return false;
                foreach (var h in headers)
                {
                    var captured = h;
                    display.Add(captured);
                    _letterPickerTargets.Add(() => ScrollToHeader(captured));
                }
            }

            if (display.Count == 0) return false;

            LetterPickerGrid.ItemsSource = display;
            LetterPickerBackdrop.Background = AppearanceService.CreateScrim();
            LetterPickerGrid.Visibility = Visibility.Visible;
            LetterPickerHost.Visibility = Visibility.Visible;
            AnimateLetterPicker(open: true);
            return true;
        }

        private void CloseLetterPicker()
        {
            if (LetterPickerHost.Visibility != Visibility.Visible) return;
            AnimateLetterPicker(open: false);
        }

        private Storyboard? _letterPickerStoryboard;

        /// <summary>淡入 + 轻微上移；关闭时淡出下沉，避免整块突然出现/消失。</summary>
        private void AnimateLetterPicker(bool open)
        {
            _letterPickerStoryboard?.Stop();

            var sb = new Storyboard();
            var duration = TimeSpan.FromMilliseconds(open ? 200 : 140);
            var ease = new CubicEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn };

            var fade = new DoubleAnimation
            {
                From = open ? 0 : LetterPickerHost.Opacity,
                To = open ? 1 : 0,
                Duration = duration,
                EasingFunction = ease,
            };
            Storyboard.SetTarget(fade, LetterPickerHost);
            Storyboard.SetTargetProperty(fade, "Opacity");
            sb.Children.Add(fade);

            var slide = new DoubleAnimation
            {
                From = open ? 12 : 0,
                To = open ? 0 : 8,
                Duration = duration,
                EasingFunction = ease,
            };
            Storyboard.SetTarget(slide, LetterPickerTransform);
            Storyboard.SetTargetProperty(slide, "TranslateY");
            sb.Children.Add(slide);

            sb.Completed += (_, __) =>
            {
                if (open || sb != _letterPickerStoryboard) return;
                LetterPickerHost.Visibility = Visibility.Collapsed;
                LetterPickerHost.Opacity = 1;
                LetterPickerTransform.TranslateY = 12;
            };

            _letterPickerStoryboard = sb;
            try { sb.Begin(); }
            catch (Exception ex) { AppLog.Log("Letter picker animation failed: " + ex.Message); }
        }

        private void OnLetterPickerBackdropTapped(object sender, Windows.UI.Xaml.Input.TappedRoutedEventArgs e)
        {
            e.Handled = true;
            CloseLetterPicker();
        }

        private void OnLetterPickerItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not GroupHeader header) return;
            CloseLetterPicker();

            var source = LetterPickerGrid.ItemsSource as List<GroupHeader>;
            var index = source?.IndexOf(header) ?? -1;
            if (index >= 0 && index < _letterPickerTargets.Count)
                _letterPickerTargets[index]();
        }

        private List<Action> _letterPickerTargets = new();

        private void ScrollToHeader(GroupHeader header)
        {
            if (MusicList.ItemsSource is not List<object> source) return;
            var index = source.IndexOf(header);
            if (index >= 0)
                MusicList.ScrollIntoView(source[index], ScrollIntoViewAlignment.Leading);
        }

        // ---------------- 分组标题吸顶 ----------------

        private ScrollViewer? _listScrollViewer;
        private bool _stickyGrouped;
        private bool _hookPending;

        private void HookScrollViewer()
        {
            if (_listScrollViewer is not null) return;

            // 列表模板可能尚未应用（例如 Visibility 仍为 Collapsed），此时挂到 LayoutUpdated 重试
            var sv = FindDescendant<ScrollViewer>(MusicList);
            if (sv is not null)
            {
                _listScrollViewer = sv;
                sv.ViewChanged += (_, _) => UpdateStickyHeader();
                sv.ViewChanging += (_, _) => UpdateStickyHeader();
                AppLog.Log("sticky: scroll viewer hooked");
                return;
            }

            if (_hookPending) return;
            _hookPending = true;
            AppLog.Log("sticky: scroll viewer not found, waiting layout");
            MusicList.LayoutUpdated += OnMusicListLayoutUpdated;
        }

        private void OnMusicListLayoutUpdated(object? sender, object e)
        {
            if (_listScrollViewer is not null)
            {
                MusicList.LayoutUpdated -= OnMusicListLayoutUpdated;
                _hookPending = false;
                return;
            }

            var sv = FindDescendant<ScrollViewer>(MusicList);
            if (sv is null) return;

            _listScrollViewer = sv;
            sv.ViewChanged += (_, _) => UpdateStickyHeader();
            sv.ViewChanging += (_, _) => UpdateStickyHeader();
            MusicList.LayoutUpdated -= OnMusicListLayoutUpdated;
            _hookPending = false;
            AppLog.Log("sticky: scroll viewer hooked (deferred)");
        }

        private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T typed) return typed;
                var found = FindDescendant<T>(child);
                if (found is not null) return found;
            }
            return null;
        }

        private bool _stickyVisible;

        /// <summary>吸顶词头高度；列表按这个高度裁剪顶部，保证行不会渲染到词头带里。</summary>
        private const double StickyBandHeight = 36;

        private void SetStickyVisible(bool visible, string? title = null)
        {
            if (visible) StickyHeaderText.Text = title;
            if (_stickyVisible != visible)
            {
                _stickyVisible = visible;
                AppLog.Log($"sticky: visible={visible} title={title}");
            }
            StickyHeader.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            ApplyStickyClip(visible);
        }

        /// <summary>按词头可见性设置列表顶部裁剪。裁剪不改布局，所以打开页面时列表不会下沉。</summary>
        private void ApplyStickyClip(bool on)
        {
            if (!on || !_stickyGrouped)
            {
                MusicList.Clip = null;
                return;
            }
            var w = MusicList.ActualWidth;
            var h = MusicList.ActualHeight;
            if (w <= 0 || h <= StickyBandHeight) return;
            MusicList.Clip = new RectangleGeometry
            {
                Rect = new Rect(0, StickyBandHeight, w, h - StickyBandHeight),
            };
        }

        private void UpdateStickyHeader()
        {
            if (!_stickyGrouped || MusicList.ItemsSource is not List<object> source)
            {
                SetStickyVisible(false);
                return;
            }

            var panel = MusicList.ItemsPanelRoot as ItemsStackPanel
                        ?? FindDescendant<ItemsStackPanel>(MusicList);
            if (panel is null || panel.FirstVisibleIndex < 0)
            {
                SetStickyVisible(false);
                return;
            }

            var first = Math.Min(panel.FirstVisibleIndex, source.Count - 1);
            int headerIndex = -1;
            for (var i = first; i >= 0; i--)
            {
                if (source[i] is GroupHeader) { headerIndex = i; break; }
            }
            if (headerIndex < 0)
            {
                SetStickyVisible(false);
                return;
            }

            var header = (GroupHeader)source[headerIndex];
            double top;
            var container = MusicList.ContainerFromIndex(headerIndex) as FrameworkElement;
            if (container is not null)
                top = container.TransformToVisual(MusicList).TransformPoint(new Point(0, 0)).Y;
            else if (first > headerIndex)
                top = -1; // 容器已虚拟化出可视区，说明标题确实滚过了顶部
            else
            {
                SetStickyVisible(false);
                return;
            }

            // 真实标题仍在可视区时不叠加吸顶层
            if (top >= 0) SetStickyVisible(false);
            else SetStickyVisible(true, header.Title);
        }

        /// <summary>
        /// 首字母/拼音分组：Windows 排序规则（zh-Hans-CN 返回 "A" 或 "拼音A" 之类的标签），
        /// 中文字符自动按拼音首字母归类。
        /// </summary>
        private static class TitleGrouping
        {
            private static Windows.Globalization.Collation.CharacterGroupings? _groupings;
            private static Dictionary<string, int>? _order;

            private static Windows.Globalization.Collation.CharacterGroupings? Groupings
            {
                get
                {
                    if (_groupings is null)
                    {
                        try { _groupings = new Windows.Globalization.Collation.CharacterGroupings("zh-Hans-CN"); }
                        catch { try { _groupings = new Windows.Globalization.Collation.CharacterGroupings(); } catch { } }
                    }
                    return _groupings;
                }
            }

            public static string GetLabel(string text)
            {
                try
                {
                    var g = Groupings;
                    if (g is null) return "#";
                    var label = g.Lookup(text.TrimStart());
                    return string.IsNullOrWhiteSpace(label) ? "#" : label;
                }
                catch { return "#"; }
            }

            /// <summary>按系统排序规则中的组序排序（# 等非字母组通常排在最前）。</summary>
            public static int GetOrder(string label)
            {
                try
                {
                    var g = Groupings;
                    if (g is null) return 0;
                    if (_order is null)
                    {
                        _order = new Dictionary<string, int>(StringComparer.Ordinal);
                        for (var i = 0; i < g.Count; i++)
                        {
                            var lbl = g[i].Label;
                            if (!string.IsNullOrEmpty(lbl) && !_order.ContainsKey(lbl))
                                _order[lbl] = i;
                        }
                    }
                    return _order.TryGetValue(label, out var index) ? index : int.MaxValue;
                }
                catch { return 0; }
            }
        }

        private static void Bind(ItemsControl control, object source, DataTemplate? template, RowSelector? selector)
        {
            control.ItemsSource = source;
            if (control is ListView lv)
            {
                lv.ItemTemplate = template;
                lv.ItemTemplateSelector = selector;
            }
            else if (control is GridView gv)
            {
                gv.ItemTemplate = template;
                gv.ItemTemplateSelector = selector;
            }
        }

        /// <summary>点击播放：从当前可见（可能分组）列表构建队列，从点击项开始播放（复用 WinUI3）。</summary>
        private async void OnMusicItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not MediaItem item) return;

            // 快照期 StorageFile 可能还没补上，先按路径取回再建队列
            await EnsureFileAsync(item);

            List<MediaItem> queue;
            if (_currentGroups is not null)
            {
                queue = _currentGroups.SelectMany(g => g.Items).ToList();
            }
            else
            {
                var current = ((ListViewBase)(MusicList.Visibility == Visibility.Visible ? MusicList : MusicGrid)).ItemsSource;
                queue = current switch
                {
                    List<MediaItem> flat => flat,
                    List<object> grouped => grouped.OfType<MediaItem>().ToList(),
                    _ => _items,
                };
            }

            var reqs = new List<PlaybackRequest>();
            int reqIdx = 0, found = -1;
            foreach (var m in queue)
            {
                if (m.File == null) continue;
                reqs.Add(PlaybackRequest.FromLocalFile(m.File, m.Title));
                if (found < 0 && ReferenceEquals(m, item)) found = reqIdx;
                reqIdx++;
            }
            if (found >= 0 && reqs.Count > 0)
                _ = PlaybackService.Instance.PlayQueueAsync(reqs, found);
        }

        // ---------------- 右键菜单（复用 WinUI3；UWP 无 CoverInjector/云歌词，省略相关项） ----------------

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
                    Tag = pl.Id,
                    // 必须按列表 Id 判断：同名列表（删除后重建同名）靠名字会串到别的列表上。
                    IsChecked = pl.Tracks.Any(t => t.Path == item.Uri),
                };
                var id = pl.Id;
                pick.Click += (_, _) => TogglePlaylist(id, item);
                subMenu.Items.Add(pick);
            }
        }

        // ---------------- 右键菜单：重命名 / 添加封面 ----------------

        private async void OnMenuRenameClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not MediaItem item || item.File is null)
                return;

            var oldName = item.File.Name;
            var stem = System.IO.Path.GetFileNameWithoutExtension(oldName);
            var ext = System.IO.Path.GetExtension(oldName);

            var box = new TextBox
            {
                Text = stem,
                PlaceholderText = Loc.Get("CsMu824", "新文件名（不含扩展名）"),
                SelectionStart = stem.Length,
            };
            var dialog = new ContentDialog
            {
                Title = Loc.Get("CsMu829", "重命名"),
                Content = box,
                PrimaryButtonText = Loc.Get("CsMu831", "重命名"),
                CloseButtonText = Loc.Get("CsMu832", "取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;

            var newStem = box.Text.Trim().TrimEnd('.', ' ');
            if (newStem.Length == 0 || newStem == stem)
                return;
            if (newStem.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
            {
                await ShowMessageAsync(Loc.Get("CsMu843", "文件名里不能有这些字符。"));
                return;
            }

            var newName = newStem + ext;
            try
            {
                var oldPath = item.File.Path;
                // 同名冲突时自动加 (1)，不静默覆盖（RenameAsync 无返回值，文件对象自身会刷新 Name/Path）
                await item.File.RenameAsync(newName, Windows.Storage.NameCollisionOption.GenerateUniqueName);
                var newPath = item.File.Path;
                // 播放列表按路径记曲目，改名后要把旧路径换掉，否则列表里变死链
                try
                {
                    if (!string.IsNullOrEmpty(oldPath) && !string.IsNullOrEmpty(newPath)
                        && !string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
                    {
                        var playlists = PlaylistStore.Load();
                        var touched = false;
                        foreach (var pl in playlists)
                            for (var i = 0; i < pl.Tracks.Count; i++)
                                if (string.Equals(pl.Tracks[i].Path, oldPath, StringComparison.OrdinalIgnoreCase))
                                {
                                    pl.Tracks[i].Path = newPath;
                                    if (string.IsNullOrWhiteSpace(pl.Tracks[i].Title))
                                        pl.Tracks[i].Title = newStem;
                                    touched = true;
                                }
                        if (touched) PlaylistStore.Save(playlists);
                    }
                }
                catch { }
                CoverService.ForgetAll();
                await LoadAsync();
            }
            catch (Exception ex)
            {
                await ShowMessageAsync(Loc.Get("CsMu880", "重命名失败：") + ex.Message);
            }
        }

        private async void OnMenuCoverClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not MediaItem item || item.File is null)
                return;

            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary,
                ViewMode = Windows.Storage.Pickers.PickerViewMode.Thumbnail,
            };
            foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".bmp" })
                picker.FileTypeFilter.Add(ext);

            var pic = await picker.PickSingleFileAsync();
            if (pic is null)
                return;

            byte[] cover;
            try { cover = await ReadAllBytesAsync(pic); }
            catch (Exception ex)
            {
                await ShowMessageAsync(Loc.Get("CsMu905", "读取图片失败：") + ex.Message);
                return;
            }
            if (cover.Length == 0)
            {
                await ShowMessageAsync(Loc.Get("CsMu910", "这张图片是空的。"));
                return;
            }
            if (cover.Length > 8 * 1024 * 1024)
            {
                await ShowMessageAsync(Loc.Get("CsMu915", "图片超过 8 MB，换一张小点的。"));
                return;
            }

            byte[] audio;
            try { audio = await ReadAllBytesAsync(item.File); }
            catch (Exception ex)
            {
                await ShowMessageAsync(Loc.Get("CsMu923", "读取音频失败：") + ex.Message);
                return;
            }

            // MP3（有标签/裸帧都行）与 FLAC 支持写入；其它容器返回 null
            var updated = TagMux.AddCover(audio, cover);
            if (updated is null)
            {
                await ShowMessageAsync(Loc.Get("CsMu931", "目前只支持给 MP3 和 FLAC 写封面（M4A/WMA/APE 需要另写容器解析）。"));
                return;
            }

            try
            {
                await Windows.Storage.FileIO.WriteBytesAsync(item.File, updated);
            }
            catch (Exception ex)
            {
                await ShowMessageAsync(Loc.Get("CsMu941", "写入失败（文件可能正在播放或被占用）：") + ex.Message);
                return;
            }

            // 立刻换掉当前列表里的封面（CoverService 的失败缓存也一起清掉），再整体刷新元数据
            CoverService.Forget(item.File);
            item.AlbumArt = await CoverService.LoadBitmapAsync(item.File, 180);
            await LoadAsync();
        }

        private static async Task<byte[]> ReadAllBytesAsync(Windows.Storage.StorageFile file)
        {
            using var s = await file.OpenStreamForReadAsync();
            var len = (int)Math.Min(s.Length, 256 * 1024 * 1024);
            if (len <= 0)
                return Array.Empty<byte>();
            var buf = new byte[len];
            int read = 0;
            while (read < len)
            {
                int n = await s.ReadAsync(buf, read, len - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < len)
                Array.Resize(ref buf, read);
            return buf;
        }

        private async Task ShowMessageAsync(string text)
        {
            try
            {
                var dialog = new ContentDialog
                {
                    Title = Loc.Get("CsMu976", "提示"),
                    Content = text,
                    PrimaryButtonText = Loc.Get("CsMu978", "好"),
                    DefaultButton = ContentDialogButton.Primary,
                };
                await dialog.ShowAsync();
            }
            catch { }
        }

        private async void OnMenuDeleteClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not MediaItem item) return;
            var dialog = new ContentDialog
            {
                Title = Loc.Get("CsMu991", "删除歌曲"),
                Content = Loc.Format("CsMu992", "确定删除《{0}》？（UWP 沙箱内为永久删除，不进回收站）", item.DisplayTitle),
                PrimaryButtonText = Loc.Get("CsMu993", "删除"),
                CloseButtonText = Loc.Get("CsMu994", "取消"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (item.File != null) { try { await item.File.DeleteAsync(); } catch { } }
            await LoadAsync();
        }

        private async void OnMenuQueueEndClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not MediaItem item) return;
            await EnsureFileAsync(item);
            if (item.File is null) return;
            PlaybackService.Instance.AddToQueueEnd(PlaybackRequest.FromLocalFile(item.File, item.Title));
        }

        private async void OnMenuPlayNextClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not MediaItem item) return;
            await EnsureFileAsync(item);
            if (item.File is null) return;
            PlaybackService.Instance.PlayNext(PlaybackRequest.FromLocalFile(item.File, item.Title));
        }

        private void TogglePlaylist(string id, MediaItem item)
        {
            var playlists = PlaylistStore.Load();
            var pl = playlists.FirstOrDefault(p => p.Id == id);
            if (pl is null) return;

            // 增删都走 PlaylistStore：只有那里会登记/释放沙箱授权令牌。
            // 之前在这里直接 new PlaylistTrack 不填 FileToken，从播放列表起播时只能靠
            // 兜底重扫音乐库，文件改名后就成了死链；移除时也不还令牌，迟早撞上 1000 条上限。
            if (PlaylistStore.Contains(pl, item.Uri))
                PlaylistStore.RemoveByPath(pl, item.Uri);
            else
                PlaylistStore.Add(pl, item);
            PlaylistStore.Save(playlists);
        }

        private void OnCoverFailed(object sender, ExceptionRoutedEventArgs e)
        {
            if (sender is Image img) img.Visibility = Visibility.Collapsed;
        }

        private sealed class RowSelector : DataTemplateSelector
        {
            public DataTemplate? Header { get; set; }
            public DataTemplate? Item { get; set; }

            protected override DataTemplate SelectTemplateCore(object item)
                => item is GroupHeader ? Header! : Item!;

            protected override DataTemplate SelectTemplateCore(object item, DependencyObject container)
                => item is GroupHeader ? Header! : Item!;
        }
    }

    /// <summary>图标分组视图的数据组：CollectionViewSource 的 ItemsPath 指向 Items。</summary>
    public sealed class MediaGroup
    {
        public MediaGroup(string title) => Title = title;

        public string Title { get; }
        public List<MediaItem> Items { get; } = new();
    }
}