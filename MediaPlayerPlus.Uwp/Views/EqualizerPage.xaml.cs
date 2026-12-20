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
using MediaPlayerPlus.Uwp.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;

namespace MediaPlayerPlus.Uwp.Views
{
    /// <summary>
    /// 均衡器页：总开关 + 预设 + 10 段竖滑杆。
    /// 开关切换会重开当前本地曲目（引擎从 MediaPlayer 切到 AudioGraph 或反向），拖动滑杆只实时改滤波增益。
    /// </summary>
    public sealed partial class EqualizerPage : Page
    {
        private readonly Slider[] _sliders = new Slider[EqualizerService.BandCount];
        private readonly TextBlock[] _values = new TextBlock[EqualizerService.BandCount];
        private bool _loading;

        public EqualizerPage()
        {
            this.InitializeComponent();
            BuildBands();
            BuildPresets();
            RefreshAll();
            RefreshEffectsUi();

            // 拖动滑杆不再重开播放管线：自研 DSP 只是换目标系数，音频线程自己平滑过去。
            // 只有开关（切引擎）和混响（挂/摘效果节点）需要重建。
            Unloaded += (_, _) => EqualizerService.Instance.Changed -= OnEqualizerChanged;
            Loaded += (_, _) =>
            {
                EqualizerService.Instance.Changed -= OnEqualizerChanged;
                EqualizerService.Instance.Changed += OnEqualizerChanged;
                UpdateBandInfo();
            };
        }

        private void OnEqualizerChanged() => UpdateBandInfo();

        /// <summary>把当前生效的段数与频点写在页面上，免得「某几根滑杆没反应」被当成 Bug。</summary>
        private void UpdateBandInfo()
        {
            var svc = EqualizerService.Instance;
            if (svc.DspActive)
            {
                BandInfoText.Text = Loc.Get("EqDspReady", "自研 31 段（20 Hz – 20 kHz，1/3 倍频程），每段独立生效，拖动即时听到变化。");
                return;
            }

            var freqs = svc.DeviceFrequencies;
            if (freqs.Count == 0)
            {
                BandInfoText.Text = Loc.Get("EqDspPending", "首次播放后确定实际段数；若是系统 4 段回退，相邻滑杆会按频段取平均合并。");
                return;
            }

            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < freqs.Count; i++)
            {
                if (i > 0) sb.Append(" / ");
                sb.Append(freqs[i] >= 1000
                    ? (freqs[i] / 1000).ToString("0.#") + "k"
                    : freqs[i].ToString("0"));
            }

            BandInfoText.Text = freqs.Count >= EqualizerService.BandCount
                ? Loc.Format("EqBandCountCur", "当前 {0} 段：{1} Hz", freqs.Count, sb.ToString())
                : Loc.Format("EqBandCountFallback", "系统解码器只给 {0} 段（{1} Hz），自研 DSP 未能启用，相邻滑杆按频段平均合并。", freqs.Count, sb.ToString());
        }

        private void BuildBands()
        {
            for (var i = 0; i < EqualizerService.BandCount; i++)
            {
                // 31 段必须定宽排开、横向滚动：等分星号宽会把每根压成几像素
                BandHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });

                var value = new TextBlock
                {
                    FontSize = 10,
                    Opacity = 0.6,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Text = "0",
                };

