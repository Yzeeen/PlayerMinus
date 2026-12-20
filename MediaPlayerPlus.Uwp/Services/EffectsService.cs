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
using Windows.Media.Audio;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 高级音频效果：混响。
    /// 3D 环绕（Echo 短延时）实测效果不佳，已移除——UWP 的 AudioGraph 没有 HRTF/空间声像接口，
    /// 用回声硬凑出来的声场只会发虚、发糊，不如不做。
    /// 混响往 AudioGraph 的输入节点挂效果，和均衡器共用同一条本地音频通道。
    /// </summary>
    public sealed class EffectsService
    {
        private static readonly Lazy<EffectsService> _lazy = new(() => new EffectsService());

        public static EffectsService Instance => _lazy.Value;

        public event Action? Changed;

        public bool ReverbEnabled
        {
            get => SettingsStore.ReverbEnabled;
            set { if (value == ReverbEnabled) return; SettingsStore.ReverbEnabled = value; Changed?.Invoke(); }
        }

        public int ReverbRoom
        {
            get => SettingsStore.ReverbRoom;
            set { if (value == ReverbRoom) return; SettingsStore.ReverbRoom = value; Changed?.Invoke(); }
        }

        public int ReverbWet
        {
            get => SettingsStore.ReverbWet;
            set { if (value == ReverbWet) return; SettingsStore.ReverbWet = value; Changed?.Invoke(); }
        }

        /// <summary>是否有任一效果在用（决定本地音频要不要走 AudioGraph 通道）。</summary>
        public bool AnyEnabled => ReverbEnabled;

        /// <summary>把当前参数写进混响实例；reverb 为 null 时忽略。</summary>
        public void ApplyTo(ReverbEffectDefinition? reverb)
        {
            if (reverb is null) return;

            var room = ReverbRoom / 100.0;
            Set("reverb.RoomSize", () => reverb.RoomSize = 0.15 + 0.85 * room);
            Set("reverb.DecayTime", () => reverb.DecayTime = 0.35 + 1.65 * room);
            // 早期反射：左右两侧轻推，避免混响糊在正中
            Set("reverb.PositionLeft", () => reverb.PositionLeft = 20);
            Set("reverb.PositionRight", () => reverb.PositionRight = 20);
            Set("reverb.RearDelay", () => reverb.RearDelay = 5);
            // 混响的 WetDryMix 跟 XAudio2 原生参数一致，是 0–100 的百分数（不是回声那种 0–1）
            Set("reverb.WetDryMix", () => reverb.WetDryMix = ReverbWet);
        }

        /// <summary>单个属性独立兜底：某一项被驱动拒绝时不影响其余项，日志里能看出是哪一项。</summary>
        private static void Set(string name, Action apply)
        {
            try { apply(); }
            catch (Exception ex) { AppLog.Log($"fx {name} failed: {ex.Message}"); }
        }
    }
}
