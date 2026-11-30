using System.Text.Json;
using DeezSpoTag.Services.Download.Shared.Models;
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
        => RaiseAsync(new NotificationRequest(
            context.Kind,
            context.Title,
            context.Body,
            Enum.TryParse<NotificationSeverity>(context.Severity, ignoreCase: true, out var parsed)
                ? parsed
                : NotificationSeverity.Info,
            context.DedupeKey,
            context.EntityType,
            context.EntityId,
            context.Link), cancellationToken);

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
        NotificationRequest? Recovery);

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
    private readonly NotificationWebhookSender _sender;
    private readonly IDeezSpoTagListener _events;
    private readonly ILogger<NotificationService> _logger;
    private readonly TimeProvider _clock;
    private readonly object _summaryGate = new();
    private readonly Dictionary<string, PendingSummary> _pendingSummaries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _currentBatchKeys = new(StringComparer.Ordinal);
    private static readonly TimeSpan PublicApiWindow = TimeSpan.FromSeconds(5);

    private sealed class PendingSummary
    {
        public required string Key { get; init; }
        public DateTimeOffset Due { get; init; }
        public Dictionary<string, string> Items { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public NotificationService(
        NotificationStore store,
        IHttpClientFactory httpClientFactory,
        IDeezSpoTagListener events,
        ILogger<NotificationService> logger,
        TimeProvider? clock = null)
    {
        _store = store;
        _sender = new NotificationWebhookSender(httpClientFactory, logger);
        _events = events;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public void NotifyChanged() => _events.Send("notificationsChanged", new { });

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

    private async ValueTask EnqueueAsync(NotificationWork work, CancellationToken cancellationToken)
    {
        await _acceptanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_accepting)
                throw new NotificationPersistenceException();
            var payload = JsonSerializer.Serialize(work, _jsonOptions);
            await _store.EnqueueJobAsync(
                work.Raise?.Kind ?? "resolve", payload, cancellationToken).ConfigureAwait(false);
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
            return new(NotificationSendOutcome.PermanentFailure, Reason: "Configure an OpenWA API key and chat destination first.");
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
                MaintainIncidentsAsync(stoppingToken),
                FlushSummariesAsync(stoppingToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task FlushSummariesAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            DateTimeOffset? due;
            lock (_summaryGate)
            {
                due = _pendingSummaries.Values.Count == 0
                    ? null
                    : _pendingSummaries.Values.Min(entry => entry.Due);
            }

            try { await Task.Delay(TimeSpan.FromMilliseconds(100), stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }

            if (due is null) continue;

            foreach (var key in TakeDueSummaryKeys())
            {
                PublishSummary(key);
            }
        }
    }

    private string[] TakeDueSummaryKeys()
    {
        lock (_summaryGate)
        {
            var now = _clock.GetUtcNow();
            return _pendingSummaries
                .Where(entry => entry.Value.Due <= now)
                .Select(entry => entry.Key)
                .ToArray();
        }
    }

    private void PublishSummary(string key)
        => PublishSummary(key, null);

    private void PublishSummary(string key, PendingSummary? expired)
    {
        PendingSummary? summary = expired;
        if (summary is null)
        {
            lock (_summaryGate)
            {
                if (!_pendingSummaries.Remove(key, out summary)) return;
                foreach (var pair in _currentBatchKeys.Where(pair => pair.Value == key).ToList())
                    _currentBatchKeys.Remove(pair.Key);
            }
        }
        else
        {
            lock (_summaryGate)
            {
                if (_currentBatchKeys.TryGetValue(key, out var currentKey) && currentKey == summary.Key)
                    _currentBatchKeys.Remove(key);
            }
        }

        var items = summary.Items
            .OrderBy(pair => pair.Value, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new { label = pair.Key, detail = pair.Value, href = string.Empty })
            .ToArray();
        var problems = summary.Key.StartsWith("public-api-problems", StringComparison.Ordinal);
        var title = problems
            ? $"{items.Length} public API provider{(items.Length == 1 ? string.Empty : "s")} need attention"
            : $"{items.Length} public API provider{(items.Length == 1 ? string.Empty : "s")} recovered";
        try
        {
            _events.Send("summaryToast", new
            {
                message = title,
                type = problems ? "warning" : "success",
                summary = new
                {
                    id = summary.Key,
                    items
                }
            });
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogDebug(ex, "Failed pushing a grouped public API toast.");
        }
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
                    await _jobWake.WaitAsync(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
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
            var result = await _store.ApplyJobAsync(job, _leaseOwner, work, cancellationToken).ConfigureAwait(false);
            if (result is not null && result.InApp)
            {
                CollectPublicApiSummary(work.Recovery ?? work.Raise, result.Added.Entry);
            }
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

    private async Task MaintainIncidentsAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _store.CloseStaleIncidentsAsync().ConfigureAwait(false);
                await _store.PruneFinishedDeliveriesAsync().ConfigureAwait(false);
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

    private void CollectPublicApiSummary(NotificationRequest? request, NotificationEntry entry)
    {
        if (request?.Kind is not (NotificationKinds.VerificationRequired or NotificationKinds.ProviderUnhealthy
            or NotificationKinds.ProviderRecovered))
        {
            return;
        }

        var problems = request.Kind is NotificationKinds.VerificationRequired or NotificationKinds.ProviderUnhealthy;
        var key = problems ? "public-api-problems" : "public-api-recovered";
        var label = string.IsNullOrWhiteSpace(request.EntityType)
            ? entry.Title
            : $"{request.EntityType}:{request.EntityId}";
        PendingSummary? expired = null;
        var batchKey = key;
        lock (_summaryGate)
        {
            PendingSummary? pending = null;
            if (_currentBatchKeys.TryGetValue(key, out var currentKey)
                && _pendingSummaries.TryGetValue(currentKey, out pending)
                && _clock.GetUtcNow() >= pending.Due)
            {
                // Seal the expired batch under its own identity so publishing it can never pick up
                // the next batch's items. The new event starts a fresh, separately keyed window.
                expired = pending;
                _pendingSummaries.Remove(currentKey);
                pending = null;
            }
            if (pending is null)
            {
                var started = _clock.GetUtcNow();
                batchKey = $"{key}:{started:O}";
                pending = new PendingSummary { Key = batchKey, Due = started + PublicApiWindow };
                _pendingSummaries[batchKey] = pending;
                _currentBatchKeys[key] = batchKey;
            }
            else
            {
                batchKey = pending.Key;
            }

            pending.Items[label] = entry.Body;
        }
        if (expired is not null) PublishSummary(batchKey, expired);
    }

    private async Task DeliverWebhooksAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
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

    private async Task ProcessDeliveryAsync(NotificationStore.DeliveryRow row, CancellationToken cancellationToken)
    {
        if (!await _store.RecordSendStartedAsync(row.Id, _leaseOwner, _clock.GetUtcNow(), markStarted: false).ConfigureAwait(false))
            return;
        var destination = _store.ReadDeliveryDestination(row);
        var isOpenWa = destination?.Provider == NotificationTransportProvider.OpenWa;
        var key = isOpenWa ? TryReadOpenWaKey(destination?.ProtectedApiKey) : null;
        if (destination is null || (isOpenWa && key is null))
        {
            await _store.RecordWebhookAttemptAsync(row.Id, false, null, _leaseOwner,
                "Original destination or credential is unavailable. Review the delivery configuration.",
                duplicateRisk: row.DuplicateRisk).ConfigureAwait(false);
            return;
        }

        var now = _clock.GetUtcNow();
        var retryStart = row.FirstAttemptUtc ?? (row.DuplicateRisk ? row.CreatedUtc : now);
        if (now >= retryStart + WebhookRetryWindow)
        {
            await _store.RecordWebhookAttemptAsync(row.Id, false, null, _leaseOwner,
                "The 24-hour retry window expired. Review before retrying.", clock: _clock,
                duplicateRisk: row.DuplicateRisk).ConfigureAwait(false);
            return;
        }

        var parts = isOpenWa ? JsonSerializer.Deserialize<string[]>(row.PayloadJson) : [row.PayloadJson];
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
    {
        try
        {
            return protectedKey is null ? null : _store.ReadOpenWaApiKey(protectedKey);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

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
