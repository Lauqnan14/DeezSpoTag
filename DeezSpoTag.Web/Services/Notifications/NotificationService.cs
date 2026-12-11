using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Services;

namespace DeezSpoTag.Web.Services.Notifications;

/// <summary>
/// Hosted notification dispatcher. Raise/resolve work is persisted as a durable job before it is
/// signalled to the in-process pump; webhook attempts are persisted as delivery rows and processed
/// by a separate loop. Both survive a restart, and neither can block the other.
/// </summary>
public sealed class NotificationService : BackgroundService, INotificationSink
{
    public ValueTask ResolveAsync(string dedupeKey, bool manuallyResolved, string? recoveryTitle = null,
        string? recoveryBody = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dedupeKey))
        {
            return ValueTask.CompletedTask;
        }

        var recovery = string.IsNullOrWhiteSpace(recoveryTitle)
            ? null
            : new NotificationRequest(
                NotificationKinds.ProviderRecovered,
                recoveryTitle,
                recoveryBody ?? string.Empty,
                NotificationSeverity.Info,
                $"{dedupeKey}:recovered");
        return EnqueueAsync(new NotificationWork(null, dedupeKey.Trim(), manuallyResolved, recovery), cancellationToken);
    }

    ValueTask INotificationSink.RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken)
        => EnqueueAsync(new NotificationWork(
            ToRequest(context), null, false, null, null, context.SuppressOutbound), cancellationToken);

    ValueTask INotificationSink.RaiseGroupedAsync(
        NotificationRaiseContext context,
        IReadOnlyList<string> incidentKeys,
        CancellationToken cancellationToken)
        => RaiseGroupedAsync(ToRequest(context), incidentKeys, cancellationToken);

    private static NotificationRequest ToRequest(NotificationRaiseContext context)
        => new(
            context.Kind,
            context.Title,
            context.Body,
            Enum.TryParse<NotificationSeverity>(context.Severity, ignoreCase: true, out var parsed)
                ? parsed
                : NotificationSeverity.Info,
            context.DedupeKey,
            context.EntityType,
            context.EntityId,
            context.Link,
            context.SuppressGenreRecap,
            SourceItems: null,
            Platform: context.Platform);

    /// <summary>
    /// Persists a grouped summary and cancels only the still-safe outbound deliveries of its
    /// individual incidents. Messages already submitted or with an uncertain outcome are kept.
    /// </summary>
    public ValueTask RaiseGroupedAsync(
        NotificationRequest request,
        IReadOnlyList<string> incidentKeys,
        CancellationToken cancellationToken = default)
        => RaiseGroupedAsync(request, incidentKeys, suppressOutbound: false, cancellationToken);

    private ValueTask RaiseGroupedAsync(
        NotificationRequest request,
        IReadOnlyList<string> incidentKeys,
        bool suppressOutbound,
        CancellationToken cancellationToken = default)
    {
        if (!NotificationKinds.IsKnown(request.Kind))
        {
            return ValueTask.CompletedTask;
        }

        return EnqueueAsync(new NotificationWork(
            request, null, false, null, incidentKeys.ToArray(), suppressOutbound), cancellationToken);
    }

    private static readonly TimeSpan WebhookRetryWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan MaximumRetryInterval = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan[] JobRetryDelays = [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30)
    ];

    /// <summary>The named HttpClient used for outbound notification webhooks.</summary>
    public const string WebhookHttpClientName = "NotificationWebhook";

    internal sealed record NotificationWork(
        NotificationRequest? Raise,
        string? ResolveKey,
        bool ManuallyResolved,
        NotificationRequest? Recovery,
        IReadOnlyList<string>? IncidentKeys = null,
        bool SuppressOutbound = false,
        ApiSummaryContext? ApiSummary = null,
        string? ConfirmOutagePlatform = null,
        string? ConfirmOutageProviderId = null);

    internal sealed record ApiSummaryContext(bool InApp, bool Outbound, string? ProtectedDestination);

    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly SemaphoreSlim _acceptanceGate = new(1, 1);
    private volatile bool _accepting = true;
    private readonly SemaphoreSlim _jobWake = new(0, 1);
    private readonly SemaphoreSlim _webhookWake = new(0, 1);
    private readonly string _leaseOwner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
    private readonly NotificationStore _store;
    private readonly PersonalGenreStore? _genreStore;
    private readonly NotificationWebhookSender _sender;
    private readonly IDeezSpoTagListener _events;
    private readonly ILogger<NotificationService> _logger;
    private readonly TimeProvider _clock;
    private readonly Func<string, CancellationToken, Task>? _providerOutageProbe;
    private readonly Func<CancellationToken, Task>? _providerConfirmationReconciler;
    public NotificationService(
        NotificationStore store,
        IHttpClientFactory httpClientFactory,
        IDeezSpoTagListener events,
        ILogger<NotificationService> logger,
        TimeProvider? clock = null,
        PersonalGenreStore? genreStore = null,
        Func<string, CancellationToken, Task>? providerOutageProbe = null,
        Func<CancellationToken, Task>? providerConfirmationReconciler = null)
    {
        _store = store;
        _genreStore = genreStore;
        _sender = new NotificationWebhookSender(httpClientFactory, logger);
        _events = events;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _providerOutageProbe = providerOutageProbe;
        _providerConfirmationReconciler = providerConfirmationReconciler;
    }

    /// <summary>
    /// Persists the single bounded confirmation probe for a suspected provider outage, or
    /// for the end of a recovery candidate's stability period. The existing job pump claims
    /// it at its due time and invokes the injected provider probe, which records a fresh
    /// health observation instead of announcing on elapsed time alone. Enqueues are
    /// idempotent by (platform, provider, due), so registry retries, the periodic
    /// reconciler and concurrent workers coalesce to one durable job.
    /// </summary>
    public ValueTask ScheduleProviderOutageConfirmationAsync(
        string platform,
        string providerId,
        DateTimeOffset dueUtc,
        CancellationToken cancellationToken = default)
        => EnqueueAsync(
            new NotificationWork(null, null, false, null, ConfirmOutagePlatform: platform, ConfirmOutageProviderId: providerId),
            cancellationToken,
            dueUtc);

    private async ValueTask EnqueueAsync(NotificationWork work, CancellationToken cancellationToken, DateTimeOffset? dueUtc)
    {
        await _acceptanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_accepting)
                throw new NotificationPersistenceException();
            var payload = JsonSerializer.Serialize(work, _jsonOptions);
            var kind = work.ConfirmOutagePlatform is { } platform
                ? $"provider-outage-confirmation:{platform}:{work.ConfirmOutageProviderId ?? string.Empty}"
                : work.Raise?.Kind ?? "resolve";
            // Confirmations are enqueued idempotently by (platform, provider, due): the
            // registry, its startup/periodic reconciler, retries and concurrent workers may
            // all attempt the same confirmation, and exactly one durable job must result.
            var deterministicId = work.ConfirmOutagePlatform is { } confirmPlatform && dueUtc is { } due
                ? ConfirmationJobId(confirmPlatform, work.ConfirmOutageProviderId ?? string.Empty, due)
                : null;
            await _store.EnqueueJobAsync(kind, payload, cancellationToken, dueUtc, deterministicId).ConfigureAwait(false);
            Release(_jobWake);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or NotificationPersistenceException))
        {
            _logger.LogWarning("Could not persist notification work ({ErrorType}).", ex.GetType().Name);
            throw new NotificationPersistenceException();
        }
        finally
        {
            _acceptanceGate.Release();
        }
    }

    public void NotifyChanged() => _events.Send("notificationsChanged", new { });

    /// <summary>Reading helper for producers that fold their incidents into one summary.</summary>
    public Task<IReadOnlyList<string>> GetRaisedKeysAsync(
        IReadOnlyList<string> kinds, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken = default)
        => _store.GetRaisedKeysAsync(kinds, since, until, cancellationToken);

    /// <summary>Wakes the delivery loop after a manual retry from the settings page.</summary>
    public void WakeDelivery() => Release(_webhookWake);

    public ValueTask RaiseAsync(NotificationRequest request, CancellationToken cancellationToken = default)
    {
        if (!NotificationKinds.IsKnown(request.Kind))
        {
            return ValueTask.CompletedTask;
        }

        return EnqueueAsync(new NotificationWork(request, null, false, null), cancellationToken);
    }

    internal static string ConfirmationJobId(string platform, string providerId, DateTimeOffset dueUtc)
    {
        var identity = $"{platform}|{providerId}|{dueUtc.ToUniversalTime():O}";
        return "pconfirm-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
    }

    private async ValueTask EnqueueAsync(NotificationWork work, CancellationToken cancellationToken)
    {
        if (work.Raise is not null && !NotificationKinds.IsKnown(work.Raise.Kind))
        {
            return;
        }

        await EnqueueAsync(work, cancellationToken, dueUtc: null).ConfigureAwait(false);
    }

    private static void Release(SemaphoreSlim semaphore)
    {
        if (semaphore.CurrentCount == 0)
        {
            try { semaphore.Release(); }
            catch (SemaphoreFullException) { /* Another producer already signalled. */ }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _accepting = false;
        try
        {
            await _acceptanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            _acceptanceGate.Release();
        }
        finally
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Closes an open incident. When the condition cleared on its own the recovery is announced;
    /// when the user acted on it themselves it is closed silently.
    /// </summary>
    public async Task ResolveIncidentAsync(
        string dedupeKey,
        bool manuallyResolved,
        NotificationRequest? recovery = null)
    {
        var result = await _store.ApplyWorkAsync(new(null, dedupeKey, manuallyResolved, recovery)).ConfigureAwait(false);
        PublishCommitted(result);
    }

    public Task<bool> SendWebhookTestAsync(string url, CancellationToken cancellationToken)
        => SendWebhookTestAsync(url, cancellationToken, preferences: null);

    public async Task<bool> SendWebhookTestAsync(
        string url,
        CancellationToken cancellationToken,
        NotificationPreferences? preferences)
        => (await SendProviderTestAsync(url, preferences, cancellationToken).ConfigureAwait(false)).Accepted;

    public async Task<NotificationSendResult> SendProviderTestAsync(
        string url, NotificationPreferences? preferences, CancellationToken cancellationToken)
    {
        var probe = new NotificationEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = NotificationKinds.RunCompleted,
            DedupeKey = "test",
            Title = "DeezSpoTag test notification",
            Body = "If you can read this, the webhook is configured correctly."
        };
        var transport = preferences ?? await _store.LoadPreferencesAsync().ConfigureAwait(false);
        var key = transport.ResolvedProvider == NotificationTransportProvider.OpenWa
            ? TryReadOpenWaKey(transport.ProtectedOpenWaApiKey) : null;
        if (transport.ResolvedProvider == NotificationTransportProvider.OpenWa
            && (key is null || string.IsNullOrWhiteSpace(transport.OpenWaChatId)))
        {
            var reason = transport.ProtectedOpenWaApiKey is not null && key is null
                ? "The saved OpenWA API key cannot be read. Enter a replacement API key first."
                : "Configure an OpenWA API key and chat destination first.";
            return new(NotificationSendOutcome.PermanentFailure, Reason: reason);
        }
        if (await _store.QueueTestIfQuietAsync(probe, transport, url, cancellationToken).ConfigureAwait(false) is { } resume)
        {
            WakeDelivery();
            return new(NotificationSendOutcome.Accepted, QueuedUntilUtc: resume);
        }
        if (transport.ResolvedProvider != NotificationTransportProvider.OpenWa)
            return await _sender.PostEntryAsync(url, probe, transport, cancellationToken).ConfigureAwait(false);
        var payload = NotificationTransportAdapter.BuildOpenWaPayloads(probe, transport.OpenWaChatId).Single();
        return await _sender.PostAsync(url, payload, probe.Id, cancellationToken, key).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.WhenAll(
                ProcessNotificationsAsync(stoppingToken),
                DeliverWebhooksAsync(stoppingToken),
                MaintainIncidentsAsync(stoppingToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task ProcessNotificationsAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var jobs = await _store.ClaimJobsAsync(1, NotificationStore.JobLease, _leaseOwner, stoppingToken).ConfigureAwait(false);
                foreach (var job in jobs)
                {
                    await ProcessJobAsync(job, stoppingToken).ConfigureAwait(false);
                }

                if (jobs.Count == 0)
                {
                    await _jobWake.WaitAsync(TimeSpan.FromMilliseconds(250), stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Notification dispatch cycle failed; pending work is retained.");
                try { await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
    }

    private async Task ProcessJobAsync(NotificationStore.JobRow job, CancellationToken cancellationToken)
    {
        try
        {
            var work = JsonSerializer.Deserialize<NotificationWork>(job.PayloadJson, _jsonOptions)
                ?? throw new JsonException("Missing notification work.");

            // Outage confirmations only produce a fresh bounded health observation through the
            // injected probe; the registry state machine decides whether that observation
            // matures an alert. Elapsed time alone never announces anything, and a missing
            // probe (hosts without provider registries) simply consumes the job.
            if (work.ConfirmOutagePlatform is { } confirmPlatform)
            {
                if (_providerOutageProbe is not null)
                    await _providerOutageProbe(confirmPlatform, cancellationToken).ConfigureAwait(false);
                await _store.ApplyJobAsync(job, _leaseOwner,
                    new NotificationWork(null, null, false, null), cancellationToken).ConfigureAwait(false);
                return;
            }

            // The ordinary-run genre recap has its own channel preferences. Schedule its
            // durable job before committing the run-completed job so a crash at this seam
            // cannot lose the recap: the uncommitted run job is retried and the dedupe key
            // coalesces the repeated attempt.
            if (work.Raise is { } runCompleted
                && string.Equals(runCompleted.Kind, NotificationKinds.RunCompleted, StringComparison.Ordinal)
                && !runCompleted.SuppressGenreRecap)
            {
                await RaiseGenreCompletionSummaryAsync(cancellationToken).ConfigureAwait(false);
            }

            var result = await _store.ApplyJobAsync(job, _leaseOwner, work, cancellationToken).ConfigureAwait(false);
            PublishCommitted(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Leave the job claimed; recovery returns it to the pending set on restart.
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Notification dispatch failed ({ErrorType}); the job was retained.", ex.GetType().Name);
            var attempts = job.Attempts + 1;
            var delay = ex is JsonException ? (TimeSpan?)null : JobRetryDelays[Math.Min(attempts, JobRetryDelays.Length) - 1];
            await _store.FailJobAsync(job.Id, _leaseOwner, attempts, delay, "Notification dispatch failed.").ConfigureAwait(false);
        }
    }

    ValueTask INotificationSink.RaiseGenreBatchAsync(
        string jobId,
        int batchNumber,
        int batchCount,
        IReadOnlyList<string> signatures,
        CancellationToken cancellationToken)
        => new ValueTask(RaiseGenreBatchAsync(jobId, batchNumber, batchCount, signatures, cancellationToken));

    /// <summary>
    /// One grouped review notification per completed Enhancement batch, built only from
    /// pending proposals that were actually encountered in that batch. It never changes
    /// review state, taxonomy or file tags.
    /// </summary>
    public async Task RaiseGenreBatchAsync(
        string jobId,
        int batchNumber,
        int batchCount,
        IReadOnlyList<string> signatures,
        CancellationToken cancellationToken = default)
    {
        if (_genreStore is null || signatures.Count == 0) return;
        var wanted = signatures.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending = (await _genreStore.GetCompositeProposalsAsync("pending", cancellationToken).ConfigureAwait(false))
            .Where(item => wanted.Contains(item.Signature))
            .OrderBy(item => item.Signature, StringComparer.Ordinal)
            .ToArray();
        if (pending.Length == 0) return;

        await RaiseGenreSummaryAsync(
            pending,
            $"DeezSpoTag — Enhancement batch {batchNumber} of {batchCount}: {pending.Length} genre/style value{(pending.Length == 1 ? string.Empty : "s")} need review",
            $"genre_review_required:enhancement:{jobId}:batch:{batchNumber}/{batchCount}",
            cancellationToken).ConfigureAwait(false);
    }

    private const string GenreReviewRelativeLink = "/AutoTag?tab=autotag-genre-intelligence-panel";

    /// <summary>
    /// Completion-based recap for supported runs that are not library-wide Enhancement
    /// (those are announced per batch). Preserves the original summary identity.
    /// </summary>
    internal async Task RaiseGenreCompletionSummaryAsync(CancellationToken cancellationToken)
    {
        if (_genreStore is null) return;
        var pending = (await _genreStore.GetCompositeProposalsAsync("pending", cancellationToken).ConfigureAwait(false))
            .OrderBy(item => item.Signature, StringComparer.Ordinal).ToArray();
        if (pending.Length == 0) return;

        var identity = string.Join("|", pending.Select(item => $"{item.Kind}:{item.Signature}"));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
        await RaiseGenreSummaryAsync(
            pending,
            $"{pending.Length} genre/style value{(pending.Length == 1 ? string.Empty : "s")} need your attention",
            $"genre_review_required:pending:{hash}",
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the in-app notification with the relative review route and a plain review
    /// instruction for outbound recipients. No application URL is needed to send a genre
    /// summary: OpenWA carries the findings themselves, while in-app navigation stays relative.
    /// Channel preferences and delivery-time review filtering stay in the existing store path.
    /// </summary>
    private async Task RaiseGenreSummaryAsync(
        IReadOnlyList<PersonalGenreCompositeProposal> ordered,
        string title,
        string dedupeKey,
        CancellationToken cancellationToken)
    {
        var lines = ordered.Select(item =>
        {
            var fields = item.Fields is { Count: > 0 } ? string.Join("/", item.Fields) : "Genre/Style";
            var kind = string.Equals(item.Kind, "unknown", StringComparison.OrdinalIgnoreCase)
                ? "unrecognised value awaiting classification"
                : "combined value awaiting review";
            return $"• **{item.RawValue}** — {kind} ({fields})";
        });
        await RaiseGroupedAsync(new NotificationRequest(
            NotificationKinds.GenreReviewRequired,
            title,
            string.Join("\n", lines) + "\n\nReview these values in DeezSpoTag → Genre Intelligence.",
            NotificationSeverity.Info,
            dedupeKey,
            "genre-review",
            string.Join(",", ordered.Select(item => item.Signature)),
            GenreReviewRelativeLink),
            [],
            cancellationToken).ConfigureAwait(false);
    }

    private async Task MaintainIncidentsAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _store.CloseStaleIncidentsAsync().ConfigureAwait(false);
                await _store.PruneFinishedDeliveriesAsync().ConfigureAwait(false);
                // Re-drive any provider confirmation whose due marker was persisted but whose
                // durable job never landed (crash or failed enqueue between the two writes).
                // Runs immediately on startup and then with this maintenance loop; the store
                // deduplicates confirmation jobs, so repeated cycles cannot duplicate work.
                if (_providerConfirmationReconciler is not null)
                    await _providerConfirmationReconciler(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Stale incident sweep failed; it will be retried.");
            }

            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private void PublishCommitted(NotificationStore.DispatchResult? result)
    {
        if (result is null)
            return;

        var added = result.Added;
        var entry = added.Entry;

        if (result.InApp)
        {
            try
            {
                if (entry.EntityType == "public-api" && entry.SourceItems is { Count: > 0 } sources)
                {
                    _events.Send("summaryToast", new
                    {
                        message = entry.Title,
                        type = entry.Kind == NotificationKinds.ProviderRecovered ? "success" : "warning",
                        summary = new { id = entry.Id, items = sources.Select(source =>
                            new { label = source.Title, detail = source.Body, href = string.Empty }).ToArray() }
                    });
                }
                _events.Send(added.IsNewIncident ? "notificationRaised" : "notificationsChanged", new
                {
                    entry.Id,
                    entry.Kind,
                    severity = entry.Severity.ToString(),
                    entry.Title,
                    entry.Body,
                    entry.Link,
                    entry.OccurrenceCount,
                    unreadCount = added.UnreadCount
                });
            }
            catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                _logger.LogDebug(ex, "Failed pushing in-app notification.");
            }
        }

        if (entry.WebhookPending) Release(_webhookWake);
    }

    private async Task DeliverWebhooksAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileHeldApiAsync().ConfigureAwait(false);
                var pending = await _store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, _leaseOwner, stoppingToken).ConfigureAwait(false);
                foreach (var row in pending)
                {
                    await ProcessDeliveryAsync(row, stoppingToken).ConfigureAwait(false);
                }
                if (pending.Count > 0)
                    continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning("Notification outbound delivery could not complete ({ErrorType}); pending work is retained.",
                    ex.GetType().Name);
            }

            try
            {
                var due = await _store.GetNextDeliveryDueAsync(stoppingToken).ConfigureAwait(false);
                var delay = due is { } next
                    ? TimeSpan.FromSeconds(Math.Clamp((next - _clock.GetUtcNow()).TotalSeconds, 0.1, 30))
                    : TimeSpan.FromSeconds(30);
                using var timer = new CancellationTokenSource(delay, _clock);
                using var wakeOrDue = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, stoppingToken);
                try { await _webhookWake.WaitAsync(wakeOrDue.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (timer.IsCancellationRequested && !stoppingToken.IsCancellationRequested) { }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                _logger.LogWarning("Could not read the next notification delivery time ({ErrorType}).", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(2), _clock, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Rebuilds held API outbound work when quiet hours end. The store rechecks genuinely held
    /// originals and consumes them in the same transaction that records their replacement;
    /// resolved warnings and recoveries without a submitted warning are discarded, and only
    /// unresolved originals are summarised once under a stable, provenance-based identity.
    /// </summary>
    private Task ReconcileHeldApiAsync()
        => _store.ReconcileHeldApiAsync(BuildHeldApiPlan);

    private static NotificationStore.ReconcilePlan BuildHeldApiPlan(
        IReadOnlyList<NotificationStore.HeldApiIncident> held,
        IReadOnlyCollection<string> submittedWarnings,
        NotificationPreferences preferences)
    {
        var cancelIds = new List<string>();
        var warnings = new Dictionary<string, NotificationStore.HeldApiIncident>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in held)
        {
            var isWarning = item.Entry.Kind is NotificationKinds.VerificationRequired or NotificationKinds.ProviderUnhealthy;
            if (!isWarning)
            {
                var suffix = item.Entry.DedupeKey.Split(':').Last();
                if (!submittedWarnings.Any(key => key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
                    cancelIds.Add(item.Delivery.Id);
                continue;
            }

            if (!item.Entry.IsOpen)
            {
                cancelIds.Add(item.Delivery.Id);
                continue;
            }

            if (warnings.TryGetValue(item.Entry.DedupeKey, out var first))
            {
                if (item.Delivery.CreatedUtc >= first.Delivery.CreatedUtc) cancelIds.Add(item.Delivery.Id);
                else { cancelIds.Add(first.Delivery.Id); warnings[item.Entry.DedupeKey] = item; }
            }
            else
            {
                warnings.Add(item.Entry.DedupeKey, item);
            }
        }

        if (warnings.Count == 0)
            return new(cancelIds, Array.Empty<NotificationStore.ReconcileSummaryGroup>());

        var summaries = new List<NotificationStore.ReconcileSummaryGroup>();
        foreach (var group in warnings.Values.GroupBy(DestinationKey, StringComparer.Ordinal))
        {
            var items = group.OrderBy(item => item.Entry.Title, StringComparer.Ordinal).ToArray();
            var identities = items.Select(item => $"{item.Entry.Id}:{item.Entry.DedupeKey}")
                .OrderBy(value => value, StringComparer.Ordinal);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", identities))))[..16];
            var body = string.Join("\n", items.Select(item => $"• {item.Entry.Title} — {item.Entry.Body}"));
            var first = items[0];
            summaries.Add(new NotificationStore.ReconcileSummaryGroup(
                $"{items.Length} public API provider{(items.Length == 1 ? string.Empty : "s")} still need attention",
                body,
                $"verification_required:api-held:{hash}",
                hash,
                items.Select(item => item.Entry.DedupeKey).ToArray(),
                items.Select(item => item.Delivery.Id).ToArray(),
                first.ProtectedDestination,
                first.Destination,
                Webhook: true,
                SourceItems: items.Select(item => new NotificationIncidentSnapshot(
                    item.Entry.DedupeKey, item.Entry.Title, item.Entry.Body, item.Entry.Kind, item.Entry.Id)).ToArray()));
        }

        return new(cancelIds, summaries);
    }

    private static string DestinationKey(NotificationStore.HeldApiIncident item)
        => item.Destination is { } destination
            ? string.Join('|', destination.Url, (int)destination.Provider,
                destination.ProtectedApiKey ?? string.Empty, destination.OpenWaChatId ?? string.Empty,
                (int)(destination.AppriseMode ?? ApprisePayloadMode.UniversalCompatibility))
            : $"none:{item.Entry.Id}";

    private async Task ProcessDeliveryAsync(NotificationStore.DeliveryRow row, CancellationToken cancellationToken)
    {
        if (string.Equals(row.Kind, NotificationKinds.GenreReviewRequired, StringComparison.OrdinalIgnoreCase)
            && _genreStore is not null)
        {
            var entry = await _store.GetEntryAsync(row.EntryId, cancellationToken).ConfigureAwait(false);
            var signatures = (entry?.EntityId ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var pending = await _genreStore.GetCompositeProposalsAsync("pending", cancellationToken).ConfigureAwait(false);
            if (signatures.Count == 0 || !pending.Any(item => signatures.Contains(item.Signature)))
            {
                await _store.CancelDeliveryRowsAsync(
                    [row.Id], "All reviewed genre findings were resolved before delivery.", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
        }

        if (!await _store.RecordSendStartedAsync(row.Id, _leaseOwner, _clock.GetUtcNow(), markStarted: false).ConfigureAwait(false))
            return;
        var destination = _store.ReadDeliveryDestination(row);
        var isOpenWa = destination?.Provider == NotificationTransportProvider.OpenWa;
        var key = isOpenWa ? TryReadOpenWaKey(destination?.ProtectedApiKey) : null;
        if (destination is null || (isOpenWa && key is null))
        {
            // Name the exact configuration problem in the delivery history; no HTTP request is
            // attempted and the row dead-letters instead of retrying a broken credential.
            var configurationReason = destination is null
                ? "Delivery destination is unavailable or unreadable. Review the saved notification destination."
                : destination.ProtectedApiKey is null
                    ? "OpenWA API key is missing. Save a valid API key, then retry or reassign this delivery."
                    : "Saved OpenWA API key cannot be read. Replace the API key, then retry or reassign this delivery.";
            await _store.RecordWebhookAttemptAsync(row.Id, false, null, _leaseOwner,
                configurationReason, duplicateRisk: row.DuplicateRisk).ConfigureAwait(false);
            return;
        }

        // A generated API summary must reflect current provider state, not the state at grouping
        // time. Revalidate before any outbound attempt; the store cancels or rebuilds atomically.
        var revalidation = await _store.RevalidateGeneratedSummaryAsync(row, _leaseOwner, cancellationToken)
            .ConfigureAwait(false);
        if (revalidation.Cancelled) return;
        var payloadJson = revalidation.PayloadJson ?? row.PayloadJson;

        var now = _clock.GetUtcNow();
        var retryStart = row.FirstAttemptUtc ?? (row.DuplicateRisk ? row.CreatedUtc : now);
        if (now >= retryStart + WebhookRetryWindow)
        {
            await _store.RecordWebhookAttemptAsync(row.Id, false, null, _leaseOwner,
                "The 24-hour retry window expired. Review before retrying.", clock: _clock,
                duplicateRisk: row.DuplicateRisk).ConfigureAwait(false);
            return;
        }

        var parts = isOpenWa ? JsonSerializer.Deserialize<string[]>(payloadJson) : [payloadJson];
        if (parts is null || row.AcceptedParts >= parts.Length)
        {
            await _store.RecordWebhookAttemptAsync(row.Id, false, null, _leaseOwner,
                "Stored delivery payload is invalid.", duplicateRisk: row.DuplicateRisk).ConfigureAwait(false);
            return;
        }

        if (!await _store.RecordSendStartedAsync(row.Id, _leaseOwner, now).ConfigureAwait(false))
            return;
        var requestKey = isOpenWa ? $"{row.Id}-{row.AcceptedParts + 1}" : row.Id;
        var result = await _sender.PostAsync(destination.Url, parts[row.AcceptedParts], requestKey, cancellationToken, key)
            .ConfigureAwait(false);
        now = _clock.GetUtcNow();
        var delay = ResolveRetryDelay(row.Attempts, retryStart, now, result, Random.Shared.NextDouble());
        var risk = !result.Accepted && (row.DuplicateRisk
            || result.Outcome == NotificationSendOutcome.Uncertain
            || result.Outcome == NotificationSendOutcome.TransientFailure && result.HttpStatus != 429);
        var reason = !result.Hold && delay is null
            && result.Outcome is NotificationSendOutcome.TransientFailure or NotificationSendOutcome.Uncertain
            ? $"{result.Reason} No further retry fits in the 24-hour window."
            : result.Reason;
        await _store.RecordWebhookAttemptAsync(row.Id, result.Accepted && row.AcceptedParts + 1 == parts.Length,
            delay, _leaseOwner, reason, _clock, risk,
            partAccepted: isOpenWa && result.Accepted, acceptanceId: result.AcceptanceId, httpStatus: result.HttpStatus)
            .ConfigureAwait(false);
    }

    private string? TryReadOpenWaKey(string? protectedKey)
        => _store.TryReadOpenWaApiKey(protectedKey);

    internal static TimeSpan? ResolveRetryDelay(
        int previousAttempts, DateTimeOffset created, DateTimeOffset now, NotificationSendResult result, double jitter)
    {
        if (result.Hold || result.Outcome is not (NotificationSendOutcome.TransientFailure or NotificationSendOutcome.Uncertain))
            return null;

        var seconds = Math.Min(MaximumRetryInterval.TotalSeconds,
            5 * Math.Pow(2, Math.Clamp(previousAttempts, 0, 10)) * (1 + 0.2 * jitter));
        var delay = TimeSpan.FromSeconds(seconds);
        if (result.RetryAfter is { } retryAfter && retryAfter > delay)
            delay = retryAfter;
        return delay < created + WebhookRetryWindow - now ? delay : null;
    }
}
