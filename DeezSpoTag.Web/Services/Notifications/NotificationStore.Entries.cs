using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DeezSpoTag.Web.Services.Notifications;

public sealed partial class NotificationStore
{
    private const string EntryColumns = """
        id, kind, dedupe_key, severity, title, body, entity_type, entity_id, link,
        occurrence_count, created_utc, last_seen_utc, read_utc, dismissed_utc, resolved_utc,
        manually_resolved, webhook_pending, webhook_attempts, webhook_next_attempt_utc, webhook_delivered_utc,
        source_items_json
        """;

    public Task<IReadOnlyList<NotificationEntry>> GetAsync(bool unreadOnly = false, int limit = 100)
        => WithConnectionAsync(async connection =>
        {
            var entries = await ReadInAppVisibleEntriesAsync(connection, CancellationToken.None).ConfigureAwait(false);
            return (IReadOnlyList<NotificationEntry>)entries
                .Where(entry => !unreadOnly || !entry.IsRead)
                .OrderByDescending(entry => entry.LastSeenUtc)
                .Take(Math.Clamp(limit, 1, MaxEntries))
                .ToList();
        });

    public Task<int> GetUnreadCountAsync()
        => WithConnectionAsync(async connection =>
        {
            var entries = await ReadInAppVisibleEntriesAsync(connection, CancellationToken.None).ConfigureAwait(false);
            return entries.Count(entry => !entry.IsRead);
        });

