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
using System.Globalization;
using Windows.Media.Audio;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 31 段 1/3 倍频程均衡器：增益曲线、预设、开关、持久化，以及两套下发目标。
    ///
    /// 系统自带的 <see cref="EqualizerEffectDefinition"/> 只有固定 4 段（100/800/2k/10k Hz），
    /// 拿不到 31 段。所以主路径是自研 DSP（见 EqAudioPlayer 的拉/推帧 + 级联 biquad），
    /// 只有 DSP 起不来时才回落到系统 4 段，此时把 31 段按对数频段平均合并成 4 段。
    /// </summary>
    public sealed class EqualizerService
    {
        // 注意：不能用「静态字段直接 new」——静态字段按声明顺序初始化，
        // 而构造里会读 Presets/PresetIndex，声明在后面就会拿到 null（启动即崩）。
        private static readonly Lazy<EqualizerService> _lazy = new(() => new EqualizerService());

        public static EqualizerService Instance => _lazy.Value;

        /// <summary>31 段：20 Hz – 20 kHz 标准 1/3 倍频程中心频率。</summary>
        public const int BandCount = 31;

        public static readonly double[] Frequencies =
        {
            20, 25, 31.5, 40, 50, 63, 80, 100, 125, 160,
            200, 250, 315, 400, 500, 630, 800, 1000, 1250, 1600,
            2000, 2500, 3150, 4000, 5000, 6300, 8000, 10000, 12500, 16000, 20000,
        };

        /// <summary>旧版 10 段频点：老存档、老预设都是按这 10 根写的，需要插值迁移到 31 段。</summary>
        private static readonly double[] LegacyFrequencies = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };

        /// <summary>1/3 倍频程对应的 Q。</summary>
        public const double BandQ = 4.318;

        /// <summary>预设：0 自定义。曲线按 10 个点给出，装载时插值成 31 段。</summary>
        public static readonly (string Key, string Fallback, double[] Gains)[] Presets =
        {
            ("EqPresetCustom", "自定义", new double[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }),
            ("EqPresetFlat", "平坦", new double[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }),
            ("EqPresetPop", "流行", new double[] { -1, 0, 2, 4, 5, 3, 0, -1, -1, -2 }),
            ("EqPresetRock", "摇滚", new double[] { 5, 4, 2, -1, -2, 0, 2, 4, 5, 5 }),
            ("EqPresetJazz", "爵士", new double[] { 3, 2, 1, 2, -1, -1, 0, 1, 2, 3 }),
            ("EqPresetClassical", "古典", new double[] { 4, 3, 2, 0, -1, -1, 0, 2, 3, 4 }),
            ("EqPresetVocal", "人声", new double[] { -3, -2, -1, 2, 4, 5, 4, 2, -1, -2 }),
            ("EqPresetBass", "低音增强", new double[] { 7, 6, 4, 2, 0, 0, 0, 0, 0, 0 }),
            ("EqPresetTreble", "高音增强", new double[] { 0, 0, 0, 0, 0, 1, 3, 5, 6, 7 }),
            ("EqPresetLoudness", "响度", new double[] { 6, 5, 3, 1, -1, -2, -2, -1, 1, 3 }),
            ("EqPresetNight", "夜间", new double[] { -2, -1, 0, 1, 3, 4, 3, 1, -1, -2 }),
        };

        public const double MinGain = -12;
        public const double MaxGain = 12;

        private readonly double[] _gains = new double[BandCount];

        /// <summary>设置变化（界面与播放引擎据此刷新）。</summary>
        public event Action? Changed;

        private EqualizerService()
        {
            Load();
        }

        public bool Enabled
        {
            get => SettingsStore.EqualizerEnabled;
            set
            {
                if (SettingsStore.EqualizerEnabled == value) return;
                SettingsStore.EqualizerEnabled = value;
                Changed?.Invoke();
            }
        }

        public int PresetIndex
        {
            get => Math.Clamp(SettingsStore.EqualizerPreset, 0, Presets.Length - 1);
            set => SettingsStore.EqualizerPreset = Math.Clamp(value, 0, Presets.Length - 1);
        }

        public double GetGain(int band) => band >= 0 && band < BandCount ? _gains[band] : 0;

        /// <summary>改单段增益。手动改任一段即视为「自定义」。</summary>
        public void SetGain(int band, double db)
        {
            if (band < 0 || band >= BandCount) return;
            var v = Math.Round(Math.Clamp(db, MinGain, MaxGain), 1);
            if (Math.Abs(_gains[band] - v) < 0.001) return;
            _gains[band] = v;
            PresetIndex = 0;
            Save();
            Changed?.Invoke();
        }

        public void ApplyPreset(int index)
        {
            index = Math.Clamp(index, 0, Presets.Length - 1);
            Array.Copy(Presets[index].Gains, _gains, BandCount);
            PresetIndex = index;
            Save();
            Changed?.Invoke();
        }

        public void Reset()
        {
            Array.Clear(_gains, 0, BandCount);
            PresetIndex = 1;   // 平坦
            Save();
            Changed?.Invoke();
        }

        /// <summary>当前增益快照（dB）。</summary>
        public double[] Snapshot() => (double[])_gains.Clone();

        private void Load()
        {
            var raw = SettingsStore.EqualizerGains;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var parts = raw.Split(',');
                if (parts.Length == BandCount)
                {
                    for (var i = 0; i < BandCount; i++)
                        if (double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                            _gains[i] = Math.Clamp(v, MinGain, MaxGain);
                    return;
                }
                if (parts.Length == LegacyFrequencies.Length)
                {
                    // 0.1.116 及以前存的是 10 段曲线：插值到 31 段，别让用户白调一遍
                    var legacy = new double[LegacyFrequencies.Length];
                    for (var i = 0; i < legacy.Length; i++)
                        if (double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                            legacy[i] = Math.Clamp(v, MinGain, MaxGain);
                    Array.Copy(Expand(legacy), _gains, BandCount);
                    return;
                }
            }

            // 没有存档：用当前预设（或平坦）的曲线当初始值
            var idx = Math.Clamp(PresetIndex, 0, Presets.Length - 1);
            Array.Copy(Expand(Presets[idx].Gains), _gains, BandCount);
        }

        private void Save()
        {
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < BandCount; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(_gains[i].ToString("0.#", CultureInfo.InvariantCulture));
            }
            SettingsStore.EqualizerGains = sb.ToString();
        }

        /// <summary>把 10 点曲线按对数频率线性插值成 31 段。</summary>
        internal static double[] Expand(double[] points)
        {
            var result = new double[BandCount];
            if (points.Length != LegacyFrequencies.Length)
            {
                Array.Copy(points, result, Math.Min(points.Length, BandCount));
                return result;
            }

            for (var i = 0; i < BandCount; i++)
            {
                var f = Math.Log2(Frequencies[i]);
                var j = 0;
                while (j < LegacyFrequencies.Length - 2 && Math.Log2(LegacyFrequencies[j + 1]) < f) j++;

                var f0 = Math.Log2(LegacyFrequencies[j]);
                var f1 = Math.Log2(LegacyFrequencies[j + 1]);
                var t = f1 > f0 ? (f - f0) / (f1 - f0) : 0;
                t = Math.Clamp(t, 0, 1);
                result[i] = points[j] + (points[j + 1] - points[j]) * t;
            }
            return result;
        }

        // ---------- 下发到引擎 ----------

        private bool _bandsLogged;

        /// <summary>本机实际生效的频点（DSP 模式下就是 31 段）。</summary>
        private double[] _deviceFreqs = Array.Empty<double>();

        /// <summary>实际生效的曲线（DSP 模式下 31 段；回落到系统 4 段时是合并后的 4 段）。</summary>
        private double[] _deviceGains = Array.Empty<double>();

        private string _lastAppliedLog = "";

        public IReadOnlyList<double> DeviceFrequencies => _deviceFreqs;

        /// <summary>true 表示当前跑的是自研 31 段 DSP（而不是系统 4 段回退）。</summary>
        public bool DspActive { get; private set; }

        /// <summary>DSP 成功建立时调用，让余量与界面文案按 31 段走。</summary>
        public void SetDspActive(bool active)
        {
            DspActive = active;
            if (!active) return;

            _deviceFreqs = (double[])Frequencies.Clone();
            _deviceGains = (double[])_gains.Clone();
            if (!_bandsLogged)
            {
                AppLog.Log($"eq: dsp 31 段 {Frequencies[0]:0}–{Frequencies[BandCount - 1]:0} Hz");
                _bandsLogged = true;
            }
        }

        /// <summary>DSP 每帧刷新曲线时同步一份，供余量与界面文案使用。</summary>
        public void SyncApplied(double[] gains)
        {
            if (!DspActive) return;
            _deviceGains = (double[])gains.Clone();
        }

        /// <summary>
        /// 回退路径：系统只有 4 段，把 31 段按对数频段平均合并过去。
        /// 只写 Gain，不写 Bandwidth——驱动会拒绝 1.0（"Value does not fall within the expected
        /// range"），一抛异常就把后面的赋值全带走，表现为「只有一段有反应」。
        /// </summary>
        public void ApplyTo(EqualizerEffectDefinition? eq)
        {
            if (eq is null) return;
            try
            {
                var bands = eq.Bands;
                if (bands is null || bands.Count == 0)
                {
                    if (!_bandsLogged) { AppLog.Log("eq: bands empty"); _bandsLogged = true; }
                    return;
                }

                var n = bands.Count;
                var freqs = new double[n];
                for (var i = 0; i < n; i++) freqs[i] = bands[i].FrequencyCenter;
                _deviceFreqs = freqs;

                var dev = new double[n];
                for (var i = 0; i < n; i++) dev[i] = GainForDeviceBand(freqs, i);
                _deviceGains = dev;

                if (!_bandsLogged)
                {
                    var sb = new System.Text.StringBuilder();
                    for (var i = 0; i < n; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(freqs[i].ToString("0", CultureInfo.InvariantCulture));
                    }
                    AppLog.Log($"eq: fallback to device bands={n} f=[{sb}]");
                    _bandsLogged = true;
                }

                for (var i = 0; i < n; i++)
                {
                    try { bands[i].Gain = dev[i]; }
                    catch (Exception ex)
                    {
                        AppLog.Log($"eq gain fail i={i} f={freqs[i]:0} g={dev[i]:0.##}: {ex.Message}");
                    }
                }

                var sb2 = new System.Text.StringBuilder();
                for (var i = 0; i < n; i++)
                {
                    double got;
                    try { got = bands[i].Gain; } catch { got = double.NaN; }
                    if (i > 0) sb2.Append(" / ");
                    sb2.Append($"{freqs[i]:0}Hz {got:0.#}dB" + (Math.Abs(got - dev[i]) > 0.1 ? "(未写入)" : ""));
                }
                var line = "eq: applied " + sb2;
                if (line != _lastAppliedLog) { _lastAppliedLog = line; AppLog.Log(line); }
            }
            catch (Exception ex)
            {
                AppLog.Log("eq apply failed: " + ex.Message);
            }
        }

        /// <summary>回退路径：声卡第 i 段吃哪些滑杆——按对数频段取平均。</summary>
        private double GainForDeviceBand(double[] freqs, int i)
        {
            var lo = i == 0 ? 20.0 : Math.Sqrt(freqs[i - 1] * freqs[i]);
            var hi = i == freqs.Length - 1 ? 20000.0 : Math.Sqrt(freqs[i] * freqs[i + 1]);

            var sum = 0.0;
            var count = 0;
            for (var b = 0; b < BandCount; b++)
            {
                if (Frequencies[b] >= lo && Frequencies[b] < hi) { sum += _gains[b]; count++; }
            }
            if (count == 0) return _gains[NearestIndex(freqs[i])];
            return Math.Clamp(sum / count, MinGain, MaxGain);
        }

        private static int NearestIndex(double frequency)
        {
            var best = 0;
            var bestDelta = double.MaxValue;
            for (var i = 0; i < BandCount; i++)
            {
                var d = Math.Abs(Math.Log2(Frequencies[i]) - Math.Log2(Math.Max(1, frequency)));
                if (d < bestDelta) { bestDelta = d; best = i; }
            }
            return best;
        }

        /// <summary>曲线里最大的正增益（dB），用来给输出留余量，避免削波变成杂音。</summary>
        public double MaxBoostDb
        {
            get
            {
                var max = 0.0;
                for (var i = 0; i < BandCount; i++)
                    if (_gains[i] > max) max = _gains[i];
                return max;
            }
        }

        /// <summary>实际生效曲线里的最大提升量：合并到 4 段后峰值会被摊平，余量要按这个算。</summary>
        private double AppliedMaxBoostDb
        {
            get
            {
                // 自研 DSP 跑的就是 31 段本身，直接用界面曲线
                if (DspActive) return MaxBoostDb;
                if (_deviceGains.Length == 0) return MaxBoostDb;
                var max = 0.0;
                foreach (var g in _deviceGains)
                    if (g > max) max = g;
                return max;
            }
        }

        /// <summary>抵消最大提升量的线性增益（0.5~1），乘到输出节点上。</summary>
        public double HeadroomGain => Math.Pow(10, -AppliedMaxBoostDb / 20.0);
    }
}