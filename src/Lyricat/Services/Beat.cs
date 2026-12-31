using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LyricsStatus.Services;

public sealed record BeatGrid(double Period, double Anchor, double Confidence)
{
    public double Bpm => 60 / Period;
}

public sealed class BeatTracker
{
    const double Fps = 100;
    const int History = 600;
    const double MinBpm = 70, SearchMaxBpm = 180;

    readonly int _hop;
    readonly double[] _env = new double[History];
    int _frames;
    double _lastFrameTime;

    readonly double _b0, _b1, _b2, _a1, _a2;
    double _x1, _x2, _y1, _y2;
    int _inHop;
    double _lowSum, _fullSum, _prevLow, _prevFull;

    double _period;
    double _hintBpm;
    public BeatGrid? Grid { get; private set; }

    public double? TempoHint
    {
        get => Volatile.Read(ref _hintBpm) is > 0 and var v ? v : null;
        set => Volatile.Write(ref _hintBpm, value ?? 0);
    }

    double _maxBpm = DefaultMaxBpm;
    public const double DefaultMaxBpm = 160;

    // Songs faster than this are followed at half speed (or a quarter, and so on).
    public double MaxBpm
    {
        get => Volatile.Read(ref _maxBpm);
        set => Volatile.Write(ref _maxBpm, value);
    }

    public static double Fold(double bpm, double max)
    {
        while (bpm > max) bpm /= 2;
        while (bpm < 60) bpm *= 2;
        return bpm;
    }

    public BeatTracker(int sampleRate)
    {
        _hop = Math.Max(1, (int)Math.Round(sampleRate / Fps));
        var w = 2 * Math.PI * 150 / sampleRate;
        var alpha = Math.Sin(w) / (2 * 0.707);
        var cos = Math.Cos(w);
        var a0 = 1 + alpha;
        _b0 = (1 - cos) / 2 / a0; _b1 = (1 - cos) / a0; _b2 = _b0;
        _a1 = -2 * cos / a0; _a2 = (1 - alpha) / a0;
    }

    public void Process(ReadOnlySpan<float> mono, double endTime, double sampleRate)
    {
        for (var i = 0; i < mono.Length; i++)
        {
            double x = mono[i];
            var y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
            _lowSum += y * y;
            _fullSum += x * x;
            if (++_inHop < _hop) continue;

            var low = Math.Log(_lowSum / _hop + 1e-7);
            var full = Math.Log(_fullSum / _hop + 1e-7);
            var silent = _fullSum / _hop < 1e-7;
            var onset = silent ? 0 : Math.Max(0, low - _prevLow) + 0.5 * Math.Max(0, full - _prevFull);
            _prevLow = low; _prevFull = full;
            _lowSum = _fullSum = 0; _inHop = 0;

            _env[_frames % History] = onset;
            _frames++;
            _lastFrameTime = endTime - (mono.Length - 1 - i) / sampleRate;
            if (_frames % 25 == 0 && _frames >= 300) Analyze();
        }
    }

    public void Reset()
    {
        Array.Clear(_env);
        _frames = 0;
        _period = 0;
        Grid = null;
    }

    void Analyze()
    {
        var n = Math.Min(_frames, History);
        var e = new double[n];
        for (var i = 0; i < n; i++) e[i] = _env[(_frames - n + i) % History];
        var mean = e.Average();
        for (var i = 0; i < n; i++) e[i] = Math.Max(0, e[i] - mean);

        double zero = 0;
        for (var i = 0; i < n; i++) zero += e[i] * e[i];
        if (zero < 1e-9) { Grid = null; return; }

        double confidence;
        if (TempoHint is { } hint)
        {
            _period = 60 / Fold(hint, MaxBpm);
            confidence = 1;
        }
        else if (EstimatePeriod(e, n, zero) is { } estimate)
        {
            (_period, confidence) = estimate;
        }
        else { Grid = null; return; }

        var p = _period * Fps;
        int bestOffset = 0; double bestPhase = -1;
        for (var offset = 0; offset < (int)Math.Ceiling(p); offset++)
        {
            double s = 0; var k = 0;
            for (var pos = n - 1 - offset; pos >= 0; pos = n - 1 - offset - (int)Math.Round(++k * p))
                s += e[pos] * (1 - 0.06 * k);
            if (s > bestPhase) { bestPhase = s; bestOffset = offset; }
        }
        Grid = new BeatGrid(_period, _lastFrameTime - bestOffset / Fps, confidence);
    }

