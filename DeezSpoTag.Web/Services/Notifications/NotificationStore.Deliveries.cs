using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace DeezSpoTag.Web.Services.Notifications;

public sealed partial class NotificationStore
{
    internal sealed record BoundDestination(string Url, NotificationTransportProvider Provider, string? ProtectedApiKey,
        Guid ConfigurationRevision, string? OpenWaChatId = null, ApprisePayloadMode? AppriseMode = null);

    internal sealed record HeldApiIncident(
        DeliveryRow Delivery, NotificationEntry Entry, string? ProtectedDestination, BoundDestination? Destination);

    internal sealed record ReconcileSummaryGroup(
        string Title,
        string Body,
        string DedupeKey,
        string EntityId,
        IReadOnlyList<string> IncidentKeys,
        IReadOnlyList<string> ConsumeDeliveryIds,
        string? ProtectedDestination,
        BoundDestination? SavedDestination,
        bool Webhook,
        IReadOnlyList<NotificationIncidentSnapshot> SourceItems);

    internal sealed record ReconcilePlan(
        IReadOnlyList<string> CancelDeliveryIds, IReadOnlyList<ReconcileSummaryGroup> Summaries);

    /// <summary>
    /// Rechecks genuinely quiet-held original incidents inside one store transaction, consumes
    /// only the originals that are still safely unattempted, and durably creates their replacement
    /// summary in the same commit. Generated API summaries and ordinary retries are never inputs,
    /// and a second worker or a restart cannot produce two summaries for the same release group.
    /// </summary>
    internal Task<int> ReconcileHeldApiAsync(
        Func<IReadOnlyList<HeldApiIncident>, IReadOnlyCollection<string>, NotificationPreferences, ReconcilePlan> planFactory,
        CancellationToken cancellationToken = default)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var now = _clock.GetUtcNow();
            var preferences = await ReadPreferencesCoreAsync(connection, cancellationToken, transaction).ConfigureAwait(false);
            if (preferences.QuietHours.ResumeUtc(now) is not null) return 0;

            var held = await ReadHeldApiIncidentsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            if (held.Count == 0) return 0;
            var submitted = await ReadSubmittedApiWarningKeysAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var plan = planFactory(held, submitted, preferences);

            await CancelHeldRowsAsync(connection, transaction, plan.CancelDeliveryIds, now,
                "Reconciled from current provider state after quiet hours.", cancellationToken).ConfigureAwait(false);

            var applied = 0;
            foreach (var group in plan.Summaries)
            {
                var consumed = await CancelHeldRowsAsync(connection, transaction, group.ConsumeDeliveryIds, now,
                    "Folded into a reconciled API summary.", cancellationToken).ConfigureAwait(false);
                if (consumed != group.ConsumeDeliveryIds.Count) continue;

                var request = new NotificationRequest(
                    NotificationKinds.VerificationRequired,
                    group.Title,
                    group.Body,
                    NotificationSeverity.Warning,
                    group.DedupeKey,
                    "public-api",
                    group.EntityId,
                    "/Settings",
                    SourceItems: group.SourceItems);
                var added = await AddOrCoalesceCoreAsync(connection, transaction, request,
                    preferences.RetentionDays,
                    group.Webhook && preferences.Resolve(NotificationKinds.VerificationRequired).Webhook,
                    preferences, group.ProtectedDestination, group.SavedDestination).ConfigureAwait(false);
                if (!added.Suppressed) applied++;
            }

