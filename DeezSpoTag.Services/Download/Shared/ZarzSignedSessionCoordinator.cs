using DeezSpoTag.Core.Security;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeezSpoTag.Services.Utils;
using DeezSpoTag.Services.Download.Fallback;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Services.Download.Shared;

public sealed class ZarzSignedSessionCoordinator
{
    private static readonly TimeSpan PendingChallengeLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SessionStageTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    // DeezSpoTag's retained wire identities. A legacy record without a scope fingerprint may
    // only be associated with its unchanged pre-plan configuration; it is never migrated to
    // another app version, platform or gateway base URL.
    private static readonly IReadOnlyDictionary<string, string> PrePlanAppVersions =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["amazon"] = "amzn@2.2.0",
            ["qobuz"] = "qobuz-web@1.1.0",
            ["tidal"] = "tidal-web@1.1.0"
        };
    private const string PrePlanBaseUrl = "https://api.zarz.moe/v2";
    private const string Namespace = "zarz-v2";

    private readonly ILogger<ZarzSignedSessionCoordinator> _logger;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gatesLock = new();
    private readonly Dictionary<string, ScopeState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _statesLock = new();

    public ZarzSignedSessionCoordinator(ILogger<ZarzSignedSessionCoordinator> logger)
        : this(logger, TimeProvider.System)
    {
    }

    public ZarzSignedSessionCoordinator(ILogger<ZarzSignedSessionCoordinator> logger, TimeProvider clock)
    {
        _logger = logger;
        _clock = clock;
    }

    public event EventHandler<ZarzSessionStateChangedEventArgs>? StateChanged;

    private DateTimeOffset Now => _clock.GetUtcNow();

    private sealed class ScopeState
    {
        public object Sync { get; } = new();
        public long InvalidationVersion { get; set; }
        public string ScopeFingerprint { get; set; } = string.Empty;
        public Task<ZarzSessionBootstrapResult>? Bootstrap { get; set; }
        public Task<ZarzSignedSession>? Refresh { get; set; }
        public Task? ExchangeSlot { get; set; }
        public ConcurrentDictionary<string, Task> Exchanges { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? CompletedGrantHash { get; set; }
    }

    private ScopeState GetState(string provider)
    {
        var normalized = NormalizeProvider(provider);
        lock (_statesLock)
        {
            if (!_states.TryGetValue(normalized, out var state))
            {
                state = new ScopeState();
                _states[normalized] = state;
            }
            return state;
        }
    }

    /// <summary>
    /// Associates this client's immutable scope with the persisted provider session. Callers
    /// await this before any status, verification or signed-request entry point.
    /// </summary>
    public async Task RegisterScopeAsync(ZarzSessionClientOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var provider = NormalizeProvider(options.Source);
        var fingerprint = BuildScopeFingerprint(provider, options);
        var gate = GetGate(provider);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var state = GetState(provider);
            var record = await LoadNoLockAsync(provider, cancellationToken);
            if (record is not null)
            {
                var stored = record.ScopeFingerprint ?? string.Empty;
                if (string.IsNullOrEmpty(stored))
                {
                    if (record.HasCredentials && !IsUnchangedPrePlanIdentity(provider, options))
                    {
                        // Legacy credentials belong to a different scope. Throwing here would
                        // deadlock verification itself (every entry point registers scope
                        // first), so wipe them exactly like a fingerprinted mismatch below:
                        // the install id survives, the session must be re-verified.
                        var previous = record.Copy();
                        record.SessionId = string.Empty;
                        record.SessionSecret = string.Empty;
                        record.ExpiresAt = null;
                        record.BlockedGeneration = null;
                        record.BlockedReason = null;
                        record.VerificationUrl = null;
                        record.ChallengeCreatedAtUtc = null;
                        record.DownloadEntitlementConfirmedAtUtc = null;
                        record.ScopeFingerprint = fingerprint;
                        record.InvalidationVersion = Math.Max(0, record.InvalidationVersion);
                        await SaveAndPublishNoLockAsync(provider, previous, record, cancellationToken);
                    }
                    else
                    {
                        // Associate legacy credentials with their unchanged configuration. This is
                        // not a migration: the identifier, secret and server expiry stay byte-identical.
                        record.ScopeFingerprint = fingerprint;
                        record.InvalidationVersion = Math.Max(0, record.InvalidationVersion);
                        await SaveAndPublishNoLockAsync(provider, record, record, cancellationToken);
                    }
                }
                else if (!string.Equals(stored, fingerprint, StringComparison.Ordinal))
                {
                    var previous = record.Copy();
                    record.SessionId = string.Empty;
                    record.SessionSecret = string.Empty;
                    record.ExpiresAt = null;
                    record.BlockedGeneration = null;
                    record.BlockedReason = null;
                    record.VerificationUrl = null;
                    record.ChallengeCreatedAtUtc = null;
                    record.DownloadEntitlementConfirmedAtUtc = null;
                    record.ScopeFingerprint = fingerprint;
                    await SaveAndPublishNoLockAsync(provider, previous, record, cancellationToken);
                }
                state.InvalidationVersion = Math.Max(state.InvalidationVersion, record.InvalidationVersion);
            }

            lock (state.Sync)
            {
                state.ScopeFingerprint = fingerprint;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static string BuildScopeFingerprint(string provider, ZarzSessionClientOptions options)
    {
        var scope = string.Join('\n',
            provider,
            Namespace,
            NormalizeBaseUrl(options.BaseUrl),
            options.AppVersion.Trim(),
            ZarzSignedSessionContract.Platform);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(scope))).ToLowerInvariant();
    }

    private static string NormalizeBaseUrl(string value)
        => value.Trim().TrimEnd('/').ToLowerInvariant();

    private static bool IsUnchangedPrePlanIdentity(string provider, ZarzSessionClientOptions options)
        => PrePlanAppVersions.TryGetValue(provider, out var version)
            && string.Equals(version, options.AppVersion.Trim(), StringComparison.Ordinal)
            && string.Equals(PrePlanBaseUrl, NormalizeBaseUrl(options.BaseUrl), StringComparison.Ordinal);

    public async Task<bool> PeekUsableSessionAsync(string provider, CancellationToken cancellationToken)
    {
        try
        {
            var normalized = NormalizeProvider(provider);
            return (await LoadNoLockAsync(normalized, cancellationToken))?.IsUsableAt(Now) == true
                && !IsScopeMismatch(normalized);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "{Provider} signed-session peek failed.", LogSanitizer.OneLine(provider));
            }
            return false;
        }
    }

    /// <summary>Current local session state. This never mints a ticket or probes the gateway.</summary>
    public async Task<ZarzSessionStatus> GetStatusAsync(string provider, CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(provider);
        var gate = GetGate(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var session = await LoadNoLockAsync(normalized, cancellationToken);
            var now = Now;
            string status = session is null || !session.HasCredentials
                ? "missing"
                : session.IsBlocked
                    ? "verification_required"
                    : session.IsExpiredAt(now)
                        ? "expired"
                        : "verified";
            var statusScopeMatches = session?.IsUsableAt(now) == true
                && !IsScopeMismatch(normalized, session);
            return new ZarzSessionStatus(
                session?.IsUsableAt(now) == true, status, session?.ExpiresAt, now,
                statusScopeMatches ? session!.DownloadEntitlementConfirmedAtUtc : null,
                statusScopeMatches ? session!.GatewayConfirmedAtUtc : null);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> HasUsableSessionAsync(string provider, CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(provider);
        var gate = GetGate(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            return (await LoadNoLockAsync(normalized, cancellationToken))?.IsUsableAt(Now) == true
                && !IsScopeMismatch(normalized);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// True only when the currently saved credentials were issued or renewed by the gateway and
    /// persisted (durable confirmation stamp), as opposed to merely present locally. This is
    /// what explicit verification and post-recovery queue release require.
    /// </summary>
    public async Task<bool> HasGatewayConfirmedSessionAsync(string provider, CancellationToken cancellationToken)
        => await GetLastGatewayConfirmedAtUtcAsync(provider, cancellationToken) is not null;

    /// <summary>
    /// Records a successful download ticket only for the generation that signed it.
    /// The gate serializes writers only within this process. Separate processes sharing the
    /// session file are not serialized, so this load-modify-save can race another process's
    /// invalidation exactly like every other writer of that file; the in-process generation
    /// fence still discards stale confirmations.
    /// </summary>
    public async Task ConfirmDownloadEntitlementAsync(
        string provider, ZarzSignedSession requestSession, CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(provider);
        var gate = GetGate(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var current = await LoadNoLockAsync(normalized, cancellationToken);
            if (current is null || !current.IsUsableAt(Now)
                || IsScopeMismatch(normalized, current) || !SameGeneration(current, requestSession)
                || current.InvalidationVersion != requestSession.InvalidationVersion
                || current.GatewayConfirmedAtUtc != requestSession.GatewayConfirmedAtUtc)
            {
                return;
            }

            var previous = current.Copy();
            current.DownloadEntitlementConfirmedAtUtc = Now;
            await SaveAndPublishNoLockAsync(normalized, previous, current, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The durable gateway-confirmation instant for the currently saved session, if any.</summary>
    public async Task<DateTimeOffset?> GetLastGatewayConfirmedAtUtcAsync(string provider, CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(provider);
        var gate = GetGate(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var session = await LoadNoLockAsync(normalized, cancellationToken);
            return session is not null
                && session.IsUsableAt(Now)
                && session.GatewayConfirmedAtUtc is not null
                && !IsScopeMismatch(normalized, session)
                ? session.GatewayConfirmedAtUtc
                : null;
        }
        finally
        {
            gate.Release();
        }
    }

    private bool IsScopeMismatch(string provider, ZarzSignedSession? record = null)
    {
        var state = GetState(provider);
        string registered;
        lock (state.Sync)
        {
            registered = state.ScopeFingerprint;
        }
        if (string.IsNullOrEmpty(registered))
        {
            return false;
        }
        return record is not null
            && !string.IsNullOrEmpty(record.ScopeFingerprint)
            && !string.Equals(record.ScopeFingerprint, registered, StringComparison.Ordinal);
    }

    internal async Task<ZarzSignedSession?> ReadSessionAsync(string provider, CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(provider);
        var gate = GetGate(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            return (await LoadNoLockAsync(normalized, cancellationToken))?.Copy();
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<ZarzSignedSession> EnsureSessionAsync(
        string provider,
        Func<ZarzSignedSession?, CancellationToken, Task<ZarzSessionBootstrapResult>> bootstrap,
        CancellationToken cancellationToken)
        => EnsureSessionAsync(provider, bootstrap, refresh: null, cancellationToken);

    public async Task<ZarzSignedSession> EnsureSessionAsync(
        string provider,
        Func<ZarzSignedSession?, CancellationToken, Task<ZarzSessionBootstrapResult>> bootstrap,
        Func<ZarzSignedSession, CancellationToken, Task<ZarzSignedSession>>? refresh,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(provider);
        ZarzSignedSession? observed;
        bool refreshDue;
        var gate = GetGate(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            observed = await LoadNoLockAsync(normalized, cancellationToken);
            if (IsScopeMismatch(normalized, observed))
            {
                throw VerificationRequired(normalized);
            }

            refreshDue = observed?.IsUsableAt(Now) == true
                && refresh is not null
                && observed.NeedsRefreshAt(Now);
            if (observed?.IsUsableAt(Now) == true && !refreshDue)
            {
                return observed.Copy();
            }
        }
        finally
        {
            gate.Release();
        }

        return refreshDue
            ? await RefreshFlightAsync(normalized, observed!, refresh!, bootstrap, cancellationToken)
            : await BootstrapFlightAsync(normalized, observed, bootstrap, cancellationToken);
    }

    private async Task<ZarzSignedSession> RefreshFlightAsync(
        string provider,
        ZarzSignedSession observed,
        Func<ZarzSignedSession, CancellationToken, Task<ZarzSignedSession>> refresh,
        Func<ZarzSignedSession?, CancellationToken, Task<ZarzSessionBootstrapResult>> bootstrap,
        CancellationToken cancellationToken)
    {
        var state = GetState(provider);
        Task<ZarzSignedSession> flight;
        lock (state.Sync)
        {
            if (state.Refresh is null)
            {
                var completion = new TaskCompletionSource<ZarzSignedSession>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                flight = completion.Task;
                state.Refresh = flight;
                _ = RunRefreshWorkerAsync(
                    provider, observed, refresh,
                    state.InvalidationVersion, state.ScopeFingerprint, completion);
            }
            else
            {
                flight = state.Refresh;
            }
        }

        try
        {
            return (await flight.WaitAsync(cancellationToken)).Copy();
        }
        catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
        {
            // A failed refresh must not destroy a still-valid server lease. The worker already
            // reloaded persisted state; retry the owner's current session once via bootstrap.
            var gate = GetGate(provider);
            await gate.WaitAsync(cancellationToken);
            ZarzSignedSession? latest;
            try
            {
                latest = await LoadNoLockAsync(provider, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
            if (latest?.IsUsableAt(Now) == true && !latest.IsBlocked)
            {
                return latest.Copy();
            }
            return await BootstrapFlightAsync(provider, latest, bootstrap, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && IsDefinitiveSessionFailure(ex))
        {
            // Definitive rejection (session invalid / verification required): the stored
            // lease is gone, so bootstrap once in this same operation. A usable replacement
            // published concurrently is reused instead of bootstrapping again.
            var gate = GetGate(provider);
            await gate.WaitAsync(cancellationToken);
            ZarzSignedSession? latest;
            try
            {
                latest = await LoadNoLockAsync(provider, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
            if (latest?.IsUsableAt(Now) == true && !latest.IsBlocked)
            {
                return latest.Copy();
            }
            return await BootstrapFlightAsync(provider, latest, bootstrap, cancellationToken);
        }
    }

    private static bool IsDefinitiveSessionFailure(Exception exception)
    {
        var status = FallbackFailureClassifier.GetHttpStatusCode(exception);
        if (status is 429 or 503)
        {
            return false;
        }
        if (exception is TimeoutException or TaskCanceledException or OperationCanceledException)
        {
            return false;
        }

        var contract = FallbackFailureClassifier.GetZarzErrorContract(exception);
        if (contract is { Code: "SESSION_INVALID" or "VERIFY_REQUIRED" })
        {
            return true;
        }
        if (contract is { Code: "RATE_LIMITED" or "PROVIDER_UNAVAILABLE" })
        {
            return false;
        }

        var message = exception.Message;
        return message.Contains("verification is required", StringComparison.OrdinalIgnoreCase)
            || message.Contains("VERIFY_REQUIRED", StringComparison.OrdinalIgnoreCase)
            || message.Contains("SESSION_INVALID", StringComparison.OrdinalIgnoreCase)
            || message.Contains("session is invalid", StringComparison.OrdinalIgnoreCase);
    }

    private async Task RunRefreshWorkerAsync(
        string provider,
        ZarzSignedSession observed,
        Func<ZarzSignedSession, CancellationToken, Task<ZarzSignedSession>> refresh,
        long fence,
        string scope,
        TaskCompletionSource<ZarzSignedSession> completion)
    {
        ZarzSignedSession? refreshed = null;
        Exception? failure = null;
        try
        {
            // The stage owns its cancellation; every waiter applies its own token to the shared task.
            refreshed = await RunBoundedAsync(
                provider, "refresh", token => refresh(observed.Copy(), token), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failure = ex;
        }

        var gate = GetGate(provider);
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            var state = GetState(provider);
            var latest = await LoadNoLockAsync(provider, CancellationToken.None);
            if (Superseded(state, fence, scope, latest))
            {
                if (latest?.IsUsableAt(Now) == true)
                {
                    completion.TrySetResult(latest.Copy());
                }
                else
                {
                    completion.TrySetException(VerificationRequired(provider));
                }
                return;
            }

            if (refreshed?.IsUsableAt(Now) == true)
            {
                refreshed.InstallId = string.IsNullOrWhiteSpace(refreshed.InstallId)
                    ? observed.InstallId
                    : refreshed.InstallId;
                refreshed.Generation = observed.Generation;
                refreshed.InvalidationVersion = fence;
                refreshed.ScopeFingerprint = scope;
                refreshed.BlockedGeneration = null;
                refreshed.BlockedReason = null;
                refreshed.GatewayConfirmedAtUtc = Now;
                refreshed.DownloadEntitlementConfirmedAtUtc = null;
                refreshed.VerificationUrl = null;
                refreshed.ChallengeCreatedAtUtc = null;
                await SaveAndPublishNoLockAsync(provider, latest ?? observed, refreshed, CancellationToken.None);
                _logger.LogInformation(
                    "{Provider} signed-session stage={Stage} outcome={Outcome} generation={Generation}.",
                    LogSanitizer.OneLine(provider), "refresh", "succeeded", refreshed.Generation);
                completion.TrySetResult(refreshed.Copy());
                return;
            }

            if (latest?.IsUsableAt(Now) == true && !latest.IsBlocked)
            {
                // Visible, not debug-only: a silently failing refresh is how sessions
                // lapse at expiry while every status surface still claims "verified".
                // Safe fields only: exception text can embed a raw gateway body.
                _logger.LogWarning(
                    "{Provider} signed-session stage={Stage} outcome={Outcome} failureType={FailureType} httpStatus={HttpStatus} code={Code}; continuing with the current usable session until it expires.",
                    LogSanitizer.OneLine(provider), "refresh", "failed_continuing_current_lease",
                    failure?.GetType().Name ?? "none",
                    failure is null ? null : FallbackFailureClassifier.GetHttpStatusCode(failure),
                    failure is null ? null : FallbackFailureClassifier.GetZarzErrorContract(failure)?.Code);
                completion.TrySetResult(latest.Copy());
                return;
            }

            // A lost lease is never replaced by the captured snapshot. Preserve the original
            // failure so the caller can tell a definitive rejection (bootstrap recovery in
            // RefreshFlightAsync) from a transient one (no bootstrap, queue retry instead).
            completion.TrySetException(failure ?? VerificationRequired(provider));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            completion.TrySetException(ex);
        }
        finally
        {
            var state = GetState(provider);
            lock (state.Sync)
            {
                if (ReferenceEquals(state.Refresh, completion.Task))
                {
                    state.Refresh = null;
                }
            }
            gate.Release();
        }
    }

    private async Task<ZarzSignedSession> BootstrapFlightAsync(
        string provider,
        ZarzSignedSession? observed,
        Func<ZarzSignedSession?, CancellationToken, Task<ZarzSessionBootstrapResult>> bootstrap,
        CancellationToken cancellationToken)
    {
        var state = GetState(provider);
        Task<ZarzSessionBootstrapResult> flight;
        lock (state.Sync)
        {
            if (state.Bootstrap is null)
            {
                var completion = new TaskCompletionSource<ZarzSessionBootstrapResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                flight = completion.Task;
                state.Bootstrap = flight;
                _ = RunBootstrapWorkerAsync(
                    provider, observed, bootstrap,
                    state.InvalidationVersion, state.ScopeFingerprint, completion);
            }
            else
            {
                flight = state.Bootstrap;
            }
        }

        var result = await flight.WaitAsync(cancellationToken);
        if (!result.Session.IsUsableAt(Now))
        {
            throw VerificationRequired(provider);
        }
        // Re-read before returning: a late invalidation must not hand out a stale snapshot.
        var gate = GetGate(provider);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var latest = await LoadNoLockAsync(provider, cancellationToken);
            if (latest?.IsUsableAt(Now) == true)
            {
                return latest.Copy();
            }
            throw VerificationRequired(provider);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RunBootstrapWorkerAsync(
        string provider,
        ZarzSignedSession? observed,
        Func<ZarzSignedSession?, CancellationToken, Task<ZarzSessionBootstrapResult>> bootstrap,
        long fence,
        string scope,
        TaskCompletionSource<ZarzSessionBootstrapResult> completion)
    {
        ZarzSessionBootstrapResult? result = null;
        try
        {
            result = await RunBoundedAsync(
                provider, "bootstrap", token => bootstrap(observed?.Copy(), token), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Safe fields only: exception text can embed a raw gateway body.
            _logger.LogWarning(
                "{Provider} signed-session stage={Stage} outcome={Outcome} failureType={FailureType} httpStatus={HttpStatus} code={Code}.",
                LogSanitizer.OneLine(provider), "bootstrap", "failed", ex.GetType().Name,
                FallbackFailureClassifier.GetHttpStatusCode(ex),
                FallbackFailureClassifier.GetZarzErrorContract(ex)?.Code);
            completion.TrySetException(ex);
        }

        if (result is null)
        {
            ClearBootstrapFlight(provider, completion);
            return;
        }

        if (result.Session?.IsUsableAt(Now) == true)
        {
            _logger.LogInformation(
                "{Provider} signed-session stage={Stage} outcome={Outcome}.",
                LogSanitizer.OneLine(provider), "bootstrap", "session_issued");
        }
        else
        {
            _logger.LogWarning(
                "{Provider} signed-session stage={Stage} outcome={Outcome}.",
                LogSanitizer.OneLine(provider), "bootstrap", "challenge");
        }

        var gate = GetGate(provider);
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            var state = GetState(provider);
            var latest = await LoadNoLockAsync(provider, CancellationToken.None);
            if (Superseded(state, fence, scope, latest))
            {
                if (latest?.IsUsableAt(Now) == true)
                {
                    completion.TrySetResult(new(latest.Copy(), null));
                }
                else
                {
                    completion.TrySetException(VerificationRequired(provider));
                }
                return;
            }
            if (latest?.IsUsableAt(Now) == true)
            {
                completion.TrySetResult(new(latest.Copy(), null));
                return;
            }

            var updated = NormalizeReplacement(latest ?? observed, result.Session);
            updated.ScopeFingerprint = scope;
            updated.InvalidationVersion = fence;
            ApplyChallenge(updated, result.VerificationUrl);
            await SaveAndPublishNoLockAsync(provider, latest ?? observed, updated, CancellationToken.None);
            completion.TrySetResult(new(updated.Copy(), result.VerificationUrl));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            completion.TrySetException(ex);
        }
        finally
        {
            ClearBootstrapFlight(provider, completion);
            gate.Release();
        }
    }

    private void ClearBootstrapFlight(string provider, TaskCompletionSource<ZarzSessionBootstrapResult> completion)
    {
        var state = GetState(provider);
        lock (state.Sync)
        {
            if (ReferenceEquals(state.Bootstrap, completion.Task))
            {
                state.Bootstrap = null;
            }
        }
    }

    private bool Superseded(ScopeState state, long fence, string scope, ZarzSignedSession? latest)
    {
        lock (state.Sync)
        {
            if (state.InvalidationVersion != fence
                || (!string.IsNullOrEmpty(scope)
                    && !string.Equals(state.ScopeFingerprint, scope, StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return latest is not null
            && !string.IsNullOrEmpty(scope)
            && !string.IsNullOrEmpty(latest.ScopeFingerprint)
            && !string.Equals(latest.ScopeFingerprint, scope, StringComparison.Ordinal);
    }

    private async Task<T> RunBoundedAsync<T>(
        string provider,
        string stage,
        Func<CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SessionStageTimeout);
        try
        {
            return await work(timeout.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "{Provider} signed-session {Stage} exceeded {TimeoutSeconds}s and was abandoned.",
                LogSanitizer.OneLine(provider),
                stage,
                SessionStageTimeout.TotalSeconds);
            throw new TimeoutException($"{provider} signed-session {stage} timed out.");
        }
    }

    public async Task<string?> BeginVerificationAsync(
        string provider,
        Func<ZarzSignedSession?, CancellationToken, Task<ZarzSessionBootstrapResult>> bootstrap,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(provider);
        var gate = GetGate(normalized);
        ZarzSignedSession? observed;
        await gate.WaitAsync(cancellationToken);
        try
        {
            observed = await LoadNoLockAsync(normalized, cancellationToken);
            if (observed?.IsUsableAt(Now) == true)
            {
                return null;
            }
        }
        finally
        {
            gate.Release();
        }

        // Reuse the coalesced bootstrap flight so two verification requests mint one challenge.
        var state = GetState(normalized);
        Task<ZarzSessionBootstrapResult> flight;
        lock (state.Sync)
        {
            if (state.Bootstrap is null)
            {
                var completion = new TaskCompletionSource<ZarzSessionBootstrapResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                flight = completion.Task;
                state.Bootstrap = flight;
                _ = RunBootstrapWorkerAsync(
                    normalized, observed, bootstrap,
                    state.InvalidationVersion, state.ScopeFingerprint, completion);
            }
            else
            {
                flight = state.Bootstrap;
            }
        }

        var result = await flight.WaitAsync(cancellationToken);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var latest = await LoadNoLockAsync(normalized, cancellationToken);
            if (latest?.IsUsableAt(Now) == true)
            {
                return null;
            }
            return result.VerificationUrl;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task CompleteVerificationAsync(
        string provider,
        string grant,
        Func<ZarzSignedSession, string, CancellationToken, Task<ZarzSignedSession>> exchange,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(provider);
        var grantHash = ZarzSignedSessionContract.HashGrant(grant);
        var state = GetState(normalized);
        var gate = GetGate(normalized);
        ZarzSignedSession current;
        Task exchangeTask;
        await gate.WaitAsync(cancellationToken);
        try
        {
            current = await LoadNoLockAsync(normalized, cancellationToken)
                ?? throw new InvalidOperationException($"Start {DisplayName(normalized)} public download verification first.");
            bool alreadyCompleted;
            // The completed-grant check and single-flight registration must be one
            // atomic decision. Otherwise a caller that passed the earlier check can
            // register a second exchange after the first one publishes and removes
            // its flight entry, which is a load-dependent duplicate exchange.
            lock (state.Sync)
            {
                alreadyCompleted = string.Equals(
                    state.CompletedGrantHash, grantHash, StringComparison.Ordinal);
                if (!state.Exchanges.TryGetValue(grantHash, out exchangeTask!))
                {
                    var completion = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    exchangeTask = completion.Task;
                    state.Exchanges[grantHash] = exchangeTask;
                    _ = RunExchangeWorkerAsync(
                        normalized, current.Copy(), grant, grantHash, exchange,
                        state.InvalidationVersion, state.ScopeFingerprint, completion);
                }
            }
            if (alreadyCompleted && current.IsUsableAt(Now))
            {
                current.BlockedGeneration = null;
                current.BlockedReason = null;
                current.VerificationUrl = null;
                current.ChallengeCreatedAtUtc = null;
                await SaveAndPublishNoLockAsync(normalized, current, current, cancellationToken);
                return;
            }
        }
        finally
        {
            gate.Release();
        }

        await exchangeTask.WaitAsync(cancellationToken);
    }

    private async Task RunExchangeWorkerAsync(
        string provider,
        ZarzSignedSession current,
        string grant,
        string grantHash,
        Func<ZarzSignedSession, string, CancellationToken, Task<ZarzSignedSession>> exchange,
        long fence,
        string scope,
        TaskCompletionSource completion)
    {
        var state = GetState(provider);
        try
        {
            Task? previous;
            lock (state.Sync)
            {
                previous = state.ExchangeSlot;
                state.ExchangeSlot = completion.Task;
            }
            if (previous is not null)
            {
                await previous.WaitAsync(CancellationToken.None);
            }

            ZarzSignedSession? exchanged = null;
            try
            {
                exchanged = await RunBoundedAsync(
                    provider, "verification exchange",
                    token => exchange(current.Copy(), grant, token), CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                completion.TrySetException(ex);
            }
            if (exchanged is null)
            {
                return;
            }
            if (!exchanged.HasCredentials || exchanged.IsExpiredAt(Now))
            {
                completion.TrySetException(new InvalidOperationException(
                    $"{DisplayName(provider)} session exchange did not return a usable session."));
                return;
            }

            var gate = GetGate(provider);
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                var latest = await LoadNoLockAsync(provider, CancellationToken.None);
                if (Superseded(state, fence, scope, latest))
                {
                    if (latest?.IsUsableAt(Now) == true)
                    {
                        completion.TrySetResult();
                    }
                    else
                    {
                        completion.TrySetException(VerificationRequired(provider));
                    }
                    return;
                }

                var previousRecord = latest ?? current;
                exchanged.InstallId = string.IsNullOrWhiteSpace(exchanged.InstallId)
                    ? previousRecord.InstallId
                    : exchanged.InstallId;
                exchanged.Generation = Math.Max(previousRecord.Generation + 1, exchanged.Generation);
                exchanged.BlockedGeneration = null;
                exchanged.BlockedReason = null;
                exchanged.GatewayConfirmedAtUtc = Now;
                exchanged.DownloadEntitlementConfirmedAtUtc = null;
                exchanged.VerificationUrl = null;
                exchanged.ChallengeCreatedAtUtc = null;
                exchanged.CompletedGrantHash = grantHash;
                exchanged.ScopeFingerprint = scope;
                long publishFence;
                lock (state.Sync)
                {
                    // A completed verification exchange supersedes every in-flight operation
                    // started before it: their fence no longer matches, so a slower refresh or
                    // bootstrap response cannot overwrite the freshly verified credentials.
                    state.InvalidationVersion++;
                    publishFence = state.InvalidationVersion;
                    state.CompletedGrantHash = grantHash;
                }
                exchanged.InvalidationVersion = publishFence;
                await SaveAndPublishNoLockAsync(provider, previousRecord, exchanged, CancellationToken.None);
                _logger.LogInformation(
                    "{Provider} signed-session stage={Stage} outcome={Outcome} generation={Generation}.",
                    LogSanitizer.OneLine(provider), "verification_exchange", "succeeded", exchanged.Generation);
                completion.TrySetResult();
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            completion.TrySetException(ex);
        }
        finally
        {
            lock (state.Sync)
            {
                if (ReferenceEquals(state.ExchangeSlot, completion.Task))
                {
                    state.ExchangeSlot = null;
                }
                state.Exchanges.TryRemove(grantHash, out _);
            }
        }
    }

    public async Task<ZarzResponseDisposition> ProcessResponseAsync(
        string provider,
        ZarzSignedSession requestSession,
        HttpStatusCode statusCode,
        string responseBody,
        CancellationToken cancellationToken,
        string? stage = null)
    {
        var contract = ParseContract(responseBody);
        var disposition = Classify(statusCode, contract);
        if (disposition is not (ZarzResponseDisposition.SessionInvalid
            or ZarzResponseDisposition.VerificationRequired
            or ZarzResponseDisposition.RequestAuthenticationInvalid))
        {
            return disposition;
        }

        var normalized = NormalizeProvider(provider);
        var gate = GetGate(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var current = await LoadNoLockAsync(normalized, cancellationToken);
            if (current is null || !SameGeneration(current, requestSession))
            {
                return ZarzResponseDisposition.RetryWithCurrentSession;
            }

            // Restored published behaviour (v0.1.30.1-pre): a request-authentication
            // rejection leaves the saved generation untouched. Status/readiness keep
            // reporting it as-is and the next dispatch retries the same credentials (or a
            // concurrent replacement). Only SessionInvalid / VerificationRequired mutate
            // the stored session below.
            if (disposition == ZarzResponseDisposition.RequestAuthenticationInvalid)
            {
                return disposition;
            }

            var state = GetState(normalized);
            lock (state.Sync)
            {
                state.InvalidationVersion++;
                state.CompletedGrantHash = null;
            }

            var previous = current.Copy();
            if (disposition == ZarzResponseDisposition.SessionInvalid)
            {
                current.SessionId = string.Empty;
                current.SessionSecret = string.Empty;
                current.ExpiresAt = null;
                current.BlockedGeneration = null;
                current.BlockedReason = null;
                current.GatewayConfirmedAtUtc = null;
                current.DownloadEntitlementConfirmedAtUtc = null;
                current.VerificationUrl = null;
                current.ChallengeCreatedAtUtc = null;
            }
            else
            {
                current.BlockedGeneration = current.Generation;
                current.BlockedReason = ZarzSignedSessionContract.BlockedReasonVerification;
                current.DownloadEntitlementConfirmedAtUtc = null;
            }
            current.InvalidationVersion = state.InvalidationVersion;

            // Visible, sanitized, and once per definitive rejection: this is the record of
            // which session generation the gateway rejected and why. No response body, ticket,
            // secret or grant is ever included.
            _logger.LogWarning(
                "{Provider} signed-session {Stage} request was rejected by the gateway "
                    + "(HTTP {StatusCode}, code={Code}, action={Action}); session generation {Generation} invalidated ({Disposition}).",
                LogSanitizer.OneLine(normalized),
                string.IsNullOrWhiteSpace(stage) ? "request" : stage,
                (int)statusCode,
                contract.Code,
                string.IsNullOrWhiteSpace(contract.Action) ? "none" : contract.Action,
                current.Generation,
                disposition);

            await SaveAndPublishNoLockAsync(normalized, previous, current, cancellationToken);
            return disposition;
        }
        finally
        {
            gate.Release();
        }
    }

    internal static ZarzResponseDisposition Classify(HttpStatusCode statusCode, ZarzErrorContract contract)
    {
        if (contract.Origin != "gateway")
        {
            return ZarzResponseDisposition.None;
        }

        if (statusCode == HttpStatusCode.Unauthorized
            && contract.Code == "SESSION_INVALID"
            && contract.Action == "bootstrap_session")
        {
            return ZarzResponseDisposition.SessionInvalid;
        }

        if (statusCode == HttpStatusCode.PreconditionRequired
            && contract.Code == "VERIFY_REQUIRED"
            && contract.Action == "verify")
        {
            return ZarzResponseDisposition.VerificationRequired;
        }

        if (statusCode == HttpStatusCode.Forbidden
            && contract.Code == "REQUEST_AUTH_INVALID"
            && string.IsNullOrWhiteSpace(contract.Action))
        {
            return ZarzResponseDisposition.RequestAuthenticationInvalid;
        }

        return ZarzResponseDisposition.None;
    }

    internal static ZarzErrorContract ParseContract(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return new();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<ZarzErrorContract>(responseBody, JsonOptions) ?? new();
            parsed.Code = (parsed.Code ?? string.Empty).Trim().ToUpperInvariant();
            parsed.Origin = (parsed.Origin ?? string.Empty).Trim().ToLowerInvariant();
            parsed.Action = (parsed.Action ?? string.Empty).Trim().ToLowerInvariant();
            parsed.RetryMode = (parsed.RetryMode ?? string.Empty).Trim().ToLowerInvariant();
            return parsed;
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private async Task<ZarzSignedSession?> LoadNoLockAsync(string provider, CancellationToken cancellationToken)
    {
        var path = ResolvePath(provider);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken);
            var record = JsonSerializer.Deserialize<ZarzSignedSession>(json, JsonOptions);
            if (record is not null && string.IsNullOrWhiteSpace(record.InstallId))
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                record.InstallId = ReadString(root, "InstallId", "install_id");
                record.SessionId = ReadString(root, "SessionId", "session_id");
                record.SessionSecret = ReadString(root, "SessionSecret", "session_secret");
                record.ExpiresAt = ReadDateTimeOffset(root, "ExpiresAt", "expires_at");
            }
            if (record is not null && record.Generation <= 0)
            {
                record.Generation = 1;
            }
            if (record is not null)
            {
                record.ScopeFingerprint ??= string.Empty;
                record.InvalidationVersion = Math.Max(0, record.InvalidationVersion);
            }
            return record;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Failed to load {Provider} Zarz signed session.", LogSanitizer.OneLine(provider));
            return null;
        }
    }

    private static string ReadString(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString()?.Trim() ?? string.Empty;
            }
        }
        return string.Empty;
    }

    private static DateTimeOffset? ReadDateTimeOffset(JsonElement root, params string[] names)
    {
        var value = ReadString(root, names);
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;
    }

    private async Task SaveAndPublishNoLockAsync(
        string provider,
        ZarzSignedSession? previous,
        ZarzSignedSession current,
        CancellationToken cancellationToken)
    {
        var path = ResolvePath(provider);
        var directory = Path.GetDirectoryName(path) ?? DeezSpoTagDataRootResolver.Resolve();
        Directory.CreateDirectory(directory);
        var temporaryPath = path + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(current, JsonOptions), cancellationToken);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.Move(temporaryPath, path, true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var wasUsable = previous?.IsUsableAt(Now) == true;
        if (wasUsable != current.IsUsableAt(Now) || previous?.IsBlocked != current.IsBlocked)
        {
            StateChanged?.Invoke(this, new(provider, current.IsUsableAt(Now), current.IsBlocked));
        }
    }

    private ZarzSignedSession NormalizeReplacement(ZarzSignedSession? current, ZarzSignedSession replacement)
    {
        replacement.DownloadEntitlementConfirmedAtUtc = null;
        replacement.InstallId = string.IsNullOrWhiteSpace(replacement.InstallId)
            ? current?.InstallId ?? string.Empty
            : replacement.InstallId;
        var currentGeneration = current?.Generation ?? 0;
        if (replacement.HasCredentials)
        {
            replacement.Generation = Math.Max(
                currentGeneration + (SameCredentials(current, replacement) ? 0 : 1),
                1);
        }
        else
        {
            replacement.Generation = Math.Max(currentGeneration, 1);
        }
        if (replacement.HasCredentials && !replacement.IsExpiredAt(Now))
        {
            replacement.BlockedGeneration = null;
            replacement.BlockedReason = null;
            replacement.GatewayConfirmedAtUtc = Now;
        }
        else
        {
            replacement.GatewayConfirmedAtUtc = null;
        }
        return replacement;
    }

    private void ApplyChallenge(ZarzSignedSession session, string? verificationUrl)
    {
        if (string.IsNullOrWhiteSpace(verificationUrl))
        {
            session.VerificationUrl = null;
            session.ChallengeCreatedAtUtc = null;
            return;
        }
        session.VerificationUrl = verificationUrl.Trim();
        session.ChallengeCreatedAtUtc = Now;
    }

    private bool HasFreshChallenge(ZarzSignedSession? session)
        => session is not null
           && !string.IsNullOrWhiteSpace(session.VerificationUrl)
           && session.ChallengeCreatedAtUtc.HasValue
           && session.ChallengeCreatedAtUtc.Value > Now.Subtract(PendingChallengeLifetime);

    private SemaphoreSlim GetGate(string provider)
    {
        var normalized = NormalizeProvider(provider);
        lock (_gatesLock)
        {
            if (!_gates.TryGetValue(normalized, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _gates[normalized] = gate;
            }
            return gate;
        }
    }

    private static string ResolvePath(string provider)
        => Path.Join(DeezSpoTagDataRootResolver.Resolve(), NormalizeProvider(provider), "zarz-signed-session.json");

    private static string NormalizeProvider(string provider)
        => provider.Trim().ToLowerInvariant() switch
        {
            "amazon" => "amazon",
            "qobuz" => "qobuz",
            "tidal" => "tidal",
            "deezer" => "deezer",
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unsupported Zarz session provider.")
        };

    private static string DisplayName(string provider)
        => NormalizeProvider(provider) switch
        {
            "amazon" => "Amazon",
            "qobuz" => "Qobuz",
            "deezer" => "Deezer",
            _ => "Tidal"
        };

    private static InvalidOperationException VerificationRequired(string provider)
        => new($"{DisplayName(provider)} public download verification is required.");

    private static bool SameGeneration(ZarzSignedSession left, ZarzSignedSession right)
        => left.Generation == right.Generation && SameCredentials(left, right);

    private static bool SameCredentials(ZarzSignedSession? left, ZarzSignedSession? right)
        => left is not null && right is not null
           && string.Equals(left.SessionId, right.SessionId, StringComparison.Ordinal)
           && string.Equals(left.SessionSecret, right.SessionSecret, StringComparison.Ordinal);
}

public sealed class ZarzSignedSession
{
    [JsonPropertyName("install_id")]
    public string InstallId { get; set; } = string.Empty;

    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = string.Empty;

    [JsonPropertyName("session_secret")]
    public string SessionSecret { get; set; } = string.Empty;

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; set; }

    [JsonPropertyName("generation")]
    public long Generation { get; set; } = 1;

    [JsonPropertyName("blocked_generation")]
    public long? BlockedGeneration { get; set; }

    /// <summary>
    /// Why the current generation was blocked: the gateway demanded a fresh interactive
    /// verification ("verification") or rejected the request authentication ("request_auth").
    /// Diagnostic only: recovery paths re-bootstrap regardless of the recorded reason.
    /// </summary>
    [JsonPropertyName("blocked_reason")]
    public string? BlockedReason { get; set; }

    /// <summary>
    /// When the saved credentials were last issued or renewed by the gateway and persisted.
    /// Durable across restart so a recovery that completed just before a stop still converges.
    /// Null for legacy records and cleared when the credentials are invalidated.
    /// </summary>
    [JsonPropertyName("gateway_confirmed_at_utc")]
    public DateTimeOffset? GatewayConfirmedAtUtc { get; set; }

    [JsonPropertyName("download_entitlement_confirmed_at_utc")]
    public DateTimeOffset? DownloadEntitlementConfirmedAtUtc { get; set; }

    [JsonPropertyName("verification_url")]
    public string? VerificationUrl { get; set; }

    [JsonPropertyName("challenge_created_at_utc")]
    public DateTimeOffset? ChallengeCreatedAtUtc { get; set; }

    [JsonPropertyName("completed_grant_hash")]
    public string? CompletedGrantHash { get; set; }

    /// <summary>Additive scope identity; empty means an unchanged legacy pre-plan record.</summary>
    [JsonPropertyName("scope_fingerprint")]
    public string ScopeFingerprint { get; set; } = string.Empty;

    /// <summary>Additive invalidation fence, independent of credential Generation.</summary>
    [JsonPropertyName("invalidation_version")]
    public long InvalidationVersion { get; set; }

    [JsonIgnore]
    public bool HasCredentials => !string.IsNullOrWhiteSpace(SessionId) && !string.IsNullOrWhiteSpace(SessionSecret);

    [JsonIgnore]
    public bool IsBlocked => BlockedGeneration.HasValue && BlockedGeneration.Value == Generation;

    [JsonIgnore]
    public bool IsUsable => IsUsableAt(DateTimeOffset.UtcNow);

    [JsonIgnore]
    public bool IsExpired => IsExpiredAt(DateTimeOffset.UtcNow);

    /// <summary>SpotiFLAC refreshes when the server expiry is within one hour.</summary>
    [JsonIgnore]
    public bool NeedsRefresh => NeedsRefreshAt(DateTimeOffset.UtcNow);

    public bool IsExpiredAt(DateTimeOffset utcNow)
        => ExpiresAt.HasValue && ExpiresAt.Value <= utcNow;

    public bool IsUsableAt(DateTimeOffset utcNow)
        => HasCredentials && !IsExpiredAt(utcNow) && !IsBlocked;

    public bool NeedsRefreshAt(DateTimeOffset utcNow)
        => IsUsableAt(utcNow)
           && ExpiresAt.HasValue
           && ExpiresAt.Value > utcNow
           && ExpiresAt.Value - utcNow <= ZarzSignedSessionContract.RefreshSkew;

    public ZarzSignedSession Copy() => (ZarzSignedSession)MemberwiseClone();
}

public sealed record ZarzSessionBootstrapResult(ZarzSignedSession Session, string? VerificationUrl);

public sealed record ZarzSessionStatus(
    bool Authenticated,
    string Status,
    DateTimeOffset? ExpiresAtUtc,
    DateTimeOffset CheckedAtUtc,
    DateTimeOffset? DownloadEntitlementConfirmedAtUtc = null,
    DateTimeOffset? GatewayConfirmedAtUtc = null);

public sealed record ZarzSessionStateChangedEventArgs(string Provider, bool IsUsable, bool VerificationRequired);

public sealed class ZarzSessionRateLimitException : InvalidOperationException
{
    public ZarzSessionRateLimitException(string message, int? retryAfterSeconds = null)
        : base(message)
    {
        RetryAfterSeconds = retryAfterSeconds;
    }

    public int? RetryAfterSeconds { get; }

    public static ZarzSessionRateLimitException? TryCreate(
        string operation,
        HttpStatusCode statusCode,
        string responseBody,
        HttpResponseMessage? response = null)
    {
        if (statusCode != HttpStatusCode.TooManyRequests)
        {
            return null;
        }

        var retryAfter = ZarzSignedSessionContract.ReadRetryAfterSeconds(response, responseBody);
        var suffix = retryAfter.HasValue ? $" Retry after {retryAfter.Value} seconds." : string.Empty;
        return new($"{operation} is temporarily rate limited.{suffix}", retryAfter);
    }
}

/// <summary>
/// Shared SpotiFLAC-compatible signed-session request contract (Zarz gateway).
/// </summary>
public static class ZarzSignedSessionContract
{
    public const string Platform = "extension";
    public const string SchemeLabel = "ZARZ-HMAC-V1";
    public const string HeaderPrefix = "X-Zarz-";
    public const string RefreshPath = "/session/refresh";
    public const int TimeWindowSeconds = 300;
    public const int ExchangeMaxAttempts = 3;
    public const int MaxTicketedDownloadAttempts = 5; // initial send plus at most four ticket-loop retries
    private const int MaxLegacyTransportRetries = 3; // DeezSpoTag compatibility, contract-less transport only
    private static readonly TimeSpan TicketRetryBase = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan TicketRetryCeiling = TimeSpan.FromMilliseconds(4000);
    public static readonly TimeSpan RefreshSkew = TimeSpan.FromHours(1);
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>The stored generation was blocked because the gateway demanded interactive verification.</summary>
    public const string BlockedReasonVerification = "verification";

    /// <summary>The stored generation was blocked because the gateway rejected its request authentication.</summary>
    public const string BlockedReasonRequestAuth = "request_auth";

    /// <summary>Recover a provider operation without consuming a new ticket unless instructed.</summary>
    public static Task<HttpResponseMessage> SendTicketedDownloadAsync(
        Func<CancellationToken, Task<string>> issueTicket,
        Func<string, CancellationToken, Task<HttpResponseMessage>> send,
        CancellationToken cancellationToken)
        => SendTicketedDownloadWithinBudgetAsync(issueTicket, send, TimeSpan.FromSeconds(60), cancellationToken);

    public static Task<HttpResponseMessage> SendTicketedDownloadWithinBudgetAsync(
        Func<CancellationToken, Task<string>> issueTicket,
        Func<string, CancellationToken, Task<HttpResponseMessage>> send,
        TimeSpan resolutionBudget,
        CancellationToken cancellationToken)
        => SendTicketedDownloadWithinBudgetAsync(
            issueTicket, send, resolutionBudget, cancellationToken, TimeProvider.System, null);

    internal static async Task<HttpResponseMessage> SendTicketedDownloadWithinBudgetAsync(
        Func<CancellationToken, Task<string>> issueTicket,
        Func<string, CancellationToken, Task<HttpResponseMessage>> send,
        TimeSpan resolutionBudget,
        CancellationToken cancellationToken,
        TimeProvider clock,
        Func<TimeSpan, CancellationToken, Task>? delayWork)
    {
        if (resolutionBudget <= TimeSpan.Zero) throw new TimeoutException("Stream resolution budget exhausted.");
        var callerToken = cancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        deadline.CancelAfter(resolutionBudget);
        cancellationToken = deadline.Token;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        Task DelayAsync(TimeSpan delay)
            => delayWork is null ? Task.Delay(delay, cancellationToken) : delayWork(delay, cancellationToken);

        try
        {
            string? ticket = null;
            for (var attempt = 0; attempt < MaxTicketedDownloadAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ticket ??= await issueTicket(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                HttpResponseMessage response;
                try
                {
                    response = await send(ticket, cancellationToken);
                }
                catch (Exception ex) when (attempt < MaxLegacyTransportRetries
                    && !cancellationToken.IsCancellationRequested
                    && (ex is HttpRequestException { StatusCode: null } or TaskCanceledException))
                {
                    // DeezSpoTag compatibility for endpoints without an error contract. It never
                    // authorizes a new operation, a different route or a conclusive absence verdict.
                    ticket = null;
                    var delay = TimeSpan.FromMilliseconds(500 * (attempt + 1));
                    if (delay >= resolutionBudget - elapsed.Elapsed)
                    {
                        throw new TimeoutException("Transport retry exceeds the remaining stream resolution budget.", ex);
                    }
                    await DelayAsync(delay);
                    continue;
                }

                var disposition = await ProcessTicketedResponseAsync(
                    response, attempt, resolutionBudget, elapsed, clock, cancellationToken);
                if (disposition.ReturnResponse || disposition.Retry is null)
                {
                    return response;
                }

                // No request leaves before the authoritative retry instant. A deadline longer
                // than the remaining descriptor budget becomes a typed deferral, not an early send.
                response.Dispose();
                await DelayAsync(disposition.Retry.Delay);
                if (disposition.Retry.TicketMode == "new_ticket")
                {
                    ticket = null;
                }
            }
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Stream resolution budget exhausted.", ex);
        }

        throw new TimeoutException("Stream resolution budget exhausted.");
    }

    private sealed record TicketedRetry(string TicketMode, TimeSpan Delay);

    private sealed record TicketedResponseDisposition(bool ReturnResponse, TicketedRetry? Retry);

    private static async Task<TicketedResponseDisposition> ProcessTicketedResponseAsync(
        HttpResponseMessage response,
        int attempt,
        TimeSpan resolutionBudget,
        System.Diagnostics.Stopwatch elapsed,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested)
            {
                response.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (response.IsSuccessStatusCode)
            {
                return new TicketedResponseDisposition(true, null);
            }

            return new TicketedResponseDisposition(
                false,
                await EvaluateTicketedResponseAsync(response, attempt, resolutionBudget, elapsed, clock, cancellationToken));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static async Task<TicketedRetry?> EvaluateTicketedResponseAsync(
        HttpResponseMessage response,
        int attempt,
        TimeSpan resolutionBudget,
        System.Diagnostics.Stopwatch elapsed,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var (contract, hasContract) = TryParseTicketedErrorContract(body);
        var legacyTransient = !hasContract
            && (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
                || (int)response.StatusCode >= 500);
        var mode = legacyTransient ? "new_ticket" : contract?.RetryMode?.Trim().ToLowerInvariant();
        var sameOperation = ZarzSessionClient.IsProviderRetry(response.StatusCode, contract ?? new ZarzErrorContract());
        if (attempt >= MaxTicketedDownloadAttempts - 1
            || (!legacyTransient && contract?.Retryable != true)
            || sameOperation
            || !(mode is "poll_existing" or "new_ticket"))
        {
            return null;
        }

        var advertisedSeconds = ReadRetryAfterSeconds(response, body) ?? 0;
        var exponentialMs = Math.Min(TicketRetryCeiling.TotalMilliseconds,
            TicketRetryBase.TotalMilliseconds * Math.Pow(2, attempt));
        var jitterCeiling = Math.Max(25, exponentialMs / 4);
        var jitterMs = Random.Shared.Next(0, (int)jitterCeiling);
        var delay = TimeSpan.FromMilliseconds(Math.Max(exponentialMs + jitterMs, advertisedSeconds * 1000d));
        if (delay >= resolutionBudget - elapsed.Elapsed)
        {
            var timeout = new TimeoutException("Provider retry exceeds the remaining stream resolution budget.");
            var retryContract = contract ?? new ZarzErrorContract();
            retryContract.RetryAfterSeconds = Math.Max(retryContract.RetryAfterSeconds, advertisedSeconds);
            timeout.Data["ZarzErrorContract"] = retryContract;
            timeout.Data[FallbackFailureClassifier.ProviderRetryAfterUtc] =
                clock.GetUtcNow().AddSeconds(Math.Max(advertisedSeconds, delay.TotalSeconds));
            throw timeout;
        }

        return new TicketedRetry(mode!, delay);
    }

    private static (ZarzErrorContract? Contract, bool HasContract) TryParseTicketedErrorContract(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, false);
            }

            var hasContract = document.RootElement.TryGetProperty("retryable", out _)
                || document.RootElement.TryGetProperty("retry_mode", out _)
                || document.RootElement.TryGetProperty("code", out _);
            return (ZarzSignedSessionCoordinator.ParseContract(body), hasContract);
        }
        catch (JsonException)
        {
            // Body is not a recognizable error contract; fall back to the legacy
            // transient heuristics, matching ParseContract's explicit default behavior.
            return (null, false);
        }
    }

    public static string BuildBootstrapQuery(string installId, string appVersion)
        => string.Join(
            '&',
            new Dictionary<string, string>
            {
                ["app_version"] = appVersion,
                ["install_id"] = installId
            }.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

    /// <summary>
    /// Same-origin HTTPS callback for DeezSpoTag web. The verification popup returns here with
    /// <c>grant</c> so the opener can finish the public-download session.
    /// </summary>
    public static string BuildWebGrantCallbackUrl(string publicAppBaseUrl, string state)
    {
        var root = publicAppBaseUrl.Trim().TrimEnd('/');
        var callback = new UriBuilder($"{root}/api/public-download/session-grant")
        {
            Query = string.Join(
                '&',
                new Dictionary<string, string>
                {
                    ["cb_version"] = "v2grant",
                    ["state"] = state
                }.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"))
        };
        return callback.Uri.ToString();
    }

    public static string BuildChallengeUrl(
        string baseUrl,
        string challengePath,
        string challengeId,
        string state,
        string publicAppBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(publicAppBaseUrl))
        {
            return string.Empty;
        }

        var callback = BuildWebGrantCallbackUrl(publicAppBaseUrl, state);

        var challengeBase = new Uri(baseUrl.TrimEnd('/') + Path.AltDirectorySeparatorChar);
        var challengeUri = new Uri(challengeBase, challengePath.TrimStart('/'));
        var builder = new UriBuilder(challengeUri)
        {
            Query = string.Join(
                '&',
                new Dictionary<string, string>
                {
                    ["id"] = challengeId,
                    ["cb"] = callback
                }.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"))
        };
        return builder.Uri.ToString();
    }

    public static string ResolveVerificationUrl(
        string? authUrl,
        string? challengeUrl,
        string? challengeId,
        string baseUrl,
        string challengePath,
        string state,
        string? publicAppBaseUrl = null)
    {
        // Prefer challenge_id so DeezSpoTag controls the same-origin HTTPS callback.
        if (!string.IsNullOrWhiteSpace(challengeId) && !string.IsNullOrWhiteSpace(publicAppBaseUrl))
        {
            return BuildChallengeUrl(baseUrl, challengePath, challengeId.Trim(), state, publicAppBaseUrl);
        }

        if (!string.IsNullOrWhiteSpace(authUrl))
        {
            return authUrl.Trim();
        }

        if (!string.IsNullOrWhiteSpace(challengeUrl))
        {
            return challengeUrl.Trim();
        }

        return string.Empty;
    }

    public static string HashGrant(string grant)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(grant.Trim()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Dispatch eligibility for the three public Zarz routes. Diagnostic health is deliberately
    /// not an argument: an uncertain probe is not proof that a valid session cannot be used.
    /// </summary>
    public static bool IsPublicRouteEligible(
        bool enabled,
        bool requiresVerification,
        bool sessionUsable,
        DateTimeOffset? retryAtUtc,
        DateTimeOffset utcNow)
        => enabled
           && (!requiresVerification || sessionUsable)
           && (!retryAtUtc.HasValue || retryAtUtc.Value <= utcNow);

    /// <summary>
    /// One classification decision for all three Zarz providers. A null HealthCategory means the
    /// operation must not mutate provider health at all; it is never a provider success verdict.
    /// </summary>
    public static ZarzProviderFailure ClassifyProviderFailure(Exception exception, DateTimeOffset utcNow)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var contract = FallbackFailureClassifier.GetZarzErrorContract(exception);
        var status = FallbackFailureClassifier.GetHttpStatusCode(exception);
        var retryAt = FallbackFailureClassifier.GetRetryAfterUtc(exception);
        var message = exception.Message;

        if (status == 403
            && contract is { Code: "REQUEST_AUTH_INVALID", Origin: "gateway" }
            && string.IsNullOrWhiteSpace(contract.Action))
        {
            return new("request_auth_invalid", null, null, false);
        }

        if (contract is { Code: "VERIFY_REQUIRED" }
            || message.Contains("verification is required", StringComparison.OrdinalIgnoreCase)
            || message.Contains("VERIFY_REQUIRED", StringComparison.Ordinal))
        {
            return new("verification_required", "verification_required", null, true);
        }

        if (status == 429 || contract is { Code: "RATE_LIMITED" })
        {
            var seconds = contract?.RetryAfterSeconds > 0 ? contract.RetryAfterSeconds : 1;
            return new("rate_limited", "rate_limited",
                retryAt ?? utcNow.AddSeconds(seconds), false);
        }

        if (status == 503 && contract is { Code: "PROVIDER_UNAVAILABLE", Origin: "provider" })
        {
            return new("provider_unavailable", "provider_unavailable", retryAt, false);
        }

        if (IsTerminalRecordingEvidence(status, contract, message))
        {
            return new("track_unavailable", null, null, false);
        }

        if (exception is TimeoutException or TaskCanceledException
            || message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
        {
            return new("timeout", "timeout", retryAt, false);
        }

        return new("transient", "transient", retryAt, false);
    }

    private static bool IsTerminalRecordingEvidence(
        int? status, ZarzErrorContract? contract, string message)
    {
        if (contract is null && status != 404)
        {
            return false;
        }
        if (contract?.Retryable == true)
        {
            return false;
        }
        var code = contract?.Code ?? string.Empty;
        if (code is "TRACK_NOT_FOUND" or "TRACK_UNAVAILABLE" or "TRACK_NOT_AVAILABLE"
            or "QUALITY_UNAVAILABLE" or "TIER_UNAVAILABLE")
        {
            return true;
        }
        // A contract-less 404 (no attached contract, or a bare body such as
        // {"error":"Upstream request failed"}) carries no retry/origin evidence against
        // the provider: it is recording evidence for this identity, not a provider outage.
        return status == 404
            && (contract?.RetryMode ?? string.Empty) is "none" or ""
            && (contract?.Origin ?? string.Empty) is "provider" or "catalog" or "";
    }

    public static int? ReadRetryAfterSeconds(HttpResponseMessage? response, string? responseBody)
    {
        if (response?.Headers.RetryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
        {
            return (int)Math.Ceiling(delta.TotalSeconds);
        }

        if (response?.Headers.RetryAfter?.Date is DateTimeOffset date)
        {
            var seconds = (int)Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds);
            return seconds > 0 ? seconds : null;
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.TryGetProperty("retry_after", out var retryAfter)
                && retryAfter.TryGetInt32(out var value)
                && value > 0)
            {
                return value;
            }

            if (document.RootElement.TryGetProperty("retry_after_seconds", out var retryAfterSeconds)
                && retryAfterSeconds.TryGetInt32(out var seconds)
                && seconds > 0)
            {
                return seconds;
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    public static async Task DelayForRetryAsync(int? retryAfterSeconds, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(Math.Max(1, retryAfterSeconds ?? 1));
        if (delay > MaxRetryAfter)
        {
            delay = MaxRetryAfter;
        }

        await Task.Delay(delay, cancellationToken);
    }

    public static async Task<string> ExchangeGrantAsync(
        HttpClient client,
        Uri exchangeUri,
        string userAgent,
        string grant,
        string installId,
        string appVersion,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new
        {
            grant,
            install_id = installId,
            app_version = appVersion,
            platform = Platform
        });
        var bodyBytes = System.Text.Encoding.UTF8.GetBytes(payload);
        string? lastBody = null;
        HttpStatusCode lastStatus = 0;
        for (var attempt = 1; attempt <= ExchangeMaxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, exchangeUri)
            {
                Content = new ByteArrayContent(bodyBytes)
            };
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            using var response = await client.SendAsync(request, cancellationToken);
            lastBody = await response.Content.ReadAsStringAsync(cancellationToken);
            lastStatus = response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return lastBody;
            }

            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable && attempt < ExchangeMaxAttempts)
            {
                var retryAfter = ReadRetryAfterSeconds(response, lastBody);
                await DelayForRetryAsync(retryAfter, cancellationToken);
                continue;
            }

            var rateLimit = ZarzSessionRateLimitException.TryCreate(
                "session exchange",
                response.StatusCode,
                lastBody,
                response);
            if (rateLimit is not null)
            {
                throw rateLimit;
            }

            throw new InvalidOperationException(
                $"session exchange failed: HTTP {(int)response.StatusCode}: {lastBody.Trim()}");
        }

        throw new InvalidOperationException(
            $"session exchange failed: HTTP {(int)lastStatus}: {(lastBody ?? string.Empty).Trim()}");
    }
}

public enum ZarzResponseDisposition
{
    None,
    SessionInvalid,
    VerificationRequired,
    RequestAuthenticationInvalid,
    RetryWithCurrentSession
}

public sealed record ZarzProviderFailure(
    string FailureClass,
    string? HealthCategory,
    DateTimeOffset? RetryAtUtc,
    bool RequiresVerification);

public sealed class ZarzErrorContract
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("origin")]
    public string Origin { get; set; } = string.Empty;

    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("retryable")]
    public bool Retryable { get; set; }

    [JsonPropertyName("retry_mode")]
    public string RetryMode { get; set; } = string.Empty;

    [JsonPropertyName("retry_after_seconds")]
    public int RetryAfterSeconds { get; set; }
}
