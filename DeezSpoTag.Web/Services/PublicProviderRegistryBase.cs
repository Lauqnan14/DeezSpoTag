using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeezSpoTag.Core.Constants;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Security;
using Microsoft.AspNetCore.DataProtection;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// The single implementation of the protected public-provider registry pipeline: load and reconcile
/// the protected file, serialize state changes, probe health endpoints, apply cooldown/status
/// transitions, and raise or resolve provider notifications. Provider-specific registries supply
/// only their definitions, storage identity, DTO mapping, and the few documented behavior hooks.
/// </summary>
public sealed class PublicProviderRegistryDefinition
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Kind { get; init; }
    public required string Endpoint { get; init; }
    public string? Region { get; init; }
    public string? HealthEndpoint { get; init; }
    public string? HealthServiceKey { get; init; }
    public bool RequiresVerification { get; init; }
    public object? Capabilities { get; init; }
}

internal static class PublicProviderRegistryJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
}

/// <summary>Persisted provider state. Nullable-only fields are omitted so existing registry files keep their shape.</summary>
public sealed class PublicProviderState
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Region { get; set; }
    public string? HealthEndpoint { get; set; }
    public string? HealthServiceKey { get; set; }
    public bool Enabled { get; set; }
    public string Status { get; set; } = PublicProviderRegistryBase<object>.UnknownStatus;
    public DateTimeOffset? LastCheckedAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public string? FailureCategory { get; set; }
    public string? FailureMessage { get; set; }
    public long? ResponseTimeMs { get; set; }
    public DateTimeOffset? CooldownUntil { get; set; }

    // Sustained-outage evidence for notification tolerance. Nullable fields are omitted from
    // existing registry files, and files written before this state existed simply start with
    // no candidate; a historic outage is never treated as newly observed failures.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? OutageFirstFailureAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? OutageLastFailureAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OutageFailureObservations { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? OutageAnnouncedAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RecoveryCandidateAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? OutageConfirmationDueAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RecoveryConfirmationDueAt { get; set; }
}

/// <summary>How long a provider outage must persist, and a recovery must stay stable, before
/// either is announced. Produced from notification preferences by the host.</summary>
public readonly record struct ProviderOutageTiming(TimeSpan OutageGrace, TimeSpan RecoveryStability)
{
    public static ProviderOutageTiming Default { get; } = new(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2));
}

/// <summary>Everything that differs between the Amazon, Tidal, and Qobuz registries.</summary>
public sealed class PublicProviderRegistryOptions<TProvider>
{
    public required string Name { get; init; }
    public required string NotificationKind { get; init; }
    public required Func<PublicProviderState, string> RecoveryTitle { get; init; }
    public required string FileName { get; init; }
    public required string ProtectionPurpose { get; init; }
    public required IReadOnlyList<PublicProviderRegistryDefinition> Definitions { get; init; }

    /// <summary>When set, definitions are resolved from here on every load (runtime-updatable definitions); otherwise <see cref="Definitions"/> is used.</summary>
    public Func<IReadOnlyList<PublicProviderRegistryDefinition>>? ResolveDefinitions { get; init; }

    /// <summary>Structured platform slug used for session-eligibility checks. Defaults to the lowercased name.</summary>
    public string? PlatformSlug { get; init; }

    /// <summary>Maps persisted state to the provider-specific public record.</summary>
    public required Func<PublicProviderState, TProvider> ToPublicProvider { get; init; }

    /// <summary>Creates initial state from a definition. Defaults to a direct field copy.</summary>
    public Func<PublicProviderRegistryDefinition, PublicProviderState>? CreateState { get; init; }

    /// <summary>Returns an automatic failure cooldown, or null when the caller always supplies one.</summary>
    public Func<string?, DateTimeOffset?>? ResolveCooldown { get; init; }

    /// <summary>Amazon and Tidal also match an outcome endpoint against id, endpoint, and health endpoint.</summary>
    public bool MatchByEndpoint { get; init; }

    /// <summary>Qobuz keeps an online status when re-enabled; the other registries reset it to unknown.</summary>
    public bool PreserveOnlineStatusWhenEnabled { get; init; }