                var slider = new Slider
                {
                    Orientation = Orientation.Vertical,
                    Height = 160,
                    Width = 40,
                    Minimum = EqualizerService.MinGain,
                    Maximum = EqualizerService.MaxGain,
                    StepFrequency = 1,
                    TickFrequency = 3,
                    TickPlacement = TickPlacement.None,
                    Tag = i,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                slider.ValueChanged += OnBandValueChanged;

                var label = new TextBlock
                {
                    FontSize = 9,
                    Opacity = 0.55,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Text = FormatFrequency(EqualizerService.Frequencies[i]),
                };

                var panel = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
                panel.Children.Add(value);
                panel.Children.Add(slider);
                panel.Children.Add(label);

                Grid.SetColumn(panel, i);
                BandHost.Children.Add(panel);

                _sliders[i] = slider;
                _values[i] = value;
            }
        }

        private static string FormatFrequency(double hz)
            => hz >= 1000 ? $"{hz / 1000:0.#}k" : $"{hz:0}";

        private static string FormatGain(double db)
            => Math.Abs(db) < 0.05 ? "0" : (db > 0 ? "+" : "") + db.ToString("0.#");

        private void BuildPresets()
        {
            foreach (var preset in EqualizerService.Presets)
                PresetBox.Items.Add(new ComboBoxItem { Content = Loc.Get(preset.Key, preset.Fallback) });
        }

        private void RefreshAll()
        {
            _loading = true;
            try
            {
                var svc = EqualizerService.Instance;
                EnableSwitch.IsOn = svc.Enabled;
                PresetBox.SelectedIndex = svc.PresetIndex;

                for (var i = 0; i < EqualizerService.BandCount; i++)
                {
                    var db = svc.GetGain(i);
                    _sliders[i].Value = db;
                    _values[i].Text = FormatGain(db);
                }
            }
            finally { _loading = false; }
        }

        private void RefreshSlidersOnly()
        {
            _loading = true;
            try
            {
                var svc = EqualizerService.Instance;
                for (var i = 0; i < EqualizerService.BandCount; i++)
                {
                    var db = svc.GetGain(i);
                    _sliders[i].Value = db;
                    _values[i].Text = FormatGain(db);
                }
            }
            finally { _loading = false; }
        }

        private void OnBandValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_loading || sender is not Slider slider || slider.Tag is not int band) return;

            EqualizerService.Instance.SetGain(band, e.NewValue);
            _values[band].Text = FormatGain(e.NewValue);

            // 手动改任一段 → 预设变「自定义」，不要在 UI 里触发一次 ApplyPreset
            _loading = true;
            PresetBox.SelectedIndex = 0;
            _loading = false;

            // 不重开管线：SetGain 已经触发 Changed，播放服务会让 DSP 平滑过渡到新系数
        }

        // ---------------- 高级效果：混响 ----------------

        private void RefreshEffectsUi()
        {
            _loading = true;
            var fx = EffectsService.Instance;

            ReverbSwitch.IsOn = fx.ReverbEnabled;
            ReverbRoomSlider.Value = fx.ReverbRoom;
            ReverbRoomText.Text = $"{fx.ReverbRoom}%";
            ReverbWetSlider.Value = fx.ReverbWet;
            ReverbWetText.Text = $"{fx.ReverbWet}%";
            ReverbRoomSlider.IsEnabled = fx.ReverbEnabled;
            ReverbWetSlider.IsEnabled = fx.ReverbEnabled;

            _loading = false;
        }

        private void OnReverbToggled(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            EffectsService.Instance.ReverbEnabled = ReverbSwitch.IsOn;
            ReverbRoomSlider.IsEnabled = ReverbSwitch.IsOn;
            ReverbWetSlider.IsEnabled = ReverbSwitch.IsOn;
            // 打开时先给个听得出来的默认湿度，避免 0% 看起来像"没生效"
            if (ReverbSwitch.IsOn && EffectsService.Instance.ReverbWet < 15)
            {
                EffectsService.Instance.ReverbWet = 25;
                ReverbWetSlider.Value = 25;
                ReverbWetText.Text = "25%";
            }
            PlaybackService.Instance.ApplyEqualizerChange(force: true);
        }

        private void OnReverbRoomChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            var room = (int)Math.Round(e.NewValue);
            ReverbRoomText.Text = $"{room}%";
            if (_loading) return;
            EffectsService.Instance.ReverbRoom = room;
        }

        private void OnReverbWetChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            var wet = (int)Math.Round(e.NewValue);
            ReverbWetText.Text = $"{wet}%";
            if (_loading) return;
            EffectsService.Instance.ReverbWet = wet;
        }

        private void OnPresetChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            var idx = PresetBox.SelectedIndex;
            if (idx < 0) return;

            EqualizerService.Instance.ApplyPreset(idx);
            RefreshSlidersOnly();
        }

        private void OnEnableToggled(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            EqualizerService.Instance.Enabled = EnableSwitch.IsOn;
            PlaybackService.Instance.ApplyEqualizerChange(force: true);
        }

        private void OnResetClick(object sender, RoutedEventArgs e)
        {
            EqualizerService.Instance.Reset();
            RefreshAll();
        }
    }
}
