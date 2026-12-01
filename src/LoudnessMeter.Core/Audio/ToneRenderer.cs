using System;
using System.Runtime.InteropServices;
using System.Threading;
using LoudnessMeter.Interop;

namespace LoudnessMeter.Audio;

/// <summary>
/// Plays a sine tone directly into a chosen render endpoint, bypassing the system
/// default device. Used to characterise each endpoint's volume path independently.
/// </summary>
public sealed class ToneRenderer : IDisposable
{
    private readonly IAudioClient _client;
    private readonly IAudioRenderClient _render;
    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly uint _bufferFrames;
    private bool _started;
    private long _position;

    public int SampleRate => _sampleRate;
    public int Channels => _channels;

    public ToneRenderer(string deviceId)
    {
        Type? comType = Type.GetTypeFromCLSID(Wasapi.ClsidMMDeviceEnumerator);
        if (comType is null) throw new PlatformNotSupportedException("需要 Windows 环境。");

        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(comType)!;
        IntPtr formatPtr = IntPtr.Zero;
        try
        {
            Wasapi.Check(enumerator.GetDevice(deviceId, out IMMDevice device), "打开渲染设备");
            try
            {
                Guid iidClient = typeof(IAudioClient).GUID;
                Wasapi.Check(device.Activate(ref iidClient, Wasapi.CLSCTX_ALL, IntPtr.Zero, out object clientObj), "激活渲染客户端");
                _client = (IAudioClient)clientObj;

                Wasapi.Check(_client.GetMixFormat(out formatPtr), "读取渲染混音格式");
                var fmt = Marshal.PtrToStructure<WAVEFORMATEX>(formatPtr);
                _sampleRate = (int)fmt.nSamplesPerSec;
                _channels = fmt.nChannels;

                bool isFloat = fmt.wFormatTag == Wasapi.WAVE_FORMAT_IEEE_FLOAT;
                if (fmt.wFormatTag == Wasapi.WAVE_FORMAT_EXTENSIBLE)
                {
                    Guid sub = Marshal.PtrToStructure<Guid>(IntPtr.Add(formatPtr, 24));
                    isFloat = sub == Wasapi.SubTypeIeeeFloat;
                }

                if (!isFloat) throw new NotSupportedException("渲染端不是浮点混音格式，测试跳过。");

                Wasapi.Check(_client.Initialize(Wasapi.SHAREMODE_SHARED, 0, 0, 0, formatPtr, IntPtr.Zero), "初始化渲染流");
                Wasapi.Check(_client.GetBufferSize(out _bufferFrames), "读取渲染缓冲大小");

                Guid iidRender = typeof(IAudioRenderClient).GUID;
                Wasapi.Check(_client.GetService(ref iidRender, out object renderObj), "获取渲染接口");
                _render = (IAudioRenderClient)renderObj;
            }
            finally
            {
                if (formatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPtr);
                if (Marshal.IsComObject(device)) Marshal.ReleaseComObject(device);
            }
        }
        finally
        {
            if (Marshal.IsComObject(enumerator)) Marshal.ReleaseComObject(enumerator);
        }
    }

    /// <summary>Streams a tone, then waits for it to drain. Blocks for roughly <paramref name="seconds"/>.</summary>
    public void Play(double frequency, double amplitude, double seconds)
    {
        Stream(frequency, amplitude, seconds);
        Drain();
    }

    /// <summary>Writes a tone into the render buffer, returning as soon as it is queued.</summary>
    public void Stream(double frequency, double amplitude, double seconds)
    {
        if (!_started)
        {
            Wasapi.Check(_client.Start(), "启动渲染流");
            _started = true;
        }

        long total = (long)(seconds * _sampleRate);
        int chunk = (int)Math.Min(_bufferFrames, Math.Max(64, _sampleRate / 50));
        var buffer = new float[chunk * _channels];

        long written = 0;
        while (written < total)
        {
            int n = (int)Math.Min(chunk, total - written);

            for (int i = 0; i < n; i++)
            {
                float v = (float)(amplitude * Math.Sin(2.0 * Math.PI * frequency * (_position + written + i) / _sampleRate));
                int o = i * _channels;
                for (int c = 0; c < _channels; c++) buffer[o + c] = c < 2 ? v : 0f;
            }

            if (_client.GetCurrentPadding(out uint padding) < 0) break;
            if (padding >= _bufferFrames)
            {
                Thread.Sleep(2);
                continue;
            }

            uint available = _bufferFrames - padding;
            if (available < (uint)n)
            {
                n = (int)available;
                if (n <= 0)
                {
                    Thread.Sleep(2);
                    continue;
                }
            }

            if (_render.GetBuffer((uint)n, out IntPtr data) < 0) break;
            Marshal.Copy(buffer, 0, data, n * _channels);
            _render.ReleaseBuffer((uint)n, 0);

            written += n;
        }

        _position += total;
    }

    /// <summary>Waits for the queued audio to actually leave the buffer.</summary>
    public void Drain()
    {
        int wait = (int)(_bufferFrames * 1000L / _sampleRate) + 100;
        Thread.Sleep(Math.Max(100, wait));
    }

    public void Dispose()
    {
        try { if (_started) _client.Stop(); } catch { /* ignore */ }
        try { if (Marshal.IsComObject(_render)) Marshal.ReleaseComObject(_render); } catch { /* ignore */ }
        try { if (Marshal.IsComObject(_client)) Marshal.ReleaseComObject(_client); } catch { /* ignore */ }
    }
}
