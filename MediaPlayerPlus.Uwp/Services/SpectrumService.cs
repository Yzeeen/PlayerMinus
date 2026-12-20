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
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MediaPlayerPlus.Uwp.Models;
using Windows.Foundation;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Core;
using Windows.Storage.Streams;
using Windows.Media.Render;
using Windows.UI;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 音频频谱分析：给当前曲目单独建一张 AudioGraph（只做解码分析、不出声），
    /// 从 AudioFrameOutputNode 取 PCM，做 FFT 得到分频能量，供背景频谱绘制。
    /// 与主播放引擎并行，互不影响。
    /// </summary>
    public sealed class SpectrumService
    {
        public static SpectrumService Instance { get; } = new();

        public const int BandCount = 48;

        private const int SampleRate = 44100;
        private const int FftSize = 1024;

        /// <summary>频谱能量数组（0–1），约 30fps 触发，来自后台线程。</summary>
        public event Action<float[]>? Bands;

        private AudioGraph? _graph;
        private IAudioInputNode? _input;
        private AudioFileInputNode? _fileNode;
        private AudioDeviceOutputNode? _deviceNode;
        private AudioFrameOutputNode? _frameNode;

        private readonly float[] _window = new float[FftSize];
        private readonly Complex[] _buffer = new Complex[FftSize];
        private readonly float[] _bands = new float[BandCount];
        private readonly float[] _samples = new float[FftSize * 2];

        private int _channels = 2;
        private string _currentKey = "";
        private int _frameSkip;
        private bool _loggedFirstFrame;
        private int _quantumCount;
        private int _quantumErrors;
        private float _peak;

        private SpectrumService()
        {
            for (var i = 0; i < FftSize; i++)
                _window[i] = 0.5f - 0.5f * MathF.Cos(2 * MathF.PI * i / (FftSize - 1));
        }

        /// <summary>跟随当前曲目重建分析图；key 相同则复用。</summary>
        public async void Attach(PlaybackRequest? request, TimeSpan position = default)
        {
            var key = request is null ? "" : (request.LocalFile?.Path ?? request.RemoteUri?.ToString() ?? "");
            if (key == _currentKey) return;
            _currentKey = key;

            await StopAsync();
            if (request is null) return;

            try
            {
                var settings = new AudioGraphSettings(AudioRenderCategory.Media)
                {
                    QuantumSizeSelectionMode = QuantumSizeSelectionMode.LowestLatency,
                };
                var graphResult = await AudioGraph.CreateAsync(settings);
                if (graphResult.Status != AudioGraphCreationStatus.Success)
                {
                    AppLog.Log("spectrum: graph create failed " + graphResult.Status);
                    return;
                }
                var graph = graphResult.Graph;

                _frameNode = graph.CreateFrameOutputNode();
                var fmt = _frameNode.EncodingProperties;
                _channels = fmt.ChannelCount > 0 ? (int)fmt.ChannelCount : 2;

                IAudioInputNode? node;
                string kind;
                if (request.LocalFile is not null)
                {
                    var fileResult = await graph.CreateFileInputNodeAsync(request.LocalFile);
                    if (fileResult.Status != AudioFileNodeCreationStatus.Success)
                    {
                        AppLog.Log("spectrum: file node failed " + fileResult.Status);
                        graph.Dispose();
                        return;
                    }
                    node = fileResult.FileInputNode;
                    kind = "file";
                }
                else if (request.RemoteUri is not null)
                {
                    AppLog.Log("spectrum: source " + request.RemoteUri.ToString());
                    var source = MediaSource.CreateFromUri(request.RemoteUri);
                    var inputResult = await graph.CreateMediaSourceAudioInputNodeAsync(source);
                    if (inputResult.Status != MediaSourceAudioInputNodeCreationStatus.Success)
                    {
                        AppLog.Log("spectrum: input node failed " + inputResult.Status);
                        graph.Dispose();
                        return;
                    }
                    node = inputResult.Node;
                    kind = "media";
                }
                else
                {
                    graph.Dispose();
                    return;
                }

                node.AddOutgoingConnection(_frameNode);

                // 只有帧输出节点时，图会脱离实时时钟、以最高速度把文件跑完，之后只剩末尾静音帧；
                // 挂一个增益 0 的设备输出节点来定速（听不到声音）。
                var devResult = await graph.CreateDeviceOutputNodeAsync();
                if (devResult.Status == AudioDeviceNodeCreationStatus.Success)
                {
                    devResult.DeviceOutputNode.OutgoingGain = 0;
                    node.AddOutgoingConnection(devResult.DeviceOutputNode);
                    _deviceNode = devResult.DeviceOutputNode;
                }
                else
                {
                    AppLog.Log("spectrum: device node failed " + devResult.Status);
                }

                graph.QuantumStarted += OnQuantumStarted;
                if (position > TimeSpan.Zero)
                {
                    try
                    {
                        if (node is AudioFileInputNode f) f.Seek(position);
                        else if (node is MediaSourceAudioInputNode m) m.Seek(position);
                    }
                    catch { }
                }
                try { node.Start(); } catch { }
                graph.Start();

                _graph = graph;
                _input = node;
                _fileNode = node as AudioFileInputNode;
                AppLog.Log($"spectrum: attached {kind}, ch={_channels} fmt={fmt.Subtype} rate={fmt.SampleRate}");
            }
            catch (Exception ex)
            {
                AppLog.Log("spectrum attach failed: " + ex.GetType().Name + " " + ex.Message);
                await StopAsync();
            }
        }

        public async Task StopAsync()
        {
            try
            {
                if (_graph is not null)
                {
                    _graph.QuantumStarted -= OnQuantumStarted;
                    _graph.Stop();
                }
                _input?.Dispose();
                _deviceNode?.Dispose();
                _frameNode?.Dispose();
                _graph?.Dispose();
            }
            catch { }
            _input = null;
            _fileNode = null;
            _deviceNode = null;
            _frameNode = null;
            _graph = null;

            for (var i = 0; i < _bands.Length; i++) _bands[i] = 0;
            await Task.CompletedTask;
        }

        public void Pause()
        {
            try { _graph?.Stop(); } catch { }
            try { _input?.Stop(); } catch { }
        }

        public void Resume()
        {
            try { _input?.Start(); } catch { }
            try { _graph?.Start(); } catch { }
        }

        public string DebugState() => _fileNode is null ? "media" : ("file@" + _fileNode.Position.TotalSeconds.ToString("0.0"));

        /// <summary>把分析图的播放位置拽回主播放器，偏差超过 1.2 秒才动，避免频繁 Seek。</summary>
        public void SyncPosition(TimeSpan position)
        {
            var node = _fileNode;
            if (node is null || position <= TimeSpan.Zero) return;
            try
            {
                if (Math.Abs((node.Position - position).TotalSeconds) > 1.2)
                    node.Seek(position);
            }
            catch { }
        }

        public void Reset()
        {
            _currentKey = "";
            _ = StopAsync();
        }

        private void OnQuantumStarted(AudioGraph sender, object args)
        {
            if (_quantumCount < 3)
            {
                _quantumCount++;
                AppLog.Log($"spectrum: quantum #{_quantumCount}");
            }

            // 降采样到约 30fps，避免每 10ms 都做一次 FFT
            if (++_frameSkip < 3) return;
            _frameSkip = 0;

            try
            {
                using var frame = _frameNode?.GetFrame();
                if (frame is null) return;
                ReadSamples(frame);
                ComputeBands();
                if (!_loggedFirstFrame)
                {
                    _loggedFirstFrame = true;
                    AppLog.Log($"spectrum: first frame ok, peak={_peak:F3}");
                }
                Bands?.Invoke(_bands);
            }
            catch (Exception ex)
            {
                if (_quantumErrors++ < 3)
                    AppLog.Log($"spectrum: frame error {ex.GetType().Name} {ex.Message}");
            }
        }

        private unsafe void ReadSamples(Windows.Media.AudioFrame frame)
        {
            using var buffer = frame.LockBuffer(AudioBufferAccessMode.Read);
            using var reference = buffer.CreateReference();

            if (!TryCopySamples(reference))
                throw new InvalidOperationException("spectrum: no PCM access path");
        }

        /// <summary>先走经典 COM 互操作强转，失败再走 CsWinRT 原生 vtable。</summary>
        private unsafe bool TryCopySamples(IMemoryBufferReference reference)
        {
            try
            {
                var access = (IMemoryBufferByteAccess)(object)reference;
                access.GetBuffer(out var data, out var capacity);
                CopySamples(data, capacity);
                if (!_loggedPath)
                {
                    _loggedPath = true;
                    AppLog.Log("spectrum: pcm via com-cast");
                }
                return true;
            }
            catch (Exception ex)
            {
                if (!_loggedPathA)
                {
                    _loggedPathA = true;
                    AppLog.Log("spectrum: com-cast failed " + ex.GetType().Name);
                }
            }

            try
            {
                if (reference is not WinRT.IWinRTObject winrt || winrt.NativeObject is null)
                {
                    AppLog.Log("spectrum: no native object");
                    return false;
                }
                var thisPtr = winrt.NativeObject.ThisPtr;

                var vtbl = *(IntPtr**)thisPtr;
                var qi = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[0];
                var iid = new Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D");
                IntPtr accessPtr;
                var hr = qi(thisPtr, &iid, &accessPtr);

                if (hr < 0 || accessPtr == IntPtr.Zero) return false;

                try
                {
                    var accVtbl = *(IntPtr**)accessPtr;
                    var getBuffer = (delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, int>)accVtbl[3];
                    byte* dataPtr;
                    uint capacityPtr;
                    hr = getBuffer(accessPtr, &dataPtr, &capacityPtr);

                    if (hr < 0) return false;
                    CopySamples(dataPtr, capacityPtr);
                    if (!_loggedPath)
                    {
                        _loggedPath = true;
                        AppLog.Log($"spectrum: pcm via qi, {capacityPtr} bytes");
                    }
                    return true;
                }
                finally
                {
                    Marshal.Release(accessPtr);
                }
            }
            catch (Exception ex)
            {
                if (!_loggedPathB)
                {
                    _loggedPathB = true;
                    AppLog.Log("spectrum: vtable failed " + ex.GetType().Name + " " + ex.Message);
                }
                return false;
            }
        }

        private bool _loggedPath;
        private bool _loggedPathA;
        private bool _loggedPathB;

        /// <summary>
        /// CsWinRT 下 IMemoryBufferReference 不能直接强转成 ComImport 的 IMemoryBufferByteAccess，
        /// 这里对该指针做 QI（IID 5B0D3235…）拿到 ByteAccess，再调槽位 3 的 GetBuffer。
        /// </summary>
        private unsafe void CopySamples(byte* dataInBytes, uint capacity)
        {

            var total = (int)(capacity / sizeof(float));
            var frames = total / Math.Max(1, _channels);
            var take = Math.Min(frames, FftSize);
            var offset = (frames - take) * _channels;

            fixed (float* dst = _samples)
            {
                var src = (float*)dataInBytes + offset;
                for (var i = 0; i < take; i++)
                {
                    // 取首声道；多声道直接取第 0 路
                    dst[i] = src[i * _channels];
                }
            }
            _sampleValid = take;
        }


        private int _sampleValid;

        private void ComputeBands()
        {
            var n = Math.Min(_sampleValid, FftSize);
            if (n < 64) return;

            for (var i = 0; i < FftSize; i++)
            {
                var s = i < n ? _samples[i] * _window[i] : 0f;
                _buffer[i] = new Complex(s, 0);
            }

            Fft(_buffer);

            // 对数分频：43Hz/bin（1024 点 @ 44.1k）
            var bins = FftSize / 2;
            const double fMin = 50, fMax = 16000;
            for (var b = 0; b < BandCount; b++)
            {
                var t0 = (double)b / BandCount;
                var t1 = (double)(b + 1) / BandCount;
                var f0 = fMin * Math.Pow(fMax / fMin, t0);
                var f1 = fMin * Math.Pow(fMax / fMin, t1);
                var i0 = Math.Clamp((int)(f0 / SampleRate * FftSize), 1, bins - 1);
                var i1 = Math.Clamp((int)(f1 / SampleRate * FftSize), i0 + 1, bins);

                double sum = 0;
                for (var i = i0; i < i1; i++)
                    sum += _buffer[i].Magnitude;
                var avg = sum / Math.Max(1, i1 - i0);

                var value = (float)Math.Clamp(Math.Sqrt(avg / 26.0), 0, 1);
                if (value > _peak) _peak = value;
                // 下滑平滑：抬升跟得快，回落慢一点
                _bands[b] = Math.Max(value, _bands[b] * 0.74f);
            }
        }

        /// <summary>原地基-2 FFT。</summary>
        private static void Fft(Complex[] data)
        {
            var n = data.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                var bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) (data[i], data[j]) = (data[j], data[i]);
            }

            for (var len = 2; len <= n; len <<= 1)
            {
                var ang = -2 * Math.PI / len;
                var wlen = new Complex(Math.Cos(ang), Math.Sin(ang));
                for (var i = 0; i < n; i += len)
                {
                    var w = Complex.One;
                    for (var k = 0; k < len / 2; k++)
                    {
                        var u = data[i + k];
                        var v = data[i + k + len / 2] * w;
                        data[i + k] = u + v;
                        data[i + k + len / 2] = u - v;
                        w *= wlen;
                    }
                }
            }
        }
    }

    [ComImport]
    [Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal unsafe interface IMemoryBufferByteAccess
    {
        void GetBuffer(out byte* buffer, out uint capacity);
    }
}