    /// <summary>Qobuz rewrites a legacy unprotected registry file on load.</summary>
    public Func<string, CancellationToken, Task<bool>>? NeedsRewriteAfterLoadAsync { get; init; }

    /// <summary>Qobuz keeps definition order as stored; Amazon and Tidal follow the definitions list.</summary>
    public bool ReorderByDefinitions { get; init; } = true;

    public IReadOnlyDictionary<string, string>? FailureStatusOverrides { get; init; }
    public IReadOnlyDictionary<string, string>? FailureMessageOverrides { get; init; }
}

/// <summary>Shared behavior for all protected public-provider registries.</summary>
public class PublicProviderRegistryBase<TProvider> where TProvider : class
{
    public const string UnknownStatus = "unknown";
    public const string DisabledStatus = "disabled";

    private readonly ProtectedCredentialFileStore _store;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Notification completion order follows saved-state order without holding _gate.
    // Every mutation still awaits its notification; no delivery is fire-and-forget.
    private Task _notificationTail = Task.CompletedTask;
    private readonly ILogger _logger;
    private readonly INotificationSink _notifications;
    private readonly PublicProviderRegistryOptions<TProvider> _options;
    private readonly TimeProvider _clock;
    private readonly Func<string, CancellationToken, Task<bool>>? _sessionEligibility;
    private readonly Func<CancellationToken, Task<ProviderOutageTiming>>? _alertTiming;

    protected PublicProviderRegistryBase(
        PublicProviderRegistryOptions<TProvider> options,
        IWebHostEnvironment environment,
        IDataProtectionProvider dataProtectionProvider,
        ILogger logger,
        IHttpClientFactory httpClientFactory,
        INotificationSink? notifications = null,
        TimeProvider? clock = null,
        Func<string, CancellationToken, Task<bool>>? sessionEligibility = null,
        Func<CancellationToken, Task<ProviderOutageTiming>>? alertTiming = null)
    {
        _options = options;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _notifications = notifications ?? NullNotificationSink.Instance;
        _clock = clock ?? TimeProvider.System;
        _sessionEligibility = sessionEligibility;
        _alertTiming = alertTiming;
        _store = new ProtectedCredentialFileStore(dataProtectionProvider, options.ProtectionPurpose);
        _path = Path.Join(AppDataPaths.GetDataRoot(environment), "autotag", options.FileName);
    }

    private string PlatformSlug => _options.PlatformSlug ?? _options.Name.ToLowerInvariant();

    private enum ProviderObservation { Failure, Success, Unknown }

    private enum ProviderAlertAction { None, RaiseUnhealthy, ResolveRecovered }

    public async Task<IReadOnlyList<TProvider>> GetProvidersAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return (await LoadNoLockAsync(cancellationToken)).Providers
                .Select(_options.ToPublicProvider).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadNoLockAsync(cancellationToken);
            var provider = state.Providers.FirstOrDefault(item => string.Equals(item.Id, providerId, StringComparison.OrdinalIgnoreCase));
            if (provider is null) return null;
            provider.Enabled = enabled;
            // Toggling resets any unannounced outage candidate; an already-announced incident
            // stays open in the notification store until a stable recovery resolves it.
            ResetOutageCandidate(provider);
            if (!enabled)
            {
                provider.Status = DisabledStatus;
            }
            else if (!_options.PreserveOnlineStatusWhenEnabled
                     || string.Equals(provider.Status, DisabledStatus, StringComparison.OrdinalIgnoreCase))
            {
                provider.Status = UnknownStatus;
            }
            await SaveNoLockAsync(state, cancellationToken);
            return _options.ToPublicProvider(provider);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<TProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
    {
        var providers = (await GetProvidersAsync(cancellationToken))
            .Where(provider => IsEnabled(provider))
            .ToArray();
        await Task.WhenAll(providers.Select(provider => CheckProviderAsync(provider, cancellationToken)));
        return await GetProvidersAsync(cancellationToken);
    }

