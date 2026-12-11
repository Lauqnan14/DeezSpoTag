using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;

namespace DeezSpoTag.Web.Services.Notifications;

/// <summary>
/// Durable notification persistence. Entries, preferences, dispatch jobs and webhook deliveries
/// live in one SQLite database so read-modify-write sequences are transactional and survive a
/// process restart. Legacy JSON files are imported once and kept as .bak copies.
/// </summary>
public sealed partial class NotificationStore
{
    private const string NotificationsFolderName = "notifications";
    private const string EntriesFileName = "entries.json";
    private const string PreferencesFileName = "preferences.json";
    private const string DatabaseFileName = "notifications.db";
    private const int MaxEntries = 500;

    internal static readonly TimeSpan JobLease = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan DeliveryLease = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _dbConnectionString;
    private readonly string _legacyEntriesPath;
    private readonly string _legacyPreferencesPath;
    private readonly ILogger<NotificationStore> _logger;
    private readonly IDataProtector _destinations;
    private readonly TimeProvider _clock;
    private readonly Func<string, CancellationToken, Task<bool>>? _publicApiSessionEligibility;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    internal DateTimeOffset UtcNow => _clock.GetUtcNow();
    private bool _initialized;

    /// <summary>
    /// Whether a public download session is currently verified for the platform, which is what
    /// makes public API health information relevant to the user. Unknown platforms and hosts
    /// without an eligibility check stay eligible; the check itself only peeks at saved session
    /// state and never initiates verification or refresh work.
    /// </summary>
    internal async Task<bool> IsPublicApiSessionEligibleAsync(string? platform, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(platform) || _publicApiSessionEligibility is null)
            return true;
        try
        {
            return await _publicApiSessionEligibility(platform.Trim().ToLowerInvariant(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Public API session eligibility peek failed; suppressing the health alert.");
            return false;
        }
    }

    internal static readonly string[] PublicApiPlatformSlugs = ["amazon", "tidal", "qobuz", "deezer"];

    /// <summary>
    /// Reads the structured platform segment from a provider-health dedupe key
    /// ({kind}:{platform}:{providerId}). Display text is never used for identity.
    /// </summary>
    internal static string? ParsePublicApiPlatform(string? dedupeKey)
    {
        if (string.IsNullOrWhiteSpace(dedupeKey)) return null;
        var parts = dedupeKey.Split(':');
        if (parts.Length < 2) return null;
        var platform = parts[1].Trim().ToLowerInvariant();
        return PublicApiPlatformSlugs.Contains(platform, StringComparer.Ordinal) ? platform : null;
    }

    public NotificationStore(IWebHostEnvironment env, ILogger<NotificationStore> logger,
        IDataProtectionProvider? protection = null, TimeProvider? clock = null,
        Func<string, CancellationToken, Task<bool>>? publicApiSessionEligibility = null)
    {
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _publicApiSessionEligibility = publicApiSessionEligibility;
        var dataDir = Path.Join(AppDataPaths.GetDataRoot(env), NotificationsFolderName);
        Directory.CreateDirectory(dataDir);
        _destinations = (protection ?? DataProtectionProvider.Create(new DirectoryInfo(Path.Join(dataDir, "keys"))))
            .CreateProtector("DeezSpoTag.NotificationDestination.v1");
        _legacyEntriesPath = Path.Join(dataDir, EntriesFileName);
        _legacyPreferencesPath = Path.Join(dataDir, PreferencesFileName);
        var connectionBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Join(dataDir, DatabaseFileName),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _dbConnectionString = connectionBuilder.ToString();
    }

    public sealed record AddResult(NotificationEntry Entry, bool IsNewIncident, int UnreadCount = 0, bool Suppressed = false);

    public sealed record ResolveResult(bool HadOpenIncident, bool ManuallyResolved, string? IncidentId = null,
        bool SuppressRecoveryOutbound = false);

    public sealed record DeliveryRow(
        string Id,
        string EntryId,
        string Kind,
        string PayloadJson,
        string Status,
        int Attempts,
        DateTimeOffset NextAttemptUtc,
        string? LastError,
        DateTimeOffset? DeliveredUtc,
        string? ProtectedDestination,
        DateTimeOffset CreatedUtc,
        int AcceptedParts,
        bool DuplicateRisk,
        DateTimeOffset? FirstAttemptUtc,
        DateTimeOffset? LastAttemptUtc,
        int? LastHttpStatus);

    public sealed record JobRow(string Id, string Kind, string PayloadJson, int Attempts);

    public sealed record DeliveryStatus(
        int Pending,
        int Processing,
        int Failed,
        int Dead,
        int Delivered,
        int Cancelled,
        IReadOnlyList<DeliveryRow> Items);

    internal static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    internal static string? FormatNullable(DateTimeOffset? value) => value is { } moment ? Format(moment) : null;

    internal static DateTimeOffset? ParseNullable(object? value)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            Convert.ToString(value, CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed
            : null;
    }

    internal static DateTimeOffset Parse(object? value)
        => ParseNullable(value) ?? DateTimeOffset.MinValue;

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_dbConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout = 5000;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task EnsureInitializedAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode = WAL;";
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS notification_entries (
                    id TEXT NOT NULL PRIMARY KEY,
                    kind TEXT NOT NULL,
                    dedupe_key TEXT NOT NULL,
                    severity INTEGER NOT NULL,
                    title TEXT NOT NULL,
                    body TEXT NOT NULL,
                    entity_type TEXT,
                    entity_id TEXT,
                    link TEXT,
                    occurrence_count INTEGER NOT NULL,
                    created_utc TEXT NOT NULL,
                    last_seen_utc TEXT NOT NULL,
                    read_utc TEXT,
                    dismissed_utc TEXT,
                    resolved_utc TEXT,
                    manually_resolved INTEGER NOT NULL,
                    webhook_pending INTEGER NOT NULL,
                    webhook_attempts INTEGER NOT NULL,
                    webhook_next_attempt_utc TEXT,
                    webhook_delivered_utc TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_notification_entries_dedupe ON notification_entries(dedupe_key);
                CREATE INDEX IF NOT EXISTS ix_notification_entries_last_seen ON notification_entries(last_seen_utc DESC);

                CREATE TABLE IF NOT EXISTS notification_preferences (
                    id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                    payload_json TEXT NOT NULL,
                    version INTEGER NOT NULL,
                    updated_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS notification_jobs (
                    id TEXT NOT NULL PRIMARY KEY,
                    kind TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    status TEXT NOT NULL,
                    attempts INTEGER NOT NULL,
                    next_attempt_utc TEXT NOT NULL,
                    lease_owner TEXT,
                    lease_until_utc TEXT,
                    last_error TEXT,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_notification_jobs_claim ON notification_jobs(status, next_attempt_utc);

                CREATE TABLE IF NOT EXISTS notification_deliveries (
                    id TEXT NOT NULL PRIMARY KEY,
                    entry_id TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    status TEXT NOT NULL,
                    attempts INTEGER NOT NULL,
                    next_attempt_utc TEXT NOT NULL,
                    lease_owner TEXT,
                    lease_until_utc TEXT,
                    last_error TEXT,
                    delivered_utc TEXT,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_notification_deliveries_claim ON notification_deliveries(status, next_attempt_utc);
                CREATE TABLE IF NOT EXISTS notification_migrations (
                    name TEXT NOT NULL PRIMARY KEY
                );
                CREATE TABLE IF NOT EXISTS notification_announcement_times (
                    kind TEXT NOT NULL PRIMARY KEY COLLATE NOCASE,
                    announced_utc TEXT NOT NULL
                );
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await EnsureDeliverySchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        await MigrateLegacyJsonAsync(connection, cancellationToken).ConfigureAwait(false);
        await RepairOrphanedDeliveriesAsync(connection, cancellationToken).ConfigureAwait(false);

        // Import an existing update's last announcement before the inbox can be cleared.
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                INSERT OR IGNORE INTO notification_announcement_times(kind, announced_utc)
                SELECT @kind, MAX(last_seen_utc) FROM notification_entries WHERE kind = @kind
                HAVING COUNT(*) > 0;
                """;
            seed.Parameters.AddWithValue("@kind", NotificationKinds.AppUpdateAvailable);
            await seed.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Repair counts inflated by older builds that repeated a one-time or sticky announcement.
        var onceOnlyKinds = NotificationEventCatalog.All
            .Where(descriptor => descriptor.AnnouncementInterval.HasValue || descriptor.Sticky)
            .Select(descriptor => descriptor.Kind)
            .ToList();
        if (onceOnlyKinds.Count > 0)
        {
            var placeholders = onceOnlyKinds.Select((_, index) => $"@kind{index}").ToList();
            await using var repair = connection.CreateCommand();
            repair.CommandText =
                $"UPDATE notification_entries SET occurrence_count = 1 WHERE occurrence_count > 1 AND kind IN ({string.Join(", ", placeholders)});";
            for (var index = 0; index < onceOnlyKinds.Count; index++)
            {
                repair.Parameters.AddWithValue(placeholders[index], onceOnlyKinds[index]);
            }

            await repair.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        _initialized = true;
    }

    private async Task<T> WithConnectionAsync<T>(Func<SqliteConnection, Task<T>> action, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await EnsureInitializedAsync(connection, cancellationToken).ConfigureAwait(false);
            return await action(connection).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task<T> WithTransactionAsync<T>(
        Func<SqliteConnection, SqliteTransaction, Task<T>> action, CancellationToken cancellationToken = default)
        => WithConnectionAsync(async connection =>
        {
            await using var transaction = connection.BeginTransaction();
            var result = await action(connection, transaction).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }, cancellationToken);

    private Task WithConnectionAsync(Func<SqliteConnection, Task> action, CancellationToken cancellationToken = default)
        => WithConnectionAsync(async connection =>
        {
            await action(connection).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    internal static List<NotificationEntry> Prune(List<NotificationEntry> entries, int retentionDays,
        HashSet<string>? owedIds = null)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, retentionDays));
        // Open sticky incidents remain deduplicated through dismissal and retention expiry.
        var stickyIncidents = entries.Where(IsOpenStickyIncident).ToList();
        var pendingDelivery = entries.Where(entry => entry.WebhookPending || owedIds?.Contains(entry.Id) == true).ToList();
        var protectedEntries = stickyIncidents
            .Concat(pendingDelivery)
            .DistinctBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var protectedIds = protectedEntries.Select(entry => entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return protectedEntries.Concat(entries
            .Where(entry => !protectedIds.Contains(entry.Id))
            .Where(entry => !entry.IsRead || entry.LastSeenUtc >= cutoff)
            .OrderByDescending(entry => entry.LastSeenUtc)
            .Take(Math.Max(0, MaxEntries - protectedEntries.Count)))
            .ToList();
    }

    private static bool IsOpenStickyIncident(NotificationEntry entry)
        => entry.IsOpen && NotificationEventCatalog.Find(entry.Kind) is { Sticky: true };
}
