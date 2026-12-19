using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Controllers.Api;

/// <summary>
/// A request field that distinguishes "the caller did not send this" from "the caller sent
/// this value, including an explicit null". A preference save can then patch only what was
/// supplied instead of overwriting every stored column with nulls.
/// </summary>
/// <remarks>
/// A direct C# <c>null</c> assignment means "not supplied" (the common test/consumer shape),
/// while JSON <c>null</c> means "clear the stored value": the implicit conversion below maps
/// null to unspecified, and the JSON converter marks every present token - null included - as
/// specified.
/// </remarks>
[JsonConverter(typeof(PatchValueJsonConverterFactory))]
public readonly struct PatchValue<T>
{
    public PatchValue(bool isSpecified, T value)
    {
        IsSpecified = isSpecified;
        Value = value;
    }

    public bool IsSpecified { get; }

    public T Value { get; }

    public static implicit operator PatchValue<T>(T value)
        => value is null ? default : new PatchValue<T>(true, value);
}

public sealed class PatchValueJsonConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert)
        => typeToConvert.IsGenericType
           && typeToConvert.GetGenericTypeDefinition() == typeof(PatchValue<>);

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        var valueType = typeToConvert.GetGenericArguments()[0];
        return (JsonConverter)Activator.CreateInstance(
            typeof(PatchValueJsonConverter<>).MakeGenericType(valueType))!;
    }
}

internal sealed class PatchValueJsonConverter<T> : JsonConverter<PatchValue<T>>
{
    public override PatchValue<T> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
        => new(true, JsonSerializer.Deserialize<T>(ref reader, options)!);

    public override void Write(Utf8JsonWriter writer, PatchValue<T> value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value.IsSpecified ? value.Value : default, options);
}

public partial class WatchlistApiController
{
    /// <summary>
    ///     The engine ids below are aliased to the one canonical definition.
    /// </summary>
    /// <remarks>
    ///     These are declared here rather than in a sibling file of this partial controller because
    ///     a constant is one definition across the whole type: declaring them twice would not compile,
    ///     and declaring them in only one of the files would leave the others reading a name that
    ///     appears from nowhere. Each one selects which id column a watchlist entry is stored in, so a
    ///     copy that drifted would write the id into the wrong column and read it back as empty.
    /// </remarks>
    private const string SpotifySource = DownloadTagSourceHelper.SpotifySource;

    private const string AppleSource = DownloadTagSourceHelper.AppleSource;

    private const string DeezerSource = DownloadTagSourceHelper.DeezerSource;

    private const string TidalSource = DownloadTagSourceHelper.TidalSource;

    private const string QobuzSource = DownloadTagSourceHelper.QobuzSource;

    /// <summary>Amazon's source id. Spelled out here because it is not one of the five above.</summary>
    private const string AmazonSource = DownloadTagSourceHelper.AmazonSource;

    private const string AddWatchlistFailedMessage = "Failed to add watchlist entry.";
    [HttpGet("~/api/library/watchlist")]
    public async Task<IActionResult> GetAllArtists(CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var items = await _repository.GetWatchlistAsync(cancellationToken);
        return Ok(items);
    }

    [HttpGet("~/api/library/watchlist/{artistId:long}")]
    public async Task<IActionResult> GetStatus(long artistId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var canonicalId = await _repository.ResolveCanonicalWatchlistArtistIdAsync(artistId, cancellationToken);
        var watching = canonicalId.HasValue;
        return Ok(new { watching });
    }

