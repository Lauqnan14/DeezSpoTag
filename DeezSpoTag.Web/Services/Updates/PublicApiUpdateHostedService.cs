namespace DeezSpoTag.Web.Services.Updates;

/// <summary>
/// Periodically refreshes the public API update check and, when the administrator
/// opted in, applies data-only updates. The first pass runs after startup grace;
/// the cadence matches the app-version checker (6 hours). Actual outbound-call
/// budgeting lives in <see cref="PublicApiUpdateService"/>.
/// </summary>
public sealed class PublicApiUpdateHostedService : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromHours(6);

    private readonly PublicApiUpdateService _updateService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PublicApiUpdateHostedService> _logger;
    private readonly DeezSpoTag.Services.Runtime.BackgroundWorkCoordinator _workCoordinator;

    public PublicApiUpdateHostedService(
        PublicApiUpdateService updateService,
        IConfiguration configuration,
        ILogger<PublicApiUpdateHostedService> logger,
        DeezSpoTag.Services.Runtime.BackgroundWorkCoordinator workCoordinator)
    {
        _updateService = updateService;
        _configuration = configuration;
        _logger = logger;
        _workCoordinator = workCoordinator;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!BackgroundAutomationPolicy.IsEnabled(_configuration, "PublicApiUpdateCheck"))
        {
            return;
        }

        try
        {
            await _workCoordinator.WaitForStartupGraceAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(PollInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshAsync(stoppingToken);
            if (!await SafeWaitForNextTickAsync(timer, stoppingToken))
            {
                return;
            }
        }
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _workCoordinator.RunHeavyWorkAsync(async token =>
            {
                await _updateService.CheckAsync(force: false, token);
                await _updateService.AutoUpdateOnceAsync(token);
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(ex, "Background public API update pass failed.");
        }
    }

    private static async Task<bool> SafeWaitForNextTickAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