            return applied;
        }, cancellationToken);

    private async Task<IReadOnlyList<HeldApiIncident>> ReadHeldApiIncidentsAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        var rows = new List<(DeliveryRow Delivery, string? ProtectedDestination)>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT d.id, d.entry_id, d.kind, d.payload_json, d.status, d.attempts, d.next_attempt_utc, d.last_error,
                       d.delivered_utc, d.protected_destination, d.created_utc, d.accepted_parts, d.duplicate_risk,
                       d.first_attempt_utc, d.last_attempt_utc, d.last_http_status
                FROM notification_deliveries d
                JOIN notification_entries e ON e.id = d.entry_id
                WHERE d.status IN ('pending', 'failed')
                  AND d.quiet_hold_utc IS NOT NULL
                  AND d.first_attempt_utc IS NULL AND d.accepted_parts = 0 AND d.duplicate_risk = 0
                  AND e.kind IN ('verification_required', 'provider_unhealthy', 'provider_recovered')
                  AND (e.entity_type IS NULL OR e.entity_type <> 'public-api')
                  AND e.dedupe_key NOT LIKE 'verification_required:api-window:%'
                  AND e.dedupe_key NOT LIKE 'verification_required:api-held:%'
                ORDER BY d.created_utc, d.id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((new DeliveryRow(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), reader.GetInt32(5), Parse(reader.GetValue(6)), NullableString(reader, 7),
                    ParseNullable(reader.GetValue(8)), NullableString(reader, 9), Parse(reader.GetValue(10)),
                    reader.GetInt32(11), reader.GetBoolean(12), ParseNullable(reader.GetValue(13)),
                    ParseNullable(reader.GetValue(14)), reader.IsDBNull(15) ? null : reader.GetInt32(15)),
                    NullableString(reader, 9)));
            }
        }

        var incidents = new List<HeldApiIncident>(rows.Count);
        foreach (var (row, protectedDestination) in rows)
        {
            var entry = await ReadEntryAsync(connection, row.EntryId, cancellationToken, transaction).ConfigureAwait(false);
            if (entry is not null)
                incidents.Add(new HeldApiIncident(row, entry, protectedDestination, DecodeDestination(protectedDestination)));
        }
        return incidents;
    }

    private static async Task<IReadOnlyCollection<string>> ReadSubmittedApiWarningKeysAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT DISTINCT e.dedupe_key FROM notification_deliveries d
            JOIN notification_entries e ON e.id = d.entry_id
            WHERE e.kind IN ('verification_required', 'provider_unhealthy')
              AND (d.first_attempt_utc IS NOT NULL OR d.delivered_utc IS NOT NULL);
            """;
        var keys = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            keys.Add(reader.GetString(0));
        return keys;
    }

    private static async Task<int> CancelHeldRowsAsync(
        SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<string> ids,
        DateTimeOffset now, string reason, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0) return 0;
        var parameters = ids.Select((_, index) => $"@id{index}").ToList();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            UPDATE notification_deliveries
            SET status = 'cancelled', lease_owner = NULL, lease_until_utc = NULL,
                updated_utc = @now, last_error = @reason
            WHERE id IN ({string.Join(", ", parameters)})
              AND status IN ('pending', 'failed') AND quiet_hold_utc IS NOT NULL
              AND first_attempt_utc IS NULL AND accepted_parts = 0 AND duplicate_risk = 0;
            """;
        command.Parameters.AddWithValue("@now", Format(now));
        command.Parameters.AddWithValue("@reason", reason);
        for (var index = 0; index < ids.Count; index++)
            command.Parameters.AddWithValue(parameters[index], ids[index]);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal sealed record SummaryRevalidation(bool Cancelled, string? PayloadJson);

    /// <summary>
    /// Rechecks the original incidents behind a generated API summary immediately before it is
    /// sent. An entirely resolved summary is cancelled; a partially resolved one is rebuilt from
    /// the still-open incidents using its saved destination. Deliveries that already started an
    /// attempt are left in their normal retry path.
    /// </summary>
    /// <param name="beforeCommit">Test-only fault-injection seam; production callers leave it null.</param>
    internal Task<SummaryRevalidation> RevalidateGeneratedSummaryAsync(
        DeliveryRow row, string owner, CancellationToken cancellationToken = default, Func<Task>? beforeCommit = null)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var entry = await ReadEntryAsync(connection, row.EntryId, cancellationToken, transaction).ConfigureAwait(false);
            if (entry is null || !string.Equals(entry.EntityType, "public-api", StringComparison.OrdinalIgnoreCase)
                || entry.SourceItems is not { Count: > 0 } sources)
            {
                return new SummaryRevalidation(false, null);
            }

            var remaining = new List<NotificationIncidentSnapshot>(sources.Count);
            foreach (var source in sources)
            {
                // Provider keys recur across outages. Only the original immutable incident can
                // keep its snapshot eligible; key-only legacy snapshots cannot prove identity.
                if (string.IsNullOrWhiteSpace(source.IncidentId)) continue;
                await using var check = connection.CreateCommand();
                check.Transaction = transaction;
                check.CommandText = """
                    SELECT 1 FROM notification_entries
                    WHERE id = @incidentId AND dedupe_key = @key COLLATE NOCASE
                      AND kind = @kind AND resolved_utc IS NULL LIMIT 1;
                    """;
                check.Parameters.AddWithValue("@incidentId", source.IncidentId);
                check.Parameters.AddWithValue("@key", source.Key);
                check.Parameters.AddWithValue("@kind", source.Kind);
                if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null) continue;
                // A source whose public download session is no longer verified must not be
                // released by a later grouping, quiet-hours reconciliation or restart.
                // Verification-required sources bypass this health gate.
                if (source.Kind is NotificationKinds.ProviderUnhealthy or NotificationKinds.ProviderRecovered
                    && ParsePublicApiPlatform(source.Key) is { } sourcePlatform
                    && !await IsPublicApiSessionEligibleAsync(sourcePlatform, cancellationToken).ConfigureAwait(false))
                    continue;
                if (source.Kind == NotificationKinds.ProviderRecovered)
                {
                    // A recovery that waited in the queue is obsolete if the same provider
                    // has opened another outage. Follow the exact original warning identity.
                    check.CommandText = """
                        SELECT 1 FROM notification_entries recovery
                        JOIN notification_entries original ON original.id = recovery.entity_id
                        WHERE recovery.id = @incidentId AND recovery.entity_type = 'api-recovery'
                          AND original.resolved_utc IS NOT NULL AND NOT EXISTS (
                              SELECT 1 FROM notification_entries active
                              WHERE active.dedupe_key = original.dedupe_key COLLATE NOCASE
                                AND active.kind = original.kind AND active.resolved_utc IS NULL
                          );
                        """;
                    if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null) continue;
                }
                remaining.Add(source);
            }

            if (remaining.Count == sources.Count)
                return new SummaryRevalidation(false, null);

            if (beforeCommit is not null) await beforeCommit().ConfigureAwait(false);
            var now = _clock.GetUtcNow();
            if (remaining.Count == 0)
            {
                await using var cancel = connection.CreateCommand();
                cancel.Transaction = transaction;
                cancel.CommandText = """
                    UPDATE notification_deliveries
                    SET status = 'cancelled', lease_owner = NULL, lease_until_utc = NULL,
                        updated_utc = @now, last_error = @reason
                    WHERE id = @id AND status = 'processing' AND lease_owner = @owner
                      AND first_attempt_utc IS NULL AND accepted_parts = 0 AND duplicate_risk = 0;
                    """;
                cancel.Parameters.AddWithValue("@now", Format(now));
                cancel.Parameters.AddWithValue("@reason", "All source API incidents were resolved before delivery.");
                cancel.Parameters.AddWithValue("@id", row.Id);
                cancel.Parameters.AddWithValue("@owner", owner);
                if (await cancel.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                    return new SummaryRevalidation(false, null);

                await using var clear = connection.CreateCommand();
                clear.Transaction = transaction;
                clear.CommandText = """
                    UPDATE notification_entries SET webhook_pending = 0, webhook_next_attempt_utc = NULL
                    WHERE id = @id AND webhook_pending = 1 AND NOT EXISTS (
                        SELECT 1 FROM notification_deliveries d
                        WHERE d.entry_id = @id AND d.status NOT IN ('cancelled', 'dead'));
                    """;
                clear.Parameters.AddWithValue("@id", row.EntryId);
                await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return new SummaryRevalidation(true, null);
            }

            var rebuilt = entry with
            {
                Title = BuildSummaryTitle(entry, remaining.Count),
                Body = string.Join("\n", remaining.Select(source => $"• {source.Title} — {source.Body}"))
            };
            var preferences = await ReadPreferencesCoreAsync(connection, cancellationToken, transaction).ConfigureAwait(false);
            var destination = DecodeDestination(row.ProtectedDestination);
            var provider = destination?.Provider ?? preferences.ResolvedProvider;
            var payload = provider == NotificationTransportProvider.OpenWa
                ? JsonSerializer.Serialize(NotificationTransportAdapter.BuildOpenWaPayloads(
                    rebuilt, destination?.OpenWaChatId ?? preferences.OpenWaChatId))
                : JsonSerializer.Serialize(
                    NotificationTransportAdapter.BuildPayload(rebuilt, provider,
                        destination?.AppriseMode ?? preferences.ResolvedApprisePayloadMode),
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE notification_deliveries SET payload_json = @payload, updated_utc = @now
                WHERE id = @id AND status = 'processing' AND lease_owner = @owner
                  AND first_attempt_utc IS NULL AND accepted_parts = 0 AND duplicate_risk = 0;
                """;
            update.Parameters.AddWithValue("@payload", payload);
            update.Parameters.AddWithValue("@now", Format(now));
            update.Parameters.AddWithValue("@id", row.Id);
            update.Parameters.AddWithValue("@owner", owner);
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                return new SummaryRevalidation(false, null);
            return new SummaryRevalidation(false, payload);
        }, cancellationToken);

    private static string BuildSummaryTitle(NotificationEntry entry, int count)
    {
        var plural = count == 1 ? string.Empty : "s";
        if (entry.Kind == NotificationKinds.ProviderRecovered)
            return $"{count} public API provider{plural} recovered";
        if (entry.DedupeKey?.Contains(":api-held:", StringComparison.Ordinal) == true)
            return $"{count} public API provider{plural} still need attention";
        return $"{count} public API provider{plural} need attention";
    }

    internal string ProtectOpenWaApiKey(string key) => _destinations.Protect(key);
    internal string ReadOpenWaApiKey(string key) => _destinations.Unprotect(key);

    /// <summary>Reads a protected API key when possible; a missing or undecryptable blob reads as null.</summary>
    internal string? TryReadOpenWaApiKey(string? protectedKey)
    {
        if (protectedKey is null) return null;
        try
        {
            return _destinations.Unprotect(protectedKey);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException)
        {
            return null;
        }
    }

    private async Task EnsureDeliveryAsync(
        SqliteConnection connection,
        NotificationEntry entry,
        NotificationPreferences preferences,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        string? replacementId = null,
        string? destinationUrl = null,
        string? protectedDestination = null,
        BoundDestination? savedDestination = null)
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

        var provider = savedDestination?.Provider ?? preferences.ResolvedProvider;
        var appriseMode = savedDestination?.AppriseMode ?? preferences.ResolvedApprisePayloadMode;
        var chatId = savedDestination?.OpenWaChatId ?? preferences.OpenWaChatId;
        var payload = provider == NotificationTransportProvider.OpenWa
            ? JsonSerializer.Serialize(NotificationTransportAdapter.BuildOpenWaPayloads(entry, chatId))
            : JsonSerializer.Serialize(NotificationTransportAdapter.BuildPayload(entry, provider, appriseMode),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO notification_deliveries(
                id, entry_id, kind, payload_json, status, attempts, next_attempt_utc,
                lease_owner, lease_until_utc, last_error, delivered_utc, created_utc, updated_utc,
                protected_destination, quiet_hold_utc)
            VALUES (@id, @entryId, @kind, @payload, 'pending', 0, @now, NULL, NULL, NULL, NULL, @now, @now,
                    @destination, @hold);
            """;
        command.Parameters.AddWithValue("@id", deliveryId);
        command.Parameters.AddWithValue("@entryId", entry.Id);
        command.Parameters.AddWithValue("@kind", entry.Kind);
        command.Parameters.AddWithValue("@payload", payload);
        command.Parameters.AddWithValue("@now", Format(now));
        command.Parameters.AddWithValue("@hold",
            (object?)FormatNullable(preferences.QuietHours.ResumeUtc(now)) ?? DBNull.Value);
        var endpoint = destinationUrl ?? savedDestination?.Url ?? preferences.OutboundEndpoint;
        var protectedValue = protectedDestination;
        if (protectedValue is null && !string.IsNullOrWhiteSpace(endpoint))
        {
            protectedValue = _destinations.Protect(JsonSerializer.Serialize(new BoundDestination(
                endpoint, provider, preferences.ProtectedOpenWaApiKey, preferences.ConfigurationRevision,
                provider == NotificationTransportProvider.OpenWa ? chatId : null, appriseMode)));
        }
        command.Parameters.AddWithValue("@destination", (object?)protectedValue ?? DBNull.Value);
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
            // Last pre-send gate for individual (non-summary) health alerts: a session that
            // expired after grouping, during quiet hours or before a restart must not release
            // a stale warning. Generated summaries are filtered per source in revalidation.
            string? healthSuppressionReason = null;
            if (entry is { Kind: NotificationKinds.ProviderUnhealthy or NotificationKinds.ProviderRecovered, SourceItems: not { Count: > 0 } }
                && ParsePublicApiPlatform(entry.DedupeKey) is { } platform
                && !await IsPublicApiSessionEligibleAsync(platform, CancellationToken.None).ConfigureAwait(false))
            {
                healthSuppressionReason = "Public download session is not verified; API health alert suppressed.";
            }
            if (verified || quiet || resolutionPending || healthSuppressionReason is not null)
            {
                command.CommandText = """
                    UPDATE notification_deliveries
                    SET status = CASE WHEN @verified = 1 OR @suppress = 1 THEN
                            CASE WHEN duplicate_risk = 1 OR accepted_parts > 0 THEN 'dead' ELSE 'cancelled' END
                            ELSE 'pending' END,
                        lease_owner = NULL, lease_until_utc = NULL, updated_utc = @now,
                        next_attempt_utc = CASE WHEN @waiting = 1 THEN @later ELSE next_attempt_utc END,
                        last_error = CASE WHEN @verified = 1 THEN 'Session verified before deferred delivery.'
                            WHEN @suppress = 1 THEN @suppressReason ELSE last_error END
                    WHERE id = @id AND status = 'processing' AND lease_owner = @owner;
                    """;
                command.Parameters.AddWithValue("@verified", verified ? 1 : 0);
                command.Parameters.AddWithValue("@suppress", healthSuppressionReason is not null ? 1 : 0);
                command.Parameters.AddWithValue("@suppressReason", (object?)healthSuppressionReason ?? DBNull.Value);
                command.Parameters.AddWithValue("@waiting", resolutionPending ? 1 : 0);
                command.Parameters.AddWithValue("@later", Format(now.AddSeconds(1)));
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                if ((verified || healthSuppressionReason is not null) && entry is not null)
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
