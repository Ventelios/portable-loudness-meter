using System;
using System.Runtime.InteropServices;
using System.Threading;
using LoudnessMeter.Interop;

namespace LoudnessMeter.Audio;

/// <summary>
/// Captures whatever the default playback device is rendering, using
/// WASAPI loopback in shared mode. No drivers, no virtual cable.
/// </summary>
public sealed class LoopbackCapture : IDisposable
{
    private readonly Action<float[], int> _onData;

    private IAudioClient? _client;
    private IAudioCaptureClient? _capture;
    private IAudioEndpointVolume? _endpointVolume;
    private IntPtr _mixFormat;
    private Thread? _thread;
    private volatile bool _running;
    private volatile float _inputGain = 1f;

    private float[] _buffer = new float[48000 * 2];
    private float[] _silence = new float[48000 * 2];
    private short[] _shortBuffer = new short[48000 * 2];
    private long _lastDataMs;

    private bool _isFloat;
    private int _bytesPerSample;

    public int SampleRate { get; }
    public int Channels { get; }
    public int BitsPerSample { get; }

    /// <summary>True when the endpoint exposes a usable volume control.</summary>
    public bool HasVolumeControl => _endpointVolume is not null;

    /// <summary>Master volume of the endpoint, 0..1.</summary>
    public double VolumeScalar
    {
        get
        {
            if (_endpointVolume is null) return 1.0;
            try
            {
                return _endpointVolume.GetMasterVolumeLevelScalar(out float v) >= 0 ? Math.Clamp(v, 0f, 1f) : 1.0;
            }
            catch
            {
                return 1.0;
            }
        }
    }

    /// <summary>Actual attenuation the endpoint applies, in dB (0 = full scale).</summary>
    public double VolumeDb
    {
        get
        {
            if (_endpointVolume is null) return 0.0;
            try
            {
                return _endpointVolume.GetMasterVolumeLevel(out float db) >= 0 ? db : 0.0;
            }
            catch
            {
                return 0.0;
            }
        }
    }

