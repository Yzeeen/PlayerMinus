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
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Services;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace MediaPlayerPlus.Uwp.Views
{
    /// <summary>单曲统计详情：上方封面，下方次数 / 时长 / 平均 / 首次 / 最近。</summary>
    public sealed partial class StatsDetailPage : Page
    {
        private string _key = "";

        public StatsDetailPage()
        {
            InitializeComponent();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _key = e.Parameter as string ?? "";
            AppLog.Log("stats detail: " + _key);
            Show(PlayStatsService.Instance.TryGet(_key));
            _ = LoadCoverAsync();
        }

        private void Show(SongPlayStat? stat)
        {
            if (stat == null)
            {
                TitleText.Text = "—";
                return;
            }

            TitleText.Text = string.IsNullOrWhiteSpace(stat.Title) ? Loc.Get("CsSt92", "未知曲目") : stat.Title;
            ArtistText.Text = stat.Artist ?? "";
            ArtistText.Visibility = string.IsNullOrWhiteSpace(stat.Artist) ? Visibility.Collapsed : Visibility.Visible;

            CountText.Text = stat.Count.ToString();
            TotalText.Text = FormatDuration(stat.TotalMs);
            AvgText.Text = stat.Count > 0 ? FormatDuration(stat.TotalMs / stat.Count) : FormatDuration(0);
            FirstText.Text = FormatDate(stat.FirstTicks);
            LastText.Text = FormatDate(stat.LastTicks);
        }

        private async Task LoadCoverAsync()
        {
            try
            {
                if (!_key.StartsWith("f:", StringComparison.Ordinal)) return;
                var file = await StorageFile.GetFileFromPathAsync(_key.Substring(2));
                var bmp = await CoverService.LoadBitmapAsync(file, 360);
                if (bmp == null) return;
                CoverImage.Source = bmp;
                CoverImage.Visibility = Visibility.Visible;
                CoverIcon.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                AppLog.Log("stats detail cover failed: " + ex.GetType().Name);
            }
        }

        private static string FormatDuration(long ms)
        {
            var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            return t.TotalHours >= 1
                ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
                : $"{t.Minutes}:{t.Seconds:00}";
        }

        private static string FormatDate(long ticks)
        {
            if (ticks <= 0) return "—";
            try
            {
                return new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            }
            catch { return "—"; }
        }

        private void OnBackClick(object sender, RoutedEventArgs e)
        {
            if (Frame.CanGoBack) Frame.GoBack();
            else Frame.Navigate(typeof(StatsPage));
        }
    }
}
