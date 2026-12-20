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
using System.Linq;
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using MediaPlayerPlus.Uwp.Services;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace MediaPlayerPlus.Uwp.Views
{
    public sealed partial class CloudPage : Page
    {
        private sealed record ProviderOption(string Id, string Name, ICloudMusicService Service);

        private ICloudMusicService? _svc;
        private readonly ObservableCollection<CloudSong> _results = new();
        private List<CloudSong> _list = new();

        /// <summary>页面重新加载时要自动重搜的关键词（读自 SettingsStore.LastCloudSearch）。</summary>
        private string _pendingRestore = "";

        /// <summary>最近一次真正发出去的关键词，防抖 tick 用来吃掉"程序写文本触发的那一次"。</summary>
        private string _lastRan = "";

        public CloudPage()
        {
            this.InitializeComponent();
            Loaded += OnLoaded;
            ToolTipService.SetToolTip(ClearHistoryButton, Loc.Get("Cl59Tip", "清空最近搜索记录"));
        }

        /// <summary>下载按钮位于数据模板内，加载时补上本地化提示。</summary>
        private void OnDownloadButtonLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe)
                ToolTipService.SetToolTip(fe, Loc.Get("Cl103Tip", "下载到音乐库「云下载」"));
        }

        /// <summary>页面被缓存复用（例如从设置页退出登录后返回）时，登录按钮文案需要按当前状态刷新。</summary>
        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            UpdateLoginButton();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {            ResultsList.ItemsSource = _results;

            var integrated = new List<ProviderOption>
            {
                new(KuGouCloudMusicService.ProviderId, KuGouCloudMusicService.InstanceName, new KuGouCloudMusicService()),
                new(NeteaseCloudMusicService.ProviderId, NeteaseCloudMusicService.InstanceName, new NeteaseCloudMusicService()),
                new(AudiusCloudMusicService.ProviderId, AudiusCloudMusicService.InstanceName, new AudiusCloudMusicService()),
            };
            ProviderBox.Items.Clear();
            foreach (var opt in integrated)
                ProviderBox.Items.Add(new ComboBoxItem { Content = opt.Name, Tag = opt });

            // 上次搜索词：开着"自动重搜"就恢复，并优先用当时的服务商；随后由 OnProviderChanged 自动重搜
            _pendingRestore = SettingsStore.CloudSearchAutoRestore ? (SettingsStore.LastCloudSearch ?? "").Trim() : "";
            RefreshHistory();

            var wantId = _pendingRestore.Length > 0 && !string.IsNullOrWhiteSpace(SettingsStore.LastCloudSearchProvider)
                ? SettingsStore.LastCloudSearchProvider
                : SettingsStore.DefaultCloudProvider;

            var preferred = integrated.FirstOrDefault(p => p.Id == wantId)
                            ?? integrated.FirstOrDefault(p => p.Id == "kugou")
                            ?? integrated.FirstOrDefault();
            if (preferred is not null)
                ProviderBox.SelectedItem = ProviderBox.Items.OfType<ComboBoxItem>()
                    .First(i => i.Tag is ProviderOption po && po.Id == preferred.Id);
            else
                SetStatus(Loc.Get("CsCl63", "未找到可用云服务"));
        }

        private void RefreshHistory()
        {
            var history = SettingsStore.GetCloudSearchHistory();
            HistoryList.ItemsSource = history;
            HistoryPanel.Visibility = history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private string CurrentProviderId => _svc switch
        {
            KuGouCloudMusicService => KuGouCloudMusicService.ProviderId,
            NeteaseCloudMusicService => NeteaseCloudMusicService.ProviderId,
            AudiusCloudMusicService => AudiusCloudMusicService.ProviderId,
            _ => "",
        };

        private async void OnHistoryItemClick(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string kw || string.IsNullOrWhiteSpace(kw))
                return;
            SearchBox.Text = kw;
            await RunSearchAsync();
        }

        private void OnClearHistoryClick(object sender, RoutedEventArgs e)
        {
            SettingsStore.ClearCloudSearchHistory();
            RefreshHistory();
            SetStatus(Loc.Get("CsCl92", "已清空搜索记录"));
        }

        private async void OnProviderChanged(object sender, SelectionChangedEventArgs e)
        {
            _svc = (ProviderBox.SelectedItem as ComboBoxItem)?.Tag is ProviderOption po ? po.Service : null;
            if (_svc is null)
                return;
            SettingsStore.DefaultCloudProvider = _svc switch
            {
                KuGouCloudMusicService => KuGouCloudMusicService.ProviderId,
                AudiusCloudMusicService => AudiusCloudMusicService.ProviderId,
                _ => NeteaseCloudMusicService.ProviderId,
            };
            UpdateLoginButton();
            _results.Clear();
            _list.Clear();

            if (_pendingRestore.Length > 0)
            {
                var kw = _pendingRestore;
                _pendingRestore = "";
                SearchBox.Text = kw;
                await RunSearchAsync();
                return;
            }

            await LoadRecommendedAsync();
        }

        private void UpdateLoginButton()
        {
            bool loggedIn = _svc switch
            {
                KuGouCloudMusicService => KuGouCloudMusicService.IsLoggedIn,
                NeteaseCloudMusicService => NeteaseCloudMusicService.IsLoggedIn,
                _ => false,
            };
            if (_svc is AudiusCloudMusicService)
            {
                LoginButton.Content = Loc.Get("CsClAudNone", "无需登录");
                return;
            }
            LoginButton.Content = loggedIn
                ? Loc.Get("CsCl129", "已登录")
                : Loc.Get("CloudLoginAction", "登录");
        }

        private async Task LoadRecommendedAsync()
        {
            if (_svc is null)
                return;
            SetBusy(Loc.Get("CsCl136", "正在加载热门…"));
            try
            {
                var items = await _svc.GetRecommendedAsync(30);
                Apply(items);
            }
            catch
            {
                SetStatus(Loc.Get("CsCl144", "热门加载失败"));
            }
        }

        private async void OnSearchClick(object sender, RoutedEventArgs e)
            => await RunSearchAsync();

        private DispatcherTimer _searchDebounce;

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            _searchDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
            _searchDebounce.Stop();
            _searchDebounce.Tick -= OnSearchDebounceTick;
            _searchDebounce.Tick += OnSearchDebounceTick;
            _searchDebounce.Start();
        }

        private async void OnSearchDebounceTick(object? sender, object e)
        {
            _searchDebounce.Stop();
            // 程序性写入（自动恢复关键词 / 点历史）已经搜过一次，这里不再重复请求
            if (string.Equals(SearchBox.Text?.Trim(), _lastRan, StringComparison.Ordinal))
                return;
            await RunSearchAsync();
        }

        private async void OnHotClick(object sender, RoutedEventArgs e)
            => await LoadRecommendedAsync();

        private async Task RunSearchAsync()
        {
            if (_svc is null)
            {
                SetStatus(Loc.Get("CsCl178", "请先选择云服务商"));
                return;
            }
            var kw = SearchBox.Text?.Trim();
            if (string.IsNullOrEmpty(kw))
                return;
            if (kw.IndexOf('\uFFFD') >= 0)
            {
                SetStatus(Loc.Get("CsCl186", "输入包含异常字符，已忽略"));
                return;
            }
            SetBusy(Loc.Format("CsCl189", "正在搜索：{0}…", kw));
            _lastRan = kw;
            try
            {
                var items = await _svc.SearchAsync(kw);
                Apply(items);

                // 记一次搜索：切走再回来自动重搜 + 搜索栏下方历史
                SettingsStore.RecordCloudSearch(kw, CurrentProviderId);
                RefreshHistory();
            }
            catch
            {
                SetStatus(Loc.Get("CsCl202", "搜索失败，请稍后再试"));
            }
        }

        private void Apply(IReadOnlyList<CloudSong> items)
        {
            _list = items.ToList();
            _results.Clear();
            foreach (var song in items)
                _results.Add(song);
            EmptyPanel.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SetStatus(items.Count == 0
                ? Loc.Get("CsCl221", "未找到结果")
                : Loc.Format("CsCl222", "共 {0} 首", items.Count));

            // 封面异步加载：不阻塞列表出现，加载完成后通过 INotifyPropertyChanged 回填
            _ = LoadCoversAsync(items);
        }

        private async Task LoadCoversAsync(IReadOnlyList<CloudSong> items)
        {
            foreach (var song in items)
            {
                if (song.CoverImage is not null || song.CoverUri is null) continue;
                // 下载可在后台线程，解码（BitmapImage）必须在 UI 线程；
                // 本方法从 UI 线程以 async 方式启动，await 后自然回到 UI 线程。
                var bytes = await RemoteImageService.DownloadAsync(song.CoverUri);
                if (bytes is null) continue;
                var bmp = await RemoteImageService.DecodeAsync(bytes, 96);
                if (bmp is not null) song.CoverImage = bmp;
            }
        }

        private async void OnItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not CloudSong song || _svc is null)
                return;
            SetBusy(Loc.Format("CsCl229", "正在解析播放地址：{0}…", song.Title));
            try
            {
                var uri = await _svc.ResolvePlaybackUriAsync(song);
                if (uri is null)
                {
                    SetStatus(Loc.Get("CsCl235", "该曲目暂不可播放（可能需登录或版权受限）"));
                    return;
                }
                var req = PlaybackRequest.FromRemote(uri, song.Title);
                req.Artist = song.Artist;
                req.CoverUri = song.CoverUri?.ToString();
                req.CloudProviderId = song.ProviderId;
                req.CloudSongId = song.CloudSongId;
                await PlaybackService.Instance.PlaySingleAsync(req);
                SetStatus(Loc.Format("CsCl244", "播放中：{0}", song.Title));
            }
            catch
            {
                SetStatus(Loc.Get("CsCl248", "解析播放地址失败"));
            }
        }

        // ---------------- 下载 ----------------

        private async void OnDownloadClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not CloudSong song || _svc is null)
                return;
            var btn = sender as Button;
            if (btn is not null) btn.IsEnabled = false;
            SetBusy(Loc.Format("CsCl260", "正在下载：{0}…", song.Title));
            try
            {
                var path = await CloudDownloadService.DownloadAsync(_svc, song);
                SetStatus(path is null
                    ? Loc.Format("CsCl265", "下载失败：{0}（可能需登录或版权受限）", song.Title)
                    : Loc.Format("CsCl266", "已下载：{0} → {1}", song.Title, path));
            }
            catch
            {
                SetStatus(Loc.Format("CsCl270", "下载失败：{0}", song.Title));
            }
            finally
            {
                if (btn is not null) btn.IsEnabled = true;
            }
        }

        private void SetBusy(string text)
        {
            LoadingRing.IsActive = true;
            StatusText.Text = text;
        }

        private void SetStatus(string text)
        {
            LoadingRing.IsActive = false;
            StatusText.Text = text;
        }

        // ---------------- QR 登录 ----------------

        private async void OnLoginClick(object sender, RoutedEventArgs e)
        {
            if (_svc is null)
            {
                SetStatus(Loc.Get("CsCl296", "请先选择云服务商"));
                return;
            }
            if (_svc is AudiusCloudMusicService)
            {
                SetStatus(Loc.Get("CsClAudNoLogin", "Audius 无需登录，直接搜索或点热门"));
                return;
            }
            var r = await BeginQrAsync();
            if (r is null)
            {
                SetStatus(Loc.Get("CsCl302", "获取二维码失败，请检查网络"));
                return;
            }
            var (key, qrDataUrl) = r.Value;

            BitmapImage? qr = null;
            try
            {
                var b64 = qrDataUrl;
                int idx = b64.IndexOf(',');
                if (idx >= 0) b64 = b64[(idx + 1)..];
                var bytes = Convert.FromBase64String(b64);
                var ras = new InMemoryRandomAccessStream();
                using (var dw = new DataWriter(ras.GetOutputStreamAt(0)))
                {
                    dw.WriteBytes(bytes);
                    await dw.StoreAsync();
                    await dw.FlushAsync();
                }
                ras.Seek(0);
                qr = new BitmapImage();
                await qr.SetSourceAsync(ras);
            }
            catch { qr = null; }

            var statusTb = new TextBlock { Text = Loc.Get("CsCl327", "请用手机扫码登录"), TextWrapping = TextWrapping.Wrap };
            var stack = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
            if (qr is not null)
                stack.Children.Add(new Image { Source = qr, Width = 200, Height = 200, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform });
            stack.Children.Add(statusTb);

            var dialog = new ContentDialog
            {
                Title = Loc.Format("CsCl335", "{0} 扫码登录", _svc.Name),
                Content = stack,
                CloseButtonText = Loc.Get("CsCl337", "关闭"),
            };

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += async (_, _) =>
            {
                var res = await PollQrAsync(key);
                if (res.done)
                {
                    timer.Stop();
                    statusTb.Text = Loc.Format("CsCl347", "登录成功（{0}）", res.userId);
                    UpdateLoginButton();
                    return;
                }
                statusTb.Text = res.status;
            };
            timer.Start();
            await dialog.ShowAsync();
            timer.Stop();
        }

        private async Task<(string key, string qrDataUrl)?> BeginQrAsync()
        {
            if (_svc is KuGouCloudMusicService)
                return await KuGouCloudMusicService.BeginQrLoginAsync();
            if (_svc is NeteaseCloudMusicService)
                return await NeteaseCloudMusicService.BeginQrLoginAsync();
            return null;
        }

        private async Task<(bool done, string userId, string status)> PollQrAsync(string key)
        {
            if (_svc is KuGouCloudMusicService)
            {
                var r = await KuGouCloudMusicService.PollQrLoginAsync(key);
                return (r.done, r.userId, r.status);
            }
            if (_svc is NeteaseCloudMusicService)
            {
                var r = await NeteaseCloudMusicService.PollQrLoginAsync(key);
                return (r.done, r.userId, r.status);
            }
            return (false, "", Loc.Get("CsCl379", "未选择服务商"));
        }
    }
}