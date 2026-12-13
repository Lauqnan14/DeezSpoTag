using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using DeezSpoTag.Services.Utils;

namespace DeezSpoTag.Services.Library;

/// <summary>
/// Server-owned Discovery Spotlight watch history. Rows are scoped by the
/// authenticated user scope and the held generation id, so history survives
/// reloads, restarts and devices, and a generation rollover naturally starts
/// a fresh window (rows for superseded generations are pruned on write).
/// </summary>
public sealed class DiscoverySpotlightHistoryRepository
{
    private const int MaxKeyLength = 512;
    private const int MaxImportKeys = 500;

    private static readonly string EnsureSchemaSql = """
        CREATE TABLE IF NOT EXISTS discovery_spotlight_history (
            user_scope TEXT NOT NULL,
            generation_id TEXT NOT NULL,
            canonical_key TEXT NOT NULL,
            seen_at_utc TEXT NOT NULL,
            PRIMARY KEY (user_scope, generation_id, canonical_key)
        );
        CREATE INDEX IF NOT EXISTS idx_discovery_spotlight_history_seen
            ON discovery_spotlight_history (user_scope, generation_id, seen_at_utc DESC);
        """;

    private readonly IConfiguration _configuration;
    private readonly ILogger<DiscoverySpotlightHistoryRepository> _logger;

    public DiscoverySpotlightHistoryRepository(IConfiguration configuration, ILogger<DiscoverySpotlightHistoryRepository> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<HashSet<string>> GetSeenKeysAsync(string userScope, string generationId, CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(userScope) || string.IsNullOrWhiteSpace(generationId))
        {
            return result;
        }

        var connectionString = GetConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return result;
        }

        try
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await EnsureSchemaAsync(connection, cancellationToken);
            await using var command = new SqliteCommand(
                "SELECT canonical_key FROM discovery_spotlight_history WHERE user_scope = $scope AND generation_id = $generation;",
                connection);
            command.Parameters.AddWithValue("$scope", userScope);
            command.Parameters.AddWithValue("$generation", generationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                result.Add(reader.GetString(0));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Discovery Spotlight history lookup failed.");
        }

        return result;
    }

    /// <summary>Records one impression. Idempotent per (scope, generation, key).</summary>
    public async Task<bool> RecordAsync(string userScope, string generationId, string canonicalKey, CancellationToken cancellationToken)
    {
        var keys = NormalizeKeys([canonicalKey]);
        if (keys.Count == 0 || string.IsNullOrWhiteSpace(userScope) || string.IsNullOrWhiteSpace(generationId))
        {
            return false;
        }

        return await InsertKeysAsync(userScope, generationId, keys, cancellationToken) > 0;
    }

    /// <summary>
    /// Imports bounded legacy keys (already filtered to current generation
    /// members by the caller). Returns how many valid keys were accepted.
    /// </summary>
    public async Task<int> ImportAsync(string userScope, string generationId, IEnumerable<string>? canonicalKeys, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userScope) || string.IsNullOrWhiteSpace(generationId))
        {
            return 0;
        }

        var keys = NormalizeKeys(canonicalKeys);
        if (keys.Count == 0)
        {
            return 0;
        }

        return await InsertKeysAsync(userScope, generationId, keys, cancellationToken);
    }

    private async Task<int> InsertKeysAsync(string userScope, string generationId, List<string> keys, CancellationToken cancellationToken)
    {
        var connectionString = GetConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return 0;
        }

        try
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await EnsureSchemaAsync(connection, cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var seenAt = DateTimeOffset.UtcNow.ToString("O");
            foreach (var key in keys)
            {
                await using var command = new SqliteCommand(
                    """
                    INSERT OR IGNORE INTO discovery_spotlight_history (user_scope, generation_id, canonical_key, seen_at_utc)
                    VALUES ($scope, $generation, $key, $seenAt);
                    """,
                    connection, (SqliteTransaction)transaction);
                command.Parameters.AddWithValue("$scope", userScope);
                command.Parameters.AddWithValue("$generation", generationId);
                command.Parameters.AddWithValue("$key", key);
                command.Parameters.AddWithValue("$seenAt", seenAt);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            // Prune superseded generations for this user so history stays
            // bounded to the currently held set.
            await using var prune = new SqliteCommand(
                "DELETE FROM discovery_spotlight_history WHERE user_scope = $scope AND generation_id <> $generation;",
                connection, (SqliteTransaction)transaction);
            prune.Parameters.AddWithValue("$scope", userScope);
            prune.Parameters.AddWithValue("$generation", generationId);
            await prune.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return keys.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Discovery Spotlight history write failed.");
            return 0;
        }
    }

    private static List<string> NormalizeKeys(IEnumerable<string>? keys)
    {
        var result = new List<string>();
        if (keys is null)
        {
            return result;
        }

        foreach (var key in keys)
        {
            var trimmed = key?.Trim() ?? string.Empty;
            if (trimmed.Length == 0 || trimmed.Length > MaxKeyLength || result.Contains(trimmed))
            {
                continue;
            }

            result.Add(trimmed);
            if (result.Count >= MaxImportKeys)
            {
                break;
            }
        }

        return result;
    }

    private static async Task EnsureSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand(EnsureSchemaSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private string? GetConnectionString()
    {
        var rawConnection = Environment.GetEnvironmentVariable("LIBRARY_DB")
            ?? _configuration.GetConnectionString("Library");
        return SqliteConnectionStringResolver.Resolve(rawConnection, "deezspotag.db");
    }
}