    [HttpGet("~/api/library/watchlist/spotify/{spotifyId}")]
    public async Task<IActionResult> GetSpotifyStatus(string spotifyId, CancellationToken cancellationToken)
    {
        var normalizedSpotifyId = WatchlistPreferenceNormalizer.SpotifyId(spotifyId);
        if (string.IsNullOrWhiteSpace(normalizedSpotifyId))
        {
            return BadRequest("Spotify ID is required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var watching = await _repository.IsWatchlistedBySpotifyIdAsync(normalizedSpotifyId, cancellationToken);
        if (!watching)
        {
            var artistId = await _repository.GetArtistIdBySourceIdAsync(SpotifySource, normalizedSpotifyId, cancellationToken);
            if (artistId.HasValue)
            {
                watching = (await _repository.ResolveCanonicalWatchlistArtistIdAsync(artistId.Value, cancellationToken)).HasValue;
            }
        }

        return Ok(new { watching });
    }

    [HttpGet("~/api/library/watchlist/apple/{appleId}")]
    public async Task<IActionResult> GetAppleStatus(string appleId, CancellationToken cancellationToken)
    {
        var normalizedAppleId = WatchlistPreferenceNormalizer.IncomingId(appleId);
        if (string.IsNullOrWhiteSpace(normalizedAppleId))
        {
            return BadRequest("Apple ID is required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var artistId = await _repository.GetArtistIdBySourceIdAsync(AppleSource, normalizedAppleId, cancellationToken);
        var watching = artistId.HasValue
            && (await _repository.ResolveCanonicalWatchlistArtistIdAsync(artistId.Value, cancellationToken)).HasValue;
        return Ok(new { watching });
    }

    [HttpGet("~/api/library/watchlist/deezer/{deezerId}")]
    public async Task<IActionResult> GetDeezerStatus(string deezerId, CancellationToken cancellationToken)
    {
        var normalizedDeezerId = WatchlistPreferenceNormalizer.IncomingId(deezerId);
        if (string.IsNullOrWhiteSpace(normalizedDeezerId))
        {
            return BadRequest("Deezer ID is required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var artistId = await _repository.GetArtistIdBySourceIdAsync(DeezerSource, normalizedDeezerId, cancellationToken);
        var watching = artistId.HasValue
            && (await _repository.ResolveCanonicalWatchlistArtistIdAsync(artistId.Value, cancellationToken)).HasValue;
        return Ok(new { watching });
    }

    [HttpGet("~/api/library/watchlist/tidal/{artistId}")]
    public Task<IActionResult> GetTidalStatus(string artistId, CancellationToken cancellationToken)
        => GetProviderStatusAsync(TidalSource, artistId, cancellationToken);

    [HttpGet("~/api/library/watchlist/qobuz/{artistId}")]
    public Task<IActionResult> GetQobuzStatus(string artistId, CancellationToken cancellationToken)
        => GetProviderStatusAsync(QobuzSource, artistId, cancellationToken);

    public sealed record WatchlistRequest(long? ArtistId, string ArtistName);
    public sealed record SpotifyWatchlistRequest(string SpotifyId, string ArtistName, string? DeezerId);
    public sealed record AppleWatchlistRequest(string AppleId, string ArtistName, string? SpotifyId, string? DeezerId);
    public sealed record DeezerWatchlistRequest(string DeezerId, string ArtistName, string? SpotifyId);
    public sealed record ProviderWatchlistRequest(string ArtistId, string ArtistName, string? SpotifyId, string? DeezerId);
    public sealed record ArtistWatchlistPreferenceRequest(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<long?> DestinationFolderId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<bool?> DestinationFolderOverride,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<IReadOnlyList<string>?> WatchedArtistAlbumGroup,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<bool?> WatchArtistTopSongsEnabled,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<bool?> WatchArtistLatestReleasesOnly,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<string?> PreferredEngine,
        DeezSpoTag.Core.Models.Settings.DownloadEngineOrderSettings? DownloadEngineOrder,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<IReadOnlyList<PlaylistTrackRoutingRule>?> RoutingRules,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<long?> AtmosDestinationFolderId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<bool?> AtmosDestinationFolderOverride,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<string?> DownloadVariantMode,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<string?> TopSongsSyncMode,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<bool?> DownloadDiscographyEnabled,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<IReadOnlyList<PlaylistTrackBlockRule>?> BlockRules);

    [HttpPost("~/api/library/watchlist")]
    public async Task<IActionResult> Add([FromBody] WatchlistRequest request, CancellationToken cancellationToken)
    {
        if (request is null || !request.ArtistId.HasValue || request.ArtistId.Value <= 0 || string.IsNullOrWhiteSpace(request.ArtistName))
        {
            return BadRequest("Artist ID and name are required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var artistId = request.ArtistId.Value;
        if (!await _repository.ArtistExistsAsync(artistId, cancellationToken))
        {
            return BadRequest("Artist was not found.");
        }

        var spotifyId = await _repository.GetArtistSourceIdAsync(artistId, SpotifySource, cancellationToken);
        var deezerId = await _repository.GetArtistSourceIdAsync(artistId, DeezerSource, cancellationToken);
        var added = await _repository.AddWatchlistAsync(
            artistId,
            request.ArtistName,
            spotifyId,
            deezerId,
            cancellationToken);
        return CreateAddedResponse(request.ArtistName, added);
    }

    [HttpPost("~/api/library/watchlist/spotify")]
    public async Task<IActionResult> AddSpotify([FromBody] SpotifyWatchlistRequest request, CancellationToken cancellationToken)
    {
        var normalizedSpotifyId = WatchlistPreferenceNormalizer.SpotifyId(request?.SpotifyId);
        var normalizedArtistName = WatchlistPreferenceNormalizer.IncomingText(request?.ArtistName);
        var normalizedDeezerId = WatchlistPreferenceNormalizer.IncomingId(request?.DeezerId);
        if (request is null || string.IsNullOrWhiteSpace(normalizedSpotifyId) || string.IsNullOrWhiteSpace(normalizedArtistName))
        {
            return BadRequest("Spotify ID and artist name are required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var artistId = await ResolveArtistIdForSpotifyAsync(normalizedSpotifyId, normalizedDeezerId, cancellationToken);
        var added = await _repository.AddWatchlistAsync(
            artistId,
            normalizedArtistName,
            normalizedSpotifyId,
            normalizedDeezerId,
            cancellationToken);
        return CreateAddedResponse(normalizedArtistName, added);
    }

    [HttpPost("~/api/library/watchlist/apple")]
    public async Task<IActionResult> AddApple([FromBody] AppleWatchlistRequest request, CancellationToken cancellationToken)
    {
        var normalizedAppleId = WatchlistPreferenceNormalizer.IncomingId(request?.AppleId);
        var normalizedArtistName = WatchlistPreferenceNormalizer.IncomingText(request?.ArtistName);
        var normalizedSpotifyId = WatchlistPreferenceNormalizer.SpotifyId(request?.SpotifyId);
        var normalizedDeezerId = WatchlistPreferenceNormalizer.IncomingId(request?.DeezerId);
        if (request is null || string.IsNullOrWhiteSpace(normalizedAppleId) || string.IsNullOrWhiteSpace(normalizedArtistName))
        {
            return BadRequest("Apple ID and artist name are required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var artistId = await ResolveArtistIdForAppleAsync(normalizedAppleId, normalizedDeezerId, normalizedSpotifyId, cancellationToken);
        // A synthetic (negative) id names a watchlist entry, not a library artist row:
        // writing provider ids for it would create artist_source rows that point nowhere.
        var artistVerified = await _repository.ArtistExistsAsync(artistId, cancellationToken);
        if (artistVerified)
        {
            await _repository.UpsertArtistSourceIdAsync(artistId, AppleSource, normalizedAppleId, cancellationToken);

            if (!string.IsNullOrWhiteSpace(normalizedSpotifyId))
            {
                await _repository.UpsertArtistSourceIdAsync(artistId, SpotifySource, normalizedSpotifyId, cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(normalizedDeezerId))
            {
                await _repository.UpsertArtistSourceIdAsync(artistId, DeezerSource, normalizedDeezerId, cancellationToken);
            }
        }

        var spotifyId = !string.IsNullOrWhiteSpace(normalizedSpotifyId)
            ? normalizedSpotifyId
            : await _repository.GetArtistSourceIdAsync(artistId, SpotifySource, cancellationToken);
        var deezerId = !string.IsNullOrWhiteSpace(normalizedDeezerId)
            ? normalizedDeezerId
            : await _repository.GetArtistSourceIdAsync(artistId, DeezerSource, cancellationToken);

        var added = await _repository.AddWatchlistAsync(
            artistId,
            normalizedArtistName,
            spotifyId,
            deezerId,
            cancellationToken);
        return CreateAddedResponse(normalizedArtistName, added);
    }

    [HttpPost("~/api/library/watchlist/deezer")]
    public async Task<IActionResult> AddDeezer([FromBody] DeezerWatchlistRequest request, CancellationToken cancellationToken)
    {
        var normalizedDeezerId = WatchlistPreferenceNormalizer.IncomingId(request?.DeezerId);
        var normalizedArtistName = WatchlistPreferenceNormalizer.IncomingText(request?.ArtistName);
        var normalizedSpotifyId = WatchlistPreferenceNormalizer.SpotifyId(request?.SpotifyId);
        if (request is null || string.IsNullOrWhiteSpace(normalizedDeezerId) || string.IsNullOrWhiteSpace(normalizedArtistName))
        {
            return BadRequest("Deezer ID and artist name are required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var artistId = await ResolveArtistIdForDeezerAsync(normalizedDeezerId, normalizedSpotifyId, cancellationToken);
        if (await _repository.ArtistExistsAsync(artistId, cancellationToken))
        {
            await _repository.UpsertArtistSourceIdAsync(artistId, DeezerSource, normalizedDeezerId, cancellationToken);

            if (!string.IsNullOrWhiteSpace(normalizedSpotifyId))
            {
                await _repository.UpsertArtistSourceIdAsync(artistId, SpotifySource, normalizedSpotifyId, cancellationToken);
            }
        }

        var spotifyId = !string.IsNullOrWhiteSpace(normalizedSpotifyId)
            ? normalizedSpotifyId
            : await _repository.GetArtistSourceIdAsync(artistId, SpotifySource, cancellationToken);

        var added = await _repository.AddWatchlistAsync(
            artistId,
            normalizedArtistName,
            spotifyId,
            normalizedDeezerId,
            cancellationToken);
        return CreateAddedResponse(normalizedArtistName, added);
    }

    [HttpPost("~/api/library/watchlist/tidal")]
    public Task<IActionResult> AddTidal([FromBody] ProviderWatchlistRequest request, CancellationToken cancellationToken)
        => AddProviderAsync(TidalSource, request, cancellationToken);

    [HttpPost("~/api/library/watchlist/qobuz")]
    public Task<IActionResult> AddQobuz([FromBody] ProviderWatchlistRequest request, CancellationToken cancellationToken)
        => AddProviderAsync(QobuzSource, request, cancellationToken);

    [HttpDelete("~/api/library/watchlist/tidal/{artistId}")]
    public Task<IActionResult> RemoveTidal(string artistId, CancellationToken cancellationToken)
        => RemoveProviderAsync(TidalSource, artistId, cancellationToken);

    [HttpDelete("~/api/library/watchlist/qobuz/{artistId}")]
    public Task<IActionResult> RemoveQobuz(string artistId, CancellationToken cancellationToken)
        => RemoveProviderAsync(QobuzSource, artistId, cancellationToken);

    [HttpDelete("~/api/library/watchlist/{artistId:long}")]
    public async Task<IActionResult> Remove(long artistId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var canonicalId = await _repository.ResolveCanonicalWatchlistArtistIdAsync(artistId, cancellationToken);
        var removed = canonicalId.HasValue && await _repository.RemoveWatchlistAsync(canonicalId.Value, cancellationToken);
        return Ok(new { removed });
    }

    [HttpPost("~/api/library/watchlist/{artistId:long}/preferences")]
    public async Task<IActionResult> SavePreferences(
        long artistId,
        [FromBody] ArtistWatchlistPreferenceRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest("Artist watchlist preference request is required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var canonicalId = await _repository.ResolveCanonicalWatchlistArtistIdAsync(artistId, cancellationToken);
        if (!canonicalId.HasValue)
        {
            return NotFound("Artist watchlist entry not found.");
        }
        artistId = canonicalId.Value;
        var storedArtistWatch = (await _repository.GetWatchlistAsync(cancellationToken))
            .FirstOrDefault(item => item.ArtistId == artistId);

        var validFolderIds = await GetArtistValidFolderIdsAsync(cancellationToken);

        if (request.DestinationFolderId.IsSpecified
            && request.DestinationFolderId.Value is long folderId
            && !validFolderIds.Contains(folderId))
        {
            return BadRequest("Destination folder was not found or is disabled.");
        }

        if (request.AtmosDestinationFolderId.IsSpecified
            && request.AtmosDestinationFolderId.Value is long atmosFolderId
            && !validFolderIds.Contains(atmosFolderId))
        {
            return BadRequest("Atmos destination folder was not found or is disabled.");
        }

        IReadOnlyList<string>? normalizedAlbumGroups = null;
        if (request.WatchedArtistAlbumGroup.IsSpecified
            && request.WatchedArtistAlbumGroup.Value is { } albumGroups)
        {
            normalizedAlbumGroups = ArtistWatchService.NormalizeAlbumGroups(albumGroups);
            // Validate against the value the save will actually leave in the row: an
            // omitted TopSongs field keeps the stored one, so a partial save for an artist
            // that already watches top songs must not be rejected as "no options".
            var effectiveTopSongsEnabled = request.WatchArtistTopSongsEnabled.IsSpecified
                ? request.WatchArtistTopSongsEnabled.Value == true
                : storedArtistWatch?.TopSongsEnabled == true;
            if (normalizedAlbumGroups.Count == 0 && !effectiveTopSongsEnabled)
            {
                return BadRequest("Select at least one artist watch option.");
            }
        }

        string? preferredEngine = null;
        if (request.PreferredEngine.IsSpecified)
        {
            var requestedEngine = request.PreferredEngine.Value;
            if (!string.IsNullOrWhiteSpace(requestedEngine)
                && !DeezSpoTag.Services.Download.DownloadSourceCatalog.IsSourcePolicy(requestedEngine))
            {
                return BadRequest($"'{requestedEngine.Trim()}' is not a download engine this app offers.");
            }

            preferredEngine = WatchlistPreferenceNormalizer.PreferredEngine(requestedEngine);
        }

        // The request is a patch: when it omits the engine, the row's stored engine is what
        // the save will leave in place, so an order-only save for an already-Custom artist
        // must validate against that stored value rather than against the request's null.
        var engineForOrderValidation = request.PreferredEngine.IsSpecified
            ? preferredEngine
            : storedArtistWatch?.PreferredEngine;
        var preferredEngineIsCustom = string.Equals(
            engineForOrderValidation,
            DeezSpoTag.Services.Download.DownloadSourceCatalog.Custom,
            StringComparison.Ordinal);
        if (request.DownloadEngineOrder is not null && !preferredEngineIsCustom)
        {
            // An order only has meaning with the Custom engine. Accepting it silently would
            // either drop it or leave an order no engine selection can display.
            return BadRequest("A custom download source order requires the Custom engine.");
        }

        var downloadEngineOrderSpecified = request.DownloadEngineOrder is not null
            // Leaving Custom clears the stored custom order instead of leaving it behind.
            || (request.PreferredEngine.IsSpecified && !preferredEngineIsCustom);
        DeezSpoTag.Core.Models.Settings.DownloadEngineOrderSettings? downloadEngineOrder = null;
        if (preferredEngineIsCustom && request.DownloadEngineOrder is { } requestedOrder)
        {
            // A custom order only has meaning enabled, so the request's flag is forced on
            // *before* validation/normalization. Validating the raw flag would let a disabled
            // order pass trivially and then persist disabled, leaving Custom with no order.
            var enabledOrder = new DeezSpoTag.Core.Models.Settings.DownloadEngineOrderSettings
            {
                Enabled = true,
                Engines = requestedOrder.Engines
            };
            var validation = DeezSpoTag.Services.Download.DownloadSourceOrder.ValidateDownloadEngineOrderSettings(enabledOrder);
            if (!validation.IsValid)
            {
                return BadRequest(validation.Error);
            }
            downloadEngineOrder = DeezSpoTag.Services.Download.DownloadSourceOrder.NormalizeDownloadEngineOrderSettings(enabledOrder);
        }
        // A non-null unknown value is a typo, not a request to clear: the normalizer maps
        // unknown text to null, which would silently erase the stored choice.
        if (request.DownloadVariantMode.IsSpecified
            && !string.IsNullOrWhiteSpace(request.DownloadVariantMode.Value)
            && WatchlistPreferenceNormalizer.DownloadVariantMode(request.DownloadVariantMode.Value) is null)
        {
            return BadRequest($"'{request.DownloadVariantMode.Value.Trim()}' is not a download variant mode this app offers.");
        }

        var downloadVariantMode = request.DownloadVariantMode.IsSpecified
            ? WatchlistPreferenceNormalizer.DownloadVariantMode(request.DownloadVariantMode.Value)
            : null;
        // TopSongsSyncMode: an explicit null clears the stored value; readers already treat
        // null as the mirror default. The normalizer maps null to "mirror", so null is kept
        // here instead of being passed through it.
        var topSongsSyncMode = request.TopSongsSyncMode.IsSpecified
            ? (string.IsNullOrWhiteSpace(request.TopSongsSyncMode.Value)
                ? null
                : WatchlistPreferenceNormalizer.TopSongsSyncMode(request.TopSongsSyncMode.Value))
            : null;
        var routingRules = request.RoutingRules.IsSpecified
            ? WatchlistPreferenceNormalizer.RoutingRules(request.RoutingRules.Value)
            : null;
        if (routingRules?.Any(rule => !validFolderIds.Contains(rule.DestinationFolderId)) == true)
        {
            return BadRequest("Routing destination folder was not found or is disabled.");
        }
        var blockRules = request.BlockRules.IsSpecified
            ? WatchlistPreferenceNormalizer.BlockRules(request.BlockRules.Value)
            : null;

        var updated = await _repository.UpdateWatchlistPreferencesAsync(
            new LibraryRepository.ArtistWatchPreferenceUpdateInput(
                artistId,
                request.DestinationFolderId.Value,
                request.DestinationFolderOverride.Value,
                normalizedAlbumGroups,
                request.WatchArtistTopSongsEnabled.Value,
                request.WatchArtistLatestReleasesOnly.Value,
                preferredEngine,
                downloadEngineOrder,
                routingRules,
                request.AtmosDestinationFolderId.Value,
                request.AtmosDestinationFolderOverride.Value,
                downloadVariantMode,
                topSongsSyncMode,
                request.DownloadDiscographyEnabled.Value,
                blockRules,
                DestinationFolderIdSpecified: request.DestinationFolderId.IsSpecified,
                AtmosDestinationFolderIdSpecified: request.AtmosDestinationFolderId.IsSpecified,
                PreferredEngineSpecified: request.PreferredEngine.IsSpecified,
                DownloadEngineOrderSpecified: downloadEngineOrderSpecified,
                DownloadVariantModeSpecified: request.DownloadVariantMode.IsSpecified,
                TopSongsSyncModeSpecified: request.TopSongsSyncMode.IsSpecified,
                DestinationFolderOverrideSpecified: request.DestinationFolderOverride.IsSpecified,
                AlbumGroupsSpecified: request.WatchedArtistAlbumGroup.IsSpecified,
                TopSongsEnabledSpecified: request.WatchArtistTopSongsEnabled.IsSpecified,
                LatestReleasesOnlySpecified: request.WatchArtistLatestReleasesOnly.IsSpecified,
                RoutingRulesSpecified: request.RoutingRules.IsSpecified,
                AtmosDestinationFolderOverrideSpecified: request.AtmosDestinationFolderOverride.IsSpecified,
                DownloadDiscographyEnabledSpecified: request.DownloadDiscographyEnabled.IsSpecified,
                IgnoreRulesSpecified: request.BlockRules.IsSpecified),
            cancellationToken);
        if (!updated)
        {
            return NotFound("Artist watchlist entry not found.");
        }

        // Answer with what is stored, not with the request: a partial save keeps every
        // omitted column at its previous value, and echoing the request's nulls would
        // claim those columns were cleared.
        var stored = (await _repository.GetWatchlistAsync(cancellationToken))
            .FirstOrDefault(item => item.ArtistId == artistId);
        if (stored is null)
        {
            return NotFound("Artist watchlist entry not found.");
        }

        var globalSettings = _settingsService?.LoadSettings();
        var effectivePreferredEngine = stored.PreferredEngine
            ?? (globalSettings is null ? null : DeezSpoTag.Services.Download.ManualDownloadPreferenceResolver.ResolvePreferredEngine(globalSettings));
        var effectiveDownloadVariantMode = stored.DownloadVariantMode
            ?? (globalSettings?.MultiQuality?.Enabled == true && globalSettings.MultiQuality.SecondaryEnabled
                ? "dual_quality"
                : "standard");

        return Ok(new
        {
            artistId,
            destinationFolderId = stored.DestinationFolderId,
            destinationFolderOverride = stored.DestinationFolderOverride,
            watchedArtistAlbumGroup = stored.WatchedAlbumGroups,
            watchArtistTopSongsEnabled = stored.TopSongsEnabled,
            watchArtistLatestReleasesOnly = stored.LatestReleasesOnly,
            preferredEngine = stored.PreferredEngine,
            downloadEngineOrder = stored.DownloadEngineOrder,
            routingRules = stored.RoutingRules,
            atmosDestinationFolderId = stored.AtmosDestinationFolderId,
            atmosDestinationFolderOverride = stored.AtmosDestinationFolderOverride,
            downloadVariantMode = stored.DownloadVariantMode,
            topSongsSyncMode = stored.TopSongsSyncMode,
            downloadDiscographyEnabled = stored.DownloadDiscographyEnabled,
            blockRules = stored.IgnoreRules,
            effectiveDestinationFolderId = stored.DestinationFolderOverride == true
                ? stored.DestinationFolderId
                : globalSettings?.MultiQuality?.PrimaryDestinationFolderId,
            effectiveAtmosDestinationFolderId = stored.AtmosDestinationFolderOverride == true
                ? stored.AtmosDestinationFolderId
                : globalSettings?.MultiQuality?.SecondaryDestinationFolderId,
            effectivePreferredEngine,
            effectiveDownloadEngineOrder = string.Equals(effectivePreferredEngine, DeezSpoTag.Services.Download.DownloadSourceCatalog.Custom, StringComparison.Ordinal)
                ? stored.DownloadEngineOrder ?? globalSettings?.DownloadEngineOrder
                : null,
            effectiveDownloadVariantMode
        });
    }

    [HttpDelete("~/api/library/watchlist/spotify/{spotifyId}")]
    public async Task<IActionResult> RemoveSpotify(string spotifyId, CancellationToken cancellationToken)
    {
        var normalizedSpotifyId = WatchlistPreferenceNormalizer.SpotifyId(spotifyId);
        if (string.IsNullOrWhiteSpace(normalizedSpotifyId))
        {
            return BadRequest("Spotify ID is required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var removed = await _repository.RemoveWatchlistBySpotifyIdAsync(normalizedSpotifyId, cancellationToken);
        if (!removed)
        {
            var artistId = await _repository.GetArtistIdBySourceIdAsync(SpotifySource, normalizedSpotifyId, cancellationToken);
            if (artistId.HasValue)
            {
                var canonicalId = await _repository.ResolveCanonicalWatchlistArtistIdAsync(artistId.Value, cancellationToken);
                removed = canonicalId.HasValue && await _repository.RemoveWatchlistAsync(canonicalId.Value, cancellationToken);
            }
        }

        return Ok(new { removed });
    }

    [HttpDelete("~/api/library/watchlist/apple/{appleId}")]
    public async Task<IActionResult> RemoveApple(string appleId, CancellationToken cancellationToken)
    {
        var normalizedAppleId = WatchlistPreferenceNormalizer.IncomingId(appleId);
        if (string.IsNullOrWhiteSpace(normalizedAppleId))
        {
            return BadRequest("Apple ID is required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        return await RemoveProviderAsync(AppleSource, normalizedAppleId, cancellationToken);
    }

    [HttpDelete("~/api/library/watchlist/deezer/{deezerId}")]
    public async Task<IActionResult> RemoveDeezer(string deezerId, CancellationToken cancellationToken)
    {
        var normalizedDeezerId = WatchlistPreferenceNormalizer.IncomingId(deezerId);
        if (string.IsNullOrWhiteSpace(normalizedDeezerId))
        {
            return BadRequest("Deezer ID is required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        return await RemoveProviderAsync(DeezerSource, normalizedDeezerId, cancellationToken);
    }

    [HttpPost("~/api/library/watchlist/trigger-check")]
    public async Task<IActionResult> TriggerAllArtists(CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var items = await _repository.GetWatchlistAsync(cancellationToken);
        var trigger = _watchlistCoordinator == null
            ? null
            : await _watchlistCoordinator.TriggerRunOnceAsync(cancellationToken);

        return Ok(new { triggered = trigger?.Scheduled == true ? items.Count : 0, status = trigger?.Status.ToString() });
    }

    [HttpPost("~/api/library/watchlist/trigger-check/{artistId:long}")]
    public async Task<IActionResult> TriggerOne(long artistId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var canonicalId = await _repository.ResolveCanonicalWatchlistArtistIdAsync(artistId, cancellationToken);
        var items = await _repository.GetWatchlistAsync(cancellationToken);
        var item = canonicalId.HasValue ? items.FirstOrDefault(entry => entry.ArtistId == canonicalId.Value) : null;
        if (item == null)
        {
            return NotFound("Artist watchlist entry not found.");
        }

        var trigger = _watchlistCoordinator == null
            ? null
            : await _watchlistCoordinator.TriggerArtistOnceAsync(canonicalId!.Value, cancellationToken);

        return Ok(new { triggered = trigger?.Scheduled == true ? 1 : 0, status = trigger?.Status.ToString() });
    }

    private async Task<HashSet<long>> GetArtistValidFolderIdsAsync(CancellationToken cancellationToken)
        => await WatchlistDestinationFolderResolver.GetValidFolderIdsAsync(_profileResolutionService, cancellationToken);

    private async Task<IActionResult> GetProviderStatusAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var normalizedId = WatchlistPreferenceNormalizer.IncomingId(sourceId);
        if (string.IsNullOrWhiteSpace(normalizedId))
        {
            return BadRequest($"{source} artist ID is required.");
        }
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }
        var artistId = await _repository.GetArtistIdBySourceIdAsync(source, normalizedId, cancellationToken);
        var watching = artistId.HasValue
            && (await _repository.ResolveCanonicalWatchlistArtistIdAsync(artistId.Value, cancellationToken)).HasValue;
        return Ok(new { watching });
    }

    private async Task<IActionResult> AddProviderAsync(
        string source,
        ProviderWatchlistRequest request,
        CancellationToken cancellationToken)
    {
        var sourceId = WatchlistPreferenceNormalizer.IncomingId(request?.ArtistId);
        var artistName = WatchlistPreferenceNormalizer.IncomingText(request?.ArtistName);
        var spotifyId = WatchlistPreferenceNormalizer.SpotifyId(request?.SpotifyId);
        var deezerId = WatchlistPreferenceNormalizer.IncomingId(request?.DeezerId);
        if (request is null || string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(artistName))
        {
            return BadRequest($"{source} artist ID and artist name are required.");
        }
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var artistId = await ResolveArtistIdForProviderAsync(source, sourceId, spotifyId, deezerId, cancellationToken);
        if (await _repository.ArtistExistsAsync(artistId, cancellationToken))
        {
            await _repository.UpsertArtistSourceIdAsync(artistId, source, sourceId, cancellationToken);
            if (!string.IsNullOrWhiteSpace(spotifyId))
            {
                await _repository.UpsertArtistSourceIdAsync(artistId, SpotifySource, spotifyId, cancellationToken);
            }
            if (!string.IsNullOrWhiteSpace(deezerId))
            {
                await _repository.UpsertArtistSourceIdAsync(artistId, DeezerSource, deezerId, cancellationToken);
            }
        }
        var added = await _repository.AddWatchlistAsync(artistId, artistName, spotifyId, deezerId, cancellationToken);
        return CreateAddedResponse(artistName, added);
    }

    private async Task<IActionResult> RemoveProviderAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var normalizedId = WatchlistPreferenceNormalizer.IncomingId(sourceId);
        if (string.IsNullOrWhiteSpace(normalizedId))
        {
            return BadRequest($"{source} artist ID is required.");
        }
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }
        var artistId = await _repository.GetArtistIdBySourceIdAsync(source, normalizedId, cancellationToken);
        var canonicalId = artistId.HasValue
            ? await _repository.ResolveCanonicalWatchlistArtistIdAsync(artistId.Value, cancellationToken)
            : null;
        var removed = canonicalId.HasValue && await _repository.RemoveWatchlistAsync(canonicalId.Value, cancellationToken);
        return Ok(new { removed });
    }

    private async Task<long> ResolveArtistIdForProviderAsync(
        string source,
        string sourceId,
        string? spotifyId,
        string? deezerId,
        CancellationToken cancellationToken)
    {
        var existing = await _repository.GetArtistIdBySourceIdAsync(source, sourceId, cancellationToken);
        if (existing.HasValue)
        {
            return existing.Value;
        }
        if (!string.IsNullOrWhiteSpace(spotifyId))
        {
            var bySpotify = await ResolveArtistIdForSpotifyAsync(spotifyId, deezerId, cancellationToken);
            if (bySpotify != GetSyntheticArtistId(SpotifySource, spotifyId))
            {
                return bySpotify;
            }
        }
        if (!string.IsNullOrWhiteSpace(deezerId))
        {
            return await ResolveArtistIdForDeezerAsync(deezerId, spotifyId, cancellationToken);
        }
        return GetSyntheticArtistId(source, sourceId);
    }

    private IActionResult CreateAddedResponse(string artistName, object? addedEntry)
    {
        if (addedEntry is null)
        {
            return StatusCode(500, AddWatchlistFailedMessage);
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Watchlist added: {artistName}."));

        return Ok(addedEntry);
    }

    private async Task<long> ResolveArtistIdForSpotifyAsync(string spotifyId, string? deezerId, CancellationToken cancellationToken)
    {
        var watched = await _repository.GetWatchlistedArtistIdByProviderIdAsync(SpotifySource, spotifyId, cancellationToken);
        if (watched.HasValue)
        {
            return watched.Value;
        }
        var existing = await _repository.GetArtistIdBySourceIdAsync(SpotifySource, spotifyId, cancellationToken);
        if (existing.HasValue)
        {
            return existing.Value;
        }

        if (!string.IsNullOrWhiteSpace(deezerId))
        {
            // A Deezer id is an id, not a local artist primary key. Only a verified
            // watchlist/artist_source mapping may be reused.
            var watchedDeezer = await _repository.GetWatchlistedArtistIdByProviderIdAsync(DeezerSource, deezerId, cancellationToken);
            if (watchedDeezer.HasValue)
            {
                return watchedDeezer.Value;
            }
            var byDeezer = await _repository.GetArtistIdBySourceIdAsync(DeezerSource, deezerId, cancellationToken);
            if (byDeezer.HasValue)
            {
                return byDeezer.Value;
            }
        }

        return GetSyntheticArtistId(SpotifySource, spotifyId);
    }

    private async Task<long> ResolveArtistIdForAppleAsync(string appleId, string? deezerId, string? spotifyId, CancellationToken cancellationToken)
    {
        var existing = await _repository.GetArtistIdBySourceIdAsync(AppleSource, appleId, cancellationToken);
        if (existing.HasValue)
        {
            return existing.Value;
        }

        if (!string.IsNullOrWhiteSpace(spotifyId))
        {
            var watchedSpotify = await _repository.GetWatchlistedArtistIdByProviderIdAsync(SpotifySource, spotifyId, cancellationToken);
            if (watchedSpotify.HasValue)
            {
                return watchedSpotify.Value;
            }
            var bySpotify = await _repository.GetArtistIdBySourceIdAsync(SpotifySource, spotifyId, cancellationToken);
            if (bySpotify.HasValue)
            {
                return bySpotify.Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(deezerId))
        {
            var watchedDeezer = await _repository.GetWatchlistedArtistIdByProviderIdAsync(DeezerSource, deezerId, cancellationToken);
            if (watchedDeezer.HasValue)
            {
                return watchedDeezer.Value;
            }
            var byDeezer = await _repository.GetArtistIdBySourceIdAsync(DeezerSource, deezerId, cancellationToken);
            if (byDeezer.HasValue)
            {
                return byDeezer.Value;
            }
        }

        return GetSyntheticArtistId(AppleSource, appleId);
    }

    private async Task<long> ResolveArtistIdForDeezerAsync(string deezerId, string? spotifyId, CancellationToken cancellationToken)
    {
        var watched = await _repository.GetWatchlistedArtistIdByProviderIdAsync(DeezerSource, deezerId, cancellationToken);
        if (watched.HasValue)
        {
            return watched.Value;
        }
        var existing = await _repository.GetArtistIdBySourceIdAsync(DeezerSource, deezerId, cancellationToken);
        if (existing.HasValue)
        {
            return existing.Value;
        }

        if (!string.IsNullOrWhiteSpace(spotifyId))
        {
            var watchedSpotify = await _repository.GetWatchlistedArtistIdByProviderIdAsync(SpotifySource, spotifyId, cancellationToken);
            if (watchedSpotify.HasValue)
            {
                return watchedSpotify.Value;
            }
            var bySpotify = await _repository.GetArtistIdBySourceIdAsync(SpotifySource, spotifyId, cancellationToken);
            if (bySpotify.HasValue)
            {
                return bySpotify.Value;
            }
        }

        return GetSyntheticArtistId(DeezerSource, deezerId);
    }

    private static long GetSyntheticArtistId(string source, string sourceId)
    {
        const ulong offset = 1469598103934665603;
        const ulong prime = 1099511628211;
        ulong hash = offset;
        var input = $"{source}:{sourceId}";
        foreach (var ch in input)
        {
            hash ^= (byte)ch;
            hash *= prime;
        }

        var value = unchecked((long)hash);
        if (value >= 0)
        {
            value = -value - 1;
        }
        if (value == 0)
        {
            value = long.MinValue + 1;
        }
        return value;
    }

}
