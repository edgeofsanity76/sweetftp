using System.Diagnostics;

namespace SweetFtp.Core.Utilities;

/// <summary>Computes a smoothed transfer speed from cumulative byte counts.</summary>
public sealed class SpeedMeter
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly double _smoothing;
    private long _lastBytes;
    private TimeSpan _lastTime;
    private bool _hasSample;

    public SpeedMeter(double smoothing = 0.3) => _smoothing = smoothing;

    public double BytesPerSecond { get; private set; }

    /// <summary>Records the total bytes transferred so far; returns the smoothed speed.</summary>
    public double Sample(long totalBytes) => Sample(totalBytes, _clock.Elapsed);

    internal double Sample(long totalBytes, TimeSpan now)
    {
        if (!_hasSample)
        {
            _hasSample = true;
            _lastBytes = totalBytes;
            _lastTime = now;
            return BytesPerSecond;
        }

        var seconds = (now - _lastTime).TotalSeconds;
        if (seconds < 0.05)
        {
            return BytesPerSecond;
        }

        var instant = (totalBytes - _lastBytes) / seconds;
        BytesPerSecond = BytesPerSecond <= 0 ? instant : (_smoothing * instant) + ((1 - _smoothing) * BytesPerSecond);
        _lastBytes = totalBytes;
        _lastTime = now;
        return BytesPerSecond;
    }

    public static TimeSpan? EstimateRemaining(long total, long done, double bytesPerSecond)
    {
        if (total <= 0 || bytesPerSecond <= 1 || done >= total)
        {
            return done >= total && total > 0 ? TimeSpan.Zero : null;
        }

        return TimeSpan.FromSeconds((total - done) / bytesPerSecond);
    }
}
