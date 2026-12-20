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
using Windows.ApplicationModel.Resources;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 本地化入口（骨架，先留好接入位置）。
    ///
    /// 现状：UWP 各页文案仍是硬编码中文，本类暂不改变任何界面展示。
    /// 后续接入时按以下两步即可，不需要改动本类逻辑：
    ///  1) 把文案表放进 <c>Strings/&lt;culture&gt;/Resources.resw</c>
    ///     （目录与 Package.appxmanifest 的 &lt;Resource Language="x-generate"/&gt; 对应）；
    ///  2) 硬编码处改为 <c>Loc.Get("键", "原始中文")</c> / <c>Loc.Format("键", "原始中文", 参数)</c>，
    ///     或在 XAML 元素上标 <c>AutomationProperties.AutomationId="__uid:键"</c> ，
    ///     页面 Loaded 时调用 <c>Loc.Apply(根元素)</c> 统一回填。
    ///
    /// 资源缺失时一律回退到调用方给出的默认文案，因此提前埋点不会把界面变空。
    /// </summary>
    public static class Loc
    {
        /// <summary>XAML 中标记资源键的前缀，形如 <c>AutomationProperties.AutomationId="__uid:Settings.Title"</c>。</summary>
        public const string UidMarkerPrefix = "__uid:";

        private static readonly Lazy<ResourceLoader> Loader =
            new(() => ResourceLoader.GetForViewIndependentUse());

        /// <summary>按资源键取文案；键不存在时返回 <paramref name="fallback"/>。</summary>
        public static string Get(string key, string fallback)
        {
            try
            {
                var value = Loader.Value.GetString(key);
                return string.IsNullOrEmpty(value) ? fallback : value;
            }
            catch
            {
                return fallback;
            }
        }

        /// <summary>按资源键取格式化文案；键不存在时用 <paramref name="fallback"/> 套参数。</summary>
        public static string Format(string key, string fallback, params object[] args)
        {
            var text = Get(key, fallback);
            try { return string.Format(text, args); }
            catch { return text; }
        }

        /// <summary>
        /// 遍历可视树，按 <c>__uid:</c> 标记回填文案（与 WinUI3 版 Loc 的语义一致）。
        /// 目前无任何元素带标记，调用是空操作；接入后每个页面 Loaded 里调一次即可。
        /// </summary>
        public static void Apply(DependencyObject root)
        {
            if (root == null) return;

            if (root is TextBlock tb && UidOf(root) is { } tbKey)
                tb.Text = Get(tbKey, tb.Text);
            else if (root is ComboBox cb && UidOf(root) is { } cbKey)
                cb.Header = Get(cbKey, cb.Header as string ?? "");
            else if (root is ContentControl cc && UidOf(root) is { } ccKey)
                cc.Content = Get(ccKey, cc.Content as string ?? "");
            else if (root is TextBox txt && UidOf(root) is { } txtKey)
                txt.PlaceholderText = Get(txtKey, txt.PlaceholderText);
            else if (UidOf(root) is { } tipKey)
                ToolTipService.SetToolTip(root, Get(tipKey, ToolTipService.GetToolTip(root) as string ?? ""));

            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
                Apply(VisualTreeHelper.GetChild(root, i));
        }

        private static string? UidOf(DependencyObject element)
        {
            var id = Windows.UI.Xaml.Automation.AutomationProperties.GetAutomationId(element);
            return id != null && id.StartsWith(UidMarkerPrefix, StringComparison.Ordinal)
                ? id.Substring(UidMarkerPrefix.Length)
                : null;
        }
    }
}