    public bool IsMuted
    {
        get
        {
            if (_endpointVolume is null) return false;
            try
            {
                return _endpointVolume.GetMute(out bool muted) >= 0 && muted;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Linear gain applied to captured samples. Used as 1/volume to remove the
    /// influence of the system volume slider from the measured loudness.
    /// </summary>
    public void SetInputGain(double gain)
    {
        // Float capture has enormous headroom, so allow compensating very low endpoint
        // volumes (2 % is around -58 dB). Capping low silently biased the readings.
        _inputGain = (float)Math.Clamp(gain, 1.0, 20000.0);
    }

    public LoopbackCapture(Action<float[], int> onData)
        : this(null, onData)
    {
    }

    public LoopbackCapture(string? deviceId, Action<float[], int> onData)
    {
        _onData = onData ?? throw new ArgumentNullException(nameof(onData));

        Type? comType = Type.GetTypeFromCLSID(Wasapi.ClsidMMDeviceEnumerator);
        if (comType is null) throw new PlatformNotSupportedException("无法创建 WASAPI 设备枚举器，需要 Windows 环境。");

        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(comType)!;
        try
        {
            IMMDevice device;
            if (string.IsNullOrEmpty(deviceId))
                Wasapi.Check(enumerator.GetDefaultAudioEndpoint(Wasapi.E_RENDER, Wasapi.E_CONSOLE, out device), "获取默认播放设备");
            else
                Wasapi.Check(enumerator.GetDevice(deviceId!, out device), "打开指定播放设备");
            try
            {
                Guid iidClient = typeof(IAudioClient).GUID;
                Wasapi.Check(device.Activate(ref iidClient, Wasapi.CLSCTX_ALL, IntPtr.Zero, out object clientObj), "激活音频客户端");
                _client = (IAudioClient)clientObj;

                Wasapi.Check(_client.GetMixFormat(out _mixFormat), "读取设备混音格式");
                var fmt = Marshal.PtrToStructure<WAVEFORMATEX>(_mixFormat);

                SampleRate = (int)fmt.nSamplesPerSec;
                Channels = fmt.nChannels;
                BitsPerSample = fmt.wBitsPerSample;
                _bytesPerSample = Math.Max(1, BitsPerSample / 8);

                if (SampleRate <= 0 || Channels <= 0) throw new InvalidOperationException("设备返回了无效的音频格式。");

                _isFloat = fmt.wFormatTag == Wasapi.WAVE_FORMAT_IEEE_FLOAT;
                if (fmt.wFormatTag == Wasapi.WAVE_FORMAT_EXTENSIBLE && _mixFormat != IntPtr.Zero)
                {
                    Guid sub = Marshal.PtrToStructure<Guid>(IntPtr.Add(_mixFormat, 24));
                    _isFloat = sub == Wasapi.SubTypeIeeeFloat;
                }

                if (!_isFloat && BitsPerSample != 16 && BitsPerSample != 32)
                    throw new NotSupportedException($"暂不支持 {BitsPerSample} 位整数格式的混音输出。");

                Wasapi.Check(_client.Initialize(
                    Wasapi.SHAREMODE_SHARED,
                    Wasapi.STREAMFLAGS_LOOPBACK,
                    0,
                    0,
                    _mixFormat,
                    IntPtr.Zero), "初始化环回采集");

                Guid iidCapture = typeof(IAudioCaptureClient).GUID;
                Wasapi.Check(_client.GetService(ref iidCapture, out object captureObj), "获取采集接口");
                _capture = (IAudioCaptureClient)captureObj;

                // Optional: endpoint volume, so the meter can undo the system volume slider.
                try
                {
                    Guid iidVolume = typeof(IAudioEndpointVolume).GUID;
                    if (device.Activate(ref iidVolume, Wasapi.CLSCTX_ALL, IntPtr.Zero, out object volObj) >= 0)
                        _endpointVolume = (IAudioEndpointVolume)volObj;
                }
                catch
                {
                    _endpointVolume = null;
                }
            }
            finally
            {
                Release(device);
            }
        }
        finally
        {
            Release(enumerator);
        }
    }

    /// <summary>Sets the endpoint master volume (0..1). Only used by the volume probe.</summary>
    public bool SetVolumeScalar(double value)
    {
        if (_endpointVolume is null) return false;
        Guid context = Guid.Empty;
        try
        {
            return _endpointVolume.SetMasterVolumeLevelScalar((float)Math.Clamp(value, 0.0, 1.0), ref context) >= 0;
        }
        catch
        {
            return false;
        }
    }

    public void Start()
    {
        if (_client is null || _capture is null) throw new InvalidOperationException("采集未初始化。");
        if (_running) return;

        Wasapi.Check(_client.Start(), "启动音频流");
        _running = true;
        _lastDataMs = Environment.TickCount64;

        _thread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = "LoudnessMeter.Loopback",
            Priority = ThreadPriority.AboveNormal
        };
        _thread.Start();
    }

    public void Stop()
    {
        _running = false;
        try { _thread?.Join(500); } catch { /* ignore */ }
        _thread = null;

        try { _client?.Stop(); } catch { /* ignore */ }
    }

    private void CaptureLoop()
    {
        if (_capture is null) return;

        while (_running)
        {
            bool gotData = false;

            while (_running)
            {
                if (_capture.GetNextPacketSize(out uint packetFrames) < 0) break;
                if (packetFrames == 0) break;

                int hr = _capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _);
                if (hr < 0) break;

                if (frames > 0)
                {
                    gotData = true;
                    _lastDataMs = Environment.TickCount64;

                    if ((flags & Wasapi.BUFFERFLAGS_SILENT) != 0 || data == IntPtr.Zero)
                    {
                        EmitSilence((int)frames);
                    }
                    else
                    {
                        Emit(data, (int)frames);
                    }
                }

                _capture.ReleaseBuffer(frames);
            }

            if (!gotData) EmitSilenceGap();

            Thread.Sleep(3);
        }
    }

    private void Emit(IntPtr data, int frames)
    {
        int count = frames * Channels;

        if (_isFloat)
        {
            if (_buffer.Length < count) _buffer = new float[count];
            Marshal.Copy(data, _buffer, 0, count);
        }
        else if (BitsPerSample == 16)
        {
            if (_shortBuffer.Length < count) _shortBuffer = new short[count];
            if (_buffer.Length < count) _buffer = new float[count];
            Marshal.Copy(data, _shortBuffer, 0, count);
            for (int i = 0; i < count; i++) _buffer[i] = _shortBuffer[i] / 32768f;
        }
        else
        {
            if (_buffer.Length < count) _buffer = new float[count];
            int[] tmp = new int[count];
            Marshal.Copy(data, tmp, 0, count);
            for (int i = 0; i < count; i++) _buffer[i] = (float)(tmp[i] / 2147483648.0);
        }

        float gain = _inputGain;
        if (gain != 1f)
        {
            for (int i = 0; i < count; i++) _buffer[i] *= gain;
        }

        _onData(_buffer, frames);
    }

    private void EmitSilence(int frames)
    {
        int count = frames * Channels;
        if (_silence.Length < count) _silence = new float[count];
        Array.Clear(_silence, 0, count);
        _onData(_silence, frames);
    }

    /// <summary>
    /// When nothing is rendering, WASAPI loopback simply stops delivering packets.
    /// Feed zeros so the meters decay instead of freezing on the last value.
    /// </summary>
    private void EmitSilenceGap()
    {
        long now = Environment.TickCount64;
        long gap = now - _lastDataMs;
        if (gap < 60) return;

        int frames = (int)(gap * SampleRate / 1000);
        if (frames <= 0) return;
        int max = SampleRate / 2;
        if (frames > max) frames = max;

        _lastDataMs = now;
        EmitSilence(frames);
    }

    private static void Release(object? comObject)
    {
        if (comObject is null) return;
        try
        {
            if (Marshal.IsComObject(comObject)) Marshal.ReleaseComObject(comObject);
        }
        catch { /* ignore */ }
    }

    public void Dispose()
    {
        Stop();

        Release(_capture);
        Release(_endpointVolume);
        Release(_client);
        _capture = null;
        _endpointVolume = null;
        _client = null;

        if (_mixFormat != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(_mixFormat);
            _mixFormat = IntPtr.Zero;
        }
    }
}
