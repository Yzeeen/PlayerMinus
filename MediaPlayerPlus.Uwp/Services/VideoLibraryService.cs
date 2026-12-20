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
using System.IO;
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using Windows.ApplicationModel;
using Windows.Storage;
using Windows.Storage.Search;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 系统视频库扫描（KnownFolders.VideosLibrary，需 manifest videosLibrary 能力）。
    /// </summary>
    public static class VideoLibraryService
    {
        private static readonly string[] VideoExt = { ".mp4", ".mkv", ".avi", ".wmv", ".mov", ".m4v", ".webm" };

        public static async Task<IReadOnlyList<MediaItem>> GetVideosAsync()
        {
            var list = new List<MediaItem>();
            try
            {
                var folder = KnownFolders.VideosLibrary;
                var query = folder.CreateFileQueryWithOptions(
                    new QueryOptions(CommonFileQuery.OrderByName, VideoExt));
                var files = await query.GetFilesAsync();
                foreach (var f in files)
                {
                    var item = new MediaItem { Title = f.DisplayName, Uri = f.Path, File = f };
                    try
                    {
                        var vp = await f.Properties.GetVideoPropertiesAsync();
                        item.Duration = vp.Duration;
                        if (vp.Width > 0 && vp.Height > 0)
                            item.Artist = $"{vp.Width}×{vp.Height}";
                    }
                    catch { }
                    list.Add(item);
                }
            }
            catch (Exception ex) { Log($"video scan FAILED: {ex.Message}"); }

            Log($"video scan OK: {list.Count} items");
            return list;
        }

        private static void Log(string msg)
        {
            try
            {
                File.AppendAllText(Path.Combine(ApplicationData.Current.LocalFolder.Path, "scan.log"),
                    $"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
