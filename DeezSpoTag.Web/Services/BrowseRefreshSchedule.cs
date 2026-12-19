namespace DeezSpoTag.Web.Services;

/// <summary>
/// Independent deadline for one background browse refresh job. Each content family
/// keeps its own schedule so a failing category refresh cannot postpone the homepage
/// refresh or immediately re-trigger it. Foreground requests and the background
/// worker can update the same schedule, so it is internally synchronized.
/// </summary>
internal sealed class BrowseRefreshSchedule(TimeSpan interval, TimeSpan retry)
{
    private readonly object _lock = new();
    private DateTimeOffset _nextAt = DateTimeOffset.MinValue;

    public bool IsDue(DateTimeOffset now)
    {
        lock (_lock) { return now >= _nextAt; }
    }

    public TimeSpan DelayUntil(DateTimeOffset now)
    {
        lock (_lock) { return _nextAt > now ? _nextAt - now : TimeSpan.Zero; }
    }

    public void MarkSucceeded(DateTimeOffset now)
    {
        lock (_lock) { _nextAt = now + interval; }
    }

    public void MarkFailed(DateTimeOffset now)
    {
        lock (_lock) { _nextAt = now + retry; }
    }

    public void DueNow()
    {
        lock (_lock) { _nextAt = DateTimeOffset.MinValue; }
    }
}
