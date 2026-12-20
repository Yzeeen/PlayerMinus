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
using System.Threading;
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using Windows.ApplicationModel.Core;
using Windows.Data.Xml.Dom;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Notifications;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 开始菜单磁贴（Live Tile）。
    ///
    /// 做法：不再让系统磁贴模板去排文字，而是**在应用内用 XAML 把"封面 + 渐变压暗 + 歌名（粗体）/ 歌手（细体）"合成成一张图**，
    /// 再用纯图片模板（TileSquare150x150Image / TileWide310x150Image / TileSquare310x310Image）推送。
    /// 好处：字号、字重、留白完全可控（Microsoft YaHei UI 的 Black / Light 两档），亮封面也不会出现白字糊在浅色上。
    ///
    /// 约束：磁贴图片必须 ≤200KB，故中 300px、宽 620x300、大 620x620 各自渲染并按质量降级编码；
    /// 合成本身必须走 UI 线程（RenderTargetBitmap），由 Shell 里一块透明离屏画布承载。
    /// </summary>
    public sealed class LiveTileService
    {
        public static LiveTileService Instance { get; } = new();

        /// <summary>磁贴本地图片上限（官方 200KB）。</summary>
        private const int MaxImageBytes = 200 * 1024;

        /// <summary>没有封面时的静态品牌图。</summary>
        private const string BrandImage = "ms-appx:///Assets/Square310x310Logo.png";

        private readonly SemaphoreSlim _gate = new(1, 1);
        private PlaybackRequest? _pushed;
        private string _pushedKey = "";
        private bool _started;

        private CoreDispatcher? _dispatcher;
        private Panel? _host;

        private LiveTileService() { }

        /// <summary>
        /// App 启动（首帧之后）调用一次。host 为 Shell 里那块透明离屏画布，
        /// 用来在 UI 线程上做 RenderTargetBitmap 合成；拿不到 host 时只推静态品牌图。
        /// </summary>
        public void Start(CoreDispatcher dispatcher, Panel? host)
        {
            if (_started) return;
            _started = true;
            _dispatcher = dispatcher;
            _host = host;
            PlaybackService.Instance.StateChanged += OnStateChanged;
            _ = PushAsync(PlaybackService.Instance.Current);
        }

        /// <summary>设置改动后调用：按开关重新决定推送还是清空。</summary>
        public async Task RefreshAsync()
        {
            _pushed = null;
            _pushedKey = "";
            await PushAsync(PlaybackService.Instance.Current);
        }

        /// <summary>立即清空磁贴，回到静态品牌图。</summary>
        public void Clear()
        {
            try
            {
                TileUpdateManager.CreateTileUpdaterForApplication().Clear();
                _pushed = null;
                _pushedKey = "";
            }
            catch (Exception ex)
            {
                AppLog.Log("tile clear failed: " + ex.Message);
            }
        }

        private void OnStateChanged(object? sender, (PlaybackRequest Request, bool IsPlaying) e)
        {
            // 视频不走磁贴：磁贴是音乐场景
            if (IsVideo(e.Request)) return;
            _ = PushAsync(e.Request);
        }

        private static bool IsVideo(PlaybackRequest? item)
        {
            var path = item?.LocalFile?.Path;
            if (string.IsNullOrEmpty(path)) return false;
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            return ext is ".mp4" or ".m4v" or ".mkv" or ".avi" or ".mov" or ".wmv"
                or ".webm" or ".flv" or ".ts" or ".mpg" or ".mpeg" or ".3gp";
        }

        /// <summary>把一首曲目推到磁贴。同一首重复触发直接跳过。</summary>
        public async Task PushAsync(PlaybackRequest? item)
        {
            if (!SettingsStore.TileNowPlayingEnabled)
            {
                Clear();
                return;
            }
            if (item is null || (item.LocalFile is null && item.RemoteUri is null)) return;

            var key = BuildKey(item);
            if (key == _pushedKey) return;

            await _gate.WaitAsync();
            try
            {
                if (key == _pushedKey) return;

                var art = await GetArtBytesAsync(item);
                var title = TitleOf(item);
                var artist = SubtitleOf(item);

                string mediumSrc, wideSrc, largeSrc;
                if (_host is null || _dispatcher is null)
                {
                    // 连离屏宿主都拿不到：只能退回品牌图
                    var brand = await GetBrandUriAsync();
                    mediumSrc = wideSrc = largeSrc = brand;
                }
                else
                {
                    // 没有封面也要出图：纯色底 + 歌名/歌手，至少磁贴能反映"在听什么"
                    var images = await ComposeTilesAsync(art, title, artist, key);
                    if (images is null)
                    {
                        var brand = await GetBrandUriAsync();
                        mediumSrc = wideSrc = largeSrc = brand;
                    }
                    else
                    {
                        mediumSrc = images.Medium;
                        wideSrc = images.Wide;
                        largeSrc = images.Large;
                    }
                }

                var xml = BuildTileXml(mediumSrc, wideSrc, largeSrc);
                var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                updater.Update(new TileNotification(xml)
                {
                    ExpirationTime = DateTimeOffset.Now.AddHours(12),
                });

                _pushed = item;
                _pushedKey = key;
                AppLog.Log($"tile pushed: {title} / {artist} medium={mediumSrc}");
            }
            catch (Exception ex)
            {
                AppLog.Log("tile push failed: " + ex.Message);
            }
            finally
            {
                _gate.Release();
            }
        }

        private static string BuildKey(PlaybackRequest item)
        {
            var loc = item.LocalFile?.Path ?? "";
            var remote = item.RemoteUri?.ToString() ?? "";
            return $"{loc}|{remote}|{item.Title}|{item.CoverUri}";
        }

        private static string TitleOf(PlaybackRequest item)
        {
            if (!string.IsNullOrWhiteSpace(item.Title)) return item.Title.Trim();
            if (item.LocalFile != null && !string.IsNullOrWhiteSpace(item.LocalFile.Name))
                return System.IO.Path.GetFileNameWithoutExtension(item.LocalFile.Name);
            return "PlayerMinus";
        }

        private static string SubtitleOf(PlaybackRequest item)
        {
            var artist = item.Artist;
            if (!string.IsNullOrWhiteSpace(artist)) return artist!.Trim();
            return item.IsRemote ? Loc.Get("CsTileCloudMusic", "云音乐") : "PlayerMinus";
        }

        /// <summary>没有封面时的静态品牌图：复制到 LocalState 再用 ms-appdata 引用（磁贴对 ms-appx 的兼容性不稳）。</summary>
        private string? _brandUri;

        private async Task<string> GetBrandUriAsync()
        {
            if (_brandUri is not null) return _brandUri;
            try
            {
                var src = await StorageFile.GetFileFromApplicationUriAsync(new Uri(BrandImage));
                var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
                    "tile", CreationCollisionOption.OpenIfExists);
                var dest = await folder.CreateFileAsync("brand.png", CreationCollisionOption.ReplaceExisting);
                await src.CopyAndReplaceAsync(dest);
                _brandUri = "ms-appdata:///local/tile/brand.png";
            }
            catch (Exception ex)
            {
                AppLog.Log("tile brand copy failed: " + ex.Message);
                _brandUri = BrandImage;
            }
            return _brandUri;
        }

        /// <summary>取封面原始字节：本地走 CoverService；云曲目先试下载，失败则用纯色底出图。</summary>
        private static async Task<byte[]?> GetArtBytesAsync(PlaybackRequest item)
        {
            if (item.LocalFile is not null)
            {
                try
                {
                    var bytes = await CoverService.ReadCoverBytesAsync(item.LocalFile);
                    if (bytes is { Length: > 0 }) return bytes;
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(item.CoverUri)
                && Uri.TryCreate(item.CoverUri, UriKind.Absolute, out var cover)
                && (cover.Scheme == Uri.UriSchemeHttp || cover.Scheme == Uri.UriSchemeHttps))
            {
                try
                {
                    using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(6) };
                    var resp = await client.GetAsync(cover);
                    if (resp.IsSuccessStatusCode)
                    {
                        var buf = await resp.Content.ReadAsByteArrayAsync();
                        if (buf.Length > 0 && buf.Length <= 8 * 1024 * 1024) return buf;
                    }
                }
                catch { }
            }
            return null;
        }

        // ---------------- 合成三张尺寸图 ----------------

        private sealed class TileImages
        {
            public string Medium = "";
            public string Wide = "";
            public string Large = "";
        }

        /// <summary>合成并落盘三张图（中 300 / 宽 620x300 / 大 620x620），返回 ms-appdata 地址。</summary>
        private async Task<TileImages?> ComposeTilesAsync(byte[]? art, string title, string artist, string key)
        {
            var hash = Fnv(key);
            var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
                "tile", CreationCollisionOption.OpenIfExists);

            var medium = $"c_{hash}g3_m.jpg";
            var wide = $"c_{hash}g3_w.jpg";
            var large = $"c_{hash}g3_l.jpg";
            var result = new TileImages
            {
                Medium = $"ms-appdata:///local/tile/{medium}",
                Wide = $"ms-appdata:///local/tile/{wide}",
                Large = $"ms-appdata:///local/tile/{large}",
            };

            // 三个文件都在（同一首重播）就直接复用，避免重复合成
            var cached = true;
            foreach (var name in new[] { medium, wide, large })
            {
                if (await folder.TryGetItemAsync(name) is not StorageFile f) { cached = false; break; }
                var props = await f.GetBasicPropertiesAsync();
                if (props.Size == 0) { cached = false; break; }
            }
            if (cached) return result;

            // 规格：DIP 尺寸用于排版，像素尺寸用于渲染（2 倍，磁贴看起来更锐）
            var specs = new (string File, double W, double H, double TitleSize, double ArtistSize, double Pad, int PxW, int PxH)[]
            {
                (medium, 150, 150, 16.5, 10.0, 11, 300, 300),
                (wide,   310, 150, 19.0, 11.0, 13, 620, 300),
                (large,  310, 310, 23.0, 13.0, 16, 620, 620),
            };

            foreach (var s in specs)
            {
                // 渲染一次 → 编码；若压不进 200KB 就按 0.85 / 0.7 缩小像素再渲再编
                byte[]? jpg = null;
                foreach (var scale in new[] { 1.0, 0.85, 0.7 })
                {
                    var pw = (int)(s.PxW * scale);
                    var ph = (int)(s.PxH * scale);
                    jpg = await OnUiAsync(() => RenderTileAsync(art, title, artist,
                        s.W, s.H, s.TitleSize, s.ArtistSize, s.Pad, pw, ph));
                    if (jpg is { Length: > 0 } && jpg.Length <= MaxImageBytes) break;
                    jpg = null;
                }
                if (jpg is null || jpg.Length == 0)
                {
                    AppLog.Log("tile compose failed for " + s.File);
                    return null;
                }
                var file = await folder.CreateFileAsync(s.File, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBytesAsync(file, jpg);
            }
            return result;
        }

        private Task<T> OnUiAsync<T>(Func<Task<T>> work)
        {
            var tcs = new TaskCompletionSource<T>();
            _ = _dispatcher!.RunAsync(CoreDispatcherPriority.Low, async () =>
            {
                try { tcs.TrySetResult(await work()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return tcs.Task;
        }

        /// <summary>在离屏宿主上搭"封面 + 渐变压暗 + 粗体歌名 / 细体歌手"，渲染成 JPEG 字节。art 为 null 时用纯色底。</summary>
        private async Task<byte[]?> RenderTileAsync(byte[]? art, string title, string artist,
            double w, double h, double titleSize, double artistSize, double pad, int pxW, int pxH)
        {
            if (_host is null) return null;

            // 关键：不再靠 RenderAsync 的缩放参数（实测在这台机器上被忽略，
            // 像素宽度只有请求的一半，按请求宽度写 JPEG 会把画面撕成两半）。
            // 改为把排版按 DPI 反算成"能渲染出 pxW×pxH 的 DIP 尺寸"，再按 rtb 的真实像素尺寸编码。
            double dpi = 1.0;
            try { dpi = Windows.Graphics.Display.DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel; }
            catch { }
            if (dpi <= 0) dpi = 1.0;
            var k = pxW / (w * dpi);          // 排版缩放系数

            var stage = new Grid
            {
                Width = w * k,
                Height = h * k,
                // 无封面时用深色底，白字依旧可读
                Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x22, 0x22, 0x22)),
            };

            // 封面：铺满并居中裁切
            if (art is { Length: > 0 })
            {
                var image = new Image { Stretch = Stretch.UniformToFill };
                try
                {
                    var bmp = new BitmapImage();
                    var stream = new InMemoryRandomAccessStream();
                    var writer = new DataWriter(stream);
                    writer.WriteBytes(art);
                    await writer.StoreAsync();
                    writer.DetachStream();
                    writer.Dispose();
                    stream.Seek(0);
                    await bmp.SetSourceAsync(stream);
                    image.Source = bmp;
                    stage.Children.Add(image);
                }
                catch (Exception ex)
                {
                    // 封面解不出来不算致命：直接用纯色底继续排字
                    AppLog.Log("tile cover decode failed: " + ex.Message);
                }
            }

            // 渐变压暗：下半部渐深，白字在任何封面上都读得清
            var scrim = new Rectangle
            {
                Fill = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0.5, 0.32),
                    EndPoint = new Windows.Foundation.Point(0.5, 1),
                    GradientStops =
                    {
                        new GradientStop { Color = Color.FromArgb(0x00, 0, 0, 0), Offset = 0 },
                        new GradientStop { Color = Color.FromArgb(0x99, 0, 0, 0), Offset = 0.62 },
                        new GradientStop { Color = Color.FromArgb(0xE6, 0, 0, 0), Offset = 1 },
                    },
                },
            };

            var textPanel = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(pad * k, 0, pad * k, pad * k),
                Spacing = 1 * k,
            };
            textPanel.Children.Add(new TextBlock
            {
                Text = title,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontWeight = FontWeights.Black,     // 粗体：歌名
                FontSize = titleSize * k,
                Foreground = new SolidColorBrush(Colors.White),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            });
            textPanel.Children.Add(new TextBlock
            {
                Text = artist,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontWeight = FontWeights.Light,     // 细体：歌手
                FontSize = artistSize * k,
                Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            });

            stage.Children.Add(scrim);
            stage.Children.Add(textPanel);

            _host.Children.Add(stage);
            try
            {
                var sw = w * k;
                var sh = h * k;
                stage.Measure(new Windows.Foundation.Size(sw, sh));
                stage.Arrange(new Windows.Foundation.Rect(0, 0, sw, sh));
                stage.UpdateLayout();

                var rtb = new RenderTargetBitmap();
                await rtb.RenderAsync(stage);

                // 永远按 rtb 的真实像素尺寸编码：缓冲区宽度就是 PixelWidth，
                // 用请求尺寸写 JPEG 会在"实际输出 ≠ 请求"时把画面撕开（宽减半、高加倍）。
                var realW = rtb.PixelWidth;
                var realH = rtb.PixelHeight;
                if (realW <= 0 || realH <= 0) return null;
                if (realW != pxW || realH != pxH)
                    AppLog.Log($"tile render size {realW}x{realH} (asked {pxW}x{pxH}, dpi {dpi:0.##})");

                var pixels = await rtb.GetPixelsAsync();

                byte[] bytes;
                using (var reader = DataReader.FromBuffer(pixels))
                {
                    bytes = new byte[pixels.Length];
                    reader.ReadBytes(bytes);
                }

                // 兜底：离屏渲染失败时 RenderTargetBitmap 会给一整片黑，
                // 这种图推上去等于把磁贴弄黑，宁可回退品牌图。
                if (IsAllBlack(bytes))
                {
                    AppLog.Log("tile render looks blank, fallback to brand image");
                    return null;
                }

                var jpg = await EncodeJpegAsync(bytes, realW, realH);
                return jpg is { Length: > 0 } && jpg.Length <= MaxImageBytes ? jpg : null;
            }
            finally
            {
                _host.Children.Remove(stage);
            }
        }

        /// <summary>
        /// BGRA 像素 → JPEG。注意：某些系统/驱动上的 JPEG 编码器拒绝 `ImageQuality` 属性（0x88982F41
        /// 位图编解码器不支持位图属性），所以属性设置失败就直接改用默认质量编码，
        /// 体积超限由外层按比例缩小重渲来兜。
        /// </summary>
        private static async Task<byte[]?> EncodeJpegAsync(byte[] bgra, int w, int h)
        {
            var stream = new InMemoryRandomAccessStream();
            BitmapEncoder encoder;
            try
            {
                var props = new BitmapPropertySet
                {
                    ["ImageQuality"] = new BitmapTypedValue(0.86f, Windows.Foundation.PropertyType.Single),
                };
                encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream, props);
            }
            catch (Exception ex)
            {
                AppLog.Log("tile encode: quality property rejected (" + ex.Message + "), retry with defaults");
                stream = new InMemoryRandomAccessStream();
                encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
            }

            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)w, (uint)h, 96, 96, bgra);
            await encoder.FlushAsync();
            if (stream.Size == 0) return null;

            var jpg = new byte[(int)stream.Size];
            stream.Seek(0);
            using var reader = new DataReader(stream);
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(jpg);
            return jpg;
        }

        /// <summary>粗略判断渲染结果是不是一整片黑（RenderTargetBitmap 渲染失败时的典型表现）。</summary>
        private static bool IsAllBlack(byte[] bgra)
        {
            double sum = 0;
            var n = 0;
            // 每 64 个像素取一次（步长 = 64 * 4 字节），判断平均亮度
            for (var i = 0; i + 3 < bgra.Length; i += 256)
            {
                sum += (bgra[i] + bgra[i + 1] + bgra[i + 2]) / 3.0;
                n++;
            }
            return n == 0 || sum / n < 10;
        }

        /// <summary>
        /// 三尺寸纯图片模板：中/宽/大各给一张已经排好字的图，
        /// 模板只负责铺满，不参与排版，避免系统字体/字号不可控。
        /// </summary>
        private static XmlDocument BuildTileXml(string medium, string wide, string large)
        {
            var doc = TileUpdateManager.GetTemplateContent(TileTemplateType.TileSquare150x150Image);
            var visual = (XmlElement)doc.SelectSingleNode("/tile/visual")!;
            visual.SetAttribute("branding", "none");

            AppendBinding(doc, visual, TileTemplateType.TileWide310x150Image, wide);
            AppendBinding(doc, visual, TileTemplateType.TileSquare310x310Image, large);

            var first = (XmlElement)doc.SelectSingleNode("/tile/visual/binding")!;
            SetImage(first, medium);
            return doc;
        }

        private static void AppendBinding(XmlDocument doc, XmlElement visual, TileTemplateType type, string src)
        {
            var part = TileUpdateManager.GetTemplateContent(type);
            var binding = part.SelectSingleNode("/tile/visual/binding");
            if (binding is null) return;
            var imported = (XmlElement)doc.ImportNode(binding, true);
            SetImage(imported, src);
            visual.AppendChild(imported);
        }

        private static void SetImage(XmlElement binding, string src)
        {
            foreach (var node in binding.GetElementsByTagName("image"))
                ((XmlElement)node).SetAttribute("src", src);
        }

        /// <summary>短哈希做图片文件名：同一首稳定复用，不重复合成。</summary>
        private static string Fnv(string text)
        {
            var hash = 2166136261u;
            foreach (var ch in text)
            {
                hash ^= (uint)ch;
                hash *= 16777619u;
            }
            return (hash & 0xFFFFFFFF).ToString("x8");
        }
    }
}
