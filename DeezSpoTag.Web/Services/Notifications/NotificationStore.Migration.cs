using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DeezSpoTag.Web.Services.Notifications;

public sealed partial class NotificationStore
{
    private static async Task EnsureDeliverySchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM notification_migrations WHERE name = 'delivery-destination-v1';";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            command.CommandText = """
                ALTER TABLE notification_deliveries ADD COLUMN protected_destination TEXT;
                UPDATE notification_deliveries
                SET status = 'dead', last_error = 'Original destination was not recorded. Review before retrying.',
                    lease_owner = NULL, lease_until_utc = NULL
                WHERE status IN ('pending', 'failed', 'processing');
                INSERT INTO notification_migrations(name) VALUES ('delivery-destination-v1');
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        command.CommandText = "SELECT 1 FROM notification_migrations WHERE name = 'delivery-openwa-v1';";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            command.CommandText = """
                ALTER TABLE notification_deliveries ADD COLUMN accepted_parts INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE notification_deliveries ADD COLUMN acceptance_ids TEXT NOT NULL DEFAULT '[]';
                ALTER TABLE notification_deliveries ADD COLUMN duplicate_risk INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE notification_deliveries ADD COLUMN first_attempt_utc TEXT;
                ALTER TABLE notification_deliveries ADD COLUMN last_attempt_utc TEXT;
                UPDATE notification_deliveries SET duplicate_risk = 1
                    WHERE status = 'dead' AND protected_destination IS NULL;
                INSERT INTO notification_migrations(name) VALUES ('delivery-openwa-v1');
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        command.CommandText = "SELECT 1 FROM notification_migrations WHERE name = 'delivery-http-status-v1';";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            command.CommandText = """
                ALTER TABLE notification_deliveries ADD COLUMN last_http_status INTEGER;
                INSERT INTO notification_migrations(name) VALUES ('delivery-http-status-v1');
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        // Additive quiet-hold provenance. Legacy rows keep a NULL marker and therefore remain
        // ordinary pending/failed work; only deliveries actually created during a quiet window
        // are ever considered for held-incident reconciliation.
        command.CommandText = "SELECT 1 FROM notification_migrations WHERE name = 'delivery-quiet-hold-v1';";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            command.CommandText = """
                ALTER TABLE notification_deliveries ADD COLUMN quiet_hold_utc TEXT;
                INSERT INTO notification_migrations(name) VALUES ('delivery-quiet-hold-v1');
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        // Additive provenance for generated API summaries. Legacy summaries have no recorded
        // incidents and are left alone; only newly produced summaries can be revalidated.
        command.CommandText = "SELECT 1 FROM notification_migrations WHERE name = 'entry-summary-provenance-v1';";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            command.CommandText = """
                ALTER TABLE notification_entries ADD COLUMN source_items_json TEXT;
                INSERT INTO notification_migrations(name) VALUES ('entry-summary-provenance-v1');
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RepairOrphanedDeliveriesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = connection.BeginTransaction();
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = $"""
            SELECT {EntryColumns} FROM notification_entries AS entry
            WHERE webhook_pending = 1 AND NOT EXISTS
                (SELECT 1 FROM notification_deliveries WHERE entry_id = entry.id);
            """;
        var orphans = new List<NotificationEntry>();
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                orphans.Add(MapEntry(reader));

