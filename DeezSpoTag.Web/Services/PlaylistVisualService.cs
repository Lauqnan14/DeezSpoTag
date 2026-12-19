using DeezSpoTag.Core.Security;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Settings;
using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace DeezSpoTag.Web.Services;

public sealed class PlaylistVisualService
{
    private static readonly TimeSpan VisualMaterializationTimeout = TimeSpan.FromSeconds(10);
    private static readonly SearchValues<char> QueryOrFragmentDelimiters = SearchValues.Create("?#");
    /// <summary>
    /// Reserved path used when a source or id cannot address a directory inside the visuals
    /// root. It keeps every read/write/delete on a harmless path under the root instead of
    /// letting a malformed segment escape it.
    /// <para>
    /// The leading space is the collision guard: <see cref="SanitizeSegment"/> trims its
    /// input, so no real playlist can ever address this directory shape, even one literally
    /// named "__invalid__".
    /// </para>
    /// </summary>
    private const string InvalidVisualSegment = " __invalid__";
    private readonly ConcurrentDictionary<string, string[]> _directoryListingCache = new(StringComparer.Ordinal);
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<PlaylistVisualService> _logger;
    private readonly AppleMusicCatalogService? _appleMusicCatalogService;
    private readonly DeezSpoTagSettingsService? _settingsService;

    public PlaylistVisualService(
        IHttpClientFactory httpClientFactory,
        IWebHostEnvironment environment,
        ILogger<PlaylistVisualService> logger)
        : this(httpClientFactory, environment, null, logger, null)
    {
    }

    public PlaylistVisualService(
        IHttpClientFactory httpClientFactory,
        IWebHostEnvironment environment,
        AppleMusicCatalogService? appleMusicCatalogService,
        ILogger<PlaylistVisualService> logger)
        : this(httpClientFactory, environment, appleMusicCatalogService, logger, null)
    {
    }

    public PlaylistVisualService(
        IHttpClientFactory httpClientFactory,
        IWebHostEnvironment environment,
        AppleMusicCatalogService? appleMusicCatalogService,
        ILogger<PlaylistVisualService> logger,
        DeezSpoTagSettingsService? settingsService)
    {
        _httpClientFactory = httpClientFactory;
        _environment = environment;
        _appleMusicCatalogService = appleMusicCatalogService;
        _logger = logger;
        _settingsService = settingsService;
    }

    public async Task<string?> ResolveManagedVisualUrlAsync(
        string source,
        string sourceId,
        string? playlistName,
        string? remoteUrl,
        bool reuseSavedArtwork,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        if (!ShouldManageVisual(source, playlistName))
        {
            return remoteUrl;
        }

        var existing = GetStoredVisual(source, sourceId);
        var existingUrl = TryBuildExistingVisualUrl(source, sourceId, existing);
        if (!forceRefresh && !string.IsNullOrWhiteSpace(existingUrl))
        {
            return existingUrl;
        }

        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return existingUrl;
        }

