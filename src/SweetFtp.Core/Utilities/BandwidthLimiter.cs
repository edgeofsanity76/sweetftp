using System.Diagnostics;

namespace SweetFtp.Core.Utilities;

/// <summary>
/// A token bucket shared by all transfers in one direction. A limit of 0 means unlimited.
/// Thread safe.
/// </summary>
public sealed class BandwidthLimiter
{
    private readonly Lock _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _limit;
    private double _tokens;
    private double _lastRefill;

    public BandwidthLimiter(long bytesPerSecond = 0) => LimitBytesPerSecond = bytesPerSecond;

    public long LimitBytesPerSecond
    {
        get => Interlocked.Read(ref _limit);
        set
        {
            lock (_gate)
            {
                _limit = Math.Max(0, value);
                _tokens = Math.Min(_tokens, _limit);
            }
        }
    }

    public bool IsUnlimited => LimitBytesPerSecond <= 0;

    /// <summary>Waits until <paramref name="bytes"/> may be sent.</summary>
    public async ValueTask WaitAsync(int bytes, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            TimeSpan delay;
            lock (_gate)
            {
                if (_limit <= 0)
                {
                    return;
                }

                var now = _clock.Elapsed.TotalSeconds;
                _tokens = Math.Min(_limit, _tokens + ((now - _lastRefill) * _limit));
                _lastRefill = now;

                // Allow a chunk larger than the bucket to proceed once the bucket is full.
                var needed = Math.Min(bytes, _limit);
                if (_tokens >= needed)
                {
                    _tokens -= bytes;
                    return;
                }

                delay = TimeSpan.FromSeconds((needed - _tokens) / _limit);
            }

            await Task.Delay(delay < TimeSpan.FromMilliseconds(5) ? TimeSpan.FromMilliseconds(5) : delay, cancellationToken).ConfigureAwait(false);
        }
    }
}