    (double Period, double Confidence)? EstimatePeriod(double[] e, int n, double zero)
    {
        var max = MaxBpm;
        int minLag = (int)(Fps * 60 / Math.Max(SearchMaxBpm, max)), maxLag = (int)Math.Ceiling(Fps * 60 / MinBpm);
        var ac = new double[maxLag + 2];
        for (var lag = minLag - 1; lag <= maxLag + 1; lag++)
        {
            double s = 0;
            for (var i = lag; i < n; i++) s += e[i] * e[i - lag];
            ac[lag] = s / (n - lag);
        }
        int best = -1; double bestScore = 0;
        for (var lag = minLag; lag <= maxLag; lag++)
        {
            if (ac[lag] < ac[lag - 1] || ac[lag] < ac[lag + 1]) continue;
            var bpm = Fps * 60 / lag;
            var weight = Math.Exp(-0.5 * Math.Pow(Math.Log2(bpm / 120) / 0.8, 2));
            if (ac[lag] * weight > bestScore) { bestScore = ac[lag] * weight; best = lag; }
        }
        if (best < 0) return null;

        double l = best, y0 = ac[best - 1], y1 = ac[best], y2 = ac[best + 1];
        var denom = y0 - 2 * y1 + y2;
        if (Math.Abs(denom) > 1e-12) l += 0.5 * (y0 - y2) / denom;
        var period = 60 / Fold(Fps * 60 / l, max);
        var confidence = ac[best] / (zero / n);

        var smoothed = _period > 0 && Math.Abs(period - _period) / _period < 0.06
            ? _period * 0.8 + period * 0.2
            : period;
        return (smoothed, confidence);
    }
}

public sealed class BeatListener : IDisposable
{
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    public static double Now => Clock.Elapsed.TotalSeconds;

    WasapiRecorder? _capture;
    BeatTracker? _tracker;
    float[] _mono = [];
    double _rate;
    int _channels;
    double _quietSince = -1;
    volatile BeatGrid? _grid;
    bool _wanted;
    double? _tempo;

    // With nothing playing Windows sends no audio at all, so an old grid has to expire by itself.
    double _lastSound;
    public BeatGrid? Grid => Now - Volatile.Read(ref _lastSound) < 0.35 ? _grid : null;
    public Loudness Mood { get; } = new();

    public const int Bands = 24;
    public volatile bool WantSpectrum;
    readonly float[] _window = new float[1024];
    volatile float[] _spectrum = new float[Bands];
    double _spectrumAt;
    double _loudest = -30;
    static readonly float[] Silence = new float[Bands];
    public float[] Spectrum => Now - Volatile.Read(ref _spectrumAt) < 0.15 ? _spectrum : Silence;

