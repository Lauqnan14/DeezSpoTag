using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace DeezSpoTag.Web.Services.Notifications;

public sealed partial class NotificationStore
{
    public Task<NotificationPreferences> LoadPreferencesAsync()
        => WithConnectionAsync(async connection =>
        {
            var preferences = await ReadPreferencesCoreAsync(connection, CancellationToken.None).ConfigureAwait(false);
            return preferences;
        });

    public Task<NotificationPreferences> SavePreferencesAsync(NotificationPreferences preferences)
        => WithConnectionAsync(async connection =>
        {
            preferences.EnsureDefaults();
            preferences.QuietHours.Validate();
            preferences.ConfigurationRevision = Guid.NewGuid();
            var json = SerializePreferences(preferences);
            await WritePreferencesCoreAsync(connection, json, CancellationToken.None).ConfigureAwait(false);
            return preferences;
        });

    /// <summary>
    /// Applies a change inside the same critical section that reads and writes the database, so two
    /// concurrent requests cannot each load the same saved version and let the second write lose
    /// the first request's change.
    /// </summary>
    public Task<NotificationPreferences> PatchPreferencesAsync(Func<NotificationPreferences, NotificationPreferences> patch)
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var current = await ReadPreferencesCoreAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
            var updated = patch(current);
            updated.EnsureDefaults();
            updated.QuietHours.Validate();
            updated.ConfigurationRevision = Guid.NewGuid();
            var json = SerializePreferences(updated);
            await WritePreferencesCoreAsync(connection, json, CancellationToken.None, transaction).ConfigureAwait(false);
            return updated;
        });

    /// <summary>How the saved OpenWA API key should be described to the user without exposing it.</summary>
    internal enum OpenWaApiKeyStatus
    {
        /// <summary>No key is saved.</summary>
        Missing,
        /// <summary>A key is saved and can be read back.</summary>
        Configured,
        /// <summary>A key blob is saved but cannot be decrypted (for example after losing the
        /// Data Protection keys); it is not usable and must be replaced.</summary>
        Unreadable
    }

    internal OpenWaApiKeyStatus GetOpenWaApiKeyStatus(NotificationPreferences preferences)
    {
        if (preferences.ProtectedOpenWaApiKey is null) return OpenWaApiKeyStatus.Missing;
        return string.IsNullOrWhiteSpace(TryReadOpenWaApiKey(preferences.ProtectedOpenWaApiKey))
            ? OpenWaApiKeyStatus.Unreadable
            : OpenWaApiKeyStatus.Configured;
    }

    /// <summary>True only when the whole connection is present: valid endpoint/session, chat
    /// destination and a readable saved key. This says nothing about delivery being tested.</summary>
    internal bool IsOpenWaConnectionConfigured(NotificationPreferences preferences)
        => NotificationTransportAdapter.OpenWaEndpoint(preferences) is not null
            && !string.IsNullOrWhiteSpace(preferences.OpenWaChatId)
            && GetOpenWaApiKeyStatus(preferences) == OpenWaApiKeyStatus.Configured;

    internal Task DisconnectOpenWaAsync()
        => WithTransactionAsync(async (connection, transaction) =>
        {
            var current = await ReadPreferencesCoreAsync(connection, CancellationToken.None, transaction).ConfigureAwait(false);
            // An unreadable saved key must not make disconnect fail: fall back to matching by
            // endpoint and chat, exactly like a missing key.
            var savedKey = current.ProtectedOpenWaApiKey is { } key ? TryReadOpenWaApiKey(key) : null;
            bool MatchesConnection(BoundDestination? destination)
                => destination?.Provider == NotificationTransportProvider.OpenWa
                    && destination.Url == NotificationTransportAdapter.OpenWaEndpoint(current)
                    && destination.OpenWaChatId == current.OpenWaChatId
                    && (savedKey is null || (destination.ProtectedApiKey is { } protectedKey
                        && string.Equals(TryReadOpenWaApiKey(protectedKey), savedKey, StringComparison.Ordinal)));
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT id, entry_id, protected_destination FROM notification_deliveries
                WHERE status IN ('pending', 'processing', 'failed', 'dead') AND protected_destination IS NOT NULL;
                """;
            var affected = new List<(string Id, string EntryId)>();
            await using (var reader = await command.ExecuteReaderAsync().ConfigureAwait(false))
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    var destination = DecodeDestination(reader.GetString(2));
                    if (MatchesConnection(destination))
                        affected.Add((reader.GetString(0), reader.GetString(1)));
                }
            var now = _clock.GetUtcNow();
            foreach (var row in affected)
            {
                command.CommandText = """
                    UPDATE notification_deliveries
                    SET status = 'cancelled', protected_destination = NULL,
                        lease_owner = NULL, lease_until_utc = NULL, updated_utc = @now,
                        last_error = 'Cancelled because OpenWA was disconnected.'
                    WHERE id = @id;
                    """;
                command.Parameters.Clear();
                command.Parameters.AddWithValue("@id", row.Id);
                command.Parameters.AddWithValue("@now", Format(now));
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            foreach (var entryId in affected.Select(row => row.EntryId).Distinct(StringComparer.Ordinal))
            {
                command.CommandText = """
                    SELECT 1 FROM notification_deliveries WHERE entry_id = @entry
                        AND status IN ('pending', 'processing', 'failed', 'dead') LIMIT 1;
                    """;
                command.Parameters.Clear();
                command.Parameters.AddWithValue("@entry", entryId);
                if (await command.ExecuteScalarAsync().ConfigureAwait(false) is not null) continue;
                var entry = await ReadEntryAsync(connection, entryId, CancellationToken.None, transaction).ConfigureAwait(false);
                if (entry is not null)
                    await WriteEntryAsync(connection, transaction, entry with
                    {
                        WebhookPending = false, WebhookNextAttemptUtc = null
                    }, CancellationToken.None).ConfigureAwait(false);
            }
            // Summary jobs carry destination snapshots. Remove them under the same transaction
            // so a worker that already claimed one cannot recreate a disconnected delivery.
            command.Parameters.Clear();
            command.CommandText = "SELECT id, payload_json FROM notification_jobs WHERE kind LIKE 'api-summary:%';";
            var summaryJobs = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync().ConfigureAwait(false))
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    var work = JsonSerializer.Deserialize<NotificationService.NotificationWork>(reader.GetString(1),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    if (work?.ApiSummary?.ProtectedDestination is { } snapshot
                        && MatchesConnection(DecodeDestination(snapshot)))
                        summaryJobs.Add(reader.GetString(0));
                }
            foreach (var jobId in summaryJobs)
            {
                command.CommandText = "DELETE FROM notification_jobs WHERE id = @id;";
                command.Parameters.Clear();
                command.Parameters.AddWithValue("@id", jobId);
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            current.OpenWaBaseUrl = string.Empty;
            current.OpenWaSessionId = string.Empty;
            current.OpenWaChatId = string.Empty;
            current.ProtectedOpenWaApiKey = null;
            current.ConfigurationRevision = Guid.NewGuid();
            await WritePreferencesCoreAsync(connection, SerializePreferences(current), CancellationToken.None, transaction)
                .ConfigureAwait(false);
            return true;
        });

    private async Task<NotificationPreferences> ReadPreferencesCoreAsync(SqliteConnection connection, CancellationToken cancellationToken, SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT payload_json FROM notification_preferences WHERE id = 1;";
        var json = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        var preferences = string.IsNullOrWhiteSpace(json)
            ? NotificationPreferences.CreateDefault()
            : DeserializePreferences(json);
        preferences.EnsureDefaults();
        return preferences;
    }

    private async Task WritePreferencesCoreAsync(SqliteConnection connection, string json, CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO notification_preferences(id, payload_json, version, updated_utc)
            VALUES (1, @payload, 1, @updatedUtc)
            ON CONFLICT(id) DO UPDATE SET
                payload_json = excluded.payload_json,
                version = notification_preferences.version + 1,
                updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("@payload", json);
        command.Parameters.AddWithValue("@updatedUtc", Format(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private NotificationPreferences DeserializePreferences(string json)
    {
        var preferences = JsonSerializer.Deserialize<NotificationPreferences>(json, _jsonOptions)
            ?? throw new JsonException("Notification preferences cannot be null.");
        if (preferences.WebhookUrl.StartsWith("protected:", StringComparison.Ordinal))
            preferences.WebhookUrl = _destinations.Unprotect(preferences.WebhookUrl["protected:".Length..]);
        preferences.EnsureDefaults();
        return preferences;
    }

    private string SerializePreferences(NotificationPreferences preferences)
    {
        var clone = JsonSerializer.Deserialize<NotificationPreferences>(
            JsonSerializer.Serialize(preferences, _jsonOptions), _jsonOptions)!;
        if (!string.IsNullOrWhiteSpace(clone.WebhookUrl))
            clone.WebhookUrl = "protected:" + _destinations.Protect(clone.WebhookUrl);
        return JsonSerializer.Serialize(clone, _jsonOptions);
    }
}
