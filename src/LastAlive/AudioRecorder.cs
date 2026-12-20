using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LastAlive;

/// <summary>Records what the default speakers/headset play (game, comms) to a WAV beside the video.</summary>
public sealed class AudioRecorder : IDisposable
{
    WasapiLoopbackCapture? _capture;
    WasapiOut? _silence;
    WaveFileWriter? _writer;
    readonly object _gate = new();
    readonly System.Diagnostics.Stopwatch _clock = new();
    long _written, _first;
    DateTime _lastRow;

    /// <summary>Silence inserted to cover audio that never arrived, and surplus audio removed.</summary>
    public double FilledSeconds { get; private set; }
    public double TrimmedSeconds { get; private set; }
    public string Format { get; private set; } = "";
    public bool KeepAliveFailed { get; private set; }

    public string Path { get; }
    public DateTime? StartUtc { get; private set; }

    public AudioRecorder(string path) { Path = path; }

    public void Start()
    {
        var device = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        _capture = new WasapiLoopbackCapture(device);
        Format = $"{device.FriendlyName}, {_capture.WaveFormat.SampleRate} Hz, {_capture.WaveFormat.Channels} ch";

        // Loopback delivers nothing while the device is silent, which would shift everything after
        // a quiet moment. Playing silence keeps the stream continuous.
        try
        {
            _silence = new WasapiOut(device, AudioClientShareMode.Shared, false, 200);
            _silence.Init(new SilenceProvider(_capture.WaveFormat));
            _silence.Play();
        }
        catch { _silence = null; KeepAliveFailed = true; }

        _writer = new WaveFileWriter(Path, _capture.WaveFormat);
        var format = _capture.WaveFormat;
        int rate = format.AverageBytesPerSecond, block = Math.Max(1, format.BlockAlign);
        long slack = rate * 150L / 1000; // normal delivery jitter
        _capture.DataAvailable += (_, e) =>
        {
            try { Write(e, rate, block, slack); }
            catch (Exception ex) { Failed ??= ex.Message; } // disk full, device gone: keep the app and the video alive
        };
        _capture.RecordingStopped += (_, e) => { if (e.Exception != null) Failed ??= e.Exception.Message; };
        _capture.StartRecording();
    }

    /// <summary>Why audio stopped part way, if it did.</summary>
    public string? Failed { get; private set; }

    void Write(WaveInEventArgs e, int rate, int block, long slack)
    {
            lock (_gate)
            {
                if (_writer == null || e.BytesRecorded == 0) return;
                if (StartUtc == null)
                {
                    StartUtc = DateTime.UtcNow - TimeSpan.FromSeconds((double)e.BytesRecorded / rate);
                    _clock.Restart();
                    _first = e.BytesRecorded;
                }
                // Clips are cut by wall-clock time, so the file has to stay true to the clock:
                // one second of real time must always be one second of file. If audio went missing
                // (device hiccup, silence not delivered), fill the hole; if extra arrived, trim it.
                long shouldHave = (long)(_clock.Elapsed.TotalSeconds * rate) + _first;
                long drift = shouldHave - (_written + e.BytesRecorded);
                int skip = 0;
                if (drift > slack)
                {
                    long pad = drift / block * block;
                    var zeros = new byte[Math.Min(pad, 1 << 20)];
                    for (long left = pad; left > 0; left -= zeros.Length)
                        _writer.Write(zeros, 0, (int)Math.Min(left, zeros.Length));
                    _written += pad;
                    FilledSeconds += (double)pad / rate;
                }
                else if (drift < -slack)
                {
                    skip = (int)Math.Min(-drift / block * block, e.BytesRecorded / block * block);
                    TrimmedSeconds += (double)skip / rate;
                }
                _writer.Write(e.Buffer, skip, e.BytesRecorded - skip);
                _written += e.BytesRecorded - skip;
                var nowUtc = DateTime.UtcNow;
                if ((nowUtc - _lastRow).TotalSeconds >= 1)
                {
                    _lastRow = nowUtc;
                    try { System.IO.File.AppendAllText(Path + ".timing.csv", FormattableString.Invariant($"{nowUtc:O},{(double)_written / rate:0.000},{FilledSeconds:0.000},{TrimmedSeconds:0.000}\n")); } catch { }
                }
            }
    }

    public void Dispose()
    {
        try { _capture?.StopRecording(); } catch { }
        try { _silence?.Stop(); } catch { }
        lock (_gate)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
        try { _capture?.Dispose(); } catch { }
        try { _silence?.Dispose(); } catch { }
    }
}