    // Goertzel on the latest 1024 samples: enough for a few bars, far cheaper than a full FFT.
    void Measure(ReadOnlySpan<float> mono)
    {
        var take = Math.Min(mono.Length, _window.Length);
        Array.Copy(_window, take, _window, 0, _window.Length - take);
        mono[^take..].CopyTo(_window.AsSpan(_window.Length - take));
        if (Now - _spectrumAt < 0.03) return;

        var levels = new float[Bands];
        var decibels = new double[Bands];
        for (var b = 0; b < Bands; b++)
        {
            var frequency = 60 * Math.Pow(8000.0 / 60, b / (Bands - 1.0));
            var k = 2 * Math.Cos(2 * Math.PI * frequency / _rate);
            double s1 = 0, s2 = 0;
            for (var i = 0; i < _window.Length; i++)
            {
                var hann = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (_window.Length - 1));
                var s0 = _window[i] * hann + k * s1 - s2;
                s2 = s1; s1 = s0;
            }
            var magnitude = Math.Sqrt(Math.Max(0, s1 * s1 + s2 * s2 - k * s1 * s2)) / (_window.Length / 4);
            decibels[b] = 20 * Math.Log10(magnitude + 1e-6) + b * 0.7;
        }
        // Measured against the loudest recent bar, which slowly comes down.
        _loudest = Math.Max(-45, Math.Max(_loudest - 0.15, decibels.Max()));
        for (var b = 0; b < Bands; b++)
            levels[b] = (float)Math.Pow(Math.Clamp((decibels[b] - _loudest + 34) / 34, 0, 1), 1.6);
        _spectrum = levels;
        Volatile.Write(ref _spectrumAt, Now);
    }

    public void SetTempo(double? bpm)
    {
        _tempo = bpm;
        if (_tracker is { } t) t.TempoHint = bpm;
    }

    double _maxBpm = BeatTracker.DefaultMaxBpm;

    public void SetMaxBpm(double bpm)
    {
        _maxBpm = bpm;
        if (_tracker is { } t) t.MaxBpm = bpm;
    }
    public BeatGrid? RawGrid => _tracker?.Grid;
    public event Action<string>? Log;
    public event Action? Lost;

    public void Start()
    {
        _wanted = true;
        if (_capture is not null) return;
        try
        {
            var capture = new WasapiRecorderBuilder().WithLoopbackCapture().Build();
            _tracker = null;
            capture.DataAvailable += OnData;
            capture.RecordingStopped += OnStopped;
            _capture = capture;
            capture.StartRecording();
        }
        catch (Exception e)
        {
            _capture = null;
            Log?.Invoke($"Ears: couldn't listen to the audio output ({e.Message}).");
        }
    }

    public void Stop()
    {
        _wanted = false;
        var capture = _capture;
        _capture = null;
        _grid = null;
        if (capture is null) return;
        capture.DataAvailable -= OnData;
        capture.RecordingStopped -= OnStopped;
        try { capture.StopRecording(); } catch (Exception) { }
        capture.Dispose();
    }

    public void Restart()
    {
        if (!_wanted) return;
        Stop();
        Start();
    }

    void OnData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        var tracker = _tracker ?? CreateTracker();
        if (tracker is null) return;
        var channels = _channels;
        var silent = flags.HasFlag(AudioClientBufferFlags.Silent);
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(buffer[..(buffer.Length - buffer.Length % 4)]);
        var frames = samples.Length / channels;
        if (_mono.Length < frames) _mono = new float[frames];
        double peak = 0;
        for (var f = 0; f < frames; f++)
        {
            float sum = 0;
            if (!silent)
                for (var c = 0; c < channels; c++) sum += samples[f * channels + c];
            var v = sum / channels;
            _mono[f] = v;
            if (Math.Abs(v) > peak) peak = Math.Abs(v);
        }
        var now = Now;
        tracker.Process(_mono.AsSpan(0, frames), now, _rate);
        Mood.Add(_mono.AsSpan(0, frames), _rate);
        if (WantSpectrum) Measure(_mono.AsSpan(0, frames));

        if (peak < 0.003) { if (_quietSince < 0) _quietSince = now; }
        else { _quietSince = -1; Volatile.Write(ref _lastSound, now); }
        if (_quietSince >= 0 && now - _quietSince > 2) { tracker.Reset(); _grid = null; return; }

        _grid = tracker.Grid is { Confidence: > 0.25 } g ? g : null;
    }

    BeatTracker? CreateTracker()
    {
        if (_capture?.WaveFormat is not { } format) return null;
        if (format.BitsPerSample != 32 || format.Encoding is not (WaveFormatEncoding.IeeeFloat or WaveFormatEncoding.Extensible))
        {
            Log?.Invoke($"Ears: unsupported audio format ({format}).");
            ThreadPool.QueueUserWorkItem(_ => Stop());
            return null;
        }
        _rate = format.SampleRate;
        _channels = format.Channels;
        return _tracker = new BeatTracker(format.SampleRate) { TempoHint = _tempo, MaxBpm = _maxBpm };
    }

    void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is null) return;
        Log?.Invoke($"Ears: audio capture stopped ({e.Exception.Message}).");
        Lost?.Invoke();
    }

    public void Dispose() => Stop();
}

public sealed class BeatClock
{
    double _period, _next = double.NaN;
    int _offBeats;

    public void Reset() => _next = double.NaN;

    public double? Tick(double now, BeatGrid? grid, double lead, double latency)
    {
        if (grid is null) { _next = double.NaN; return null; }
        var origin = grid.Anchor + latency;

        if (double.IsNaN(_next) || Math.Abs(grid.Period - _period) / _period > 0.04 || now > _next + _period)
        {
            _period = grid.Period;
            _next = origin + Math.Ceiling((now - origin) / _period) * _period;
            _offBeats = 0;
        }
        if (now < _next - lead) return null;

        var beat = _next;
        var error = origin - beat;
        error -= Math.Round(error / grid.Period) * grid.Period;
        if (Math.Abs(error) < 0.25 * _period) { _next += 0.2 * error; _offBeats = 0; }
        else if (++_offBeats >= 4) { _next += error; _offBeats = 0; }
        _period += 0.1 * (grid.Period - _period);
        _next += _period;
        return beat;
    }
}
