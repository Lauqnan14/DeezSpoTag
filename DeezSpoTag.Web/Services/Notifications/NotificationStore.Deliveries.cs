using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace DeezSpoTag.Web.Services.Notifications;

public sealed partial class NotificationStore
{
    internal sealed record BoundDestination(string Url, NotificationTransportProvider Provider, string? ProtectedApiKey,
        Guid ConfigurationRevision);

    internal string ProtectOpenWaApiKey(string key) => _destinations.Protect(key);
    internal string ReadOpenWaApiKey(string key) => _destinations.Unprotect(key);

    private async Task EnsureDeliveryAsync(
        SqliteConnection connection,
        NotificationEntry entry,
        NotificationPreferences preferences,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        string? replacementId = null,
        string? destinationUrl = null)
    {
        var deliveryId = replacementId ?? entry.Id;
        string? status = null;
        await using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT status FROM notification_deliveries WHERE id = @id LIMIT 1;";
            check.Parameters.AddWithValue("@id", deliveryId);
            status = await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }

        // Another occurrence is not authorization to replay a held delivery.
        if (status is not null)
        {
            return;
        }

        var payload = preferences.ResolvedProvider == NotificationTransportProvider.OpenWa
            ? JsonSerializer.Serialize(NotificationTransportAdapter.BuildOpenWaPayloads(entry, preferences.OpenWaChatId))
            : JsonSerializer.Serialize(NotificationTransportAdapter.BuildPayload(entry, preferences),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO notification_deliveries(
                id, entry_id, kind, payload_json, status, attempts, next_attempt_utc,
                lease_owner, lease_until_utc, last_error, delivered_utc, created_utc, updated_utc, protected_destination)
            VALUES (@id, @entryId, @kind, @payload, 'pending', 0, @now, NULL, NULL, NULL, NULL, @now, @now, @destination);
            """;
        command.Parameters.AddWithValue("@id", deliveryId);
        command.Parameters.AddWithValue("@entryId", entry.Id);
        command.Parameters.AddWithValue("@kind", entry.Kind);
        command.Parameters.AddWithValue("@payload", payload);
        command.Parameters.AddWithValue("@now", Format(now));
        var endpoint = destinationUrl ?? preferences.OutboundEndpoint;
        command.Parameters.AddWithValue("@destination", string.IsNullOrWhiteSpace(endpoint)
            ? DBNull.Value
            : _destinations.Protect(JsonSerializer.Serialize(new BoundDestination(
                endpoint, preferences.ResolvedProvider, preferences.ProtectedOpenWaApiKey,
                preferences.ConfigurationRevision))));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<DeliveryRow>> ClaimDeliveriesAsync(
        int limit,
        TimeSpan lease,
        string leaseOwner,
        CancellationToken cancellationToken = default)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var now = _clock.GetUtcNow();
            var preferences = await ReadPreferencesCoreAsync(connection, cancellationToken, transaction).ConfigureAwait(false);
            if (preferences.QuietHours.ResumeUtc(now) is not null) return (IReadOnlyList<DeliveryRow>)Array.Empty<DeliveryRow>();
            var leaseUntil = now + lease;
            var rows = new List<DeliveryRow>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT id, entry_id, kind, payload_json, status, attempts, next_attempt_utc, last_error, delivered_utc,
                           protected_destination, created_utc, accepted_parts, duplicate_risk, first_attempt_utc, last_attempt_utc, last_http_status
                    FROM notification_deliveries
                    -- A live lease excludes an in-flight row; an expired one is recoverable work.
                    WHERE status IN ('pending', 'failed', 'processing')
                      AND next_attempt_utc <= @now
                      AND (lease_until_utc IS NULL OR lease_until_utc <= @now)
                    ORDER BY next_attempt_utc, created_utc
                    LIMIT @limit;
                    """;
                select.Parameters.AddWithValue("@now", Format(now));
                select.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 32));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows.Add(new DeliveryRow(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetInt32(5),
                        Parse(reader.GetValue(6)),
                        NullableString(reader, 7),
                        ParseNullable(reader.GetValue(8)), NullableString(reader, 9), Parse(reader.GetValue(10)),
                        reader.GetInt32(11), reader.GetBoolean(12), ParseNullable(reader.GetValue(13)), ParseNullable(reader.GetValue(14)),
                        reader.IsDBNull(15) ? null : reader.GetInt32(15)));
                }
            }

            if (rows.Count > 0)
            {
                var ids = rows.Select(row => row.Id).ToList();
                var parameters = ids.Select((_, index) => $"@id{index}").ToList();
                await using var claim = connection.CreateCommand();
                claim.Transaction = transaction;
                claim.CommandText = $"""
                    UPDATE notification_deliveries
                    SET status = 'processing', lease_owner = @owner, lease_until_utc = @leaseUntil, updated_utc = @now
                    WHERE id IN ({string.Join(", ", parameters)})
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

            return (IReadOnlyList<DeliveryRow>)rows;
        }, cancellationToken);

    /// <summary>
    /// Suppresses outbound delivery of individual incidents folded into one grouped
    /// summary. Only deliveries that never started, accepted no part and carry no
    /// duplicate risk can be cancelled; submitted or uncertain messages stay untouched.
    /// </summary>
    internal async Task CancelSafeOutboundForKeysAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<string> keys,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (keys.Count == 0) return;
        var parameters = keys.Select((_, index) => $"@key{index}").ToList();
        var keyList = string.Join(", ", parameters);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                UPDATE notification_deliveries
                SET status = 'cancelled', lease_owner = NULL, lease_until_utc = NULL,
                    updated_utc = @now, last_error = 'Folded into a grouped summary.'
                WHERE status IN ('pending', 'failed')
                  AND first_attempt_utc IS NULL AND accepted_parts = 0 AND duplicate_risk = 0
                  AND entry_id IN (SELECT id FROM notification_entries WHERE dedupe_key IN ({keyList}) COLLATE NOCASE);
                """;
            command.Parameters.AddWithValue("@now", Format(now));
            for (var index = 0; index < keys.Count; index++)
                command.Parameters.AddWithValue(parameters[index], keys[index]);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                UPDATE notification_entries
                SET webhook_pending = 0, webhook_next_attempt_utc = NULL
                WHERE webhook_pending = 1
                  AND dedupe_key IN ({keyList}) COLLATE NOCASE
                  AND NOT EXISTS (
                      SELECT 1 FROM notification_deliveries d
                      WHERE d.entry_id = notification_entries.id AND d.status NOT IN ('cancelled', 'dead'));
                """;
            for (var index = 0; index < keys.Count; index++)
                command.Parameters.AddWithValue(parameters[index], keys[index]);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Held outbound API incidents with the current sidebar state for each entry.</summary>
    internal async Task<IReadOnlyList<(DeliveryRow Delivery, NotificationEntry Entry)>> GetHeldApiDeliveriesAsync(
        CancellationToken cancellationToken = default)
        => await WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT d.id, d.entry_id, d.kind, d.payload_json, d.status, d.attempts, d.next_attempt_utc, d.last_error,
                       d.delivered_utc, d.protected_destination, d.created_utc, d.accepted_parts, d.duplicate_risk,
                       d.first_attempt_utc, d.last_attempt_utc, d.last_http_status
                FROM notification_deliveries d
                JOIN notification_entries e ON e.id = d.entry_id
                WHERE d.status IN ('pending', 'failed')
                  AND e.kind IN ('verification_required', 'provider_unhealthy', 'provider_recovered')
                ORDER BY d.created_utc, d.id;
                """;
            var rows = new List<(DeliveryRow, NotificationEntry)>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var entryId = reader.GetString(1);
                var entry = await ReadEntryAsync(connection, entryId, cancellationToken).ConfigureAwait(false);
                if (entry is null) continue;
                rows.Add((new DeliveryRow(
                    reader.GetString(0), entryId, reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetInt32(5), Parse(reader.GetValue(6)), NullableString(reader, 7),
                    ParseNullable(reader.GetValue(8)), NullableString(reader, 9), Parse(reader.GetValue(10)),
                    reader.GetInt32(11), reader.GetBoolean(12), ParseNullable(reader.GetValue(13)),
                    ParseNullable(reader.GetValue(14)), reader.IsDBNull(15) ? null : reader.GetInt32(15)), entry));
            }

            return (IReadOnlyList<(DeliveryRow, NotificationEntry)>)rows;
        }, cancellationToken);

    internal Task CancelDeliveryRowsAsync(
        IReadOnlyList<string> ids, string reason, CancellationToken cancellationToken = default)
        => WithTransactionAsync<bool>(async (connection, transaction) =>
        {
            if (ids.Count == 0) return true;
            var parameters = ids.Select((_, index) => $"@id{index}").ToList();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                UPDATE notification_deliveries
                SET status = 'cancelled', lease_owner = NULL, lease_until_utc = NULL,
                    updated_utc = @now, last_error = @reason
                WHERE id IN ({string.Join(", ", parameters)})
                  AND first_attempt_utc IS NULL AND accepted_parts = 0 AND duplicate_risk = 0;
                """;
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@reason", reason);
            for (var index = 0; index < ids.Count; index++)
                command.Parameters.AddWithValue(parameters[index], ids[index]);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    public Task<DeliveryStatus> GetDeliveryStatusAsync(int offset = 0)
        => WithConnectionAsync(async connection =>
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            await using (var countCommand = connection.CreateCommand())
            {
                countCommand.CommandText = "SELECT status, COUNT(*) FROM notification_deliveries GROUP BY status;";
                await using var reader = await countCommand.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
                while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    counts[reader.GetString(0)] = reader.GetInt32(1);
                }
            }

            var items = new List<DeliveryRow>();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT id, entry_id, kind, payload_json, status, attempts, next_attempt_utc, last_error, delivered_utc,
                           protected_destination, created_utc, accepted_parts, duplicate_risk, first_attempt_utc, last_attempt_utc, last_http_status
                    FROM notification_deliveries
                    ORDER BY (status = 'dead') DESC, updated_utc DESC, id
                    LIMIT 100 OFFSET @offset;
                    """;
                command.Parameters.AddWithValue("@offset", Math.Max(0, offset));
                await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
                while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    items.Add(new DeliveryRow(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetInt32(5),
                        Parse(reader.GetValue(6)),
                        NullableString(reader, 7),
                        ParseNullable(reader.GetValue(8)), NullableString(reader, 9), Parse(reader.GetValue(10)),
                        reader.GetInt32(11), reader.GetBoolean(12), ParseNullable(reader.GetValue(13)), ParseNullable(reader.GetValue(14)),
                        reader.IsDBNull(15) ? null : reader.GetInt32(15)));
                }
            }

            return new DeliveryStatus(
                counts.GetValueOrDefault("pending"),
                counts.GetValueOrDefault("processing"),
                counts.GetValueOrDefault("failed"),
                counts.GetValueOrDefault("dead"),
                counts.GetValueOrDefault("delivered"),
                counts.GetValueOrDefault("cancelled"),
                items);
        });

    internal Task<bool> CancelDeliveryAsync(string id)
        => ChangeHeldDeliveryAsync(id, reassign: false, confirmRisk: false);

    internal Task<bool> ReassignDeliveryAsync(string id, bool confirmRisk)
        => ChangeHeldDeliveryAsync(id, reassign: true, confirmRisk);

    private Task<bool> ChangeHeldDeliveryAsync(string id, bool reassign, bool confirmRisk)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE notification_deliveries SET status = 'cancelled', updated_utc = @now, last_error = @reason,
                    lease_owner = NULL, lease_until_utc = NULL
                WHERE id = @id AND (
                    (@reassign = 0 AND status IN ('pending', 'failed', 'dead'))
                    OR (@reassign = 1 AND status = 'dead' AND ((duplicate_risk = 0 AND accepted_parts = 0) OR @confirm = 1))
                )
                RETURNING entry_id;
                """;
            var now = _clock.GetUtcNow();
            update.Parameters.AddWithValue("@id", id);
            update.Parameters.AddWithValue("@now", Format(now));
            update.Parameters.AddWithValue("@reassign", reassign ? 1 : 0);
            update.Parameters.AddWithValue("@confirm", confirmRisk ? 1 : 0);
            update.Parameters.AddWithValue("@reason", reassign ? "Reassigned to the currently saved provider." : "Cancelled by an operator.");
            var entryId = await update.ExecuteScalarAsync().ConfigureAwait(false) as string;
            if (entryId is null)
                return false;
            var entry = await ReadEntryAsync(connection, entryId, CancellationToken.None, transaction).ConfigureAwait(false);
            if (reassign)
            {
                var preferences = await ReadPreferencesCoreAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
                if (entry is null || string.IsNullOrWhiteSpace(preferences.OutboundEndpoint) ||
                    preferences.ResolvedProvider == NotificationTransportProvider.OpenWa &&
                    (preferences.ProtectedOpenWaApiKey is null || string.IsNullOrWhiteSpace(preferences.OpenWaChatId)))
                    throw new InvalidOperationException("A saved destination and retained notification are required.");
                await EnsureDeliveryAsync(connection, entry, preferences, now, CancellationToken.None, transaction,
                    Guid.NewGuid().ToString("N")).ConfigureAwait(false);
            }
            if (entry is not null)
                await WriteEntryAsync(connection, transaction, entry with
                {
                    WebhookPending = reassign,
                    WebhookNextAttemptUtc = reassign ? now : null
                }, CancellationToken.None).ConfigureAwait(false);
            return true;
        });

    internal Task<DateTimeOffset?> GetNextDeliveryDueAsync(CancellationToken cancellationToken)
        => WithConnectionAsync(async connection =>
        {
            var preferences = await ReadPreferencesCoreAsync(connection, cancellationToken).ConfigureAwait(false);
            if (preferences.QuietHours.ResumeUtc(_clock.GetUtcNow()) is { } resume) return (DateTimeOffset?)resume;
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT MIN(CASE WHEN status = 'processing' THEN lease_until_utc ELSE next_attempt_utc END)
                FROM notification_deliveries WHERE status IN ('pending', 'failed', 'processing');
                """;
            return ParseNullable(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }, cancellationToken);

    /// <summary>Manually retries a dead-lettered delivery from the settings page.</summary>
    public Task<bool> RetryDeliveryAsync(string id, bool confirmDuplicateRisk = false)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var now = Format(_clock.GetUtcNow());
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE notification_deliveries
                SET status = 'pending', attempts = 0, next_attempt_utc = @now,
                    lease_owner = NULL, lease_until_utc = NULL, last_error = NULL, updated_utc = @now,
                    created_utc = @now, first_attempt_utc = NULL, duplicate_risk = 0
                WHERE id = @id AND status = 'dead' AND protected_destination IS NOT NULL
                    AND (duplicate_risk = 0 OR @confirmed = 1)
                RETURNING entry_id;
                """;
            command.Parameters.AddWithValue("@now", now);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@confirmed", confirmDuplicateRisk ? 1 : 0);
            if (await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is not string entryId)
            {
                return false;
            }

            var entry = await ReadEntryAsync(connection, entryId, CancellationToken.None, transaction).ConfigureAwait(false);
            if (entry is not null)
            {
                await WriteEntryAsync(connection, transaction, entry with
                {
                    WebhookPending = true,
                    WebhookAttempts = 0,
                    WebhookNextAttemptUtc = _clock.GetUtcNow(),
                    WebhookDeliveredUtc = null
                }, CancellationToken.None).ConfigureAwait(false);
            }

            return true;
        });

    private static async Task<HashSet<string>> ReadOwedDeliveryEntryIdsAsync(
        SqliteConnection connection, SqliteTransaction transaction)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT DISTINCT entry_id FROM notification_deliveries
            WHERE status IN ('pending', 'processing', 'failed', 'dead');
            """;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
            ids.Add(reader.GetString(0));
        return ids;
    }

    internal Task<int> PruneFinishedDeliveriesAsync()
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var preferences = await ReadPreferencesCoreAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM notification_deliveries
                WHERE status IN ('delivered', 'cancelled') AND updated_utc < @cutoff
                    AND NOT EXISTS (SELECT 1 FROM notification_entries WHERE id = entry_id AND resolved_utc IS NULL);
                """;
            command.Parameters.AddWithValue("@cutoff", Format(DateTimeOffset.UtcNow.AddDays(-preferences.RetentionDays)));
            return await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        });

    internal BoundDestination? ReadDeliveryDestination(DeliveryRow row)
        => DecodeDestination(row.ProtectedDestination);

    private BoundDestination? DecodeDestination(string? protectedDestination)
    {
        try
        {
            return protectedDestination is { } encoded
                ? JsonSerializer.Deserialize<BoundDestination>(_destinations.Unprotect(encoded))
                : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
    }

    internal Task<DateTimeOffset?> QueueTestIfQuietAsync(
        NotificationEntry probe, NotificationPreferences transport, string url, CancellationToken cancellationToken)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var preferences = await ReadPreferencesCoreAsync(connection, cancellationToken, transaction).ConfigureAwait(false);
            var resume = preferences.QuietHours.ResumeUtc(_clock.GetUtcNow());
            if (resume is null) return null;
            await EnsureDeliveryAsync(connection, probe, transport, _clock.GetUtcNow(), cancellationToken,
                transaction, destinationUrl: url).ConfigureAwait(false);
            return resume;
        }, cancellationToken);

    /// <summary>Authorizes one actual HTTP attempt against current preferences and incident state.</summary>
    internal Task<bool> RecordSendStartedAsync(string id, string owner, DateTimeOffset now, bool markStarted = true)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT entry_id FROM notification_deliveries
                WHERE id = @id AND status = 'processing' AND lease_owner = @owner AND lease_until_utc > @now;
                """;
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@owner", owner);
            command.Parameters.AddWithValue("@now", Format(now));
            if (await command.ExecuteScalarAsync().ConfigureAwait(false) is not string entryId) return false;
            var entry = await ReadEntryAsync(connection, entryId, CancellationToken.None, transaction).ConfigureAwait(false);
            var verified = entry is { Kind: NotificationKinds.VerificationRequired, IsOpen: false, ManuallyResolved: false };
            var resolutionPending = false;
            if (entry is { Kind: NotificationKinds.VerificationRequired })
            {
                command.CommandText = """
                    SELECT 1 FROM notification_jobs
                    WHERE status IN ('pending', 'failed', 'processing')
                      AND json_extract(payload_json, '$.resolveKey') = @key COLLATE NOCASE
                      AND json_extract(payload_json, '$.manuallyResolved') = 0
                      AND created_utc >= @created LIMIT 1;
                    """;
                command.Parameters.AddWithValue("@key", entry.DedupeKey);
                command.Parameters.AddWithValue("@created", Format(entry.CreatedUtc));
                resolutionPending = await command.ExecuteScalarAsync().ConfigureAwait(false) is not null;
            }
            var preferences = await ReadPreferencesCoreAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
            var quiet = preferences.QuietHours.ResumeUtc(now) is not null;
            if (verified || quiet || resolutionPending)
            {
                command.CommandText = """
                    UPDATE notification_deliveries
                    SET status = CASE WHEN @verified = 1 THEN
                            CASE WHEN duplicate_risk = 1 OR accepted_parts > 0 THEN 'dead' ELSE 'cancelled' END
                            ELSE 'pending' END,
                        lease_owner = NULL, lease_until_utc = NULL, updated_utc = @now,
                        next_attempt_utc = CASE WHEN @waiting = 1 THEN @later ELSE next_attempt_utc END,
                        last_error = CASE WHEN @verified = 1 THEN 'Session verified before deferred delivery.' ELSE last_error END
                    WHERE id = @id AND status = 'processing' AND lease_owner = @owner;
                    """;
                command.Parameters.AddWithValue("@verified", verified ? 1 : 0);
                command.Parameters.AddWithValue("@waiting", resolutionPending ? 1 : 0);
                command.Parameters.AddWithValue("@later", Format(now.AddSeconds(1)));
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                if (verified && entry is not null)
                    await WriteEntryAsync(connection, transaction, entry with
                    { WebhookPending = false, WebhookNextAttemptUtc = null }, CancellationToken.None).ConfigureAwait(false);
                return false;
            }
            if (!markStarted) return true;
            command.CommandText = """
                UPDATE notification_deliveries
                SET first_attempt_utc = COALESCE(first_attempt_utc, @now), last_attempt_utc = @now, duplicate_risk = 1
                WHERE id = @id AND status = 'processing' AND lease_owner = @owner AND lease_until_utc > @now;
                """;
            return await command.ExecuteNonQueryAsync().ConfigureAwait(false) == 1;
        });
}
