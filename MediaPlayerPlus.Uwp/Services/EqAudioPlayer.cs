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
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Render;
using Windows.Storage;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 带 31 段均衡器的本地文件播放器。
    ///
    /// 为什么不用 <c>EqualizerEffectDefinition</c>：那是系统写死的 4 段（100/800/2k/10k Hz），
    /// 加不了段、也改不了频点。要 31 段只能自己做 DSP：
    ///
    ///   AudioFileInputNode → AudioFrameOutputNode   （QuantumStarted 里逐帧拉）
    ///        ↓ C# 32 位浮点级联 biquad（31 个 peak filter，1/3 倍频程）
    ///   AudioFrameInputNode → AudioDeviceOutputNode （逐帧推）
    ///
    /// 好处是改曲线只需重算系数，不用重开管线——拖动滑杆不再打断播放。
    /// DSP 建不起来时回落到系统 4 段（依然带混响），保证至少能出声。
    /// </summary>
    public sealed class EqAudioPlayer : IDisposable
    {
        private const int MaxChannels = 8;
        private const int Bands = EqualizerService.BandCount;

        private AudioGraph? _graph;
        private AudioFileInputNode? _input;
        private AudioDeviceOutputNode? _output;

        // 回退路径（系统 4 段）专用
        private EqualizerEffectDefinition? _eq;

        private ReverbEffectDefinition? _reverb;

        // 自研 DSP 路径
        private AudioFrameOutputNode? _frameOut;
        private AudioFrameInputNode? _frameIn;
        private bool _dsp;
        private int _sampleRate = 48000;
        private int _channels = 2;
        private float[] _scratch = Array.Empty<float>();

        private readonly double[] _curGain = new double[Bands];
        private readonly double[] _targetGain = new double[Bands];
        private readonly bool[] _active = new bool[Bands];
        private readonly double[] _b0 = new double[Bands];
        private readonly double[] _b1 = new double[Bands];
        private readonly double[] _b2 = new double[Bands];
        private readonly double[] _a1 = new double[Bands];
        private readonly double[] _a2 = new double[Bands];
        private readonly double[] _z1 = new double[Bands * MaxChannels];
        private readonly double[] _z2 = new double[Bands * MaxChannels];
        private readonly object _gainLock = new();
        private readonly double[] _incoming = new double[Bands];
        private bool _gainDirty = true;

        private bool _paused;
        private TimeSpan _pausePos;
        private double _speed = 1.0;
        private bool _completedRaised;
        private bool _nullFrameLogged;
        private int _quantumErrors;

        /// <summary>文件自然播完。</summary>
        public event Action? Completed;

        public bool IsOpen => _input is not null;
        public bool IsPlaying => _input is not null && !_paused;
        public TimeSpan Duration => _input?.Duration ?? TimeSpan.Zero;
        public TimeSpan Position => _input?.Position ?? TimeSpan.Zero;

        public bool HasEqualizer => _eq is not null;

        /// <summary>true 表示走的是自研 31 段 DSP（而不是系统 4 段回退）。</summary>
        public bool IsDsp => _dsp;

        public async Task<bool> OpenAsync(StorageFile file)
        {
            Dispose();
            try
            {
                var settings = new AudioGraphSettings(AudioRenderCategory.Media)
                {
                    QuantumSizeSelectionMode = QuantumSizeSelectionMode.LowestLatency,
                };
                var created = await AudioGraph.CreateAsync(settings);
                if (created.Status != AudioGraphCreationStatus.Success)
                {
                    AppLog.Log("eq: graph create failed " + created.Status);
                    return false;
                }
                _graph = created.Graph;

                var outRes = await _graph.CreateDeviceOutputNodeAsync();
                if (outRes.Status != AudioDeviceNodeCreationStatus.Success)
                {
                    AppLog.Log("eq: output node failed " + outRes.Status);
                    Dispose();
                    return false;
                }
                _output = outRes.DeviceOutputNode;

                var fileRes = await _graph.CreateFileInputNodeAsync(file);
                if (fileRes.Status != AudioFileNodeCreationStatus.Success)
                {
                    AppLog.Log("eq: file node failed " + fileRes.Status);
                    Dispose();
                    return false;
                }
                _input = fileRes.FileInputNode;
                _input.FileCompleted += OnFileCompleted;

                // 混响挂输入节点上：不管后面是 DSP 还是 4 段，都会先过效果再被拉走
                AttachEffects();

                _dsp = SetupDsp();

                if (!_dsp)
                {
                    // 回退：系统 4 段（挂不上就退化成无 EQ 的 AudioGraph 播放，至少还能出声）
                    try
                    {
                        _eq = new EqualizerEffectDefinition(_graph);
                        EqualizerService.Instance.ApplyTo(_eq);
                        _input.EffectDefinitions.Add(_eq);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Log("eq: effect attach failed " + ex.Message);
                        _eq = null;
                    }
                    _input.AddOutgoingConnection(_output);
                }

                SeedGains();
                ApplyHeadroom();
                TrySetSpeed(_speed);

                _graph.Start();
                _input.Start();
                if (_dsp)
                {
                    _frameIn?.Start();
                    _frameOut?.Start();
                }
                _paused = false;
                _completedRaised = false;
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Log("eq: open failed " + ex.Message);
                Dispose();
                return false;
            }
        }

        // ---------- 自研 DSP 管线 ----------

        private bool SetupDsp()
        {
            try
            {
                if (!ProbeFrameAccess()) return false;

                var enc = _graph!.EncodingProperties;
                _sampleRate = (int)Math.Max(8000, enc.SampleRate);
                _channels = Math.Clamp((int)enc.ChannelCount, 1, MaxChannels);
                if (enc.BitsPerSample != 32)
                {
                    // 拉/推是按 float32 处理的，格式不符就别硬上
                    AppLog.Log($"eq: dsp skipped, bits={enc.BitsPerSample}");
                    return false;
                }

                _frameOut = _graph.CreateFrameOutputNode(enc);
                _frameIn = _graph.CreateFrameInputNode(enc);
                _frameIn.AddOutgoingConnection(_output!);
                _input!.AddOutgoingConnection(_frameOut);

                var quantum = Math.Max(64, _graph.SamplesPerQuantum);
                _scratch = new float[quantum * _channels * 2];

                _graph.QuantumStarted += OnQuantumStarted;
                EqualizerService.Instance.SetDspActive(true);
                AppLog.Log($"eq: dsp ready fs={_sampleRate} ch={_channels} quantum={quantum}");
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Log("eq: dsp setup failed " + ex.Message);
                try { EqualizerService.Instance.SetDspActive(false); } catch { }
                return false;
            }
        }

        /// <summary>打开时把当前曲线直接落到目标值，避免刚开播从 0 dB 爬上来。</summary>
        private void SeedGains()
        {
            var snapshot = EqualizerService.Instance.Snapshot();
            for (var i = 0; i < Bands; i++)
            {
                _curGain[i] = snapshot[i];
                _targetGain[i] = snapshot[i];
                RecalcCoefficients(i, snapshot[i]);
                _active[i] = Math.Abs(snapshot[i]) > 0.05;
            }
            _gainDirty = false;
        }

        /// <summary>音频线程：每个 quantum 拉一帧、滤波、再推出去。这里不能阻塞、不能分配大对象。</summary>
        private void OnQuantumStarted(AudioGraph sender, object args)
        {
            if (_frameOut is null || _frameIn is null) return;

            try
            {
                var frames = PullFrame();
                if (frames <= 0) return;

                UpdateGainsIfDirty();
                Process(_scratch, frames);
                PushFrame(frames);
            }
            catch (Exception ex)
            {
                if (_quantumErrors < 3)
                {
                    _quantumErrors++;
                    AppLog.Log("eq: dsp quantum failed " + ex.Message);
                }
            }
        }

        /// <summary>把输入帧拷到 _scratch，返回帧数（0 表示没拿到）。</summary>
        private int PullFrame()
        {
            var frame = _frameOut!.GetFrame();
            if (frame is null)
            {
                if (!_nullFrameLogged) { _nullFrameLogged = true; AppLog.Log("eq: dsp frame null"); }
                return 0;
            }

            AudioBuffer? buffer = null;
            try
            {
                buffer = frame.LockBuffer(AudioBufferAccessMode.Read);
                using var reference = buffer.CreateReference();
                var pointer = LockBuffer(reference, out var capacity);
                var bytes = (int)Math.Min((uint)buffer.Length, capacity);
                var samples = bytes / 4;
                if (samples <= 0) return 0;

                if (_scratch.Length < samples) _scratch = new float[samples];
                Marshal.Copy(pointer, _scratch, 0, samples);
                return samples / _channels;
            }
            finally
            {
                buffer?.Dispose();
                frame.Dispose();
            }
        }

        private void PushFrame(int frames)
        {
            var bytes = frames * _channels * 4;
            var frame = new AudioFrame((uint)bytes);
            try
            {
                var buffer = frame.LockBuffer(AudioBufferAccessMode.Write);
                try
                {
                    buffer.Length = (uint)bytes;
                    using var reference = buffer.CreateReference();
                    var pointer = LockBuffer(reference, out _);
                    Marshal.Copy(_scratch, 0, pointer, frames * _channels);
                }
                finally
                {
                    buffer.Dispose();
                }
                _frameIn!.AddFrame(frame);
            }
            finally
            {
                frame.Dispose();
            }

            // 兜底判尾：拉模式下 FileCompleted 偶发不触发
            if (!_completedRaised && _input is not null)
            {
                var dur = _input.Duration;
                if (dur > TimeSpan.Zero && _input.Position >= dur - TimeSpan.FromMilliseconds(80))
                    RaiseCompleted();
            }
        }

        /// <summary>把界面的目标曲线搬进来，并按块做平滑（约 30 ms 时间常数），避免拖滑杆爆音。</summary>
        private void UpdateGainsIfDirty()
        {
            if (_gainDirty)
            {
                lock (_gainLock)
                {
                    Array.Copy(_incoming, _targetGain, Bands);
                }
                _gainDirty = false;
            }

            for (var i = 0; i < Bands; i++)
            {
                var t = _targetGain[i];
                var c = _curGain[i];
                if (Math.Abs(t - c) < 0.05)
                {
                    if (c != t)
                    {
                        _curGain[i] = t;
                        RecalcCoefficients(i, t);
                    }
                }
                else
                {
                    c += (t - c) * 0.35;
                    _curGain[i] = c;
                    RecalcCoefficients(i, c);
                }
                _active[i] = Math.Abs(_curGain[i]) > 0.05;
            }
        }

        /// <summary>RBJ peaking EQ。a0 已归一化。</summary>
        private void RecalcCoefficients(int band, double gainDb)
        {
            var f = EqualizerService.Frequencies[band];
            var w0 = 2 * Math.PI * f / _sampleRate;
            var cos = Math.Cos(w0);
            var alpha = Math.Sin(w0) / (2 * EqualizerService.BandQ);
            var a = Math.Pow(10, gainDb / 40.0);

            var a0 = 1 + alpha / a;
            _b0[band] = (1 + alpha * a) / a0;
            _b1[band] = (-2 * cos) / a0;
            _b2[band] = (1 - alpha * a) / a0;
            _a1[band] = (-2 * cos) / a0;
            _a2[band] = (1 - alpha / a) / a0;
        }

        /// <summary>级联滤波：每段按通道各自维护状态（Transposed Direct Form II）。</summary>
        private void Process(float[] buf, int frames)
        {
            var ch = Math.Min(_channels, MaxChannels);
            for (var b = 0; b < Bands; b++)
            {
                if (!_active[b]) continue;

                var b0 = _b0[b];
                var b1 = _b1[b];
                var b2 = _b2[b];
                var a1 = _a1[b];
                var a2 = _a2[b];

                for (var c = 0; c < ch; c++)
                {
                    var slot = b * MaxChannels + c;
                    var z1 = _z1[slot];
                    var z2 = _z2[slot];
                    var i = c;
                    for (var n = 0; n < frames; n++, i += ch)
                    {
                        var x = (double)buf[i];
                        var y = b0 * x + z1;
                        z1 = b1 * x - a1 * y + z2;
                        z2 = b2 * x - a2 * y;
                        buf[i] = (float)y;
                    }
                    _z1[slot] = z1;
                    _z2[slot] = z2;
                }
            }
        }

        // ---------- IMemoryBufferByteAccess ----------
        //
        // 注意：官方示例里的 (IMemoryBufferByteAccess)(object)reference 在 .NET 5+ 的
        // CsWinRT 投影下会抛 "Invalid cast from 'WinRT.IInspectable' to ..."，
        // 所以这里自己取 IUnknown → QueryInterface → 直接调 vtable 第 4 个槽位。

        [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMemoryBufferByteAccess
        {
            void GetBuffer(out IntPtr buffer, out uint capacity);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetBufferFn(IntPtr self, out IntPtr buffer, out uint capacity);

        private static IntPtr LockBuffer(IMemoryBufferReference reference, out uint capacity)
        {
            // ① 直接当自定义 COM 接口用：.NET Native 时代成立，现在多半抛 InvalidCast，只试一次
            if ((_strategy == 0 || _strategy == 1) && Allowed(1))
            {
                try
                {
                    var direct = (IMemoryBufferByteAccess)(object)reference;
                    direct.GetBuffer(out var directPtr, out capacity);
                    if (directPtr != IntPtr.Zero)
                    {
                        Remember(1, "direct cast");
                        return directPtr;
                    }
                }
                catch when (_strategy == 0)
                {
                    _badMask |= 1 << 1; // 以后别再试，异常开销大
                }
            }

            // ② 取原生 IInspectable* → QI 到 IID → 按 vtable 第 4 槽调用 GetBuffer
            var (native, owned) = AcquireNative(reference, out var used);
            if (native == IntPtr.Zero)
                throw new InvalidOperationException("取不到 IMemoryBufferReference 的原生指针");

            IntPtr access = IntPtr.Zero;
            try
            {
                var iid = typeof(IMemoryBufferByteAccess).GUID;
                var hr = Marshal.QueryInterface(native, ref iid, out access);
                if (hr != 0 || access == IntPtr.Zero)
                {
                    // 这个策略取到的指针没实现该接口，标记作废、下次换下一条
                    _badMask |= 1 << StrategyFor(used);
                    _strategy = 0;
                    throw new InvalidOperationException($"QI(IMemoryBufferByteAccess) 0x{hr:X8} via {used}");
                }

                var vtable = Marshal.ReadIntPtr(access);
                var slot = Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size); // IUnknown 占前 3 槽
                var getBuffer = (GetBufferFn)Marshal.GetDelegateForFunctionPointer(slot, typeof(GetBufferFn));
                getBuffer(access, out var buffer, out capacity);

                Remember(usedId: StrategyFor(used), name: used);
                return buffer;
            }
            finally
            {
                if (access != IntPtr.Zero) Marshal.Release(access);
                if (owned) Marshal.Release(native);
            }
        }

        // 0=未定 1=直接强转 2=IWinRTObject.ThisPtr 3=MarshalInspectable.FromManaged 4=GetIUnknownForObject
        private static int _strategy;
        private static int _badMask;

        private static bool Allowed(int id) => (_badMask & (1 << id)) == 0;

        private static int StrategyFor(string name) => name switch
        {
            "IWinRTObject.ThisPtr" => 2,
            "MarshalInspectable.FromManaged" => 3,
            "GetIUnknownForObject" => 4,
            _ => 0,
        };

        private static void Remember(int usedId, string name)
        {
            if (_strategy != 0) return;
            _strategy = usedId;
            AppLog.Log("dsp: frame access via " + name);
        }

        /// <summary>
        /// 取原生 IInspectable 指针。<c>owned=true</c> 表示指针带一次引用，调用方要 Release。
        /// </summary>
        private static (IntPtr Ptr, bool Owned) AcquireNative(object obj, out string used)
        {
            used = "?";

            // CsWinRT 投影对象内部就存着原生指针
            if ((_strategy == 0 || _strategy == 2) && Allowed(2))
            {
                try
                {
                    var iwrt = obj.GetType().GetInterface("WinRT.IWinRTObject");
                    var nativeObj = iwrt?.GetProperty("NativeObject")?.GetValue(obj);
                    var thisPtr = nativeObj is null ? IntPtr.Zero : ReadThisPtr(nativeObj);
                    if (thisPtr != IntPtr.Zero)
                    {
                        used = "IWinRTObject.ThisPtr";
                        return (thisPtr, false);
                    }
                }
                catch (Exception ex) when (_strategy == 0)
                {
                    AppLog.Log("dsp: ThisPtr probe " + ex.GetType().Name);
                }
            }

            // CsWinRT 的托管→ABI 封送（返回已 AddRef 的指针）
            if ((_strategy == 0 || _strategy == 3) && Allowed(3))
            {
                try
                {
                    var fromManaged = FromManagedMethod;
                    if (fromManaged?.Invoke(null, new object[] { obj }) is IntPtr p && p != IntPtr.Zero)
                    {
                        used = "MarshalInspectable.FromManaged";
                        return (p, true);
                    }
                }
                catch (Exception ex) when (_strategy == 0)
                {
                    AppLog.Log("dsp: FromManaged probe " + ex.GetType().Name);
                }
            }

            // 兜底：COM interop 的 IUnknown（对 CsWinRT 对象常拿到 CCW，QI 会 E_NOINTERFACE）
            if ((_strategy == 0 || _strategy == 4) && Allowed(4))
            {
                try
                {
                    var p = Marshal.GetIUnknownForObject(obj);
                    if (p != IntPtr.Zero)
                    {
                        used = "GetIUnknownForObject";
                        return (p, true);
                    }
                }
                catch (Exception ex) when (_strategy == 0)
                {
                    AppLog.Log("dsp: GetIUnknown probe " + ex.GetType().Name);
                }
            }

            return (IntPtr.Zero, false);
        }

        private static IntPtr ReadThisPtr(object nativeObj)
        {
            if (nativeObj.GetType().GetProperty("ThisPtr")?.GetValue(nativeObj) is IntPtr direct
                && direct != IntPtr.Zero)
                return direct;

            var iface = nativeObj.GetType().GetInterface("WinRT.IObjectReference");
            if (iface?.GetProperty("ThisPtr")?.GetValue(nativeObj) is IntPtr viaIface
                && viaIface != IntPtr.Zero)
                return viaIface;

            return IntPtr.Zero;
        }

        private static System.Reflection.MethodInfo? _fromManaged;
        private static bool _fromManagedSearched;

        private static System.Reflection.MethodInfo? FromManagedMethod
        {
            get
            {
                if (_fromManagedSearched) return _fromManaged;
                _fromManagedSearched = true;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type? type;
                    try { type = assembly.GetType("WinRT.MarshalInspectable`1"); }
                    catch { continue; }
                    if (type is null) continue;

                    try
                    {
                        var closed = type.MakeGenericType(typeof(object));
                        _fromManaged = closed.GetMethod("FromManaged", new[] { typeof(object) })
                                    ?? closed.GetMethod("FromManaged");
                        if (_fromManaged is not null) break;
                    }
                    catch { }
                }
                return _fromManaged;
            }
        }

        /// <summary>
        /// 开播前先用一个空帧试一遍取指针：不通就别上 DSP，直接回退系统 4 段，
        /// 免得整条本地播放静音（这是 0.1.118 静音的教训）。
        /// </summary>
        private static bool ProbeFrameAccess()
        {
            try
            {
                var probe = new AudioFrame(64);
                var buffer = probe.LockBuffer(AudioBufferAccessMode.Write);
                try
                {
                    buffer.Length = 64;
                    using var reference = buffer.CreateReference();
                    var pointer = LockBuffer(reference, out var capacity);
                    if (pointer != IntPtr.Zero && capacity >= 64)
                    {
                        AppLog.Log("dsp: frame probe ok");
                        return true;
                    }
                    AppLog.Log($"dsp: frame probe bad ptr/cap={capacity}");
                    return false;
                }
                finally
                {
                    buffer.Dispose();
                    probe.Dispose();
                }
            }
            catch (Exception ex)
            {
                AppLog.Log("dsp: frame probe failed " + ex.Message);
                return false;
            }
        }

        // ---------- 传输控制 ----------

        public void Play()
        {
            if (_input is null || !_paused) return;
            try
            {
                if (_pausePos > TimeSpan.Zero) _input.Seek(_pausePos);
                _graph?.Start();
                _paused = false;
            }
            catch (Exception ex)
            {
                AppLog.Log("eq: resume failed " + ex.Message);
            }
        }

        public void Pause()
        {
            if (_input is null || _paused) return;
            try
            {
                _pausePos = _input.Position;
                _graph?.Stop();
                _paused = true;
            }
            catch (Exception ex)
            {
                AppLog.Log("eq: pause failed " + ex.Message);
            }
        }

        public void Seek(long ms)
        {
            if (_input is null) return;
            var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            try
            {
                _input.Seek(t);
                _pausePos = t;
                _completedRaised = false;
                Array.Clear(_z1, 0, _z1.Length);
                Array.Clear(_z2, 0, _z2.Length);
            }
            catch (Exception ex)
            {
                AppLog.Log("eq: seek failed " + ex.Message);
            }
        }

        public void SetSpeed(double speed)
        {
            _speed = Math.Clamp(speed, 0.5, 2.0);
            TrySetSpeed(_speed);
        }

        private void TrySetSpeed(double speed)
        {
            try { if (_input is not null) _input.PlaybackSpeedFactor = speed; } catch { }
        }

        // ---------- 曲线 / 效果刷新 ----------

        /// <summary>曲线变化：DSP 只换目标值（音频线程平滑过渡）；4 段回退直接改写各段增益。</summary>
        public void RefreshEqualizer()
        {
            var snapshot = EqualizerService.Instance.Snapshot();
            if (_dsp)
            {
                lock (_gainLock)
                {
                    Array.Copy(snapshot, _incoming, Bands);
                }
                _gainDirty = true;
                EqualizerService.Instance.SyncApplied(snapshot);
            }
            else
            {
                EqualizerService.Instance.ApplyTo(_eq);
            }
            ApplyHeadroom();
        }

        private void AttachEffects()
        {
            if (_input is null || _graph is null) return;
            if (!EffectsService.Instance.ReverbEnabled) return;

            try
            {
                _reverb = new ReverbEffectDefinition(_graph);
                EffectsService.Instance.ApplyTo(_reverb);
                _input.EffectDefinitions.Add(_reverb);
                AppLog.Log($"fx: reverb attached room={EffectsService.Instance.ReverbRoom}% wet={EffectsService.Instance.ReverbWet}%");
            }
            catch (Exception ex)
            {
                AppLog.Log("fx: reverb attach failed " + ex.Message);
                _reverb = null;
            }
        }

        /// <summary>高级效果参数变化：已挂上的效果直接改属性，不重建管线。</summary>
        public void RefreshEffects() => EffectsService.Instance.ApplyTo(_reverb);

        private void ApplyHeadroom()
        {
            try
            {
                if (_output is not null)
                    _output.OutgoingGain = EqualizerService.Instance.HeadroomGain;
            }
            catch (Exception ex)
            {
                AppLog.Log("eq headroom failed: " + ex.Message);
            }
        }

        // ---------- 收尾 ----------

        private void OnFileCompleted(AudioFileInputNode sender, object args) => RaiseCompleted();

        private void RaiseCompleted()
        {
            if (_completedRaised) return;
            _completedRaised = true;
            Completed?.Invoke();
        }

        public void Dispose()
        {
            try { if (_graph is not null) _graph.QuantumStarted -= OnQuantumStarted; } catch { }

            var input = _input;
            _input = null;
            if (input is not null)
            {
                try { input.FileCompleted -= OnFileCompleted; } catch { }
                try { input.Stop(); } catch { }
                try { input.Dispose(); } catch { }
            }

            try { _frameIn?.Stop(); } catch { }
            try { _frameIn?.Dispose(); } catch { }
            _frameIn = null;

            try { _frameOut?.Stop(); } catch { }
            try { _frameOut?.Dispose(); } catch { }
            _frameOut = null;

            try { _output?.Dispose(); } catch { }
            _output = null;
            _eq = null;
            _reverb = null;

            try { _graph?.Stop(); } catch { }
            try { _graph?.Dispose(); } catch { }
            _graph = null;

            _dsp = false;
            _paused = false;
            _completedRaised = false;
            _nullFrameLogged = false;
            _quantumErrors = 0;
            Array.Clear(_z1, 0, _z1.Length);
            Array.Clear(_z2, 0, _z2.Length);
        }
    }
}