    /// <summary>
    /// Re-drives confirmations whose due marker was persisted but whose durable job never
    /// landed (a crash or failed enqueue between saving provider state and enqueueing the
    /// confirmation), or whose job was consumed without producing a usable observation.
    /// The persisted due markers are the recovery record: this method only reads them, and
    /// the notification store deduplicates the resulting confirmation jobs, so calling it
    /// on startup, periodically and from concurrent workers is safe. A provider that is
    /// disabled or no longer eligible has its candidate reset here instead of being
    /// scheduled, mirroring a fresh ineligible observation.
    /// </summary>
    public async Task EnsurePendingConfirmationsAsync(CancellationToken cancellationToken)
    {
        var pending = new List<(string ProviderId, DateTimeOffset DueUtc)>();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadNoLockAsync(cancellationToken);
            var changed = false;
            foreach (var provider in state.Providers)
            {
                var due = provider.OutageConfirmationDueAt ?? provider.RecoveryConfirmationDueAt;
                if (due is null) continue;
                if (!provider.Enabled || !await IsSessionEligibleAsync(provider, cancellationToken))
                {
                    ResetOutageCandidate(provider);
                    changed = true;
                    continue;
                }
                pending.Add((provider.Id, due.Value));
            }
            if (changed)
            {
                await SaveNoLockAsync(state, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }

        foreach (var (providerId, dueUtc) in pending)
        {
            await ScheduleConfirmationAsync(providerId, dueUtc);
        }
    }

    public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
        => UpdateDownloadOutcomeAsync(providerId, null, null, cancellationToken);

    public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
        => UpdateDownloadOutcomeAsync(providerId, category, cooldownUntil, cancellationToken);

    public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, CancellationToken cancellationToken)
        => UpdateDownloadOutcomeAsync(providerId, category, _options.ResolveCooldown?.Invoke(category), cancellationToken);

