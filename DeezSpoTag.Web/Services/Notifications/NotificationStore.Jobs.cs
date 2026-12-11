using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace DeezSpoTag.Web.Services.Notifications;

public sealed partial class NotificationStore
{
    /// <summary>Persists dispatch work before it is signalled to the in-process pump, so a crash
    /// between enqueue and processing cannot drop a notification. When a deterministic id is
    /// supplied (provider confirmations), enqueueing is idempotent: a live row with that id is
    /// kept as the single pending confirmation, a dead-lettered row is revived, and concurrent
    /// or repeated attempts from retries, restarts and other workers cannot create duplicates.
    /// Once the job completes and its row is removed, the same id may be enqueued again.</summary>
    public Task<string> EnqueueJobAsync(string kind, string payloadJson, CancellationToken cancellationToken = default,
        DateTimeOffset? dueUtc = null, string? deterministicId = null)
        => deterministicId is null
            ? EnqueueJobCoreAsync(kind, payloadJson, Guid.NewGuid().ToString("N"), dueUtc, cancellationToken)
            : WithTransactionAsync(async (connection, transaction) =>
            {
                var now = Format(_clock.GetUtcNow());
                var due = Format(dueUtc ?? _clock.GetUtcNow());
                string? existingStatus;
                await using (var select = connection.CreateCommand())
                {
                    select.Transaction = transaction;
                    select.CommandText = "SELECT status FROM notification_jobs WHERE id = @id LIMIT 1;";
                    select.Parameters.AddWithValue("@id", deterministicId);
                    existingStatus = await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
                }

                if (existingStatus == "dead")
                {
                    await using var revive = connection.CreateCommand();
                    revive.Transaction = transaction;
                    revive.CommandText = """
                        UPDATE notification_jobs
                        SET kind = @kind, payload_json = @payload, status = 'pending', attempts = 0,
                            next_attempt_utc = @due, lease_owner = NULL, lease_until_utc = NULL,
                            last_error = NULL, updated_utc = @now
                        WHERE id = @id;
                        """;
                    revive.Parameters.AddWithValue("@id", deterministicId);
                    revive.Parameters.AddWithValue("@kind", kind);
                    revive.Parameters.AddWithValue("@payload", payloadJson);
                    revive.Parameters.AddWithValue("@due", due);
                    revive.Parameters.AddWithValue("@now", now);
                    await revive.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    return deterministicId;
                }

                if (existingStatus is not null)
                {
                    return deterministicId;
                }

                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT OR IGNORE INTO notification_jobs(id, kind, payload_json, status, attempts, next_attempt_utc,
                                                          lease_owner, lease_until_utc, last_error, created_utc, updated_utc)
                    VALUES (@id, @kind, @payload, 'pending', 0, @due, NULL, NULL, NULL, @now, @now);
                    """;
                command.Parameters.AddWithValue("@id", deterministicId);
                command.Parameters.AddWithValue("@kind", kind);
                command.Parameters.AddWithValue("@payload", payloadJson);
                command.Parameters.AddWithValue("@due", due);
                command.Parameters.AddWithValue("@now", now);
                // INSERT OR IGNORE makes a racing writer's row the single live confirmation.
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return deterministicId;
            }, cancellationToken);

    private Task<string> EnqueueJobCoreAsync(string kind, string payloadJson, string id, DateTimeOffset? dueUtc,
        CancellationToken cancellationToken)
        => WithConnectionAsync(async connection =>
        {
            var now = Format(_clock.GetUtcNow());
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO notification_jobs(id, kind, payload_json, status, attempts, next_attempt_utc,
                                              lease_owner, lease_until_utc, last_error, created_utc, updated_utc)
                VALUES (@id, @kind, @payload, 'pending', 0, @due, NULL, NULL, NULL, @now, @now);
                """;
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@kind", kind);
            command.Parameters.AddWithValue("@payload", payloadJson);
            command.Parameters.AddWithValue("@due", Format(dueUtc ?? _clock.GetUtcNow()));
            command.Parameters.AddWithValue("@now", now);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return id;
        }, cancellationToken);

