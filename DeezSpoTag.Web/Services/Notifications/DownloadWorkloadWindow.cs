namespace DeezSpoTag.Web.Services.Notifications;

/// <summary>
/// Tracks the original start of the current download workload and an independently advancing
/// generation. Later gate evaluations advance the generation without moving the failure window:
/// an early failure stays in the eventual summary, while a stale flush is rejected.
/// </summary>
public sealed class DownloadWorkloadWindow
{
    private readonly object _gate = new();
    private DateTimeOffset? _start;
    private long _generation;

    public void Start(DateTimeOffset now)
    {
        lock (_gate)
        {
            _start ??= now;
            _generation++;
        }
    }

    public (DateTimeOffset Start, long Generation)? Capture()
    {
        lock (_gate)
        {
            return _start is { } start ? (start, _generation) : null;
        }
    }

    public bool TryClose(DateTimeOffset expectedStart, long expectedGeneration)
    {
        lock (_gate)
        {
            if (_start != expectedStart || _generation != expectedGeneration) return false;
            _start = null;
            return true;
        }
    }
}
