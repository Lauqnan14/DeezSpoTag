namespace DeezSpoTag.Web.Services;

public sealed class MediaServerSoundtrackMonitorService : BackgroundService
{
    private static readonly TimeSpan WeeklyRefreshInterval = TimeSpan.FromDays(7);
    private static readonly TimeSpan NewItemProbeInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SchedulerPollInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan WeeklyFailureRetryDelay = TimeSpan.FromHours(1);
    private const string WeeklyJobKey = "media-server-soundtrack-sync";
    private const string NewItemJobKey = "media-server-soundtrack-new-items";
    private readonly MediaServerSoundtrackService _service;
    private readonly DeezSpoTag.Services.Library.LibraryRepository _repository;
    private readonly DeezSpoTag.Services.Runtime.BackgroundWorkCoordinator _workCoordinator;
    private readonly ILogger<MediaServerSoundtrackMonitorService> _logger;

    public MediaServerSoundtrackMonitorService(
        MediaServerSoundtrackService service,
        DeezSpoTag.Services.Library.LibraryRepository repository,
        DeezSpoTag.Services.Runtime.BackgroundWorkCoordinator workCoordinator,
        ILogger<MediaServerSoundtrackMonitorService> logger)
    {
        _service = service;
        _repository = repository;
        _workCoordinator = workCoordinator;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (await _repository.TryClaimBackgroundJobAsync(WeeklyJobKey, WeeklyRefreshInterval, DateTimeOffset.UtcNow, stoppingToken))
            {
                await RunPassAsync(
                    WeeklyJobKey, WeeklyRefreshInterval, WeeklyFailureRetryDelay,
                    RunWeeklySyncIterationAsync, timeout: null, stoppingToken);
            }
            if (await _repository.TryClaimBackgroundJobAsync(NewItemJobKey, NewItemProbeInterval, DateTimeOffset.UtcNow, stoppingToken))
            {
                await RunPassAsync(
                    NewItemJobKey, NewItemProbeInterval, NewItemProbeInterval,
                    RunNewItemDetectionIterationAsync, NewItemProbeInterval, stoppingToken);
            }
            await Task.Delay(SchedulerPollInterval, stoppingToken);
        }
    }

    /// <summary>
    /// Runs one claimed pass and settles its durable job state from the actual
    /// outcome: success completes the job, failure or cancellation fails it with a
    /// bounded retry delay (settled with a short independent cleanup token so
    /// shutdown cannot strand the row in a claimed state). A failed pass is never
    /// marked successful.
    /// </summary>
    private async Task RunPassAsync(
        string jobKey,
        TimeSpan interval,
        TimeSpan failureRetryDelay,
        Func<CancellationToken, Task<bool>> iteration,
        TimeSpan? timeout,
        CancellationToken stoppingToken)
    {
        var startedUtc = DateTimeOffset.UtcNow;
        var succeeded = false;
        var cancelled = false;
        try
        {
            using var passCts = timeout.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(stoppingToken)
                : null;
            passCts?.CancelAfter(timeout!.Value);
            var passToken = passCts?.Token ?? stoppingToken;
            await _workCoordinator.RunHeavyWorkAsync(
                cancellationToken => iteration(cancellationToken), passToken);
            succeeded = true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Soundtrack monitor pass {JobKey} timed out.", jobKey);
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(ex, "Soundtrack monitor pass {JobKey} failed.", jobKey);
        }

        var elapsed = DateTimeOffset.UtcNow - startedUtc;
        _logger.LogInformation(
            "Soundtrack monitor pass job {JobKey} outcome {Outcome} elapsedMs {ElapsedMs}",
            jobKey, succeeded ? "completed" : cancelled ? "cancelled" : "failed", (long)elapsed.TotalMilliseconds);

        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var settleToken = stoppingToken.IsCancellationRequested ? cleanup.Token : stoppingToken;
        try
        {
            if (succeeded)
            {
                await _repository.CompleteBackgroundJobAsync(jobKey, interval, DateTimeOffset.UtcNow, settleToken);
            }
            else
            {
                await _repository.FailBackgroundJobAsync(
                    jobKey, failureRetryDelay, DateTimeOffset.UtcNow, settleToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(ex, "Could not settle soundtrack monitor job {JobKey}; the claim expires for later recovery.", jobKey);
        }

        if (cancelled)
        {
            throw new OperationCanceledException(stoppingToken);
        }
    }

    private async Task<bool> RunWeeklySyncIterationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _service.RunWeeklyBackgroundSyncAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "Soundtrack monitor run timed out.");
            return false;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(ex, "Soundtrack monitor run failed.");
            return false;
        }
    }

    private async Task<bool> RunNewItemDetectionIterationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _service.DetectAndResolveNewItemsAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "New soundtrack item detection timed out.");
            return false;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(ex, "New soundtrack item detection failed.");
            return false;
        }
    }
}