        foreach (var entry in orphans)
        {
            await EnsureDeliveryAsync(connection, entry, NotificationPreferences.CreateDefault(), DateTimeOffset.UtcNow,
                cancellationToken, transaction).ConfigureAwait(false);
            await using var hold = connection.CreateCommand();
            hold.Transaction = transaction;
            hold.CommandText = """
                UPDATE notification_deliveries SET status = 'dead', attempts = @attempts, duplicate_risk = @risk,
                    last_error = 'Original destination was not recorded. Reassign this delivery to send it.'
                WHERE id = @id;
                """;
            hold.Parameters.AddWithValue("@id", entry.Id);
            hold.Parameters.AddWithValue("@attempts", entry.WebhookAttempts);
            hold.Parameters.AddWithValue("@risk", entry.WebhookAttempts > 0 ? 1 : 0);
            await hold.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await WriteEntryAsync(connection, transaction, entry with { WebhookPending = false, WebhookNextAttemptUtc = null },
                cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Imports the original entries.json/preferences.json files once. The import is a single
    /// transaction, and the source files are renamed to .bak only after it commits. A corrupt
    /// legacy file is logged and left in place rather than replacing saved history with emptiness.
    /// </summary>
    private async Task MigrateLegacyJsonAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = connection.BeginTransaction();
        await using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT 1 FROM notification_migrations WHERE name = 'legacy-json-v1';";
            if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        var hadLegacyFiles = File.Exists(_legacyPreferencesPath) || File.Exists(_legacyEntriesPath);
        try
        {
            var preferences = NotificationPreferences.CreateDefault();
            if (File.Exists(_legacyPreferencesPath))
            {
                var json = await File.ReadAllTextAsync(_legacyPreferencesPath, cancellationToken).ConfigureAwait(false);
                preferences = JsonSerializer.Deserialize<NotificationPreferences>(json, _jsonOptions)
                    ?? throw new JsonException("Legacy notification preferences cannot be null.");
                preferences.EnsureDefaults();
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT OR IGNORE INTO notification_preferences(id, payload_json, version, updated_utc)
                    VALUES (1, @payload, 1, @updatedUtc);
                    """;
                preferences.ConfigurationRevision = Guid.NewGuid();
                command.Parameters.AddWithValue("@payload", SerializePreferences(preferences));
                command.Parameters.AddWithValue("@updatedUtc", Format(DateTimeOffset.UtcNow));
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var existing = connection.CreateCommand();
            existing.Transaction = transaction;
            existing.CommandText = "SELECT id FROM notification_entries;";
            var existingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var reader = await existing.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    existingIds.Add(reader.GetString(0));

            if (File.Exists(_legacyEntriesPath))
            {
                var json = await File.ReadAllTextAsync(_legacyEntriesPath, cancellationToken).ConfigureAwait(false);
                var entries = JsonSerializer.Deserialize<List<NotificationEntry>>(json, _jsonOptions)
                    ?? throw new JsonException("Legacy notification entries cannot be null.");
                foreach (var entry in entries)
                {
                    if (!existingIds.Add(entry.Id))
                        continue;
                    await WriteEntryAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
                    if (entry.WebhookPending || entry.WebhookAttempts > 0 || entry.WebhookDeliveredUtc.HasValue)
                    {
                        await EnsureDeliveryAsync(connection, entry, preferences, _clock.GetUtcNow(), cancellationToken, transaction)
                            .ConfigureAwait(false);
                        await using var update = connection.CreateCommand();
                        update.Transaction = transaction;
                        update.CommandText = """
                            UPDATE notification_deliveries SET status = @status, attempts = @attempts, duplicate_risk = @risk,
                                delivered_utc = @delivered, next_attempt_utc = @due, last_error = @error,
                                last_attempt_utc = @delivered,
                                protected_destination = CASE WHEN @valid = 1 THEN protected_destination ELSE NULL END
                            WHERE id = @id;
                            """;
                        var accepted = entry.WebhookDeliveredUtc.HasValue;
                        var hasDestination = Uri.TryCreate(preferences.WebhookUrl, UriKind.Absolute, out var uri)
                            && uri.Scheme is "http" or "https";
                        update.Parameters.AddWithValue("@status", accepted ? "delivered" : entry.WebhookPending && hasDestination ? "pending" : "dead");
                        update.Parameters.AddWithValue("@attempts", entry.WebhookAttempts);
                        update.Parameters.AddWithValue("@risk", !accepted && entry.WebhookAttempts > 0 ? 1 : 0);
                        update.Parameters.AddWithValue("@valid", hasDestination ? 1 : 0);
                        update.Parameters.AddWithValue("@delivered", (object?)FormatNullable(entry.WebhookDeliveredUtc) ?? DBNull.Value);
                        update.Parameters.AddWithValue("@due", Format(entry.WebhookNextAttemptUtc ?? DateTimeOffset.UtcNow));
                        update.Parameters.AddWithValue("@error", accepted || entry.WebhookPending && hasDestination ? DBNull.Value
                            : hasDestination ? "Historical delivery exhausted its retries." : "Historical destination is missing or invalid.");
                        update.Parameters.AddWithValue("@id", entry.Id);
                        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                        if (entry.WebhookPending && !hasDestination)
                            await WriteEntryAsync(connection, transaction,
                                entry with { WebhookPending = false, WebhookNextAttemptUtc = null }, cancellationToken)
                                .ConfigureAwait(false);
                    }
                }
            }

            await using var mark = connection.CreateCommand();
            mark.Transaction = transaction;
            mark.CommandText = "INSERT INTO notification_migrations(name) VALUES ('legacy-json-v1');";
            await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger.LogWarning("Could not import legacy notification JSON ({ErrorType}); the SQLite history was preserved.", ex.GetType().Name);
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (hadLegacyFiles)
            BackupLegacyFiles();
    }

    private void BackupLegacyFiles()
    {
        BackupLegacyFile(_legacyPreferencesPath);
        BackupLegacyFile(_legacyEntriesPath);
    }

    private void BackupLegacyFile(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.Move(path, path + ".bak", overwrite: false);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Could not rename legacy notification file {Path}; it will be retried on next start.", path);
        }
    }
}