    /// <summary>
    /// Authoritative provider gate: an active server-advertised deadline may be extended by a
    /// later failure but never shortened by a success or an unrelated health refresh.
    /// </summary>
    public async Task<bool> IsCoolingDownAsync(string providerId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var provider = FindProvider(await LoadNoLockAsync(cancellationToken), providerId);
            return provider?.CooldownUntil > _clock.GetUtcNow();
        }
        finally
        {
            _gate.Release();
        }
    }

    protected virtual bool IsEnabled(TProvider provider) => provider switch
    {
        AmazonPublicProvider amazon => amazon.Enabled,
        DeezerPublicProvider deezer => deezer.Enabled,
        TidalPublicProvider tidal => tidal.Enabled,
        QobuzPublicProvider qobuz => qobuz.Enabled,
        _ => false
    };

    private async Task UpdateDownloadOutcomeAsync(
        string providerId,
        string? category,
        DateTimeOffset? cooldownUntil,
        CancellationToken cancellationToken)
    {
        var timing = await ResolveTimingAsync(cancellationToken);
        PublicProviderState? notificationProvider = null;
        var action = ProviderAlertAction.None;
        DateTimeOffset? scheduleConfirmationDue = null;
        Task previousNotification = Task.CompletedTask;
        TaskCompletionSource? notificationCompleted = null;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadNoLockAsync(cancellationToken);
            var provider = FindProvider(state, providerId);
            if (provider is null) return;
            var now = _clock.GetUtcNow();
            var active = provider.CooldownUntil > now ? provider.CooldownUntil : null;
            provider.FailureCategory = category;
            provider.FailureMessage = ResolveFailureMessage(category);
            provider.CooldownUntil = active.HasValue && (!cooldownUntil.HasValue || cooldownUntil.Value <= active.Value)
                ? active
                : cooldownUntil;
            if (string.IsNullOrWhiteSpace(category)
                && (!provider.CooldownUntil.HasValue || provider.CooldownUntil.Value <= now))
            {
                provider.LastSuccessAt = now;
            }
            var cooling = provider.CooldownUntil > now;
            var eligible = await IsSessionEligibleAsync(provider, cancellationToken);
            var observation = string.IsNullOrWhiteSpace(category)
                ? (cooling ? ProviderObservation.Unknown : ProviderObservation.Success)
                : ProviderObservation.Failure;
            (action, scheduleConfirmationDue) = ApplyObservation(provider, observation, now, timing, eligible, announceGate: cooling);
            await SaveNoLockAsync(state, cancellationToken);
            notificationProvider = provider;
            previousNotification = _notificationTail;
            notificationCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _notificationTail = notificationCompleted.Task;
        }
        finally
        {
            _gate.Release();
        }
        // Each load creates a separate state object. Await notifications using that
        // saved snapshot, outside the lock needed by provider-list reads/admission.
        if (notificationProvider is not null)
        {
            try
            {
                await previousNotification;
                if (action == ProviderAlertAction.RaiseUnhealthy)
                    await NotifyProviderUnhealthy(notificationProvider, _clock.GetUtcNow());
                else if (action == ProviderAlertAction.ResolveRecovered)
                    await NotifyProviderRecovered(notificationProvider);
                if (scheduleConfirmationDue is { } due)
                    await ScheduleConfirmationAsync(notificationProvider.Id, due);
            }
            finally { notificationCompleted!.TrySetResult(); }
        }
    }

    private async Task UpdateHealthAsync(
        string providerId,
        string status,
        string? category,
        long responseTimeMs,
        DateTimeOffset? cooldownUntil,
        bool preserveActiveCooldown,
        CancellationToken cancellationToken)
    {
        var timing = await ResolveTimingAsync(cancellationToken);
        PublicProviderState? notificationProvider = null;
        var action = ProviderAlertAction.None;
        DateTimeOffset? scheduleConfirmationDue = null;
        Task previousNotification = Task.CompletedTask;
        TaskCompletionSource? notificationCompleted = null;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadNoLockAsync(cancellationToken);
            var provider = FindProvider(state, providerId);
            if (provider is null) return;
            var now = _clock.GetUtcNow();
            var activeCooldown = preserveActiveCooldown
                && provider.CooldownUntil.HasValue
                && provider.CooldownUntil.Value > now;
            provider.Status = provider.Enabled ? status : DisabledStatus;
            provider.LastCheckedAt = now;
            provider.LastSuccessAt = status == ProviderHealthStatus.Online ? now : provider.LastSuccessAt;
            provider.FailureCategory = activeCooldown ? provider.FailureCategory : category;
            provider.FailureMessage = activeCooldown ? provider.FailureMessage : ResolveFailureMessage(category);
            provider.ResponseTimeMs = Math.Max(0, responseTimeMs);
            provider.CooldownUntil = activeCooldown ? provider.CooldownUntil : cooldownUntil;
            var eligible = await IsSessionEligibleAsync(provider, cancellationToken);
            var isOnline = string.Equals(status, ProviderHealthStatus.Online, StringComparison.OrdinalIgnoreCase);
            var isFailureStatus = !isOnline
                && !string.Equals(status, DisabledStatus, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(status, UnknownStatus, StringComparison.OrdinalIgnoreCase);
            var observation = isOnline
                ? (activeCooldown ? ProviderObservation.Unknown : ProviderObservation.Success)
                : isFailureStatus ? ProviderObservation.Failure : ProviderObservation.Unknown;
            (action, scheduleConfirmationDue) = ApplyObservation(provider, observation, now, timing, eligible, announceGate: isFailureStatus);
            await SaveNoLockAsync(state, cancellationToken);
            notificationProvider = provider;
            previousNotification = _notificationTail;
            notificationCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _notificationTail = notificationCompleted.Task;
        }
        finally
        {
            _gate.Release();
        }
        if (notificationProvider is not null)
        {
            try
            {
                await previousNotification;
                if (action == ProviderAlertAction.RaiseUnhealthy)
                    await NotifyProviderUnhealthy(notificationProvider, _clock.GetUtcNow());
                else if (action == ProviderAlertAction.ResolveRecovered)
                    await NotifyProviderRecovered(notificationProvider);
                if (scheduleConfirmationDue is { } due)
                    await ScheduleConfirmationAsync(notificationProvider.Id, due);
            }
            finally { notificationCompleted!.TrySetResult(); }
        }
    }

    private PublicProviderState? FindProvider(PublicProviderRegistryState state, string providerId)
    {
        var normalized = (providerId ?? string.Empty).Trim().TrimEnd('/');
        return state.Providers.FirstOrDefault(item =>
            string.Equals(item.Id, normalized, StringComparison.OrdinalIgnoreCase)
            || (_options.MatchByEndpoint && (
                string.Equals(item.Endpoint, normalized, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.HealthEndpoint, normalized, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>
    /// The sustained-outage state machine. One incident stays open through flapping until a
    /// stable recovery; repeated observations update evidence, never the announcement count.
    /// Eligibility and announcement gates are evaluated by the caller at observation time, and
    /// again downstream at job application and immediately before sending.
    /// </summary>
    private (ProviderAlertAction Action, DateTimeOffset? ScheduleConfirmationDue) ApplyObservation(
        PublicProviderState provider,
        ProviderObservation observation,
        DateTimeOffset now,
        ProviderOutageTiming timing,
        bool eligible,
        bool announceGate)
    {
        if (!provider.Enabled || !eligible)
        {
            // A disabled provider, a switch away from the public session, or an unverified
            // session resets an unannounced candidate. An announced incident stays announced;
            // its recovery is simply not fabricated while ineligible.
            ResetOutageCandidate(provider);
            return (ProviderAlertAction.None, null);
        }

        switch (observation)
        {
            case ProviderObservation.Unknown:
                // Unknown health cannot start or mature an outage, and cannot confirm a
                // recovery: only affirmative usable evidence can do either.
                provider.RecoveryCandidateAt = null;
                provider.RecoveryConfirmationDueAt = null;
                return (ProviderAlertAction.None, null);

            case ProviderObservation.Success:
                if (provider.OutageAnnouncedAt is null)
                {
                    ResetOutageCandidate(provider);
                    return (ProviderAlertAction.None, null);
                }
                provider.RecoveryCandidateAt ??= now;
                if (now - provider.RecoveryCandidateAt.Value < timing.RecoveryStability)
                {
                    // Schedule the durable confirmation probe for the end of the stability
                    // period instead of waiting for another download or Settings visit.
                    // The marker persists with the candidate; the job probe re-enters this
                    // state machine, so a failure, loss of eligibility or a disable that
                    // lands first invalidates the pending recovery just like a fresh
                    // observation would.
                    if (timing.RecoveryStability > TimeSpan.Zero && provider.RecoveryConfirmationDueAt is null)
                    {
                        provider.RecoveryConfirmationDueAt = provider.RecoveryCandidateAt.Value + timing.RecoveryStability;
                        return (ProviderAlertAction.None, provider.RecoveryConfirmationDueAt);
                    }
                    break;
                }
                ResetOutageCandidate(provider);
                provider.OutageAnnouncedAt = null;
                provider.OutageFirstFailureAt = null;
                provider.OutageLastFailureAt = null;
                return (ProviderAlertAction.ResolveRecovered, null);

            case ProviderObservation.Failure:
                provider.RecoveryCandidateAt = null;
                provider.RecoveryConfirmationDueAt = null;
                provider.OutageLastFailureAt = now;
                if (provider.OutageAnnouncedAt is not null) break;
                if (provider.OutageFirstFailureAt is null)
                {
                    provider.OutageFirstFailureAt = now;
                    provider.OutageFailureObservations = 1;
                }
                else
                {
                    provider.OutageFailureObservations = (provider.OutageFailureObservations ?? 1) + 1;
                }
                var mature = provider.OutageFailureObservations >= 2
                    && now - provider.OutageFirstFailureAt.Value >= timing.OutageGrace;
                if (mature && announceGate)
                {
                    provider.OutageAnnouncedAt = now;
                    provider.OutageConfirmationDueAt = null;
                    return (ProviderAlertAction.RaiseUnhealthy, null);
                }
                if (timing.OutageGrace > TimeSpan.Zero && provider.OutageConfirmationDueAt is null)
                {
                    provider.OutageConfirmationDueAt = now + timing.OutageGrace;
                    return (ProviderAlertAction.None, provider.OutageConfirmationDueAt);
                }
                break;
        }

        return (ProviderAlertAction.None, null);
    }

    private static void ResetOutageCandidate(PublicProviderState provider)
    {
        provider.OutageFirstFailureAt = null;
        provider.OutageLastFailureAt = null;
        provider.OutageFailureObservations = null;
        provider.RecoveryCandidateAt = null;
        provider.OutageConfirmationDueAt = null;
        provider.RecoveryConfirmationDueAt = null;
    }

    /// <summary>
    /// Eligibility requires this public source to be enabled and to actually use a verified
    /// session. Definitions without a verification requirement keep their non-session contract.
    /// The peek never initiates verification or refresh work.
    /// </summary>
    private async Task<bool> IsSessionEligibleAsync(PublicProviderState provider, CancellationToken cancellationToken)
    {
        if (!provider.Enabled) return false;
        var definition = EffectiveDefinitions.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, provider.Id, StringComparison.OrdinalIgnoreCase));
        if (definition is not { RequiresVerification: true } || _sessionEligibility is null)
            return true;
        try
        {
            return await _sessionEligibility(PlatformSlug, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "{Name} public session eligibility peek failed for {ProviderId}.", _options.Name, provider.Id);
            return false;
        }
    }

    private async Task<ProviderOutageTiming> ResolveTimingAsync(CancellationToken cancellationToken)
    {
        if (_alertTiming is null) return ProviderOutageTiming.Default;
        try
        {
            var timing = await _alertTiming(cancellationToken);
            return new(
                timing.OutageGrace < TimeSpan.Zero ? TimeSpan.Zero : timing.OutageGrace,
                timing.RecoveryStability < TimeSpan.Zero ? TimeSpan.Zero : timing.RecoveryStability);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Provider alert timing lookup failed; using defaults.");
            return ProviderOutageTiming.Default;
        }
    }

    private async Task ScheduleConfirmationAsync(string providerId, DateTimeOffset dueUtc)
    {
        try
        {
            await _notifications.ScheduleProviderOutageConfirmationAsync(PlatformSlug, providerId, dueUtc);
        }
        catch (NotificationPersistenceException)
        {
            // The due marker stays in the persisted provider state, so
            // EnsurePendingConfirmationsAsync (invoked on startup and periodically by the
            // notification dispatcher) retries the enqueue until it lands. The warning is
            // diagnostic only; it is never the recovery mechanism.
            _logger.LogWarning("Could not persist the provider confirmation for {ProviderId}; it will be retried from the persisted due marker.", providerId);
        }
    }

    private async ValueTask NotifyProviderRecovered(PublicProviderState provider)
    {
        if (!provider.Enabled)
        {
            return;
        }
        await _notifications.TryResolveAsync(_logger,
            NotificationKey(provider.Id),
            manuallyResolved: false,
            _options.RecoveryTitle(provider),
            "Downloads can use it again after stable, verified checks. No action was needed.");
    }

    private async ValueTask NotifyProviderUnhealthy(PublicProviderState provider, DateTimeOffset now)
    {
        if (!provider.Enabled)
        {
            return;
        }
        await _notifications.TryRaiseAsync(new NotificationRaiseContext(
            _options.NotificationKind,
            $"{_options.Name} provider {provider.DisplayName} is unavailable",
            $"{ResolveFailureMessage(provider.FailureCategory)}{BuildProviderUnhealthyDetail(provider, now)}")
        {
            Severity = "Warning",
            DedupeKey = NotificationKey(provider.Id),
            EntityType = "provider",
            EntityId = provider.Id,
            Platform = PlatformSlug
        }, _logger);
    }

    private string NotificationKey(string providerId) => $"{_options.NotificationKind}:{_options.Name.ToLowerInvariant()}:{providerId}";

    private string BuildProviderUnhealthyDetail(PublicProviderState provider, DateTimeOffset now)
        => provider.CooldownUntil is { } until && until > now
            ? $" Downloads route around it until {until.ToUniversalTime():HH:mm:ss} UTC."
            : " Downloads will route around it until it recovers.";

    private async Task CheckProviderAsync(TProvider provider, CancellationToken cancellationToken)
    {
        var id = ProviderId(provider);
        var providerName = _options.Name;
        var healthEndpoint = ProviderHealthEndpoint(provider);
        if (string.IsNullOrWhiteSpace(healthEndpoint))
        {
            await UpdateHealthAsync(id, UnknownStatus, null, 0, null, preserveActiveCooldown: true, cancellationToken);
            return;
        }
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var (category, unknown) = await ProbeHealthEndpointAsync(
                healthEndpoint, ProviderHealthServiceKey(provider), cancellationToken);
            stopwatch.Stop();
            if (unknown)
            {
                // Uncertainty is diagnostic only: no green health claim, no outage notification.
                await UpdateHealthAsync(id, UnknownStatus, null, stopwatch.ElapsedMilliseconds, null,
                    preserveActiveCooldown: true, cancellationToken);
                return;
            }
            if (category is null)
            {
                await UpdateHealthAsync(id, ProviderHealthStatus.Online, null, stopwatch.ElapsedMilliseconds, null, preserveActiveCooldown: true, cancellationToken);
                return;
            }
            await UpdateHealthAsync(
                id, ResolveFailureStatus(category), category, stopwatch.ElapsedMilliseconds, null,
                preserveActiveCooldown: true, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            await UpdateHealthAsync(id, ProviderHealthStatus.Degraded, ProviderHealthStatus.Timeout, stopwatch.ElapsedMilliseconds, null, preserveActiveCooldown: true, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            stopwatch.Stop();
            _logger.LogDebug(ex, "{Name} public provider health check failed for {ProviderId}.", providerName, id);
            await UpdateHealthAsync(id, ProviderHealthStatus.Degraded, ProviderHealthStatus.Transient, stopwatch.ElapsedMilliseconds, null, preserveActiveCooldown: true, cancellationToken);
        }
    }

    private async Task<(string? Category, bool Unknown)> ProbeHealthEndpointAsync(
        string healthEndpoint, string? serviceKey, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var request = new HttpRequestMessage(HttpMethod.Get, healthEndpoint);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await _httpClientFactory.CreateClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.TooManyRequests) return (ProviderHealthStatus.RateLimited, false);
        if (response.StatusCode == HttpStatusCode.Forbidden
            || response.StatusCode == HttpStatusCode.NotFound)
        {
            // A forbidden/missing diagnostic endpoint says nothing about download availability.
            return (null, true);
        }
        if (!response.IsSuccessStatusCode)
        {
            return ((int)response.StatusCode >= 500
                ? ProviderHealthStatus.Transient
                : ProviderHealthStatus.Offline, false);
        }
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        try
        {
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            return (ProviderHealthPayloadClassifier.ClassifyWithEvidence(
                document.RootElement, serviceKey, out var unknown), unknown);
        }
        catch (JsonException)
        {
            return (null, true);
        }
    }

    private string ResolveFailureStatus(string category)
    {
        if (_options.FailureStatusOverrides is not null
            && _options.FailureStatusOverrides.TryGetValue(category, out var overridden))
        {
            return overridden;
        }
        return category switch
        {
            ProviderHealthStatus.RateLimited => ProviderHealthStatus.RateLimited,
            ProviderHealthStatus.Timeout or ProviderHealthStatus.Transient => ProviderHealthStatus.Degraded,
            _ => ProviderHealthStatus.Offline
        };
    }

    private string? ResolveFailureMessage(string? category)
    {
        if (category is null) return null;
        if (_options.FailureMessageOverrides is not null
            && _options.FailureMessageOverrides.TryGetValue(category, out var overridden))
        {
            return overridden;
        }
        return category switch
        {
            ProviderHealthStatus.Timeout => "Provider check timed out.",
            "empty_response" => "Provider returned no usable stream manifest.",
            ProviderHealthStatus.RateLimited => "Provider is rate limited.",
            ProviderHealthStatus.Transient => "Provider is temporarily unavailable.",
            _ => "Provider is unavailable."
        };
    }

    private async Task<PublicProviderRegistryState> LoadNoLockAsync(CancellationToken cancellationToken)
    {
        PublicProviderRegistryState? state = null;
        if (File.Exists(_path))
        {
            try
            {
                var json = await _store.ReadTextAndMigrateAsync(_path, cancellationToken);
                state = string.IsNullOrWhiteSpace(json)
                    ? null
                    : JsonSerializer.Deserialize<PublicProviderRegistryState>(json, PublicProviderRegistryJson.Options);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to load protected {Name} public provider registry.", _options.Name);
            }
        }
        state ??= new PublicProviderRegistryState();
        var changed = ReconcileDefaults(state);
        var needsRewrite = File.Exists(_path)
                           && _options.NeedsRewriteAfterLoadAsync is not null
                           && await _options.NeedsRewriteAfterLoadAsync(_path, cancellationToken);
        if (changed || !File.Exists(_path) || needsRewrite)
        {
            await SaveNoLockAsync(state, cancellationToken);
        }
        return state;
    }

    private async Task SaveNoLockAsync(PublicProviderRegistryState state, CancellationToken cancellationToken)
    {
        await _store.WriteTextAsync(_path, JsonSerializer.Serialize(state, PublicProviderRegistryJson.Options), cancellationToken);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private IReadOnlyList<PublicProviderRegistryDefinition> EffectiveDefinitions
        => _options.ResolveDefinitions?.Invoke() ?? _options.Definitions;

    private bool ReconcileDefaults(PublicProviderRegistryState state)
    {
        var definitions = EffectiveDefinitions;
        var allowedIds = definitions.Select(definition => definition.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = state.Providers.RemoveAll(provider => !allowedIds.Contains(provider.Id)) > 0;
        foreach (var definition in definitions)
        {
            var existing = state.Providers.FirstOrDefault(provider => string.Equals(provider.Id, definition.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                state.Providers.Add(CreateState(definition));
                changed = true;
                continue;
            }
            if (existing.DisplayName != definition.DisplayName
                || existing.Kind != definition.Kind
                || existing.Endpoint != definition.Endpoint
                || existing.Region != definition.Region
                || existing.HealthEndpoint != definition.HealthEndpoint
                || existing.HealthServiceKey != definition.HealthServiceKey)
            {
                existing.DisplayName = definition.DisplayName;
                existing.Kind = definition.Kind;
                existing.Endpoint = definition.Endpoint;
                existing.Region = definition.Region;
                existing.HealthEndpoint = definition.HealthEndpoint;
                existing.HealthServiceKey = definition.HealthServiceKey;
                changed = true;
            }
        }
        if (_options.ReorderByDefinitions)
        {
            state.Providers = definitions
                .Select(definition => state.Providers.Single(provider => string.Equals(provider.Id, definition.Id, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }
        return changed;
    }

    private PublicProviderState CreateState(PublicProviderRegistryDefinition definition)
        => _options.CreateState?.Invoke(definition) ?? new PublicProviderState
        {
            Id = definition.Id,
            DisplayName = definition.DisplayName,
            Kind = definition.Kind,
            Endpoint = definition.Endpoint,
            Region = definition.Region,
            HealthEndpoint = definition.HealthEndpoint,
            HealthServiceKey = definition.HealthServiceKey,
            Enabled = true,
            Status = UnknownStatus
        };

    private static string ProviderId(TProvider provider)
        => provider switch
        {
            AmazonPublicProvider amazon => amazon.Id,
            DeezerPublicProvider deezer => deezer.Id,
            TidalPublicProvider tidal => tidal.Id,
            QobuzPublicProvider qobuz => qobuz.Id,
            _ => throw new InvalidOperationException($"Unknown public provider type {typeof(TProvider).Name}.")
        };

    private static string? ProviderHealthEndpoint(TProvider provider)
        => provider switch
        {
            AmazonPublicProvider amazon => amazon.HealthEndpoint,
            DeezerPublicProvider deezer => deezer.HealthEndpoint,
            TidalPublicProvider tidal => tidal.HealthEndpoint,
            QobuzPublicProvider qobuz => qobuz.HealthEndpoint,
            _ => null
        };

    private static string? ProviderHealthServiceKey(TProvider provider)
        => provider switch
        {
            AmazonPublicProvider amazon => amazon.HealthServiceKey,
            DeezerPublicProvider deezer => deezer.HealthServiceKey,
            TidalPublicProvider tidal => tidal.HealthServiceKey,
            QobuzPublicProvider qobuz => qobuz.HealthServiceKey,
            _ => null
        };

    private sealed class PublicProviderRegistryState
    {
        public List<PublicProviderState> Providers { get; set; } = new();
    }
}
