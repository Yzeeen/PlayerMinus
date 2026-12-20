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
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 给所有 ComboBox 的下拉弹层加「向下展开」的滑出动画（裁剪揭示，不拉伸内容）。
    /// 由 Shell 在每次页面导航后统一应用；设置页也会自行应用一次。
    /// UWP 的 Popup 只支持进入动画，关闭时系统会立即移除弹层，无法播放反向动画。
    /// </summary>
    public static class DropDownMotion
    {
        public static void ApplyTo(DependencyObject? root)
        {
            if (root is null) return;

            if (root is ComboBox combo)
                Apply(combo);

            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
                ApplyTo(VisualTreeHelper.GetChild(root, i));
        }

        private static void Apply(ComboBox combo)
        {
            combo.DropDownOpened -= OnDropDownOpened;
            combo.DropDownOpened += OnDropDownOpened;
            combo.DropDownClosed -= OnDropDownClosed;
            combo.DropDownClosed += OnDropDownClosed;
        }

        // ---------------- 裁剪揭示动画状态（同一时刻只可能有一个下拉打开） ----------------

        private static FrameworkElement? _child;
        private static FrameworkElement? _pendingChild;
        private static DateTimeOffset _pendingStart;
        private static EventHandler<object>? _pendingTick;
        private static RectangleGeometry? _savedClip;
        private static DateTimeOffset _start;
        private static double _width;
        private static double _height;
        private static readonly double DurationMs = 220;
        private static EventHandler<object>? _tick;
        private static bool _running;

        /// <summary>打开时：弹层从下拉框下沿原地向下揭示，内容本身不缩放、不偏移。</summary>
        private static void OnDropDownOpened(object? sender, object e)
        {
            if (sender is not ComboBox combo) return;

            var popup = FindPopup(combo);
            if (popup?.Child is not FrameworkElement child) return;

            try
            {
                ResetTransform(child);
                FinishTween();

                // 弹层刚打开时可能还没完成布局（尺寸为 0），等布局完成再启动揭示动画
                if (child.ActualWidth > 0 && child.ActualHeight > 0)
                {
                    BeginTween(child);
                }
                else
                {
                    SchedulePending(child);
                }
            }
            catch (Exception ex)
            {
                AppLog.Log("DropDown animation failed: " + ex.Message);
                FinishTween();
            }
        }

        /// <summary>弹层刚打开时尺寸尚未计算：逐帧等待真实尺寸后再开始揭示动画。</summary>
        private static void SchedulePending(FrameworkElement child)
        {
            _pendingChild = child;
            _pendingStart = DateTimeOffset.UtcNow;

            if (_pendingTick is not null) return;
            _pendingTick = (_, _) => StepPending();
            CompositionTarget.Rendering += _pendingTick;
        }

        private static void StepPending()
        {
            var child = _pendingChild;
            if (child is null)
            {
                StopPending();
                return;
            }

            if ((DateTimeOffset.UtcNow - _pendingStart).TotalMilliseconds > 1200)
            {
                AppLog.Log("dropdown tween pending timeout");
                StopPending();
                return;
            }

            if (child.ActualWidth <= 0 || child.ActualHeight <= 0)
            {
                // ActualSize 可能还没写回，用 DesiredSize 兜底
                var size = MeasureChild(child);
                if (size.Width <= 0 || size.Height <= 0) return;
            }

            StopPending();
            BeginTween(child);
        }

        private static Size MeasureChild(FrameworkElement child)
        {
            var width = child.ActualWidth;
            var height = child.ActualHeight;
            if (width > 0 && height > 0) return new Size(width, height);

            try
            {
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            }
            catch { }
            return child.DesiredSize;
        }

        private static void StopPending()
        {
            _pendingChild = null;
            if (_pendingTick is not null)
            {
                CompositionTarget.Rendering -= _pendingTick;
                _pendingTick = null;
            }
        }

        private static void BeginTween(FrameworkElement child)
        {
            _child = child;
            _savedClip = child.Clip;

            var size = MeasureChild(child);
            _width = size.Width;
            _height = size.Height;
            if (_width <= 0 || _height <= 0)
            {
                _child = null;
                _savedClip = null;
                return;
            }
            _start = DateTimeOffset.UtcNow;

            child.Clip = new RectangleGeometry { Rect = new Rect(0, 0, _width, 0) };

            if (!_running)
            {
                _tick = (_, _) => StepTween();
                CompositionTarget.Rendering += _tick;
                _running = true;
            }
        }

        private static void StepTween()
        {
            if (_child is null)
            {
                FinishTween();
                return;
            }

            var progress = (DateTimeOffset.UtcNow - _start).TotalMilliseconds / DurationMs;
            if (progress >= 1)
            {
                FinishTween();
                return;
            }

            if (_child.Clip is RectangleGeometry geometry)
            {
                var eased = 1 - Math.Pow(1 - progress, 3); // ease-out cubic
                geometry.Rect = new Rect(0, 0, _width, _height * eased);
            }
        }

        private static void FinishTween()
        {
            StopPending();

            if (_child is not null)
            {
                try { _child.Clip = _savedClip; } catch { }
            }
            _child = null;
            _savedClip = null;

            if (_running)
            {
                if (_tick is not null)
                    CompositionTarget.Rendering -= _tick;
                _tick = null;
                _running = false;
            }
        }

        private static void ResetTransform(FrameworkElement child)
        {
            child.Opacity = 1;
            if (child.RenderTransform is CompositeTransform transform)
            {
                transform.ScaleX = 1;
                transform.ScaleY = 1;
                transform.TranslateX = 0;
                transform.TranslateY = 0;
            }
        }

        /// <summary>关闭后复位，下次打开从干净状态开始。</summary>
        private static void OnDropDownClosed(object? sender, object e)
        {
            if (sender is not ComboBox combo) return;

            var popup = FindPopup(combo);
            if (popup?.Child is not FrameworkElement child) return;

            if (ReferenceEquals(child, _child) || ReferenceEquals(child, _pendingChild))
            {
                FinishTween();
                return;
            }

            try
            {
                if (child.Clip is RectangleGeometry)
                    child.Clip = null;
                ResetTransform(child);
            }
            catch { }
        }

        private static Popup? FindPopup(DependencyObject root)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is Popup popup) return popup;

                var found = FindPopup(child);
                if (found is not null) return found;
            }
            return null;
        }
    }
}