    public Task<IReadOnlyList<JobRow>> ClaimJobsAsync(
        int limit,
        TimeSpan lease,
        string leaseOwner,
        CancellationToken cancellationToken = default)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var now = _clock.GetUtcNow();
            var leaseUntil = now + lease;
            var rows = new List<JobRow>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT id, kind, payload_json, attempts
                    FROM notification_jobs
                    -- A live lease excludes an in-flight row; an expired one is recoverable work.
                    WHERE status IN ('pending', 'failed', 'processing')
                      AND next_attempt_utc <= @now
                      AND (lease_until_utc IS NULL OR lease_until_utc <= @now)
                    ORDER BY next_attempt_utc, created_utc, rowid
                    LIMIT @limit;
                    """;
                select.Parameters.AddWithValue("@now", Format(now));
                select.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 64));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows.Add(new JobRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
                }
            }

            if (rows.Count > 0)
            {
                var ids = rows.Select(row => row.Id).ToList();
                var parameters = ids.Select((_, index) => $"@id{index}").ToList();
                await using var claim = connection.CreateCommand();
                claim.Transaction = transaction;
                claim.CommandText = $"""
                    UPDATE notification_jobs
                    SET status = 'processing', lease_owner = @owner, lease_until_utc = @leaseUntil, updated_utc = @now
                    WHERE id IN ({string.Join(", ", parameters)})
                      AND status IN ('pending', 'failed', 'processing')
                      AND (lease_until_utc IS NULL OR lease_until_utc <= @now);
                    """;
                claim.Parameters.AddWithValue("@owner", leaseOwner);
                claim.Parameters.AddWithValue("@leaseUntil", Format(leaseUntil));
                claim.Parameters.AddWithValue("@now", Format(now));
                for (var index = 0; index < ids.Count; index++)
                {
                    claim.Parameters.AddWithValue(parameters[index], ids[index]);
                }

                await claim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return (IReadOnlyList<JobRow>)rows;
        }, cancellationToken);

    internal Task<DispatchResult?> ApplyJobAsync(
        JobRow job, string owner, NotificationService.NotificationWork work, CancellationToken cancellationToken)
        => WithTransactionAsync<DispatchResult?>(async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM notification_jobs
                WHERE id = @id AND status = 'processing' AND lease_owner = @owner;
                """;
            command.Parameters.AddWithValue("@id", job.Id);
            command.Parameters.AddWithValue("@owner", owner);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                return null;

