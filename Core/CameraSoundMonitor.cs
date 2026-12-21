using NAudio.Wave;

namespace Guanlan.Core;

/// <summary>摄像头声音异常检测：只在本机计算麦克风音量（RMS/dBFS），检测到突增时触发回调；不录音、不保存音频。</summary>
public sealed class CameraSoundMonitor : IDisposable
{
    private WaveInEvent? _waveIn;
    private volatile int _sensitivity = 60;
    private bool _disposed;

    public bool Available { get; private set; }

    /// <summary>环境音量超过门槛时触发，参数为归一化 RMS（0–1）</summary>
    public event Action<double>? LoudDetected;

    public int Sensitivity
    {
        get => _sensitivity;
        set => _sensitivity = Math.Clamp(value, 0, 100);
    }

    /// <summary>当前灵敏度对应的音量门槛（dBFS）：灵敏度 0 → -12 dBFS（很难触发），60 → -36 dBFS，100 → -52 dBFS</summary>
    public static double ThresholdDbFor(int sensitivity) => -12.0 - Math.Clamp(sensitivity, 0, 100) * 0.4;

    public bool Start()
    {
        try
        {
            _waveIn = new WaveInEvent
            {
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 100,
                NumberOfBuffers = 2
            };
            _waveIn.DataAvailable += OnDataAvailable;
            _waveIn.StartRecording();
            Available = true;
            return true;
        }
        catch
        {
            Available = false;
            Dispose();
            return false;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        try
        {
            if (e.BytesRecorded < 2) return;
            int samples = e.BytesRecorded / 2;
            double sum = 0;
            for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
            {
                short s = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
                sum += (double)s * s;
            }
            double rms = Math.Sqrt(sum / samples) / 32768.0;
            if (rms < 1e-6) return;
            double db = 20.0 * Math.Log10(rms);
            if (db > ThresholdDbFor(_sensitivity))
                LoudDetected?.Invoke(rms);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_waveIn != null)
            {
                _waveIn.DataAvailable -= OnDataAvailable;
                try { _waveIn.StopRecording(); } catch { }
                try { _waveIn.Dispose(); } catch { }
            }
        }
        catch { }
        _waveIn = null;
        Available = false;
    }
}
