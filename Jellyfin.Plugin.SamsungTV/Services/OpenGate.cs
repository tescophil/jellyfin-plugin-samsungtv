namespace Jellyfin.Plugin.SamsungTV.Services;

/// <summary>
/// Spaces out the requests to the address every stream starts at. It allows about five in ten seconds from one address and
/// then refuses everything for ten more, so all of them wait for their turn here: streams somebody opens and stream checks
/// alike. Checks leave room for a stream, so opening a channel during a refresh doesn't have to wait long.
/// </summary>
internal sealed class OpenGate
{
    private readonly object _lock = new();
    private readonly Queue<DateTime> _recent = new();
    private DateTime _closedUntil = DateTime.MinValue;
    private int _viewersWaiting;

    /// <summary>Gets the time the limits below are for, with a second to spare.</summary>
    public TimeSpan Window { get; init; } = TimeSpan.FromSeconds(11);

    /// <summary>Gets how many requests may be made in one window.</summary>
    public int Most { get; init; } = 4;

    /// <summary>Gets how many of them stream checks may use.</summary>
    public int MostForChecks { get; init; } = 3;

    /// <summary>Waits for a turn.</summary>
    /// <param name="check">Whether it is for a stream check, which gives way to somebody opening a channel.</param>
    /// <param name="ct">Stops the wait.</param>
    /// <returns>A task that ends when the request may be made.</returns>
    public async Task WaitAsync(bool check, CancellationToken ct)
    {
        if (!check)
        {
            Interlocked.Increment(ref _viewersWaiting);
        }

        try
        {
            while (true)
            {
                TimeSpan wait;
                lock (_lock)
                {
                    var now = DateTime.UtcNow;
                    while (_recent.Count > 0 && now - _recent.Peek() >= Window)
                    {
                        _recent.Dequeue();
                    }

                    var full = _recent.Count >= (check ? MostForChecks : Most);
                    if (_closedUntil <= now && !full && (!check || Volatile.Read(ref _viewersWaiting) == 0))
                    {
                        _recent.Enqueue(now);
                        return;
                    }

                    wait = _closedUntil > now ? _closedUntil - now
                        : full ? _recent.ElementAt(_recent.Count - (check ? MostForChecks : Most)) + Window - now
                        : TimeSpan.FromMilliseconds(250);
                }

                await Task.Delay(wait > TimeSpan.FromMilliseconds(20) ? wait : TimeSpan.FromMilliseconds(20), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!check)
            {
                Interlocked.Decrement(ref _viewersWaiting);
            }
        }
    }

    /// <summary>A request was refused for coming too soon: let nothing through for a while.</summary>
    /// <param name="pause">How long, as far as the answer said.</param>
    public void Close(TimeSpan? pause)
    {
        var time = pause is { } p && p > TimeSpan.Zero && p < TimeSpan.FromMinutes(2) ? p : TimeSpan.FromSeconds(10);
        lock (_lock)
        {
            var until = DateTime.UtcNow + time + TimeSpan.FromSeconds(1);
            _closedUntil = until > _closedUntil ? until : _closedUntil;
        }
    }
}
