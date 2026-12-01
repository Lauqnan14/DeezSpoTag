using Microsoft.Data.Sqlite;

namespace DeezSpoTag.Web.Services.Notifications;

public sealed partial class NotificationStore
{
    /// <summary>Persists dispatch work before it is signalled to the in-process pump, so a crash
    /// between enqueue and processing cannot drop a notification.</summary>
    public Task<string> EnqueueJobAsync(string kind, string payloadJson, CancellationToken cancellationToken = default)
        => WithConnectionAsync(async connection =>
        {
            var id = Guid.NewGuid().ToString("N");
            var now = Format(_clock.GetUtcNow());
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO notification_jobs(id, kind, payload_json, status, attempts, next_attempt_utc,
                                              lease_owner, lease_until_utc, last_error, created_utc, updated_utc)
                VALUES (@id, @kind, @payload, 'pending', 0, @now, NULL, NULL, NULL, @now, @now);
                """;
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@kind", kind);
            command.Parameters.AddWithValue("@payload", payloadJson);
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
            request = recovery with { DedupeKey = $"{recovery.DedupeKey}:{result.IncidentId}" };
        }

        if (request is null)
            return null;

        var preferences = await ReadPreferencesCoreAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
        var channels = preferences.Resolve(request.Kind);
        if (!channels.InApp && !channels.Webhook)
            return null;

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
            channels.Webhook && !suppressRecoveryOutbound && !work.SuppressOutbound, preferences).ConfigureAwait(false);
        if (work.IncidentKeys is { Count: > 0 } keys)
        {
            await CancelSafeOutboundForKeysAsync(
                connection, transaction, keys, _clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
        }

        return added.Suppressed ? null : new DispatchResult(added, channels.InApp);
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