        var result = await MaterializeVisualAsync(
            source,
            sourceId,
            remoteUrl,
            reuseSavedArtwork,
            existingUrl,
            cancellationToken);
        return result.Url;
    }

    public async Task<PlaylistArtworkInspectionResult> InspectSourceArtworkAsync(
        string source,
        string sourceId,
        string? playlistName,
        string? remoteUrl,
        bool activateChangedArtwork,
        bool authoritativeRemoval,
        CancellationToken cancellationToken)
    {
        var previousStill = GetStoredStillVisual(source, sourceId);
        var previousHash = ComputeContentHash(previousStill?.FilePath);
        var previousAnimated = GetStoredAnimatedVisual(source, sourceId);
        var previousAnimatedHash = ComputeContentHash(previousAnimated?.FilePath);

        if (!ShouldManageVisual(source, playlistName))
        {
            return new PlaylistArtworkInspectionResult(
                PlaylistArtworkInspectionStatus.Unsupported,
                remoteUrl,
                previousStill,
                previousAnimated,
                previousHash,
                previousAnimatedHash,
                Changed: false,
                "Playlist artwork inspection is not supported for this source.");
        }

        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return authoritativeRemoval
                ? new PlaylistArtworkInspectionResult(
                    PlaylistArtworkInspectionStatus.AuthoritativelyRemoved,
                    null,
                    previousStill,
                    previousAnimated,
                    previousHash,
                    previousAnimatedHash,
                    Changed: false,
                    null)
                : new PlaylistArtworkInspectionResult(
                    PlaylistArtworkInspectionStatus.TemporarilyUnavailable,
                    null,
                    previousStill,
                    previousAnimated,
                    previousHash,
                    previousAnimatedHash,
                    Changed: false,
                    "The source did not return an artwork identity.");
        }

        var existingUrl = TryBuildExistingVisualUrl(source, sourceId, GetStoredVisual(source, sourceId));
        var materialized = await MaterializeVisualAsync(
            source,
            sourceId,
            remoteUrl,
            reuseSavedArtwork: !activateChangedArtwork,
            existingUrl,
            cancellationToken);
        if (!materialized.RemoteValidated)
        {
            return new PlaylistArtworkInspectionResult(
                PlaylistArtworkInspectionStatus.TemporarilyUnavailable,
                remoteUrl.Trim(),
                previousStill,
                previousAnimated,
                previousHash,
                previousAnimatedHash,
                Changed: false,
                materialized.Error ?? "The source artwork could not be downloaded and validated.");
        }

        var managedUrl = materialized.Url;
        var currentStill = GetStoredVisualFromManagedUrl(source, sourceId, managedUrl)
            ?? GetStoredStillVisual(source, sourceId);
        var currentHash = ComputeContentHash(currentStill?.FilePath);
        if (currentStill is null || string.IsNullOrWhiteSpace(currentHash))
        {
            return new PlaylistArtworkInspectionResult(
                PlaylistArtworkInspectionStatus.TemporarilyUnavailable,
                remoteUrl.Trim(),
                previousStill,
                previousAnimated,
                previousHash,
                previousAnimatedHash,
                Changed: false,
                "The source artwork could not be downloaded and validated.");
        }

        var animated = await ResolveApplePlaylistAnimatedVisualAsync(
            source,
            sourceId,
            cancellationToken,
            forceRefresh: activateChangedArtwork);
        var animatedHash = ComputeContentHash(animated?.FilePath);
        // A first-ever materialization is not a change: without a previously stored
        // visual there is nothing the artwork changed *from*. Counting it as changed
        // flags every just-added playlist's initial cover as "new artwork".
        var hadPreviousVisual = !string.IsNullOrWhiteSpace(previousHash)
            || !string.IsNullOrWhiteSpace(previousAnimatedHash);
        var changed = hadPreviousVisual
            && (!string.Equals(previousHash, currentHash, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(previousAnimatedHash, animatedHash, StringComparison.OrdinalIgnoreCase));
        return new PlaylistArtworkInspectionResult(
            changed ? PlaylistArtworkInspectionStatus.Available : PlaylistArtworkInspectionStatus.Unchanged,
            remoteUrl.Trim(),
            currentStill,
            animated,
            currentHash,
            animatedHash,
            changed,
            null);
    }

    private async Task<VisualMaterializationResult> MaterializeVisualAsync(
        string source,
        string sourceId,
        string remoteUrl,
        bool reuseSavedArtwork,
        string? existingUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!TryNormalizeRemoteImageUri(remoteUrl, out var normalizedRemoteUri))
            {
                return new VisualMaterializationResult(
                    ResolveUnmaterializedVisualUrl(remoteUrl, reuseSavedArtwork, existingUrl),
                    false,
                    "The source artwork URL is invalid.");
            }

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(VisualMaterializationTimeout);
            var materializationToken = timeoutSource.Token;
            var client = _httpClientFactory.CreateClient();
            using var response = await client.GetAsync(normalizedRemoteUri, materializationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new VisualMaterializationResult(
                    ResolveUnmaterializedVisualUrl(remoteUrl, reuseSavedArtwork, existingUrl),
                    false,
                    $"The source artwork request returned HTTP {(int)response.StatusCode}.");
            }

            var visualDir = GetVisualDirectory(source, sourceId);
            EnsureVisualDirectory(visualDir);

            var bytes = await response.Content.ReadAsByteArrayAsync(materializationToken);
            if (bytes.Length == 0)
            {
                return new VisualMaterializationResult(
                    ResolveUnmaterializedVisualUrl(remoteUrl, reuseSavedArtwork, existingUrl),
                    false,
                    "The source artwork response was empty.");
            }

            var extension = ResolveImageExtension(response.Content.Headers.ContentType?.MediaType, normalizedRemoteUri);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var fileName = $"cover-{hash}{extension}";
            var targetPath = Path.Join(visualDir, fileName);
            if (!File.Exists(targetPath))
            {
                await File.WriteAllBytesAsync(targetPath, bytes, cancellationToken);
            }

            if (!reuseSavedArtwork)
            {
                SetActiveVisual(source, sourceId, fileName);
            }

            return new VisualMaterializationResult(
                BuildVisualUrl(source, sourceId, File.GetLastWriteTimeUtc(targetPath)),
                true,
                null);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Timed out while materializing playlist visual for {Source}:{SourceId}",
                LogSanitizer.OneLine(source),
                LogSanitizer.OneLine(sourceId));
            return new VisualMaterializationResult(
                ResolveUnmaterializedVisualUrl(remoteUrl, reuseSavedArtwork, existingUrl),
                false,
                "The source artwork request timed out.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to materialize playlist visual for {Source}:{SourceId}",
                LogSanitizer.OneLine(source),
                LogSanitizer.OneLine(sourceId));
            return new VisualMaterializationResult(
                ResolveUnmaterializedVisualUrl(remoteUrl, reuseSavedArtwork, existingUrl),
                false,
                ex.Message);
        }
    }

    public StoredPlaylistVisual? GetStoredVisual(string source, string sourceId)
    {
        var visualDir = GetVisualDirectory(source, sourceId);
        if (!Directory.Exists(visualDir))
        {
            return null;
        }

        var activePath = ResolveContainedVisualPath(visualDir, ReadActiveFileName(visualDir));
        var animatedFile = new[]
            {
                Path.Join(visualDir, "cover.webp"),
                Path.Join(visualDir, "cover.gif")
            }
            .FirstOrDefault(File.Exists);
        var file = !string.IsNullOrWhiteSpace(animatedFile)
            ? animatedFile
            : activePath is not null
            ? activePath
            : EnumerateVisualFiles(visualDir)
                .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
                .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(file))
        {
            return null;
        }

        if (!File.Exists(file))
        {
            return null;
        }

        return new StoredPlaylistVisual(
            file,
            ResolveContentType(file),
            true,
            BuildVisualVariantUrl(source, sourceId, Path.GetFileName(file), File.GetLastWriteTimeUtc(file)));
    }

    public StoredPlaylistVisual? GetStoredStillVisual(string source, string sourceId)
        => GetStoredVisuals(source, sourceId)
            .FirstOrDefault(static visual =>
                visual.ContentType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase)
                || visual.ContentType.Equals("image/png", StringComparison.OrdinalIgnoreCase)
                || visual.ContentType.Equals("image/webp", StringComparison.OrdinalIgnoreCase)
                    && !IsManagedAnimatedVisualFile(visual.FilePath));

    public StoredPlaylistVisual? GetActiveStoredStillVisual(string source, string sourceId)
    {
        var visualDir = GetVisualDirectory(source, sourceId);
        var activePath = ResolveContainedVisualPath(visualDir, ReadActiveFileName(visualDir));
        if (activePath is not null && File.Exists(activePath))
        {
            var active = new StoredPlaylistVisual(
                activePath,
                ResolveContentType(activePath),
                true,
                BuildVisualVariantUrl(source, sourceId, Path.GetFileName(activePath), File.GetLastWriteTimeUtc(activePath)));
            if (active.ContentType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase)
                || active.ContentType.Equals("image/png", StringComparison.OrdinalIgnoreCase))
            {
                return active;
            }
        }

        return GetStoredStillVisual(source, sourceId);
    }

    public StoredPlaylistVisual? GetStoredAnimatedVisual(string source, string sourceId)
        => GetStoredVisuals(source, sourceId)
            .FirstOrDefault(static visual =>
                visual.ContentType.Equals("image/webp", StringComparison.OrdinalIgnoreCase)
                    && IsManagedAnimatedVisualFile(visual.FilePath)
                || visual.ContentType.Equals("image/gif", StringComparison.OrdinalIgnoreCase)
                || visual.ContentType.Equals("video/mp4", StringComparison.OrdinalIgnoreCase));

    private static bool IsManagedAnimatedVisualFile(string path)
    {
        var fileName = Path.GetFileName(path);
        return fileName.Equals("cover.webp", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("cover_tall.webp", StringComparison.OrdinalIgnoreCase);
    }

    public string? GetActiveArtworkRevision(string source, string sourceId)
    {
        var stillHash = ComputeContentHash(GetActiveStoredStillVisual(source, sourceId)?.FilePath);
        var animatedHash = ComputeContentHash(GetStoredAnimatedVisual(source, sourceId)?.FilePath);
        return BuildArtworkRevision(stillHash, animatedHash);
    }

    public string? GetTargetArtworkRevision(string source, string sourceId, string targetService)
    {
        var normalizedTarget = (targetService ?? string.Empty).Trim().ToLowerInvariant();
        var visual = normalizedTarget == "navidrome"
            ? GetStoredAnimatedVisual(source, sourceId) ?? GetActiveStoredStillVisual(source, sourceId)
            : GetActiveStoredStillVisual(source, sourceId);
        return ComputeContentHash(visual?.FilePath);
    }

    public async Task<StoredPlaylistVisual?> ResolveApplePlaylistAnimatedVisualAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        try
        {
            var existing = GetStoredAnimatedVisual(source, sourceId);
            if (existing != null && !forceRefresh)
            {
                return existing;
            }

            if (_appleMusicCatalogService == null
                || !IsAppleSource(source)
                || string.IsNullOrWhiteSpace(sourceId))
            {
                return null;
            }

            var visualDir = GetVisualDirectory(source, sourceId);
            var result = await AppleQueueHelpers.SaveAnimatedArtworkAsync(
                _appleMusicCatalogService,
                _httpClientFactory,
                new AppleQueueHelpers.AnimatedArtworkSaveRequest
                {
                    AppleId = sourceId,
                    CollectionType = "playlist",
                    CollectionId = sourceId,
                    BaseFileName = "cover",
                    Storefront = "us",
                    MaxResolution = 2160,
                    OutputDir = visualDir,
                    OutputFormats = new[] { "webp" },
                    RenameExistingArtwork = true,
                    MaxSizeMb = ResolveAnimatedArtworkMaxSizeMb(),
                    Logger = _logger
                },
                cancellationToken);
            // The helper creates the playlist directory itself, so the listings cached
            // during segment resolution must be dropped just as for our own writes.
            InvalidateVisualDirectoryHierarchy(visualDir);
            var squarePath = result.Paths.FirstOrDefault(path =>
                Path.GetFileName(path).Equals("cover.webp", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(squarePath))
            {
                await MaterializeMatchingApplePlaylistStillAsync(
                    visualDir,
                    sourceId,
                    cancellationToken);
            }

            return string.IsNullOrWhiteSpace(squarePath)
                ? null
                : new StoredPlaylistVisual(
                    squarePath,
                    "image/webp",
                    false,
                    BuildVisualVariantUrl(source, sourceId, Path.GetFileName(squarePath), File.GetLastWriteTimeUtc(squarePath)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(
                ex,
                "Apple playlist animated artwork could not be cached for {Source}:{SourceId}.",
                LogSanitizer.OneLine(source),
                LogSanitizer.OneLine(sourceId));
            return GetStoredAnimatedVisual(source, sourceId);
        }
    }

    /// <summary>
    /// The animated-artwork size budget from the user's own settings (Technical tab),
    /// so playlist visuals honour the same preference as downloads. Falls back to the
    /// default when no settings service is available (tests) or settings cannot be read.
    /// </summary>
    private int ResolveAnimatedArtworkMaxSizeMb()
    {
        if (_settingsService == null)
        {
            return AppleQueueHelpers.DefaultAnimatedArtworkMaxSizeMb;
        }

        try
        {
            return AppleQueueHelpers.ResolveAnimatedArtworkMaxSizeMb(_settingsService.LoadSettings());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Playlist animated artwork size budget could not be read from settings; using the default.");
            return AppleQueueHelpers.DefaultAnimatedArtworkMaxSizeMb;
        }
    }

    private static string? ComputeContentHash(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private async Task MaterializeMatchingApplePlaylistStillAsync(
        string visualDir,
        string playlistId,
        CancellationToken cancellationToken)
    {
        var destinationPath = Path.Join(visualDir, "cover.jpg");
        if (File.Exists(destinationPath))
        {
            return;
        }

        var url = await AppleQueueHelpers.ResolveAppleCollectionCoverFromCatalogAsync(
            _appleMusicCatalogService!,
            "playlist",
            playlistId,
            "us",
            2000,
            _logger,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var client = _httpClientFactory.CreateClient();
        var bytes = await client.GetByteArrayAsync(url, cancellationToken);
        if (bytes.Length == 0)
        {
            return;
        }

        EnsureVisualDirectory(visualDir);
        var temporaryPath = Path.Join(visualDir, $".cover.{Guid.NewGuid():N}.tmp.jpg");
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken);
            if (!File.Exists(destinationPath))
            {
                File.Move(temporaryPath, destinationPath);
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public StoredPlaylistVisual? GetStoredVisualFromManagedUrl(string source, string sourceId, string? managedUrl)
    {
        if (!IsManagedVisualUrl(managedUrl))
        {
            return null;
        }

        var fileName = TryExtractManagedVisualFileName(managedUrl);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return GetStoredVisual(source, sourceId);
        }

        var visualDir = GetVisualDirectory(source, sourceId);
        var filePath = ResolveContainedVisualPath(visualDir, fileName);
        if (filePath is null || !File.Exists(filePath))
        {
            return null;
        }

        var activeFileName = ResolveActiveFileName(visualDir);
        return new StoredPlaylistVisual(
            filePath,
            ResolveContentType(filePath),
            string.Equals(fileName, activeFileName, StringComparison.OrdinalIgnoreCase),
            BuildVisualVariantUrl(source, sourceId, fileName, File.GetLastWriteTimeUtc(filePath)));
    }

    public IReadOnlyList<StoredPlaylistVisual> GetStoredVisuals(string source, string sourceId)
    {
        var visualDir = GetVisualDirectory(source, sourceId);
        if (!Directory.Exists(visualDir))
        {
            return Array.Empty<StoredPlaylistVisual>();
        }

        var activeFileName = ResolveActiveFileName(visualDir);
        return EnumerateVisualFiles(visualDir)
            .OrderByDescending(path => string.Equals(Path.GetFileName(path), activeFileName, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(path => File.GetLastWriteTimeUtc(path))
            .Select(path => new StoredPlaylistVisual(
                path,
                ResolveContentType(path),
                string.Equals(Path.GetFileName(path), activeFileName, StringComparison.OrdinalIgnoreCase),
                BuildVisualVariantUrl(source, sourceId, Path.GetFileName(path), File.GetLastWriteTimeUtc(path))))
            .ToList();
    }

    public void DeleteStoredVisuals(string source, string sourceId)
    {
        var visualsRoot = GetVisualsRoot();
        var visualDir = GetVisualDirectory(source, sourceId);
        // Defense in depth: never recursively delete the root itself or anything above it,
        // whatever a caller supplied as source/id.
        if (!IsStrictlyContainedInDirectory(visualsRoot, visualDir))
        {
            return;
        }

        // The directory may already be gone (an external delete): cached listings can still
        // name it, so they are dropped even when there is nothing left to delete.
        InvalidateVisualDirectoryHierarchy(visualDir);
        if (!Directory.Exists(visualDir))
        {
            return;
        }

        try
        {
            Directory.Delete(visualDir, recursive: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to remove playlist visuals for {Source}:{SourceId}",
                LogSanitizer.OneLine(source),
                LogSanitizer.OneLine(sourceId));
        }
        finally
        {
            // Even a failed or partial delete changes what the listing sees, so the
            // cached entries are dropped on every outcome.
            InvalidateVisualDirectoryHierarchy(visualDir);
        }
    }

    public async Task<string?> StoreUploadedVisualAsync(
        string source,
        string sourceId,
        byte[] bytes,
        string? contentType,
        CancellationToken cancellationToken)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        var visualDir = GetVisualDirectory(source, sourceId);
        EnsureVisualDirectory(visualDir);

        var extension = ResolveImageExtension(contentType, null);
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var fileName = $"cover-{hash}{extension}";
        var targetPath = Path.Join(visualDir, fileName);
        if (!File.Exists(targetPath))
        {
            await File.WriteAllBytesAsync(targetPath, bytes, cancellationToken);
        }

        SetActiveVisual(source, sourceId, fileName);
        return BuildVisualUrl(source, sourceId, File.GetLastWriteTimeUtc(targetPath));
    }

    public static bool IsManagedVisualUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Contains("/api/library/playlists/", StringComparison.OrdinalIgnoreCase)
            && value.Contains("/visual", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateVisualFiles(string visualDir)
    {
        return Directory.EnumerateFiles(visualDir, "*", SearchOption.TopDirectoryOnly)
            .Where(path =>
            {
                var name = Path.GetFileName(path);
                return name.StartsWith("cover-", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cover.jpg", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cover.jpeg", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cover.png", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cover.webp", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cover.gif", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cover.mp4", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cover_tall.webp", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cover_tall.gif", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cover_tall.mp4", StringComparison.OrdinalIgnoreCase);
            });
    }

    private static bool IsAppleSource(string source)
        => source.Equals("apple", StringComparison.OrdinalIgnoreCase)
            || source.Equals("applemusic", StringComparison.OrdinalIgnoreCase)
            || source.Equals("itunes", StringComparison.OrdinalIgnoreCase);

    public bool SetActiveVisual(string source, string sourceId, string fileName)
    {
        var visualDir = GetVisualDirectory(source, sourceId);
        if (!Directory.Exists(visualDir))
        {
            return false;
        }

        var targetPath = ResolveContainedVisualPath(visualDir, fileName);
        if (targetPath is null || !File.Exists(targetPath))
        {
            return false;
        }

        File.WriteAllText(Path.Join(visualDir, "active.txt"), fileName);
        return true;
    }

    private string GetVisualsRoot()
        => Path.Join(AppDataPaths.GetDataRoot(_environment), "playlist-visuals");

    private string GetVisualDirectory(string source, string sourceId)
    {
        var visualsRoot = GetVisualsRoot();
        // Sources and ids arrive from routes and request bodies with arbitrary casing, while
        // the folders were created from the stored spelling. Resolve an existing folder
        // case-insensitively so "Spotify" and "spotify" address the same artwork.
        var sourceDir = ResolveCaseInsensitiveSegment(visualsRoot, SanitizeSegment(source));
        var candidate = ResolveCaseInsensitiveSegment(sourceDir, SanitizeSegment(sourceId));
        var canonical = Path.GetFullPath(candidate);
        // Defense in depth: the segment sanitizer already refuses dot segments, and this
        // containment check keeps every read/write/delete under the visuals root even if a
        // future segment rule regresses.
        return IsStrictlyContainedInDirectory(visualsRoot, canonical)
            ? canonical
            : Path.Join(visualsRoot, InvalidVisualSegment, InvalidVisualSegment);
    }

    private string ResolveCaseInsensitiveSegment(string parent, string segment)
    {
        var exact = Path.Join(parent, segment);
        if (Directory.Exists(exact) || !Directory.Exists(parent))
        {
            return exact;
        }

        // One listing per directory instead of one enumeration per lookup: a runtime poll
        // resolves every playlist, and re-enumerating the same parent for each one is
        // quadratic. The cache is invalidated by this service's own creates/deletes.
        var parentPath = Path.GetFullPath(parent);
        var entries = GetCachedListing(parentPath);
        var match = FindListedSegment(entries, segment);
        if (match is null)
        {
            // A negative answer from the cache is never trusted. A racing writer can
            // re-add a listing it captured before its own invalidation, and the parent can
            // disappear between the Exists check above and the enumeration. Re-reading the
            // filesystem once bounds both races instead of caching a wrong "missing".
            entries = TryListDirectories(parentPath);
            if (entries is not null)
            {
                _directoryListingCache[parentPath] = entries;
            }

            match = FindListedSegment(entries, segment);
        }

        // Known limit: a listing cached before another process deleted a directory and
        // recreated it with different casing can still name the old spelling. The
        // stale-negative direction is re-checked above; a stale positive is corrected by
        // the next create/delete through this service (both invalidate the hierarchy).
        return match is null ? exact : Path.Join(parent, match);
    }

    private string[]? GetCachedListing(string parentPath)
        => _directoryListingCache.TryGetValue(parentPath, out var entries)
            ? entries
            : TryListDirectories(parentPath) is { } listed
                ? _directoryListingCache.GetOrAdd(parentPath, listed)
                : null;

    private static string? FindListedSegment(string[]? entries, string segment)
        => entries?.FirstOrDefault(
            name => string.Equals(name, segment, StringComparison.OrdinalIgnoreCase));

    private static string[]? TryListDirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path)
                .Select(Path.GetFileName)
                .Where(static name => !string.IsNullOrEmpty(name))
                .Select(static name => name!)
                .ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            // Removed between the caller's Exists check and this enumeration.
            return null;
        }
    }

    private void InvalidateDirectoryListing(params string?[] directories)
    {
        foreach (var directory in directories)
        {
            if (!string.IsNullOrWhiteSpace(directory))
            {
                _directoryListingCache.TryRemove(Path.GetFullPath(directory), out _);
            }
        }
    }

    /// <summary>
    /// Creates the playlist's visual directory and drops every cached listing it changes.
    /// A cached listing of the visuals root that predates a new source directory makes the
    /// next lookup with a different casing miss it and create a duplicate directory.
    /// </summary>
    private void EnsureVisualDirectory(string visualDir)
    {
        Directory.CreateDirectory(visualDir);
        InvalidateVisualDirectoryHierarchy(visualDir);
    }

    private void InvalidateVisualDirectoryHierarchy(string visualDir)
    {
        // The id directory, its source directory and the visuals root are each used as a
        // listing parent during segment resolution, so each cached listing is affected.
        InvalidateDirectoryListing(
            visualDir,
            Path.GetDirectoryName(visualDir),
            Path.GetDirectoryName(Path.GetDirectoryName(visualDir)));
    }

    private static bool ShouldManageVisual(string source, string? playlistName)
    {
        if (string.Equals(source, LibraryRecommendationService.RecommendationSource, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var normalizedName = (playlistName ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedName.Contains("top songs", StringComparison.Ordinal)
            || normalizedName.Contains("trending songs", StringComparison.Ordinal)
            || normalizedName.Contains("trending song", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static string BuildVisualUrl(string source, string sourceId, DateTime lastWriteUtc)
    {
        var version = new DateTimeOffset(lastWriteUtc).ToUnixTimeSeconds();
        return $"/api/library/playlists/{Uri.EscapeDataString(source)}/{Uri.EscapeDataString(sourceId)}/visual?v={version}";
    }

    private static string BuildVisualVariantUrl(string source, string sourceId, string fileName, DateTime lastWriteUtc)
    {
        var version = new DateTimeOffset(lastWriteUtc).ToUnixTimeSeconds();
        return $"/api/library/playlists/{Uri.EscapeDataString(source)}/{Uri.EscapeDataString(sourceId)}/visual?file={Uri.EscapeDataString(fileName)}&v={version}";
    }

    private static string? ReadActiveFileName(string visualDir)
    {
        var markerPath = Path.Join(visualDir, "active.txt");
        if (!File.Exists(markerPath))
        {
            return null;
        }

        var value = (File.ReadAllText(markerPath) ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? ResolveActiveFileName(string visualDir)
    {
        var activePath = ResolveContainedVisualPath(visualDir, ReadActiveFileName(visualDir));
        if (activePath is not null && File.Exists(activePath))
        {
            return Path.GetFileName(activePath);
        }

        var latest = EnumerateVisualFiles(visualDir)
            .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
            .FirstOrDefault();
        return string.IsNullOrWhiteSpace(latest) ? null : Path.GetFileName(latest);
    }

    /// <summary>
    /// A stored visual is addressed by a bare file name. A value that names a directory or
    /// contains a separator is never a stored visual, so it is rejected before any join.
    /// </summary>
    private static bool IsSafeVisualFileName(string? fileName)
        => !string.IsNullOrWhiteSpace(fileName)
           && fileName is not ("." or "..")
           && fileName.IndexOf('\0') < 0
           && fileName.IndexOf('/') < 0
           && fileName.IndexOf('\\') < 0
           && string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="candidatePath"/>, after canonicalization, is a descendant
    /// of <paramref name="directory"/> rather than merely sharing a string prefix - and is
    /// not the directory itself.
    /// </summary>
    private static bool IsStrictlyContainedInDirectory(string directory, string candidatePath)
    {
        var root = Path.GetFullPath(directory);
        var candidate = Path.GetFullPath(candidatePath);
        return !string.Equals(root, candidate, StringComparison.Ordinal)
               && IsContainedInDirectory(root, candidate);
    }

    /// <summary>
    /// True when <paramref name="candidatePath"/>, after canonicalization, is a descendant
    /// of <paramref name="directory"/> rather than merely sharing a string prefix.
    /// </summary>
    private static bool IsContainedInDirectory(string directory, string candidatePath)
    {
        var root = Path.GetFullPath(directory);
        var candidate = Path.GetFullPath(candidatePath);
        var relative = Path.GetRelativePath(root, candidate);
        return !Path.IsPathRooted(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>
    /// Canonicalizes a stored file name against the playlist's visual directory and returns
    /// the full path only when it stays inside that directory.
    /// </summary>
    private static string? ResolveContainedVisualPath(string visualDir, string? fileName)
    {
        if (!IsSafeVisualFileName(fileName))
        {
            return null;
        }

        var candidate = Path.Join(visualDir, fileName);
        return IsContainedInDirectory(visualDir, candidate) ? candidate : null;
    }

    private static string? ResolveUnmaterializedVisualUrl(
        string remoteUrl,
        bool reuseSavedArtwork,
        string? existingUrl)
    {
        if (reuseSavedArtwork && !string.IsNullOrWhiteSpace(existingUrl))
        {
            return existingUrl;
        }

        return remoteUrl;
    }

    private static string? TryBuildExistingVisualUrl(string source, string sourceId, StoredPlaylistVisual? existing)
    {
        if (existing == null || !File.Exists(existing.FilePath))
        {
            return null;
        }

        return BuildVisualUrl(source, sourceId, File.GetLastWriteTimeUtc(existing.FilePath));
    }

    private static string? TryExtractManagedVisualFileName(string? managedUrl)
    {
        if (string.IsNullOrWhiteSpace(managedUrl))
        {
            return null;
        }

        var queryIndex = managedUrl.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex < 0 || queryIndex == managedUrl.Length - 1)
        {
            return null;
        }

        foreach (var pair in managedUrl[(queryIndex + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separatorIndex = pair.IndexOf('=', StringComparison.Ordinal);
            var key = separatorIndex >= 0 ? pair[..separatorIndex] : pair;
            if (!string.Equals(Uri.UnescapeDataString(key), "file", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = separatorIndex >= 0 ? pair[(separatorIndex + 1)..] : string.Empty;
            return string.IsNullOrWhiteSpace(value) ? null : Uri.UnescapeDataString(value);
        }

        return null;
    }

    private static string ResolveImageExtension(string? mediaType, string? url)
    {
        var normalized = (mediaType ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Contains("png", StringComparison.Ordinal))
        {
            return ".png";
        }

        if (normalized.Contains("webp", StringComparison.Ordinal))
        {
            return ".webp";
        }

        if (normalized.Contains("gif", StringComparison.Ordinal))
        {
            return ".gif";
        }

        var normalizedUrl = url ?? string.Empty;
        var queryOrFragmentIndex = normalizedUrl.AsSpan().IndexOfAny(QueryOrFragmentDelimiters);
        var pathOnlyUrl = queryOrFragmentIndex >= 0
            ? normalizedUrl[..queryOrFragmentIndex]
            : normalizedUrl;
        var ext = Path.GetExtension(pathOnlyUrl);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
                ? ext.ToLowerInvariant()
                : ".jpg";
    }

    private static string ResolveContentType(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".mp4" => "video/mp4",
            _ => "image/jpeg"
        };
    }

    private static string SanitizeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value
            .Trim()
            .Select(ch => invalid.Contains(ch) || ch is '/' or '\\' ? '_' : ch)
            .ToArray();
        var sanitized = new string(chars);
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return "unknown";
        }

        // "." and ".." name the current and parent directory, and Windows strips trailing
        // dots and spaces, so a segment made only of dots and spaces would collapse to
        // nothing or to a parent reference. Those are replaced rather than kept.
        return sanitized.All(static ch => ch is '.' or ' ')
            ? new string('_', sanitized.Length)
            : sanitized;
    }

    public sealed record StoredPlaylistVisual(string FilePath, string ContentType, bool IsActive = false, string? Url = null);

    private sealed record VisualMaterializationResult(string? Url, bool RemoteValidated, string? Error);

    public enum PlaylistArtworkInspectionStatus
    {
        Available,
        Unchanged,
        AuthoritativelyRemoved,
        TemporarilyUnavailable,
        Unsupported
    }

    public sealed record PlaylistArtworkInspectionResult(
        PlaylistArtworkInspectionStatus Status,
        string? RemoteIdentity,
        StoredPlaylistVisual? Still,
        StoredPlaylistVisual? Animated,
        string? StillContentHash,
        string? AnimatedContentHash,
        bool Changed,
        string? Error)
    {
        public string? Revision => BuildArtworkRevision(StillContentHash, AnimatedContentHash);
    }

    private static string? BuildArtworkRevision(string? stillContentHash, string? animatedContentHash)
        => string.IsNullOrWhiteSpace(stillContentHash) && string.IsNullOrWhiteSpace(animatedContentHash)
            ? null
            : Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"{stillContentHash ?? "-"}|{animatedContentHash ?? "-"}"))).ToLowerInvariant();

    private static bool TryNormalizeRemoteImageUri(string value, out string normalizedUri)
    {
        normalizedUri = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (uri.Host.Equals("image-cdn-ak.spotifycdn.com", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(uri)
            {
                Host = "i.scdn.co",
                Port = -1
            };
            uri = builder.Uri;
        }

        normalizedUri = uri.AbsoluteUri;
        return true;
    }
}