    /// <summary>
    /// Entries persist regardless of channel preference so webhook delivery keeps its dedupe
    /// history, but a kind with the "in-app" channel turned off must never surface here: the toggle
    /// otherwise only silences the live push, and the stored entry would still show up the next
    /// time the panel is opened.
    /// </summary>
    private async Task<IReadOnlyList<NotificationEntry>> ReadInAppVisibleEntriesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var preferences = await ReadPreferencesCoreAsync(connection, cancellationToken).ConfigureAwait(false);
        var entries = await ReadEntriesAsync(connection, cancellationToken).ConfigureAwait(false);
        return entries
            .Where(entry => !entry.DismissedUtc.HasValue && preferences.Resolve(entry.Kind).InApp)
            .ToList();
    }

    private static async Task<List<NotificationEntry>> ReadEntriesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        var entries = new List<NotificationEntry>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {EntryColumns} FROM notification_entries ORDER BY last_seen_utc DESC;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(MapEntry(reader));
        }

        return entries;
    }

    private static async Task<NotificationEntry?> ReadEntryAsync(
        SqliteConnection connection,
        string id,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {EntryColumns} FROM notification_entries WHERE id = @id LIMIT 1;";
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? MapEntry(reader) : null;
    }

    private static NotificationEntry MapEntry(SqliteDataReader reader)
        => new()
        {
            Id = reader.GetString(0),
            Kind = reader.GetString(1),
            DedupeKey = reader.GetString(2),
            Severity = (NotificationSeverity)reader.GetInt32(3),
            Title = reader.GetString(4),
            Body = reader.GetString(5),
            EntityType = NullableString(reader, 6),
            EntityId = NullableString(reader, 7),
            Link = NullableString(reader, 8),
            OccurrenceCount = reader.GetInt32(9),
            CreatedUtc = Parse(reader.GetValue(10)),
            LastSeenUtc = Parse(reader.GetValue(11)),
            ReadUtc = ParseNullable(reader.GetValue(12)),
            DismissedUtc = ParseNullable(reader.GetValue(13)),
            ResolvedUtc = ParseNullable(reader.GetValue(14)),
            ManuallyResolved = reader.GetInt64(15) != 0,
            WebhookPending = reader.GetInt64(16) != 0,
            WebhookAttempts = reader.GetInt32(17),
            WebhookNextAttemptUtc = ParseNullable(reader.GetValue(18)),
            WebhookDeliveredUtc = ParseNullable(reader.GetValue(19)),
            SourceItems = ReadSourceItems(reader.IsDBNull(20) ? null : reader.GetString(20))
        };

    private static string? NullableString(SqliteDataReader reader, int index)
        => reader.IsDBNull(index) ? null : reader.GetString(index);

    private static IReadOnlyList<NotificationIncidentSnapshot>? ReadSourceItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<List<NotificationIncidentSnapshot>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? SerializeSourceItems(IReadOnlyList<NotificationIncidentSnapshot>? items)
        => items is { Count: > 0 } ? JsonSerializer.Serialize(items) : null;

    private static int CountUnread(IEnumerable<NotificationEntry> entries, NotificationPreferences preferences)
        => entries.Count(entry =>
            !entry.IsRead && !entry.DismissedUtc.HasValue && preferences.Resolve(entry.Kind).InApp);

    private static async Task WriteEntryAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        NotificationEntry entry,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            INSERT OR REPLACE INTO notification_entries ({EntryColumns})
            VALUES (@id, @kind, @dedupeKey, @severity, @title, @body, @entityType, @entityId, @link,
                    @occurrenceCount, @createdUtc, @lastSeenUtc, @readUtc, @dismissedUtc, @resolvedUtc,
                    @manuallyResolved, @webhookPending, @webhookAttempts, @webhookNextAttemptUtc, @webhookDeliveredUtc,
                    @sourceItems);
            """;
        command.Parameters.AddWithValue("@id", entry.Id);
        command.Parameters.AddWithValue("@kind", entry.Kind);
        command.Parameters.AddWithValue("@dedupeKey", entry.DedupeKey);
        command.Parameters.AddWithValue("@severity", (int)entry.Severity);
        command.Parameters.AddWithValue("@title", entry.Title);
        command.Parameters.AddWithValue("@body", entry.Body);
        command.Parameters.AddWithValue("@entityType", (object?)entry.EntityType ?? DBNull.Value);
        command.Parameters.AddWithValue("@entityId", (object?)entry.EntityId ?? DBNull.Value);
        command.Parameters.AddWithValue("@link", (object?)entry.Link ?? DBNull.Value);
        command.Parameters.AddWithValue("@occurrenceCount", entry.OccurrenceCount);
        command.Parameters.AddWithValue("@createdUtc", Format(entry.CreatedUtc));
        command.Parameters.AddWithValue("@lastSeenUtc", Format(entry.LastSeenUtc));
        command.Parameters.AddWithValue("@readUtc", (object?)FormatNullable(entry.ReadUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("@dismissedUtc", (object?)FormatNullable(entry.DismissedUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("@resolvedUtc", (object?)FormatNullable(entry.ResolvedUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("@manuallyResolved", entry.ManuallyResolved ? 1 : 0);
        command.Parameters.AddWithValue("@webhookPending", entry.WebhookPending ? 1 : 0);
        command.Parameters.AddWithValue("@webhookAttempts", entry.WebhookAttempts);
        command.Parameters.AddWithValue("@webhookNextAttemptUtc", (object?)FormatNullable(entry.WebhookNextAttemptUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("@webhookDeliveredUtc", (object?)FormatNullable(entry.WebhookDeliveredUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("@sourceItems", (object?)SerializeSourceItems(entry.SourceItems) ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task SyncEntriesAsync(
        SqliteConnection connection,
        IReadOnlyList<NotificationEntry> before,
        IReadOnlyList<NotificationEntry> after,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        var beforeById = before.ToDictionary(entry => entry.Id, StringComparer.OrdinalIgnoreCase);
        var afterIds = after.Select(entry => entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in beforeById.Keys.Where(id => !afterIds.Contains(id)))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM notification_entries WHERE id = @id;";
            command.Parameters.AddWithValue("@id", id);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var entry in after.Where(entry =>
                     !beforeById.TryGetValue(entry.Id, out var previous) || previous != entry))
        {
            await WriteEntryAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task PruneEntriesAsync(
        SqliteConnection connection,
        IReadOnlyList<NotificationEntry> retained,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        var keep = retained.Select(entry => entry.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (keep.Count == 0)
        {
            await using var clear = connection.CreateCommand();
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM notification_entries;";
            await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var parameters = keep.Select((id, index) => $"@keep{index}").ToList();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"DELETE FROM notification_entries WHERE id NOT IN ({string.Join(", ", parameters)});";
        for (var index = 0; index < keep.Count; index++)
        {
            command.Parameters.AddWithValue(parameters[index], keep[index]);
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<ResolveResult> ResolveIncidentAsync(string dedupeKey, bool manuallyResolved)
        => WithTransactionAsync((connection, transaction) =>
            ResolveIncidentCoreAsync(connection, transaction, dedupeKey, manuallyResolved));

    private async Task<ResolveResult> ResolveIncidentCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, string dedupeKey, bool manuallyResolved)
        {
            var entries = await ReadEntriesAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
            var before = entries.ToArray();
            var now = _clock.GetUtcNow();
            var closed = 0;
            string? incidentId = null;
            var suppressRecovery = false;
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                if (!entry.IsOpen
                    || !string.Equals(entry.DedupeKey, dedupeKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Recoveries are useful only after a warning was accepted. An attempted,
                // rejected, cancelled or still-waiting warning must not create a recovery.
                if (!manuallyResolved && entry.Kind is NotificationKinds.VerificationRequired or NotificationKinds.ProviderUnhealthy)
                {
                    await using var sent = connection.CreateCommand();
                    sent.Transaction = transaction;
                    sent.CommandText = """
                        SELECT NOT EXISTS (
                            SELECT 1 FROM notification_deliveries d
                            JOIN notification_entries warning ON warning.id = d.entry_id
                            WHERE d.delivered_utc IS NOT NULL AND (
                                d.entry_id = @id OR (
                                    warning.entity_type = 'public-api' AND EXISTS (
                                        SELECT 1 FROM json_each(warning.source_items_json) source
                                        WHERE json_extract(source.value, '$.IncidentId') = @id
                                    )
                                )
                            )
                        );
                        """;
                    sent.Parameters.AddWithValue("@id", entry.Id);
                    suppressRecovery |= Convert.ToInt64(await sent.ExecuteScalarAsync()) != 0;
                }
                var cancelled = 0;
                if (!manuallyResolved && entry.Kind == NotificationKinds.VerificationRequired)
                {
                    await using var cancel = connection.CreateCommand();
                    cancel.Transaction = transaction;
                    cancel.CommandText = """
                        UPDATE notification_deliveries SET status = 'cancelled', lease_owner = NULL,
                            lease_until_utc = NULL, updated_utc = @now,
                            last_error = 'Session verified before deferred delivery.'
                        WHERE entry_id = @entry AND status IN ('pending', 'failed', 'processing', 'dead')
                            AND first_attempt_utc IS NULL AND accepted_parts = 0 AND duplicate_risk = 0;
                        """;
                    cancel.Parameters.AddWithValue("@entry", entry.Id);
                    cancel.Parameters.AddWithValue("@now", Format(now));
                    cancelled = await cancel.ExecuteNonQueryAsync().ConfigureAwait(false);
                    suppressRecovery |= cancelled > 0;
                }
                entries[index] = entry with
                {
                    ResolvedUtc = now, ManuallyResolved = manuallyResolved,
                    WebhookPending = cancelled > 0 ? false : entry.WebhookPending,
                    WebhookNextAttemptUtc = cancelled > 0 ? null : entry.WebhookNextAttemptUtc
                };
                incidentId = entry.Id;
                closed++;
            }

            if (closed > 0)
            {
                await SyncEntriesAsync(connection,
                    before,
                    entries,
                    CancellationToken.None, transaction).ConfigureAwait(false);
            }

            return new ResolveResult(closed > 0, manuallyResolved, incidentId, suppressRecovery);
        }

    public Task<NotificationEntry?> GetEntryAsync(string id, CancellationToken cancellationToken = default)
        => WithConnectionAsync(connection => ReadEntryAsync(connection, id, cancellationToken), cancellationToken);

    public Task<AddResult> AddOrCoalesceAsync(
        NotificationRequest request,
        int retentionDays,
        bool webhookRequested = false)
        => WithTransactionAsync(async (connection, transaction) =>
            await AddOrCoalesceCoreAsync(connection, transaction, request, retentionDays, webhookRequested,
                await ReadPreferencesCoreAsync(connection, CancellationToken.None, transaction)));

    private async Task<AddResult> AddOrCoalesceCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, NotificationRequest request,
        int retentionDays, bool webhookRequested, NotificationPreferences preferences,
        string? protectedDestination = null, BoundDestination? savedDestination = null)
        {
            var entries = await ReadEntriesAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
            var dedupeKey = string.IsNullOrWhiteSpace(request.DedupeKey)
                ? NotificationEventCatalog.BuildKey(request.Kind, request.EntityType, request.EntityId)
                : request.DedupeKey.Trim();
            var now = _clock.GetUtcNow();
            var descriptor = NotificationEventCatalog.Find(request.Kind);

            // Coalesce against the open incident, not the unread flag: a condition that keeps
            // failing must not re-announce itself just because the user cleared the last alert.
            var existing = entries.FirstOrDefault(entry =>
                string.Equals(entry.DedupeKey, dedupeKey, StringComparison.OrdinalIgnoreCase)
                && entry.IsOpen);

            if (existing is not null && descriptor is { Sticky: true })
                return new AddResult(existing, false, CountUnread(entries, preferences), Suppressed: true);

            if (existing is not null
                && descriptor is { Sticky: false }
                && (descriptor.AnnouncementInterval.HasValue
                    || (descriptor.ReopenAfter != Timeout.InfiniteTimeSpan
                        && now - existing.LastSeenUtc > descriptor.ReopenAfter)))
            {
                // A producer that never called Resolve must not silence this condition forever.
                existing = existing with { ResolvedUtc = now, ManuallyResolved = false };
                await WriteEntryAsync(connection, transaction, existing, CancellationToken.None).ConfigureAwait(false);
                var staleIndex = entries.IndexOf(entries.First(entry => entry.Id == existing.Id));
                entries[staleIndex] = existing;
                existing = null;
            }

            NotificationEntry result;
            var isNewIncident = existing is null;
            if (existing is not null)
            {
                var enqueue = webhookRequested && !existing.WebhookPending && !existing.WebhookDeliveredUtc.HasValue;
                if (enqueue)
                {
                    await using var check = connection.CreateCommand();
                    check.Transaction = transaction;
                    check.CommandText = "SELECT 1 FROM notification_deliveries WHERE entry_id = @id LIMIT 1;";
                    check.Parameters.AddWithValue("@id", existing.Id);
                    enqueue = await check.ExecuteScalarAsync().ConfigureAwait(false) is null;
                }
                result = existing with
                {
                    Title = request.Title,
                    Body = request.Body,
                    Severity = request.Severity,
                    OccurrenceCount = existing.OccurrenceCount + 1,
                    LastSeenUtc = now,
                    WebhookPending = existing.WebhookPending || enqueue,
                    WebhookNextAttemptUtc = enqueue ? now : existing.WebhookNextAttemptUtc,
                    SourceItems = request.SourceItems ?? existing.SourceItems
                };
                entries[entries.FindIndex(entry => entry.Id == existing.Id)] = result;
            }
            else
            {
                result = new NotificationEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Kind = request.Kind,
                    DedupeKey = dedupeKey,
                    Severity = request.Severity,
                    Title = request.Title,
                    Body = request.Body,
                    EntityType = request.EntityType,
                    EntityId = request.EntityId,
                    Link = request.Link,
                    SourceItems = request.SourceItems,
                    CreatedUtc = now,
                    LastSeenUtc = now,
                    WebhookPending = webhookRequested,
                    WebhookNextAttemptUtc = webhookRequested ? now : null
                };
                entries.Add(result);
            }

            await WriteEntryAsync(connection, transaction, result, CancellationToken.None).ConfigureAwait(false);
            // Unread entries are retained indefinitely, so a full prune is only needed when
            // retention actually has work to do or the store reaches its cap. Doing it on every
            // raise would issue a 500-parameter DELETE each time and stall a burst.
            IReadOnlyList<NotificationEntry> retained = entries;
            var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, retentionDays));
            if (entries.Count >= MaxEntries || entries.Any(entry => entry.IsRead && entry.LastSeenUtc < cutoff))
            {
                var owedIds = await ReadOwedDeliveryEntryIdsAsync(connection, transaction).ConfigureAwait(false);
                retained = Prune(entries, retentionDays, owedIds);
                await PruneEntriesAsync(connection, retained, CancellationToken.None, transaction).ConfigureAwait(false);
            }

            var unreadCount = CountUnread(retained, preferences);

            if (webhookRequested && result.WebhookPending && !result.WebhookDeliveredUtc.HasValue)
            {
                await EnsureDeliveryAsync(connection, result, preferences, now, CancellationToken.None, transaction,
                    protectedDestination: protectedDestination, savedDestination: savedDestination).ConfigureAwait(false);
            }

            return new AddResult(result, isNewIncident, unreadCount);
        }

    /// <summary>
    /// Incident identities raised in a window, used to fold individual messages into a
    /// grouped summary without inventing identities from display text.
    /// </summary>
    public Task<IReadOnlyList<string>> GetRaisedKeysAsync(
        IReadOnlyList<string> kinds,
        DateTimeOffset since,
        DateTimeOffset until,
        CancellationToken cancellationToken = default)
        => WithConnectionAsync(async connection =>
        {
            if (kinds.Count == 0) return (IReadOnlyList<string>)Array.Empty<string>();
            var parameters = kinds.Select((_, index) => $"@kind{index}").ToList();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT DISTINCT dedupe_key FROM notification_entries
                WHERE kind IN ({string.Join(", ", parameters)})
                  AND created_utc >= @since AND created_utc <= @until;
                """;
            command.Parameters.AddWithValue("@since", Format(since));
            command.Parameters.AddWithValue("@until", Format(until));
            for (var index = 0; index < kinds.Count; index++)
                command.Parameters.AddWithValue(parameters[index], kinds[index]);
            var keys = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                keys.Add(reader.GetString(0));
            return (IReadOnlyList<string>)keys;
        }, cancellationToken);

    public Task<int> MarkReadAsync(IReadOnlyCollection<string> ids)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var entries = await ReadEntriesAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
            var before = entries.ToList();
            var now = DateTimeOffset.UtcNow;
            var changed = 0;
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                if (entry.IsRead || !ids.Contains(entry.Id, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                entries[index] = entry with
                {
                    ReadUtc = now,
                    ResolvedUtc = IsOpenStickyIncident(entry) ? entry.ResolvedUtc : entry.ResolvedUtc ?? now
                };
                changed++;
            }

            if (changed > 0)
            {
                await SyncEntriesAsync(connection, before, entries, CancellationToken.None, transaction).ConfigureAwait(false);
            }

            return changed;
        });

    public Task<int> MarkAllReadAsync()
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var entries = await ReadEntriesAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
            var before = entries.ToList();
            var now = DateTimeOffset.UtcNow;
            var changed = 0;
            for (var index = 0; index < entries.Count; index++)
            {
                if (entries[index].IsRead)
                {
                    continue;
                }

                entries[index] = entries[index] with
                {
                    ReadUtc = now,
                    ResolvedUtc = IsOpenStickyIncident(entries[index])
                        ? entries[index].ResolvedUtc : entries[index].ResolvedUtc ?? now
                };
                changed++;
            }

            if (changed > 0)
            {
                await SyncEntriesAsync(connection, before, entries, CancellationToken.None, transaction).ConfigureAwait(false);
            }

            return changed;
        });

    public Task<int> RemoveAsync(IReadOnlyCollection<string> ids)
        => DismissAsync(connection => ids.Contains(connection.Id, StringComparer.OrdinalIgnoreCase));

    public Task<int> ClearAsync() => DismissAsync(_ => true);

    private Task<int> DismissAsync(Func<NotificationEntry, bool> matches)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var entries = await ReadEntriesAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
            var before = entries.ToList();
            var owedIds = await ReadOwedDeliveryEntryIdsAsync(connection, transaction).ConfigureAwait(false);
            var removed = DismissEntries(entries, matches, owedIds);
            if (removed > 0)
            {
                await SyncEntriesAsync(connection, before, entries, CancellationToken.None, transaction).ConfigureAwait(false);
            }

            return removed;
        });

    private static int DismissEntries(List<NotificationEntry> entries, Func<NotificationEntry, bool> matches, HashSet<string> owedIds)
    {
        var count = entries.Count(entry => !entry.DismissedUtc.HasValue && matches(entry));
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (!matches(entry))
            {
                continue;
            }

            // Open sticky incidents stay deduplicated across clears, so they are kept but
            // retired from the visible panel; the same applies to a still-pending external
            // delivery, which must survive until it is delivered or exhausts retries.
            if (IsOpenStickyIncident(entry) || entry.WebhookPending || owedIds.Contains(entry.Id))
            {
                entries[index] = entry with
                {
                    DismissedUtc = entry.DismissedUtc ?? now,
                    ReadUtc = entry.ReadUtc ?? now
                };
                continue;
            }

            entries.RemoveAt(index);
            index--;
        }

        return count;
    }

    /// <summary>Closes open incidents whose kind has a stale-incident policy and whose last sighting
    /// is older than that window. Called periodically so an abandoned incident cannot suppress
    /// future alerts.</summary>
    public Task<int> CloseStaleIncidentsAsync()
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var entries = await ReadEntriesAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
            var before = entries.ToList();
            var now = DateTimeOffset.UtcNow;
            var closed = 0;
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                var descriptor = NotificationEventCatalog.Find(entry.Kind);
                if (!entry.IsOpen
                    || descriptor is null
                    || descriptor.Sticky
                    || descriptor.ReopenAfter == Timeout.InfiniteTimeSpan
                    || now - entry.LastSeenUtc <= descriptor.ReopenAfter)
                {
                    continue;
                }

                entries[index] = entry with { ResolvedUtc = now, ManuallyResolved = false };
                closed++;
            }

            if (closed > 0)
            {
                await SyncEntriesAsync(connection, before, entries, CancellationToken.None, transaction).ConfigureAwait(false);
            }

            return closed;
        });

    public Task<IReadOnlyList<NotificationEntry>> GetPendingWebhooksAsync()
        => WithConnectionAsync(async connection =>
        {
            var entries = await ReadEntriesAsync(connection, CancellationToken.None).ConfigureAwait(false);
            return (IReadOnlyList<NotificationEntry>)entries.Where(entry => entry.WebhookPending).ToList();
        });

    public Task RecordWebhookAttemptAsync(string id, bool delivered, TimeSpan? retryDelay,
        string? leaseOwner = null, string? reason = null, TimeProvider? clock = null,
        bool duplicateRisk = false, bool partAccepted = false, string? acceptanceId = null, int? httpStatus = null)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var now = (clock ?? _clock).GetUtcNow();
            var nextAttempt = !delivered && retryDelay.HasValue ? now + retryDelay.Value : (DateTimeOffset?)null;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE notification_deliveries
                SET attempts = CASE WHEN @part = 1 AND @delivered = 0 THEN 0 ELSE attempts + 1 END,
                    status = CASE WHEN @delivered = 1 THEN 'delivered' WHEN @part = 1 THEN 'pending'
                        WHEN @retry IS NULL THEN 'dead' ELSE 'failed' END,
                    next_attempt_utc = COALESCE(@nextAttempt, @now),
                    lease_owner = NULL,
                    lease_until_utc = NULL,
                    last_error = @reason,
                    last_http_status = @httpStatus,
                    duplicate_risk = @risk,
                    accepted_parts = accepted_parts + @part,
                    acceptance_ids = CASE WHEN @acceptance IS NULL THEN acceptance_ids
                        ELSE json_insert(acceptance_ids, '$[#]', @acceptance) END,
                    delivered_utc = CASE WHEN @delivered = 1 THEN @now ELSE delivered_utc END,
                    updated_utc = @now
                WHERE id = @id AND ((@owner IS NULL AND status IN ('pending', 'failed'))
                    OR (status = 'processing' AND lease_owner = @owner))
                RETURNING entry_id;
                """;
            command.Parameters.AddWithValue("@delivered", delivered ? 1 : 0);
            command.Parameters.AddWithValue("@retry", (object?)FormatNullable(retryDelay.HasValue ? now + retryDelay.Value : null) ?? DBNull.Value);
            command.Parameters.AddWithValue("@nextAttempt", (object?)FormatNullable(nextAttempt) ?? DBNull.Value);
            command.Parameters.AddWithValue("@now", Format(now));
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@owner", (object?)leaseOwner ?? DBNull.Value);
            command.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
            command.Parameters.AddWithValue("@risk", duplicateRisk ? 1 : 0);
            command.Parameters.AddWithValue("@part", partAccepted ? 1 : 0);
            command.Parameters.AddWithValue("@acceptance", (object?)acceptanceId ?? DBNull.Value);
            command.Parameters.AddWithValue("@httpStatus", (object?)httpStatus ?? DBNull.Value);
            if (await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is not string entryId)
                return false;

            var entry = await ReadEntryAsync(connection, entryId, CancellationToken.None, transaction).ConfigureAwait(false);
            if (entry is not null)
            {
                await WriteEntryAsync(connection, transaction, entry with
                {
                    WebhookAttempts = entry.WebhookAttempts + 1,
                    WebhookPending = !delivered && (retryDelay.HasValue || partAccepted),
                    WebhookNextAttemptUtc = !delivered && partAccepted ? now : nextAttempt,
                    WebhookDeliveredUtc = delivered ? now : entry.WebhookDeliveredUtc
                }, CancellationToken.None).ConfigureAwait(false);
            }
            return true;
        });
}
