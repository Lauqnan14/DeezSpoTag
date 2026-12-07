namespace DeezSpoTag.Web.Services;

/// <summary>
/// Wake-up for <see cref="WatchlistTargetSyncWorker"/> only. Deliberately separate from
/// <c>WatchlistRunSignal</c>: the worker and the Watchlist coordinator must never consume
/// each other's wake-ups, and neither may make the other wait. A request is always also
/// durable in the database, so a missed wake-up only delays work until the worker's next
/// poll instead of losing it.
/// </summary>
public sealed class WatchlistTargetSyncSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Request()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // A wake-up is already pending; the worker will see the durable request.
        }
    }

    /// <returns><c>true</c> when woken by a request, <c>false</c> when the delay elapsed.</returns>
    public async Task<bool> WaitAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        using var wakeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delayTask = Task.Delay(delay, cancellationToken);
        var signalTask = _signal.WaitAsync(wakeCancellation.Token);
        if (await Task.WhenAny(signalTask, delayTask).ConfigureAwait(false) == signalTask)
        {
            return true;
        }

        wakeCancellation.Cancel();
        try
        {
            await signalTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The poll interval won; do not consume a later explicit wake-up.
        }

        return false;
    }
}
