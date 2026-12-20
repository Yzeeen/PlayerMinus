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
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 从封面图取「区域主色」，供歌词页「封面主题渐变」使用。
    /// 做法：把封面当正方形切成 GridSize × GridSize 格，每格独立求主色（跳过近黑/近白边缘，
    /// 按饱和度加权），得到一张 10×10 的色块表；绘制时再由页面做双线性插值 + 轻模糊，
    /// 融合成整页的网格渐变。全程小图采样，不阻塞 UI。
    /// </summary>
    public static class ColorPaletteService
    {
        public const int GridSize = 10;

        /// <summary>采样分辨率：每格 12×12 像素，够求主色又不慢。</summary>
        private const int SampleSize = GridSize * 12;

        /// <summary>本地歌曲：取文件缩略图（优先内嵌封面）按格采样；失败返回 null。</summary>
        public static async Task<Color[]?> GetCellColorsAsync(StorageFile file)
        {
            try
            {
                using var thumb = await file.GetThumbnailAsync(
                    Windows.Storage.FileProperties.ThumbnailMode.MusicView, 160);
                if (thumb is null || thumb.Size == 0) return null;
                return await SampleCellsAsync(thumb);
            }
            catch { return null; }
        }

        /// <summary>在线歌曲：下载网络封面后按格采样；失败返回 null。</summary>
        public static async Task<Color[]?> GetCellColorsAsync(Uri uri)
        {
            try
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(6) };
                var bytes = await http.GetByteArrayAsync(uri);
                if (bytes.Length == 0) return null;
                using var ms = new InMemoryRandomAccessStream();
                await ms.WriteAsync(bytes.AsBuffer());
                ms.Seek(0);
                return await SampleCellsAsync(ms);
            }
            catch { return null; }
        }

        private static async Task<Color[]?> SampleCellsAsync(IRandomAccessStream stream)
        {
            var decoder = await BitmapDecoder.CreateAsync(stream);
            // 强制方形缩放：封面可能不是正方形（有些带白边），先按短边思路取方图再切格
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)SampleSize,
                ScaledHeight = (uint)SampleSize,
                InterpolationMode = BitmapInterpolationMode.Linear,
            };
            using var bmp = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);

            var w = bmp.PixelWidth;
            var h = bmp.PixelHeight;
            if (w < GridSize || h < GridSize) return null;

            var buffer = new byte[4 * w * h];
            bmp.CopyToBuffer(buffer.AsBuffer());

            var cells = new Color[GridSize * GridSize];
            var cellW = (double)w / GridSize;
            var cellH = (double)h / GridSize;

            for (var gy = 0; gy < GridSize; gy++)
            {
                for (var gx = 0; gx < GridSize; gx++)
                {
                    var x0 = (int)Math.Floor(gx * cellW);
                    var x1 = (int)Math.Floor((gx + 1) * cellW);
                    var y0 = (int)Math.Floor(gy * cellH);
                    var y1 = (int)Math.Floor((gy + 1) * cellH);
                    if (x1 <= x0) x1 = x0 + 1;
                    if (y1 <= y0) y1 = y0 + 1;

                    cells[gy * GridSize + gx] = DominantColor(buffer, w, h, x0, y0, x1, y1);
                }
            }

            return cells;
        }

        /// <summary>单格主色：所有有效像素平均；若格内彩色足够多，只用彩色部分，避免灰边拉脏。</summary>
        private static Color DominantColor(byte[] buffer, int w, int h, int x0, int y0, int x1, int y1)
        {
            double ar = 0, ag = 0, ab = 0, aw = 0;
            double sr = 0, sg = 0, sb = 0, sw = 0;
            double rr = 0, rg = 0, rb = 0, rn = 0;

            for (var y = y0; y < y1 && y < h; y++)
            {
                for (var x = x0; x < x1 && x < w; x++)
                {
                    var i = (y * w + x) * 4;
                    if (i + 3 >= buffer.Length) continue;

                    var b = buffer[i];
                    var g = buffer[i + 1];
                    var r = buffer[i + 2];
                    var a = buffer[i + 3];

                    rr += r; rg += g; rb += b; rn += 1;   // 兜底用的原始平均
                    if (a < 40) continue;

                    var max = Math.Max(r, Math.Max(g, b)) / 255.0;
                    var min = Math.Min(r, Math.Min(g, b)) / 255.0;
                    if (max < 0.10 || min > 0.96) continue;   // 跳过近黑/近白（留白、边框）

                    var sat = max <= 0 ? 0 : (max - min) / max;
                    var weight = 1.0 + sat * 3.0;
                    ar += r * weight; ag += g * weight; ab += b * weight; aw += weight;

                    if (sat >= 0.30)
                    {
                        sr += r; sg += g; sb += b; sw += 1;
                    }
                }
            }

            if (sw >= 6)
                return Color.FromArgb(255, (byte)(sr / sw), (byte)(sg / sw), (byte)(sb / sw));

            if (aw >= 1)
                return Color.FromArgb(255, (byte)(ar / aw), (byte)(ag / aw), (byte)(ab / aw));

            if (rn > 0)
                return Color.FromArgb(255, (byte)(rr / rn), (byte)(rg / rn), (byte)(rb / rn));

            return Color.FromArgb(255, 0x80, 0x80, 0x80);
        }
    }
}
