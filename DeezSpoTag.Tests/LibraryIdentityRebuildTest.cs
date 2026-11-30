using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Library;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Regression for the shared table-identity rebuild used by the schema migrations:
/// legacy keys and rows must survive the rebuild, and its index must be recreated.
/// </summary>
public sealed class LibraryIdentityRebuildTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrackSources_SharedRecordingSurvivesUpgradeUpsertAndReopen(bool legacySchema)
    {
        var root = Path.Join(Path.GetTempPath(), "shared-track-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Join(root, "library.db");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new System.Collections.Generic.Dictionary<string, string?> { ["ConnectionStrings:Library"] = $"Data Source={dbPath}" }).Build();
            var schema = new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance);
            await schema.EnsureSchemaAsync(CancellationToken.None);
            await using (var setup = new SqliteConnection($"Data Source={dbPath}"))
            {
                await setup.OpenAsync();
                await ExecuteAsync(setup, "INSERT INTO artist(id,name) VALUES(1,'Artist'); INSERT INTO album(id,artist_id,title) VALUES(1,1,'Standard'),(2,1,'Deluxe'); INSERT INTO track(id,album_id,title) VALUES(1,1,'Recording'),(2,2,'Recording');");
                if (legacySchema)
                    await ExecuteAsync(setup, "DROP TABLE track_source; CREATE TABLE track_source(track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,source TEXT NOT NULL,source_id TEXT NOT NULL,url TEXT,data TEXT,PRIMARY KEY(track_id,source),UNIQUE(source,source_id));");
                await ExecuteAsync(setup, "INSERT INTO track_source VALUES(1,'spotify','CaseSensitiveId','https://example.test/recording','original');");
            }
            await schema.EnsureSchemaAsync(CancellationToken.None);
            var repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
            await repository.UpsertTrackSourceLinkAsync(2,"spotify","CaseSensitiveId","https://example.test/recording","copy");
            await repository.UpsertTrackSourceLinkAsync(1,"spotify","CaseSensitiveId",null);
            await schema.EnsureSchemaAsync(CancellationToken.None);
            await using var verify = new SqliteConnection($"Data Source={dbPath}");
            await verify.OpenAsync();
            Assert.Equal(2L, await IntegerAsync(verify,"SELECT COUNT(*) FROM track_source WHERE source='spotify' AND source_id='CaseSensitiveId';"));
            Assert.Equal("original", await ScalarAsync(verify,"SELECT data FROM track_source WHERE track_id=1 AND source='spotify';"));
            await repository.UpsertTrackSourceLinkAsync(2,"spotify","NewId",null);
            Assert.Equal("CaseSensitiveId", await ScalarAsync(verify,"SELECT source_id FROM track_source WHERE track_id=1 AND source='spotify';"));
            Assert.Equal(2L, await IntegerAsync(verify,"SELECT COUNT(*) FROM track_source;"));
            await using var check=verify.CreateCommand();check.CommandText="PRAGMA foreign_key_check;";
            Assert.Null(await check.ExecuteScalarAsync());
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root,true); }
    }

    [Fact]
    public async Task LegacyIdentityTables_AreRebuiltWithoutLosingRows()
    {
        var root = Path.Join(Path.GetTempPath(), "library-identity-rebuild-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Join(root, "library.db");
            await using (var setup = new SqliteConnection($"Data Source={dbPath}"))
            {
                await setup.OpenAsync();
                await ExecuteAsync(setup, """
                    CREATE TABLE artist (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
                    """);
                await ExecuteAsync(setup, """
                    CREATE TABLE artist_source (
                        artist_id INTEGER NOT NULL,
                        source TEXT NOT NULL,
                        source_id TEXT NOT NULL,
                        url TEXT,
                        data TEXT,
                        PRIMARY KEY (artist_id, source));
                    """);
                await ExecuteAsync(setup, """
                    CREATE TABLE artist_biography_cache (
                        artist_id INTEGER NOT NULL,
                        source TEXT NOT NULL,
                        biography TEXT,
                        language TEXT,
                        selected INTEGER NOT NULL DEFAULT 0,
                        fetched_at TEXT,
                        PRIMARY KEY (artist_id, source));
                    """);
                await ExecuteAsync(setup, "INSERT INTO artist (id, name) VALUES (1, 'Artist');");
                await ExecuteAsync(setup, "INSERT INTO artist_source (artist_id, source, source_id, url, data) VALUES (1, 'spotify', 'abc', 'https://x', '{}');");
                await ExecuteAsync(setup, "INSERT INTO artist_biography_cache (artist_id, source, biography, language, selected, fetched_at) VALUES (1, 'lastfm', 'Bio', 'en', 1, '2026-01-01');");
            }

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
                {
                    ["ConnectionStrings:Library"] = $"Data Source={dbPath}"
                }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync(CancellationToken.None);

            await using var verify = new SqliteConnection($"Data Source={dbPath}");
            await verify.OpenAsync();
            var sourceSql = await ScalarAsync(verify, "SELECT sql FROM sqlite_master WHERE name = 'artist_source';");
            Assert.Contains("PRIMARY KEY (source, source_id)", sourceSql, StringComparison.OrdinalIgnoreCase);
            var biographySql = await ScalarAsync(verify, "SELECT sql FROM sqlite_master WHERE name = 'artist_biography_cache';");
            Assert.Contains("native_name", biographySql, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("abc", await ScalarAsync(verify, "SELECT source_id FROM artist_source WHERE source = 'spotify';"));
            Assert.Equal("verified", await ScalarAsync(verify, "SELECT verification_state FROM artist_source WHERE source = 'spotify';"));
            Assert.Equal(1L, await IntegerAsync(verify, "SELECT is_primary FROM artist_source WHERE source = 'spotify';"));
            // The legacy schema never had verified_at. No verification time may be invented;
            // the nullable column must stay absent.
            Assert.Null(await ScalarAsync(verify, "SELECT verified_at FROM artist_source WHERE source = 'spotify';"));
            Assert.Null(await ScalarAsync(verify, "SELECT native_name FROM artist_source WHERE source = 'spotify';"));
            Assert.Null(await ScalarAsync(verify, "SELECT alias_name FROM artist_source WHERE source = 'spotify';"));
            Assert.Null(await ScalarAsync(verify, "SELECT evidence FROM artist_source WHERE source = 'spotify';"));
            Assert.Equal("Bio", await ScalarAsync(verify, "SELECT biography FROM artist_biography_cache WHERE source = 'lastfm';"));
            Assert.NotNull(await ScalarAsync(verify, "SELECT name FROM sqlite_master WHERE type = 'index' AND name = 'idx_artist_source_artist_provider';"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task IdentityRebuildFailure_RollsBackRowsAndRestoresForeignKeys()
    {
        var root = Path.Join(Path.GetTempPath(), "library-identity-rollback-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            await using var connection = new SqliteConnection($"Data Source={Path.Join(root, "library.db")}");
            await connection.OpenAsync();
            await ExecuteAsync(connection, "PRAGMA foreign_keys=ON;");
            await ExecuteAsync(connection, "CREATE TABLE legacy_identity (id INTEGER PRIMARY KEY, source TEXT NOT NULL, source_id TEXT NOT NULL);");
            await ExecuteAsync(connection, "INSERT INTO legacy_identity VALUES (1, 'spotify', 'same-id');");
            await ExecuteAsync(connection, "INSERT INTO legacy_identity VALUES (2, 'spotify', 'same-id');");

            // The replacement table has a single, valid unique key on (source, source_id).
            // CREATE succeeds; the COPY is what must fail on the duplicate provider id, so this
            // exercises rollback after a real replacement table was created.
            var failure = await Assert.ThrowsAsync<SqliteException>(() => InvokeRebuildAsync(
                connection,
                "CREATE TABLE legacy_identity_replacement (source TEXT NOT NULL, source_id TEXT NOT NULL, PRIMARY KEY (source, source_id));",
                "INSERT INTO legacy_identity_replacement (source, source_id) SELECT source, source_id FROM legacy_identity;",
                CancellationToken.None));
            Assert.Contains("UNIQUE constraint failed", failure.Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(2L, await IntegerAsync(connection, "SELECT COUNT(*) FROM legacy_identity;"));
            Assert.Equal(2L, await IntegerAsync(connection, "SELECT COUNT(*) FROM legacy_identity WHERE source = 'spotify' AND source_id = 'same-id';"));
            Assert.Null(await ScalarAsync(connection, "SELECT name FROM sqlite_master WHERE type='table' AND name='legacy_identity_replacement';"));
            Assert.Equal(1L, await IntegerAsync(connection, "PRAGMA foreign_keys;"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdentityRebuildCancellation_PreservesTheOriginalForeignKeysSetting(bool initiallyEnabled)
    {
        var root = Path.Join(Path.GetTempPath(), "library-identity-cancel-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            await using var connection = new SqliteConnection($"Data Source={Path.Join(root, "library.db")}");
            await connection.OpenAsync();
            await ExecuteAsync(connection, $"PRAGMA foreign_keys={(initiallyEnabled ? "ON" : "OFF")};");
            await ExecuteAsync(connection, "CREATE TABLE legacy_identity (id INTEGER PRIMARY KEY);");
            await ExecuteAsync(connection, "INSERT INTO legacy_identity VALUES (1);");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeRebuildAsync(
                connection,
                "CREATE TABLE legacy_identity_replacement (id INTEGER PRIMARY KEY);",
                "INSERT INTO legacy_identity_replacement SELECT * FROM legacy_identity;",
                cancellation.Token));

            Assert.Equal(1L, await IntegerAsync(connection, "SELECT COUNT(*) FROM legacy_identity;"));
            Assert.Null(await ScalarAsync(connection, "SELECT name FROM sqlite_master WHERE type='table' AND name='legacy_identity_replacement';"));
            Assert.Equal(initiallyEnabled ? 1L : 0L, await IntegerAsync(connection, "PRAGMA foreign_keys;"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task LegacySourceProvenance_SurvivesCanonicalIdentityRebuild()
    {
        var root = Path.Join(Path.GetTempPath(), "library-source-provenance-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Join(root, "library.db");
            await using (var setup = new SqliteConnection($"Data Source={dbPath}"))
            {
                await setup.OpenAsync();
                await ExecuteAsync(setup, "CREATE TABLE artist (id INTEGER PRIMARY KEY, name TEXT NOT NULL);");
                await ExecuteAsync(setup, """
                    CREATE TABLE artist_source (
                        artist_id INTEGER NOT NULL,
                        source TEXT NOT NULL,
                        source_id TEXT NOT NULL,
                        url TEXT,
                        data TEXT,
                        native_name TEXT,
                        alias_name TEXT,
                        is_primary INTEGER NOT NULL DEFAULT 0,
                        verification_state TEXT NOT NULL DEFAULT 'verified',
                        evidence TEXT,
                        verified_at TEXT,
                        PRIMARY KEY (artist_id, source));
                    """);
                await ExecuteAsync(setup, """
                    CREATE TABLE artist_biography_cache (
                        artist_id INTEGER NOT NULL,
                        source TEXT NOT NULL,
                        biography TEXT,
                        language TEXT,
                        selected INTEGER NOT NULL DEFAULT 0,
                        fetched_at TEXT,
                        PRIMARY KEY (artist_id, source));
                    """);
                await ExecuteAsync(setup, "INSERT INTO artist (id, name) VALUES (1, 'Artist');");
                await ExecuteAsync(setup, """
                    INSERT INTO artist_source
                        (artist_id, source, source_id, url, data, native_name, alias_name, is_primary, verification_state, evidence, verified_at)
                    VALUES (1, 'spotify', 'kept-id', 'https://example', '{"a":1}', 'Native Name', 'Alias Name', 0, 'rejected', '{"reason":"stale"}', '2020-05-06T00:00:00Z');
                    """);
                await ExecuteAsync(setup, """
                    INSERT INTO artist_source
                        (artist_id, source, source_id, url, data, native_name, alias_name, is_primary, verification_state, evidence, verified_at)
                    VALUES (1, 'lastfm', 'nulls-id', NULL, NULL, NULL, NULL, 0, 'unverified', NULL, NULL);
                    """);
            }

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
                {
                    ["ConnectionStrings:Library"] = $"Data Source={dbPath}"
                }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance)
                .EnsureSchemaAsync(CancellationToken.None);

            await using var verify = new SqliteConnection($"Data Source={dbPath}");
            await verify.OpenAsync();
            Assert.Equal("kept-id", await ScalarAsync(verify, "SELECT source_id FROM artist_source WHERE source = 'spotify';"));
            Assert.Equal("Native Name", await ScalarAsync(verify, "SELECT native_name FROM artist_source WHERE source = 'spotify';"));
            Assert.Equal("Alias Name", await ScalarAsync(verify, "SELECT alias_name FROM artist_source WHERE source = 'spotify';"));
            Assert.Equal(0L, await IntegerAsync(verify, "SELECT is_primary FROM artist_source WHERE source = 'spotify';"));
            Assert.Equal("rejected", await ScalarAsync(verify, "SELECT verification_state FROM artist_source WHERE source = 'spotify';"));
            Assert.Equal("{\"reason\":\"stale\"}", await ScalarAsync(verify, "SELECT evidence FROM artist_source WHERE source = 'spotify';"));
            Assert.Equal("2020-05-06T00:00:00Z", await ScalarAsync(verify, "SELECT verified_at FROM artist_source WHERE source = 'spotify';"));
            Assert.Equal("https://example", await ScalarAsync(verify, "SELECT url FROM artist_source WHERE source = 'spotify';"));
            Assert.Equal("{\"a\":1}", await ScalarAsync(verify, "SELECT data FROM artist_source WHERE source = 'spotify';"));
            Assert.Null(await ScalarAsync(verify, "SELECT native_name FROM artist_source WHERE source = 'lastfm';"));
            Assert.Null(await ScalarAsync(verify, "SELECT evidence FROM artist_source WHERE source = 'lastfm';"));
            Assert.Null(await ScalarAsync(verify, "SELECT verified_at FROM artist_source WHERE source = 'lastfm';"));
            Assert.Equal("unverified", await ScalarAsync(verify, "SELECT verification_state FROM artist_source WHERE source = 'lastfm';"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task LegacyBiographyProvenance_SurvivesCanonicalIdentityRebuild()
    {
        var root = Path.Join(Path.GetTempPath(), "library-biography-provenance-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Join(root, "library.db");
            await using (var setup = new SqliteConnection($"Data Source={dbPath}"))
            {
                await setup.OpenAsync();
                await ExecuteAsync(setup, "CREATE TABLE artist (id INTEGER PRIMARY KEY, name TEXT NOT NULL);");
                await ExecuteAsync(setup, """
                    CREATE TABLE artist_source (
                        artist_id INTEGER NOT NULL,
                        source TEXT NOT NULL,
                        source_id TEXT NOT NULL,
                        url TEXT,
                        data TEXT,
                        PRIMARY KEY (artist_id, source));
                    """);
                await ExecuteAsync(setup, """
                    CREATE TABLE artist_biography_cache (
                        artist_id INTEGER NOT NULL,
                        source TEXT NOT NULL,
                        source_id TEXT NOT NULL,
                        biography TEXT,
                        language TEXT,
                        selected INTEGER NOT NULL DEFAULT 0,
                        fetched_at TEXT,
                        native_name TEXT,
                        alias_name TEXT,
                        diagnostic TEXT,
                        PRIMARY KEY (artist_id, source));
                    """);
                await ExecuteAsync(setup, "INSERT INTO artist (id, name) VALUES (1, 'Artist');");
                await ExecuteAsync(setup, "INSERT INTO artist_source (artist_id, source, source_id) VALUES (1, 'lastfm', 'provider-id');");
                await ExecuteAsync(setup, """
                    INSERT INTO artist_biography_cache
                        (artist_id, source, source_id, biography, language, selected, fetched_at, native_name, alias_name, diagnostic)
                    VALUES (1, 'lastfm', 'own-id', 'Biography', 'de', 1, '2021-02-03T00:00:00Z', 'Bio Native', 'Bio Alias', 'diag');
                    """);
            }

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
                {
                    ["ConnectionStrings:Library"] = $"Data Source={dbPath}"
                }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance)
                .EnsureSchemaAsync(CancellationToken.None);

            await using var verify = new SqliteConnection($"Data Source={dbPath}");
            await verify.OpenAsync();
            Assert.Equal("own-id", await ScalarAsync(verify, "SELECT source_id FROM artist_biography_cache WHERE source = 'lastfm';"));
            Assert.Equal("Bio Native", await ScalarAsync(verify, "SELECT native_name FROM artist_biography_cache WHERE source = 'lastfm';"));
            Assert.Equal("Bio Alias", await ScalarAsync(verify, "SELECT alias_name FROM artist_biography_cache WHERE source = 'lastfm';"));
            Assert.Equal("diag", await ScalarAsync(verify, "SELECT diagnostic FROM artist_biography_cache WHERE source = 'lastfm';"));
            Assert.Equal("Biography", await ScalarAsync(verify, "SELECT biography FROM artist_biography_cache WHERE source = 'lastfm';"));
            Assert.Equal("de", await ScalarAsync(verify, "SELECT language FROM artist_biography_cache WHERE source = 'lastfm';"));
            Assert.Equal(1L, await IntegerAsync(verify, "SELECT selected FROM artist_biography_cache WHERE source = 'lastfm';"));
            Assert.Equal("2021-02-03T00:00:00Z", await ScalarAsync(verify, "SELECT fetched_at FROM artist_biography_cache WHERE source = 'lastfm';"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private static Task InvokeRebuildAsync(
        SqliteConnection connection,
        string createSql,
        string copySql,
        CancellationToken cancellationToken)
    {
        var method = typeof(LibraryDbService).GetMethod(
            "RebuildTableIdentityAsync",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        return (Task)method.Invoke(null,
        [
            connection,
            createSql,
            copySql,
            "DROP TABLE legacy_identity;",
            "ALTER TABLE legacy_identity_replacement RENAME TO legacy_identity;",
            null,
            cancellationToken
        ])!;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = new SqliteCommand(sql, connection);
        return (await command.ExecuteScalarAsync()) as string;
    }

    private static async Task<long> IntegerAsync(SqliteConnection connection, string sql)
    {
        await using var command = new SqliteCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