            return await ApplyWorkAsync(connection, transaction, work).ConfigureAwait(false);
        }, cancellationToken);

    internal sealed record DispatchResult(AddResult Added, bool InApp);

    internal Task<DispatchResult?> ApplyWorkAsync(NotificationService.NotificationWork work)
        => WithTransactionAsync((connection, transaction) => ApplyWorkAsync(connection, transaction, work));

    private async Task<DispatchResult?> ApplyWorkAsync(
        SqliteConnection connection, SqliteTransaction transaction, NotificationService.NotificationWork work)
    {
        var request = work.Raise;
        var suppressRecoveryOutbound = false;
        if (work.ResolveKey is { } key)
        {
            var result = await ResolveIncidentCoreAsync(connection, transaction, key, work.ManuallyResolved).ConfigureAwait(false);
            if (!result.HadOpenIncident || work.ManuallyResolved || work.Recovery is not { } recovery)
                return null;
            suppressRecoveryOutbound = result.SuppressRecoveryOutbound;
            request = recovery with
            {
                DedupeKey = $"{recovery.DedupeKey}:{result.IncidentId}",
                EntityType = "api-recovery",
                EntityId = result.IncidentId
            };
        }

        if (request is null)
            return null;

        // Durable-application gate: a queued health alert whose public download session is no
        // longer verified is dropped here, even if it was eligible when produced. Recovery
        // requests reach this point only after their incident was resolved above, so dropping
        // the request resolves silently instead of fabricating a recovery announcement.
        // Verification-required and public API update notices bypass this gate by kind.
        if (request.Kind is NotificationKinds.ProviderUnhealthy or NotificationKinds.ProviderRecovered)
        {
            var platform = request.Platform
                ?? ParsePublicApiPlatform(request.DedupeKey)
                ?? ParsePublicApiPlatform(work.ResolveKey);
            if (!await IsPublicApiSessionEligibleAsync(platform, CancellationToken.None).ConfigureAwait(false))
                return null;
        }

        var preferences = await ReadPreferencesCoreAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
        var channels = preferences.Resolve(request.Kind);
        var inApp = work.ApiSummary?.InApp ?? channels.InApp;
        var outbound = work.ApiSummary?.Outbound ?? channels.Webhook;
        if (!inApp && !outbound)
            return null;
        var apiSource = request.Kind is NotificationKinds.VerificationRequired or NotificationKinds.ProviderUnhealthy
            or NotificationKinds.ProviderRecovered
            && !string.Equals(request.EntityType, "public-api", StringComparison.OrdinalIgnoreCase);
        // A standalone "online" event has no proof that a previously announced incident
        // recovered. It may remain in-app, but only the resolve path can send its recovery.
        if (apiSource && request.Kind == NotificationKinds.ProviderRecovered && work.ResolveKey is null)
        {
            outbound = false;
            if (!inApp) return null;
        }

        // Reserve the cooldown in the same transaction as the alert, outbox and job completion.
        // Inbox mutations cannot erase or extend this independent timestamp.
        if (NotificationEventCatalog.Find(request.Kind) is { AnnouncementInterval: { } interval } descriptor)
        {
            var now = _clock.GetUtcNow();
            await using var reserve = connection.CreateCommand();
            reserve.Transaction = transaction;
            reserve.CommandText = """
                INSERT INTO notification_announcement_times(kind, announced_utc)
                VALUES (@kind, @now)
                ON CONFLICT(kind) DO UPDATE SET announced_utc = excluded.announced_utc
                WHERE notification_announcement_times.announced_utc <= @cutoff;
                """;
            reserve.Parameters.AddWithValue("@kind", descriptor.Kind);
            reserve.Parameters.AddWithValue("@now", Format(now));
            reserve.Parameters.AddWithValue("@cutoff", Format(now - interval));
            if (await reserve.ExecuteNonQueryAsync().ConfigureAwait(false) == 0)
                return null;
        }

        var added = await AddOrCoalesceCoreAsync(connection, transaction, request, preferences.RetentionDays,
            outbound && !suppressRecoveryOutbound && !work.SuppressOutbound && !apiSource, preferences,
            work.ApiSummary?.ProtectedDestination,
            work.ApiSummary?.ProtectedDestination is { } saved ? DecodeDestination(saved) : null).ConfigureAwait(false);
        if (apiSource && !added.Suppressed)
            await QueueApiSummaryCoreAsync(connection, transaction, added.Entry, inApp,
                outbound && !suppressRecoveryOutbound && !work.SuppressOutbound, preferences).ConfigureAwait(false);
        if (work.IncidentKeys is { Count: > 0 } keys)
        {
            await CancelSafeOutboundForKeysAsync(
                connection, transaction, keys, _clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
        }

        return added.Suppressed ? null : new DispatchResult(added, inApp);
    }

    // The original incident and its timed summary job are committed together. No individual
    // API delivery is created, so the outbound worker can never race the grouping window.
    private async Task QueueApiSummaryCoreAsync(SqliteConnection connection, SqliteTransaction transaction,
        NotificationEntry entry, bool inApp, bool outbound, NotificationPreferences preferences)
    {
        var now = _clock.GetUtcNow();
        var problems = entry.Kind != NotificationKinds.ProviderRecovered;
        var group = problems ? "public-api-problems" : "public-api-recovered";
        var jobKind = $"api-summary:{group}:{preferences.ConfigurationRevision}:{inApp}:{outbound}";
        string? jobId = null;
        NotificationService.NotificationWork? existing = null;
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT id, payload_json FROM notification_jobs
                WHERE kind = @kind AND status = 'pending' AND next_attempt_utc > @now
                  AND lease_owner IS NULL ORDER BY created_utc LIMIT 1;
                """;
            select.Parameters.AddWithValue("@kind", jobKind);
            select.Parameters.AddWithValue("@now", Format(now));
            await using var reader = await select.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                jobId = reader.GetString(0);
                existing = JsonSerializer.Deserialize<NotificationService.NotificationWork>(reader.GetString(1), _jsonOptions);
            }
        }
        var sources = (existing?.Raise?.SourceItems ?? []).ToDictionary(
            source => source.IncidentId!, StringComparer.Ordinal);
        var label = entry.Kind == NotificationKinds.ProviderRecovered || string.IsNullOrWhiteSpace(entry.EntityType)
            ? entry.Title : $"{entry.EntityType}:{entry.EntityId}";
        sources[entry.Id] = new(entry.DedupeKey, label, entry.Body, entry.Kind, entry.Id);
        var ordered = sources.Values.OrderBy(source => source.Title, StringComparer.OrdinalIgnoreCase).ToArray();
        var kind = problems ? NotificationKinds.VerificationRequired : NotificationKinds.ProviderRecovered;
        var identity = existing?.Raise?.EntityId ?? $"{group}:{Guid.NewGuid():N}";
        var title = problems
            ? $"{ordered.Length} public API provider{(ordered.Length == 1 ? " needs" : "s need")} attention"
            : $"{ordered.Length} public API provider{(ordered.Length == 1 ? "" : "s")} recovered";
        var request = new NotificationRequest(kind, title,
            string.Join("\n", ordered.Select(source => $"• {source.Title} — {source.Body}")),
            problems ? NotificationSeverity.Warning : NotificationSeverity.Info,
            $"{kind}:api-window:{identity}", "public-api", identity, "/Settings", SourceItems: ordered);
        var destination = existing?.ApiSummary?.ProtectedDestination;
        if (destination is null && !string.IsNullOrWhiteSpace(preferences.OutboundEndpoint))
            destination = _destinations.Protect(JsonSerializer.Serialize(new BoundDestination(
                preferences.OutboundEndpoint, preferences.ResolvedProvider, preferences.ProtectedOpenWaApiKey,
                preferences.ConfigurationRevision, preferences.OpenWaChatId, preferences.ResolvedApprisePayloadMode)));
        var work = new NotificationService.NotificationWork(request, null, false, null,
            ordered.Select(source => source.Key).ToArray(),
            ApiSummary: new(inApp, outbound, destination));
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (jobId is null)
        {
            command.CommandText = """
                INSERT INTO notification_jobs(id, kind, payload_json, status, attempts, next_attempt_utc,
                    lease_owner, lease_until_utc, last_error, created_utc, updated_utc)
                VALUES (@id, @kind, @payload, 'pending', 0, @due, NULL, NULL, NULL, @now, @now);
                """;
            command.Parameters.AddWithValue("@kind", jobKind);
            command.Parameters.AddWithValue("@due", Format(now.AddSeconds(problems ? 60 : 5)));
        }
        else
            command.CommandText = "UPDATE notification_jobs SET payload_json = @payload, updated_utc = @now WHERE id = @id;";
        command.Parameters.AddWithValue("@id", jobId ?? Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("@payload", JsonSerializer.Serialize(work, _jsonOptions));
        command.Parameters.AddWithValue("@now", Format(now));
        await command.ExecuteNonQueryAsync();
    }

    public Task FailJobAsync(string id, string owner, int attempts, TimeSpan? retryDelay, string? error)
        => WithConnectionAsync(async connection =>
        {
            var now = _clock.GetUtcNow();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE notification_jobs
                SET status = CASE WHEN @retry IS NULL THEN 'dead' ELSE 'failed' END,
                    attempts = @attempts,
                    next_attempt_utc = COALESCE(@nextAttempt, @now),
                    lease_owner = NULL,
                    lease_until_utc = NULL,
                    last_error = @error,
                    updated_utc = @now
                WHERE id = @id AND status = 'processing' AND lease_owner = @owner;
                """;
            command.Parameters.AddWithValue("@retry", (object?)FormatNullable(retryDelay.HasValue ? now + retryDelay.Value : null) ?? DBNull.Value);
            command.Parameters.AddWithValue("@attempts", attempts);
            command.Parameters.AddWithValue("@nextAttempt", (object?)FormatNullable(retryDelay.HasValue ? now + retryDelay.Value : null) ?? DBNull.Value);
            command.Parameters.AddWithValue("@now", Format(now));
            command.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@owner", owner);
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        });
}
