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
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Data;

namespace MediaPlayerPlus.Uwp.Views
{
    /// <summary>云收藏：按云同步源分组展示各平台的「我喜欢」，点击即播。</summary>
    public sealed partial class CloudFavoritesPage : Page
    {
        private sealed class FavGroup : List<CloudSong>
        {
            public FavGroup(string name, IEnumerable<CloudSong> items) : base(items) { Name = name; }
            public string Name { get; }
        }

        private readonly ObservableCollection<FavGroup> _groups = new();
        private readonly ICloudMusicService _netease = new NeteaseCloudMusicService();
        private ICloudMusicService? _player;
        private string _providerTag = "all";

        public CloudFavoritesPage()
        {
            InitializeComponent();
            Loaded += OnLoaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (FavList.ItemsSource is null)
            {
                var cvs = new CollectionViewSource { IsSourceGrouped = true, Source = _groups };
                FavList.ItemsSource = cvs.View;
            }
            if (ProviderCombo.SelectedIndex < 0) ProviderCombo.SelectedIndex = 0;
            _ = ReloadAsync();
        }

        private void OnProviderChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ProviderCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                _providerTag = tag;
            _ = ReloadAsync();
        }

        private async void OnRefreshClick(object sender, RoutedEventArgs e) => await ReloadAsync();

        private async Task ReloadAsync()
        {
            if (!IsLoaded) return;

            var groups = new List<FavGroup>();
            string note = "";

            var wantNetease = _providerTag is "all" or "netease";
            var wantKugou = _providerTag is "all" or "kugou";

            SetStatus("", busy: true);
            try
            {
                if (wantNetease)
                {
                    if (NeteaseCloudMusicService.IsLoggedIn)
                    {
                        var list = await NeteaseCloudMusicService.GetLikedSongsAsync();
                        if (list.Count > 0) groups.Add(new FavGroup(Loc.Get("Cf33", "网易云音乐"), list));
                    }
                    else
                    {
                        note = Loc.Get("Cf10", "网易云未登录");
                    }
                }

                if (wantKugou)
                {
                    // 酷狗的云收藏需要登录态专用签名，目前后端未接通，不放假数据。
                    note = note.Length > 0 ? note : Loc.Get("Cf34", "酷狗云收藏暂未接通");
                }

                _groups.Clear();
                foreach (var g in groups) _groups.Add(g);

                var total = groups.Sum(g => g.Count);
                var hasAny = total > 0;
                FavList.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
                EmptyPanel.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
                SummaryText.Text = hasAny ? Loc.Format("Cf12", "共 {0} 首", total) : "";
                if (!hasAny) EmptyText.Text = _providerTag == "kugou"
                    ? Loc.Get("Cf34", "酷狗云收藏暂未接通")
                    : Loc.Get("Cf07.Text", "还没有收藏，去歌词页给喜欢的歌点个赞");

                SetStatus(note, busy: false);

                if (hasAny)
                {
                    _player = _netease;
                    _ = LoadCoversAsync(groups.SelectMany(g => g).ToList());
                }
            }
            catch (Exception ex)
            {
                AppLog.Log("favorites load failed: " + ex.GetType().Name);
                SetStatus(Loc.Get("Cf14", "加载失败，请稍后再试"), busy: false);
            }
        }

        private async Task LoadCoversAsync(IReadOnlyList<CloudSong> items)
        {
            foreach (var song in items)
            {
                if (song.CoverImage is not null || song.CoverUri is null) continue;
                var bytes = await RemoteImageService.DownloadAsync(song.CoverUri);
                if (bytes is null) continue;
                var bmp = await RemoteImageService.DecodeAsync(bytes, 96);
                if (bmp is not null) song.CoverImage = bmp;
            }
        }

        private async void OnItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not CloudSong song || _player is null) return;
            SetStatus(Loc.Format("Cf20", "正在解析播放地址：{0}…", song.Title), busy: true);
            try
            {
                var uri = await _player.ResolvePlaybackUriAsync(song);
                if (uri is null)
                {
                    SetStatus(Loc.Get("Cf21", "该曲目暂不可播放（可能需登录或版权受限）"), busy: false);
                    return;
                }
                var req = PlaybackRequest.FromRemote(uri, song.Title);
                req.Artist = song.Artist;
                req.CoverUri = song.CoverUri?.ToString();
                req.CloudProviderId = song.ProviderId;
                req.CloudSongId = song.CloudSongId;
                await PlaybackService.Instance.PlaySingleAsync(req);
                SetStatus(Loc.Format("Cf22", "播放中：{0}", song.Title), busy: false);
            }
            catch (Exception ex)
            {
                AppLog.Log("favorites play failed: " + ex.GetType().Name);
                SetStatus(Loc.Get("Cf23", "解析播放地址失败"), busy: false);
            }
        }

        private void SetStatus(string text, bool busy)
        {
            LoadingRing.IsActive = busy;
            StatusText.Text = text ?? "";
        }
    }
}
